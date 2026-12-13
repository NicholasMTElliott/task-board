using TaskBoard.Board.Claims;
using TaskBoard.Board.Resources;

namespace TaskBoard.Worker.Clients;

/// <summary>Lease timing (P4-4): the TTL is the card claim's lease plus 30 s, renewals run at a third of the claim lease.</summary>
public sealed record ResourceLeaseTiming(TimeSpan Ttl, TimeSpan RenewEvery, TimeSpan Margin)
{
    /// <summary>The product's timing: claim lease 2 min gives a 150 s TTL, a renewal every 40 s, a 15 s margin.</summary>
    public static ResourceLeaseTiming ForClaimLease(TimeSpan claimLease) =>
        new(claimLease + TimeSpan.FromSeconds(30), claimLease / 3, Min(TimeSpan.FromSeconds(15), claimLease / 4));

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}

/// <summary>How the executors of one provider are wrapped (P4-4). Kept in one place so a test can pin the order.</summary>
public static class ResourceLeasing
{
    /// <summary>
    /// Leases INSIDE, <paramref name="outer"/> (the quota wrapper) OUTSIDE: a quota probe keeps its probe slot while it waits for a
    /// lease, and a rate limit still marks the account while the lease is released on the way out (H3). A provider with no
    /// resources, or a process that takes no leases, gets the executor unchanged inside <paramref name="outer"/>.
    /// </summary>
    public static IAgentExecutor Wrap(
        string provider, IAgentExecutor executor, ResourcePlan? plan, ResourceLeaseContext? context,
        Func<IAgentExecutor, IAgentExecutor>? outer = null)
    {
        if (context is not null && plan is not null && plan.For(provider) is { Count: > 0 } needed)
            executor = new ResourceLeasingExecutor(executor, provider, needed, context);
        return outer is null ? executor : outer(executor);
    }

    /// <summary>
    /// How long a probe run keeps the quota probe slot: the executor's hard timeout, plus the time its first lease may wait, plus a
    /// margin (H3). The probe slot is taken before the run starts, so the wait for a lease happens while the slot is held.
    /// </summary>
    public static TimeSpan ProbeLease(int executorTimeoutSeconds, TimeSpan firstWait) =>
        TimeSpan.FromSeconds(executorTimeoutSeconds) + firstWait + TimeSpan.FromMinutes(10);
}

/// <summary>What the decorators of one process share: the store, the timing, who this process is and the optional GPU signal.</summary>
public sealed class ResourceLeaseContext(
    IResourceStore store,
    ResourceLeaseKeeper keeper,
    ResourceLeaseTiming timing,
    string projectId,
    string host,
    TimeSpan firstWait,
    Func<Guid?> workerId,
    ILogger logger,
    GpuSignalPublisher? gpu = null,
    TimeSpan? pollEvery = null,
    bool allowUnfenced = false,
    TimeProvider? clock = null)
{
    public IResourceStore Store { get; } = store;
    public ResourceLeaseKeeper Keeper { get; } = keeper;
    public ResourceLeaseTiming Timing { get; } = timing;
    public string ProjectId { get; } = projectId;
    public string Host { get; } = host;
    /// <summary>How long a run's FIRST acquisition waits (H1, H2).</summary>
    public TimeSpan FirstWait { get; } = firstWait;
    public Func<Guid?> WorkerId { get; } = workerId;
    public ILogger Logger { get; } = logger;
    public GpuSignalPublisher? Gpu { get; } = gpu;
    public TimeSpan PollEvery { get; } = pollEvery ?? TimeSpan.FromSeconds(2);
    /// <summary>Test seam: a call with no claim fence runs unleased instead of being refused.</summary>
    public bool AllowUnfenced { get; } = allowUnfenced;
    public TimeProvider Clock { get; } = clock ?? TimeProvider.System;
}

