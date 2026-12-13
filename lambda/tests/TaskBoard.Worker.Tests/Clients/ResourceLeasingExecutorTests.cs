using Microsoft.Extensions.Logging.Abstractions;
using TaskBoard.Board.Claims;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>P4-4 slice 2: the decorator and the keeper against an in-memory store (the database side is in ResourceStoreTests).</summary>
public class ResourceLeasingExecutorTests
{
    private static long _nextCard = 9_000_000;
    private static long NewCard() => Interlocked.Increment(ref _nextCard);

    private sealed class Rig : IAsyncDisposable
    {
        public FakeResourceStore Store { get; } = new();
        public ResourceLeaseKeeper Keeper { get; }
        public ResourceLeaseContext Context { get; }
        public ResourceLeaseTiming Timing { get; }

        public Rig(TimeSpan? firstWait = null, ResourceLeaseTiming? timing = null, bool allowUnfenced = false, GpuSignalPublisher? gpu = null)
        {
            Timing = timing ?? new ResourceLeaseTiming(TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5));
            Keeper = new ResourceLeaseKeeper(Store, Timing, NullLogger<ResourceLeaseKeeper>.Instance);
            Context = new ResourceLeaseContext(Store, Keeper, Timing, "proj", "host-a", firstWait ?? TimeSpan.FromMilliseconds(300),
                () => null, NullLogger.Instance, gpu, TimeSpan.FromMilliseconds(20), allowUnfenced);
        }

        public ResourceLeasingExecutor Wrap(IAgentExecutor inner, params string[] resources) =>
            new(inner, "test-provider", resources, Context);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static AgentExecutionContext Call(long card) => new(card.ToString(), "t", "ws", "p", "sys", null);

    private sealed class Probe(Func<CancellationToken, Task>? body = null) : IAgentExecutor
    {
        private int _running;
        public int MaxRunning;
        public int Calls;
        public Func<int>? Observe { get; set; }
        public int ObservedLive;

        public async Task<AgentResult> ExecuteAsync(AgentExecutionContext context, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var now = Interlocked.Increment(ref _running);
            int seen;
            while ((seen = Volatile.Read(ref MaxRunning)) < now && Interlocked.CompareExchange(ref MaxRunning, now, seen) != seen) { }
            if (Observe is not null) ObservedLive = Observe();
            try
            {
                if (body is not null) await body(ct);
                return new AgentResult(AgentOutcome.COMPLETE, "ok");
            }
            finally { Interlocked.Decrement(ref _running); }
        }
    }

    [Fact]
    public async Task LeaseIsHeldForTheCallAndReleasedAfterSuccess()
    {
        await using var rig = new Rig();
        rig.Store.With("r", 1);
        var probe = new Probe();
        probe.Observe = () => rig.Store.Live("r");
        var card = NewCard();
        using var fence = ClaimFence.Enter(card, "tok");

        var result = await rig.Wrap(probe, "r").ExecuteAsync(Call(card), CancellationToken.None);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal(1, probe.ObservedLive);
        Assert.Equal(0, rig.Store.Live("r"));
        Assert.Equal(0, rig.Keeper.Tracked);
    }

    [Fact]
    public async Task LeaseIsReleasedWhenTheCallThrows()
    {
        await using var rig = new Rig();
        rig.Store.With("r", 1);
        var card = NewCard();
        using var fence = ClaimFence.Enter(card, "tok");

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Wrap(
            new Probe(_ => throw new InvalidOperationException("boom")), "r").ExecuteAsync(Call(card), CancellationToken.None));

