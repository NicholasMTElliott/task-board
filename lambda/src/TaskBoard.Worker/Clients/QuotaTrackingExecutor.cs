using TaskBoard.Board.Quota;

namespace TaskBoard.Worker.Clients;

/// <summary>
/// The probe slots the current run holds, by family (P4-3): the episode each one was taken for. Set by the poller around a run.
/// An AsyncLocal, so every executor call of that run sees it, and nothing else does.
/// </summary>
public static class QuotaProbeScope
{
    private static readonly AsyncLocal<IReadOnlyDictionary<string, DateTime>?> Current = new();

    public static IDisposable Enter(IReadOnlyDictionary<string, DateTime> episodes)
    {
        var previous = Current.Value;
        Current.Value = episodes;
        return new Restore(previous);
    }

    public static DateTime? Episode(string family) =>
        Current.Value is { } d && d.TryGetValue(family, out var e) ? e : null;

    private sealed class Restore(IReadOnlyDictionary<string, DateTime>? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}

/// <summary>
/// Wraps the executor of one provider family (P4-3). It is the one place that sees every call of that family, whatever the
/// caller: steps, gates, optional steps, evaluators, the merge resolver, the step loop, candidates. It records a usage-window
/// limit (a rate-limit exception with a signal), clears the account when a run comes back, and keeps the probe slot alive for
/// the run that holds it. It changes neither the exception nor the result, never reads a claim, and never fails a run because
/// the quota store failed.
/// </summary>
public sealed class QuotaTrackingExecutor(
    IAgentExecutor inner,
    string family,
    PgHarnessQuota store,
    QuotaAccounts accounts,
    ILogger logger,
    TimeSpan? probeLease = null) : IAgentExecutor
{
    /// <summary>Default probe lease when the executor's own timeout is not known: the default hard cap (2 h) plus a margin.</summary>
    public static readonly TimeSpan DefaultProbeLease = TimeSpan.FromMinutes(130);

    /// <summary>How long a probe run keeps the slot: the executor's hard timeout plus a margin (set by the resolver from its options).</summary>
    public TimeSpan ProbeCallLease { get; } = probeLease ?? DefaultProbeLease;

    private static readonly TimeSpan StoreTimeout = TimeSpan.FromSeconds(10);

    public async Task<AgentResult> ExecuteAsync(AgentExecutionContext context, CancellationToken cancellationToken)
    {
        var account = accounts.For(family);
        var episode = QuotaProbeScope.Episode(family);
        if (episode is { } e)
            await SafeAsync("extend the probe", ct => store.ExtendProbeAsync(family, account, e, ProbeCallLease, ct));

        AgentResult result;
        try
        {
            result = await inner.ExecuteAsync(context, cancellationToken);
        }
        catch (RateLimitException ex) when (ex.Signal is { } signal)
        {
            logger.LogWarning(
                "{Family} usage limit hit on card {CardId} (resets {Reset}, type {Type}). Evidence line: {Evidence}",
                family, context.TargetCardId, signal.ResetsAt?.ToString("u") ?? "unknown", signal.LimitType ?? "unknown",
                signal.Evidence ?? "(text signal)");
            await SafeAsync("mark the account out", ct => store.MarkOutAsync(
                family, account, signal.ResetsAt?.UtcDateTime, signal.LimitType, ex.Message, ct));
            throw;
        }
        catch when (episode is { } held)
        {
            // Any other end of a probe run (cancelled, a plain failure): give the slot back.
            await SafeAsync("release the probe", ct => store.ReleaseProbeAsync(family, account, held, ct));
            throw;
        }

        // Only a real answer clears the account. An ERROR result is not proof the provider answered (a gateway 403/404 comes back
        // in-band as one), so it only gives a held probe slot back and the next card probes again.
        if (result.Outcome != AgentOutcome.ERROR)
            await SafeAsync("clear the account", ct => store.ClearAsync(family, account, episode, ct));
        else if (episode is { } slot)
            await SafeAsync("release the probe", ct => store.ReleaseProbeAsync(family, account, slot, ct));
        return result;
    }

    private async Task SafeAsync(string what, Func<CancellationToken, Task> action)
    {
        try
        {
            using var cts = new CancellationTokenSource(StoreTimeout);
            await action(cts.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Quota: could not {What} for {Family}. The run is not affected.", what, family);
        }
    }
}