/// <summary>
/// Takes the resource leases a provider needs around every call of its executor (P4-4): an agent step, a gate, an optional step, an
/// evaluator, the merge resolver, a candidate, a step-loop attempt. It sits INSIDE the quota wrapper (a probe keeps its probe slot
/// while it waits for a lease) and wraps the real executor, so every caller is covered with no per-site code. A lease is held only
/// while the call runs; a card between two calls holds nothing.
///
/// A blocked call waits. A run's FIRST acquisition waits <c>Resources:WaitSeconds</c> and then throws
/// <see cref="ResourceBusyException"/> (the poller defers that card and goes on). Once any call of the run holds a slot, a sibling
/// that has to wait keeps waiting until it is cancelled (lost claim, shutdown), so fan-out above the cap cannot kill its own run (H1).
/// No claim fence (direct tooling) is refused: nothing runs unleased by accident.
/// </summary>
public sealed class ResourceLeasingExecutor(
    IAgentExecutor inner, string provider, IReadOnlyList<string> resources, ResourceLeaseContext context) : IAgentExecutor
{
    public IReadOnlyList<string> Resources => resources;

    public async Task<AgentResult> ExecuteAsync(AgentExecutionContext call, CancellationToken cancellationToken)
    {
        ClaimFence? fence = long.TryParse(call.TargetCardId, out var cardId) ? ClaimFence.For(cardId) : null;
        if (fence is null)
        {
            if (context.AllowUnfenced) return await inner.ExecuteAsync(call, cancellationToken);
            throw new InvalidOperationException(
                $"Refusing to run provider '{provider}' for card {call.TargetCardId} without a claim: it needs resource lease(s) " +
                $"{string.Join(", ", resources)} and a lease is taken under the card's claim.");
        }

        var owner = new LeaseOwner(context.ProjectId, fence.CardId, fence.Token, context.WorkerId(), context.Host);
        var gated = resources.Any(GpuSignalPublisher.IsGated) && context.Gpu is not null;
        var logger = context.Logger;
        var waitStart = context.Clock.GetTimestamp();
        long sentAt;
        ResourceBlock? waitedOn = null;
        IReadOnlyList<LeaseHandle> ids;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (gated) await RefreshGpuAsync(cancellationToken);

            var sent = context.Clock.GetTimestamp();
            var result = await context.Store.TryAcquireAsync(resources, owner, context.Timing.Ttl, cancellationToken);
            if (result.Acquired)
            {
                ids = result.Leases;
                sentAt = sent;
                break;
            }

            var blocked = result.Blocked!;
            if (waitedOn is null)
                logger.LogInformation(
                    "Card {CardId} waits for resource '{Resource}' ({Held} of {Capacity} in use{External}); provider {Provider}",
                    fence.CardId, blocked.Resource, blocked.Held, blocked.Capacity,
                    blocked.External ? ", held outside the board" : "", provider);
            waitedOn = blocked;

            if (!fence.ResourceAcquired && context.Clock.GetElapsedTime(waitStart) >= context.FirstWait)
                throw new ResourceBusyException(Describe(blocked, context.FirstWait), blocked.Resource);

            await Task.Delay(context.PollEvery, context.Clock, cancellationToken);
        }

        if (waitedOn is not null)
            logger.LogInformation("Card {CardId} got its resource lease(s) after waiting on '{Resource}'", fence.CardId, waitedOn.Resource);
        fence.MarkResourceAcquired();

        using var lost = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tracking = context.Keeper.Track(ids, sentAt, () =>
        {
            logger.LogWarning("Card {CardId}: a resource lease could not be kept ({Resources}); stopping the call", fence.CardId,
                string.Join(", ", resources));
            try { lost.Cancel(); } catch (ObjectDisposedException) { }
        });
        try
        {
            return await inner.ExecuteAsync(call, lost.Token);
        }
        catch (OperationCanceledException) when (lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new ResourceLeaseLostException(
                $"The resource lease(s) {string.Join(", ", resources)} could not be kept for card {fence.CardId}. The card stays in its column.");
        }
        finally
        {
            tracking.Dispose();
            await ReleaseAsync(ids);
            if (gated) context.Gpu!.NoteOwnLeaseEnded();
        }
    }

    private async Task RefreshGpuAsync(CancellationToken ct)
    {
        try { await context.Gpu!.RefreshAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.Logger.LogWarning(ex, "The GPU signal could not be refreshed; going on with the last published state");
        }
    }

    private async Task ReleaseAsync(IReadOnlyList<LeaseHandle> ids)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await context.Store.ReleaseAsync(ids, cts.Token);
        }
        catch (Exception ex)
        {
            // The lease ends by itself at its TTL.
            context.Logger.LogWarning(ex, "Could not release resource lease(s) {Resources}; they expire on their own", string.Join(", ", resources));
        }
    }

    private static string Describe(ResourceBlock b, TimeSpan waited) =>
        b.External
            ? $"Resource '{b.Resource}' is in use outside the board ({b.ExternalReason}); waited {waited.TotalSeconds:F0} s."
            : $"Resource '{b.Resource}' is full ({b.Held} of {b.Capacity} in use); waited {waited.TotalSeconds:F0} s.";
}