        Assert.Equal(0, rig.Store.Live("r"));
    }

    [Fact]
    public async Task LeaseIsReleasedWhenTheCallIsCancelled()
    {
        await using var rig = new Rig();
        rig.Store.With("r", 1);
        var card = NewCard();
        using var fence = ClaimFence.Enter(card, "tok");
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource();
        var run = rig.Wrap(new Probe(async ct => { started.SetResult(); await Task.Delay(Timeout.Infinite, ct); }), "r")
            .ExecuteAsync(Call(card), cts.Token);
        await started.Task;
        Assert.Equal(1, rig.Store.Live("r"));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(0, rig.Store.Live("r"));
    }

    [Fact]
    public async Task AFailedRelease_IsLogged_NotThrown()
    {
        await using var rig = new Rig();
        rig.Store.With("r", 1);
        rig.Store.ReleaseThrows = true;
        var card = NewCard();
        using var fence = ClaimFence.Enter(card, "tok");

        var result = await rig.Wrap(new Probe(), "r").ExecuteAsync(Call(card), CancellationToken.None);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome); // the lease ends by itself at its TTL
    }

    [Fact]
    public async Task NoClaimFence_IsRefused_AndNothingRuns()
    {
        await using var rig = new Rig();
        rig.Store.With("r", 1);
        var probe = new Probe();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rig.Wrap(probe, "r").ExecuteAsync(Call(NewCard()), CancellationToken.None));

        Assert.Contains("without a claim", ex.Message);
        Assert.Equal(0, probe.Calls);
        Assert.Equal(0, rig.Store.AcquireCalls);
    }

    [Fact]
    public async Task NoClaimFence_RunsUnleased_WhenTheTestSeamIsOn()
    {
        await using var rig = new Rig(allowUnfenced: true);
        rig.Store.With("r", 1);
        var probe = new Probe();

        await rig.Wrap(probe, "r").ExecuteAsync(Call(NewCard()), CancellationToken.None);

        Assert.Equal(1, probe.Calls);
        Assert.Equal(0, rig.Store.AcquireCalls);
    }

    [Fact]
    public async Task AFence_ForAnotherCard_IsNotEnough()
    {
        await using var rig = new Rig();
        rig.Store.With("r", 1);
        using var fence = ClaimFence.Enter(NewCard(), "tok");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rig.Wrap(new Probe(), "r").ExecuteAsync(Call(NewCard()), CancellationToken.None));
    }

    [Fact]
    public async Task KeeperCancelsTheCall_WhenARenewalReportsTheLeaseGone()
    {
        await using var rig = new Rig();
        rig.Store.With("r", 1);
        rig.Store.RenewReturnsNothing = true;
        var card = NewCard();
        using var fence = ClaimFence.Enter(card, "tok");

        var ex = await Assert.ThrowsAsync<ResourceLeaseLostException>(() =>
            rig.Wrap(new Probe(ct => Task.Delay(TimeSpan.FromSeconds(20), ct)), "r").ExecuteAsync(Call(card), CancellationToken.None));

        Assert.IsAssignableFrom<AgentEnvironmentUnavailableException>(ex);
        Assert.Equal(0, rig.Store.Live("r"));
    }

    [Fact]
    public async Task KeeperCancelsTheCall_WhenNoRenewalIsConfirmedBeforeTheCutoff()
    {
        // TTL 600 ms, margin 200 ms: with every renewal failing the call must be cancelled at about 400 ms, long before the TTL.
        var timing = new ResourceLeaseTiming(TimeSpan.FromMilliseconds(600), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200));
        await using var rig = new Rig(timing: timing);
        rig.Store.With("r", 1);
        rig.Store.RenewThrows = true;
        var card = NewCard();
        using var fence = ClaimFence.Enter(card, "tok");
        var sw = System.Diagnostics.Stopwatch.StartNew();

        await Assert.ThrowsAsync<ResourceLeaseLostException>(() =>
            rig.Wrap(new Probe(ct => Task.Delay(TimeSpan.FromSeconds(20), ct)), "r").ExecuteAsync(Call(card), CancellationToken.None));

        Assert.InRange(sw.Elapsed.TotalMilliseconds, 300, 3000);
        Assert.True(rig.Store.RenewCalls >= 2, "failed renewals are retried");
    }

    [Fact]
    public async Task KeeperRenewsOnATick_AndTheCallFinishes()
    {
        await using var rig = new Rig();
        rig.Store.With("r", 1);
        var card = NewCard();
        using var fence = ClaimFence.Enter(card, "tok");

        var result = await rig.Wrap(new Probe(ct => Task.Delay(450, ct)), "r").ExecuteAsync(Call(card), CancellationToken.None);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.True(rig.Store.RenewCalls >= 2);
    }

    [Fact]
    public async Task FirstAcquisition_WaitsThenThrowsResourceBusy_WithoutHoldingAnything()
    {
        await using var rig = new Rig(firstWait: TimeSpan.FromMilliseconds(250));
        rig.Store.With("r", 1);
        var other = NewCard();
        var held = await rig.Store.TryAcquireAsync(["r"], new TaskBoard.Board.Resources.LeaseOwner("proj", other, "x", null, "host-a"), TimeSpan.FromMinutes(1), default);
        Assert.True(held.Acquired);

        var card = NewCard();
        using var fence = ClaimFence.Enter(card, "tok");
        var probe = new Probe();
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var ex = await Assert.ThrowsAsync<ResourceBusyException>(() => rig.Wrap(probe, "r").ExecuteAsync(Call(card), CancellationToken.None));

        Assert.IsAssignableFrom<AgentEnvironmentUnavailableException>(ex);
        Assert.Equal("r", ex.Resource);
        Assert.InRange(sw.Elapsed.TotalMilliseconds, 200, 3000);
        Assert.Equal(0, probe.Calls);
        Assert.Equal(1, rig.Store.Live("r")); // only the other holder's
    }

    [Fact]
    public void AFullCap_NeverTriggersRoleFallbackOrSubstitution()
    {
        var all = new HashSet<FailureReason>(Enum.GetValues<FailureReason>());
        Assert.False(TaskBoard.Worker.Processing.RoleInvoker.ShouldFallback(new ResourceBusyException("full", "claude"), all));
        Assert.False(TaskBoard.Worker.Processing.RoleInvoker.ShouldFallback(new ResourceLeaseLostException("lost"), all));
        // A usage limit is the contrast: it is a failure reason, so the quota path (not this one) owns it.
        Assert.IsAssignableFrom<AgentEnvironmentUnavailableException>(new ResourceBusyException("full", "claude"));
        Assert.False(new ResourceBusyException("full", "claude") is RateLimitException);
    }

    private sealed class QuotaSpy : TaskBoard.Board.Quota.PgHarnessQuota
    {
        public QuotaSpy() : base(null!) { }
        public List<string> Calls { get; } = [];
        public override Task MarkOutAsync(string family, string account, DateTime? resetsAtUtc, string? limitType, string? message, CancellationToken ct)
        { Calls.Add("mark"); return Task.CompletedTask; }
        public override Task<bool> ClearAsync(string family, string account, DateTime? episodeUtc, CancellationToken ct)
        { Calls.Add("clear"); return Task.FromResult(true); }
        public override Task ExtendProbeAsync(string family, string account, DateTime episodeUtc, TimeSpan lease, CancellationToken ct)
        { Calls.Add("extend"); return Task.CompletedTask; }
        public override Task ReleaseProbeAsync(string family, string account, DateTime episodeUtc, CancellationToken ct)
        { Calls.Add("release"); return Task.CompletedTask; }
    }

    [Fact]
    public async Task AFullCap_NeverMarksQuota_AndAProbeGivesItsSlotBack()
    {
        await using var rig = new Rig(firstWait: TimeSpan.FromMilliseconds(100));
        rig.Store.With("claude", 1);
        await rig.Store.TryAcquireAsync(["claude"], new TaskBoard.Board.Resources.LeaseOwner("proj", NewCard(), "x", null, "host-a"), TimeSpan.FromMinutes(1), default);
        var plan = new ResourcePlan([], new Dictionary<string, IReadOnlyList<string>> { ["docker-claude-cli"] = ["claude"] },
            "host-a", TimeSpan.FromMilliseconds(100), 25);
        var spy = new QuotaSpy();
        var wrapped = ResourceLeasing.Wrap("docker-claude-cli", new Probe(), plan, rig.Context, inner =>
            new QuotaTrackingExecutor(inner, "claude", spy, new TaskBoard.Board.Quota.QuotaAccounts(), NullLogger.Instance));
        var card = NewCard();
        using var fence = ClaimFence.Enter(card, "tok");
        using var probe = QuotaProbeScope.Enter(new Dictionary<string, DateTime> { ["claude"] = DateTime.UtcNow });

        await Assert.ThrowsAsync<ResourceBusyException>(() => wrapped.ExecuteAsync(Call(card), CancellationToken.None));

        Assert.DoesNotContain("mark", spy.Calls);
        Assert.DoesNotContain("clear", spy.Calls);
        Assert.Contains("release", spy.Calls);
    }

    [Fact]
    public async Task OutsideUse_BlocksLikeAFullCap_AndSaysSo()
    {
        await using var rig = new Rig(firstWait: TimeSpan.FromMilliseconds(100));
        rig.Store.With("gpu", 1);
        rig.Store.SetExternal("gpu", "hold-file");
        var card = NewCard();
        using var fence = ClaimFence.Enter(card, "tok");

        var ex = await Assert.ThrowsAsync<ResourceBusyException>(() => rig.Wrap(new Probe(), "gpu").ExecuteAsync(Call(card), CancellationToken.None));

        Assert.Contains("outside the board", ex.Message);
    }

    [Fact]
    public async Task AWaitingCall_GetsTheSlotWhenItFrees()
    {
        await using var rig = new Rig(firstWait: TimeSpan.FromSeconds(10));
        rig.Store.With("r", 1);
        var holder = await rig.Store.TryAcquireAsync(["r"], new TaskBoard.Board.Resources.LeaseOwner("proj", NewCard(), "x", null, "host-a"), TimeSpan.FromMinutes(1), default);
        var card = NewCard();
        using var fence = ClaimFence.Enter(card, "tok");
        var probe = new Probe();

        var run = rig.Wrap(probe, "r").ExecuteAsync(Call(card), CancellationToken.None);
        await Task.Delay(150);
        Assert.Equal(0, probe.Calls);
        await rig.Store.ReleaseAsync(holder.LeaseIds, default);

        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, probe.Calls);
    }

    [Fact]
    public async Task ASiblingCall_OfARunThatAlreadyHoldsASlot_WaitsPastTheFirstWait()
    {
        // H1: once any call of the run holds a lease, a call that has to wait keeps waiting. A timeout there would abort the run.
        await using var rig = new Rig(firstWait: TimeSpan.FromMilliseconds(200));
        rig.Store.With("r", 1);
        var card = NewCard();
        using var fence = ClaimFence.Enter(card, "tok");
        var aRunning = new TaskCompletionSource();
        var releaseA = new TaskCompletionSource();
        var a = rig.Wrap(new Probe(async _ => { aRunning.SetResult(); await releaseA.Task; }), "r").ExecuteAsync(Call(card), CancellationToken.None);
        await aRunning.Task;

        var bProbe = new Probe();
        var b = rig.Wrap(bProbe, "r").ExecuteAsync(Call(card), CancellationToken.None);
        await Task.Delay(700); // well past the 200 ms first wait
        Assert.False(b.IsCompleted, "the sibling must still be waiting, not failed");
        releaseA.SetResult();

        await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, bProbe.Calls);
    }

    [Fact]
    public async Task ThreeCandidatesUnderCapTwo_AllComplete_WhenTheyRunLongerThanTheFirstWait()
    {
        // Exit row (H1): a slow stub with 3 candidates under cap 2, running longer than the wait, completes with all three results.
        await using var rig = new Rig(firstWait: TimeSpan.FromMilliseconds(250));
        rig.Store.With("claude", 2);
        var card = NewCard();
        using var fence = ClaimFence.Enter(card, "tok");
        var probe = new Probe(ct => Task.Delay(700, ct));
        var executor = rig.Wrap(probe, "claude");

        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(() => executor.ExecuteAsync(Call(card), CancellationToken.None))))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.All(results, r => Assert.Equal(AgentOutcome.COMPLETE, r.Outcome));
        Assert.Equal(3, probe.Calls);
        Assert.Equal(2, probe.MaxRunning);
        Assert.Equal(0, rig.Store.Live("claude"));
    }

    [Fact]
    public async Task CancellingAWait_LeavesNoLease()
    {
        await using var rig = new Rig(firstWait: TimeSpan.FromSeconds(30));
        rig.Store.With("r", 1);
        await rig.Store.TryAcquireAsync(["r"], new TaskBoard.Board.Resources.LeaseOwner("proj", NewCard(), "x", null, "host-a"), TimeSpan.FromMinutes(1), default);
        var card = NewCard();
        using var fence = ClaimFence.Enter(card, "tok");
        using var cts = new CancellationTokenSource(150);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            rig.Wrap(new Probe(), "r").ExecuteAsync(Call(card), cts.Token));

        Assert.Equal(1, rig.Store.Live("r"));
        Assert.Equal(0, rig.Keeper.Tracked);
    }

    [Fact]
    public async Task TwoResources_AreTakenTogether_AndTheFullOneIsNamed()
    {
        await using var rig = new Rig(firstWait: TimeSpan.FromMilliseconds(100));
        rig.Store.With("a", 5).With("b", 1);
        await rig.Store.TryAcquireAsync(["b"], new TaskBoard.Board.Resources.LeaseOwner("proj", NewCard(), "x", null, "host-a"), TimeSpan.FromMinutes(1), default);
        var card = NewCard();
        using var fence = ClaimFence.Enter(card, "tok");

        var ex = await Assert.ThrowsAsync<ResourceBusyException>(() =>
            rig.Wrap(new Probe(), "a", "b").ExecuteAsync(Call(card), CancellationToken.None));

        Assert.Equal("b", ex.Resource);
        Assert.Equal(0, rig.Store.Live("a")); // nothing was taken
    }

    [Fact]
    public async Task QuotaIsOutside_TheLeaseInside()
    {
        // H3: the quota wrapper is the outer one, so a probe holds its probe slot while it waits for a lease.
        await using var rig = new Rig();
        rig.Store.With("claude", 1);
        var log = new List<string>();
        var plan = new ResourcePlan([], new Dictionary<string, IReadOnlyList<string>> { ["docker-claude-cli"] = ["claude"] },
            "host-a", TimeSpan.FromSeconds(1), 25);
        int liveInOuter = -1, liveInInner = -1;
        var inner = new Probe { Observe = () => { liveInInner = rig.Store.Live("claude"); lock (log) log.Add("inner"); return 0; } };

        var wrapped = ResourceLeasing.Wrap("docker-claude-cli", inner, plan, rig.Context, e => new OrderProbe(e, () =>
        {
            liveInOuter = rig.Store.Live("claude");
            lock (log) log.Add("outer-in");
        }, () => { lock (log) log.Add("outer-out"); }));

        var card = NewCard();
        using var fence = ClaimFence.Enter(card, "tok");
        await wrapped.ExecuteAsync(Call(card), CancellationToken.None);

        Assert.Equal(["outer-in", "inner", "outer-out"], log);
        Assert.Equal(0, liveInOuter); // the lease is not taken yet when the outer wrapper starts
        Assert.Equal(1, liveInInner);
        Assert.Equal(0, rig.Store.Live("claude")); // released before the outer wrapper sees the result
    }

    private sealed class OrderProbe(IAgentExecutor inner, Action before, Action after) : IAgentExecutor
    {
        public async Task<AgentResult> ExecuteAsync(AgentExecutionContext context, CancellationToken ct)
        {
            before();
            try { return await inner.ExecuteAsync(context, ct); }
            finally { after(); }
        }
    }

    [Fact]
    public async Task AProviderWithNoResources_IsNotWrapped()
    {
        await using var rig = new Rig();
        var plan = new ResourcePlan([], new Dictionary<string, IReadOnlyList<string>> { ["docker-claude-cli"] = ["claude"] },
            "host-a", TimeSpan.FromSeconds(1), 25);
        var stub = new Probe();

        Assert.Same(stub, ResourceLeasing.Wrap("stub", stub, plan, rig.Context));
        Assert.Same(stub, ResourceLeasing.Wrap("docker-claude-cli", stub, null, null)); // a process that takes no leases
        Assert.IsType<ResourceLeasingExecutor>(ResourceLeasing.Wrap("docker-claude-cli", stub, plan, rig.Context));
    }

    [Fact]
    public void TheProbeSlot_OutlivesTheTimeoutAndTheLeaseWait()
    {
        var lease = ResourceLeasing.ProbeLease(7200, TimeSpan.FromSeconds(30));
        Assert.True(lease > TimeSpan.FromSeconds(7200 + 30));
        Assert.True(ResourceLeasing.ProbeLease(60, TimeSpan.FromSeconds(3600)) > TimeSpan.FromSeconds(3660));
    }

    [Fact]
    public void LeaseTiming_FollowsTheClaimLease()
    {
        var t = ResourceLeaseTiming.ForClaimLease(TimeSpan.FromMinutes(2));
        Assert.Equal(TimeSpan.FromSeconds(150), t.Ttl);
        Assert.Equal(TimeSpan.FromSeconds(40), t.RenewEvery);
        Assert.Equal(TimeSpan.FromSeconds(15), t.Margin);
        var small = ResourceLeaseTiming.ForClaimLease(TimeSpan.FromSeconds(8));
        Assert.Equal(TimeSpan.FromSeconds(2), small.Margin); // at most a quarter of the lease
    }
}