/// <summary>
/// Renews the leases this process holds, one statement per tick for all of them (several candidates share it). Per call it keeps a
/// confirmed-end clock: no confirmed renewal before (TTL - margin) since the last one, or a lease missing from a renewal result,
/// calls <c>onLost</c> so the call is cancelled and the executor stops its container. A renewal that fails is retried every second.
/// The loop runs only while something is tracked.
/// </summary>
public sealed class ResourceLeaseKeeper(
    IResourceStore store, ResourceLeaseTiming timing, ILogger<ResourceLeaseKeeper> logger, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly List<Entry> _entries = [];
    private Task? _loop;

    private sealed class Entry(IReadOnlyList<LeaseHandle> ids, long confirmedAt, Action onLost)
    {
        public IReadOnlyList<LeaseHandle> Ids { get; } = ids;
        public long ConfirmedAt { get; set; } = confirmedAt;
        public Action OnLost { get; } = onLost;
    }

    /// <summary>Starts keeping <paramref name="ids"/>; <paramref name="startedAt"/> is the timestamp taken just BEFORE the acquire was sent.</summary>
    public IDisposable Track(IReadOnlyList<LeaseHandle> ids, long startedAt, Action onLost)
    {
        var entry = new Entry(ids, startedAt, onLost);
        lock (_gate)
        {
            _entries.Add(entry);
            _loop ??= Task.Run(LoopAsync);
        }
        return new Handle(this, entry);
    }

    /// <summary>How many calls are being kept (tests).</summary>
    public int Tracked { get { lock (_gate) return _entries.Count; } }

    private sealed class Handle(ResourceLeaseKeeper owner, Entry entry) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate) owner._entries.Remove(entry);
        }
    }

    private async Task LoopAsync()
    {
        var delay = timing.RenewEvery;
        while (true)
        {
            await Task.Delay(delay, _clock);

            Entry[] snapshot;
            lock (_gate)
            {
                if (_entries.Count == 0)
                {
                    _loop = null;
                    return;
                }
                snapshot = [.. _entries];
            }

            var sent = _clock.GetTimestamp();
            HashSet<Guid>? renewed = null;
            try
            {
                using var cts = new CancellationTokenSource(timing.RenewEvery < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : timing.RenewEvery);
                renewed = (await store.RenewAsync(snapshot.SelectMany(e => e.Ids).ToList(), timing.Ttl, cts.Token)).ToHashSet();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not renew resource leases; retrying");
            }

            var cutoff = timing.Ttl - timing.Margin;
            var failed = renewed is null;
            foreach (var entry in snapshot)
            {
                bool lost;
                if (renewed is not null)
                {
                    if (entry.Ids.All(l => renewed.Contains(l.Id))) { entry.ConfirmedAt = sent; continue; }
                    lost = true; // the database no longer has this lease alive for this holder: it ran out, the card's claim is gone, or it was taken away
                }
                else
                {
                    lost = _clock.GetElapsedTime(entry.ConfirmedAt) >= cutoff;
                }

                if (!lost) continue;
                lock (_gate) _entries.Remove(entry);
                try { entry.OnLost(); } catch (Exception ex) { logger.LogWarning(ex, "A lost-lease callback failed"); }
            }

            delay = failed ? Shorter(timing.RenewEvery, TimeSpan.FromSeconds(1)) : timing.RenewEvery;
        }
    }

    private static TimeSpan Shorter(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
