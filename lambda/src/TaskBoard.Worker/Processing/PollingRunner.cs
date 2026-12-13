using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Processing;

public sealed class PollingRunner(
    ITaskBoardClient boardClient,
    AgentRunner agentRunner,
    MergeRunner mergeRunner,
    CompletionRunner completionRunner,
    WorkflowConfig workflowConfig,
    IAgentExecutorResolver executorResolver,
    ILogger<PollingRunner> logger,
    ShutdownCoordinator? shutdownCoordinator = null,
    DependencyGuard? dependencyGuard = null,
    Steps.StepLoopRunner? stepLoopRunner = null,
    ICardClaimGuard? claimGuard = null,
    TaskBoard.Board.Clients.Db.PgBoardChanges? boardChanges = null,
    Microsoft.Extensions.Options.IOptions<DbBoardOptions>? dbBoardOptions = null,
    IQuotaGate? quotaGate = null,
    SelectionGates? gates = null)
{
    /// <summary>With change notifications, polling is only a safety net for a missed notification.</summary>
    public static readonly TimeSpan SafetyPollInterval = TimeSpan.FromSeconds(60);

    /// <summary>A card whose first resource lease was refused (P4-4) is skipped this long; the other cards go first.</summary>
    public static readonly TimeSpan ResourceBusyDeferral = TimeSpan.FromSeconds(10);

    // Adaptive polling constants
    private const int MaxConsecutiveIdleCycles = 10;   // idle stretch before hitting max delay
    private const double IdleBackoffMultiplier = 1.5;  // each idle cycle multiplies delay
    private const int MaxIdleDelaySeconds = 600;       // cap: 10 minutes
    private const int MaxErrorDelaySeconds = 300;      // cap: 5 minutes
    private const int NoSignalDeferBaseSeconds = 300;   // a rate limit with no usage window behind it: 5 min per card ...
    private const int NoSignalDeferMaxSeconds = 1800;   // ... doubling to 30 min

    /// <summary>Cards that ran without leaving their column, skipped until the time shown (stops a busy loop).</summary>
    private readonly Dictionary<string, DateTime> _deferred = new(StringComparer.Ordinal);

    /// <summary>Consecutive rate limits without a quota signal, per card (H7). Cleared when the card runs without one.</summary>
    private readonly Dictionary<string, int> _noSignalStreak = new(StringComparer.Ordinal);

    /// <summary>
    /// The selection gates (P4-2): capability, quota, later resources. Built from <paramref name="quotaGate"/> alone when none is
    /// given, so a caller that only knows the quota gate behaves as before.
    /// </summary>
    private readonly SelectionGates _gates = gates ?? new SelectionGates(quotaGate is null ? [] : [new QuotaSelectionGate(quotaGate)]);

    /// <summary>The hold kind each card is currently logged for, so a hold is logged when it starts and when it ends, not every cycle.</summary>
    private readonly Dictionary<string, SelectionHoldKind> _heldLogged = new(StringComparer.Ordinal);

    private async Task<AgentRunResult> DispatchAsync(BoardCard selected, WorkflowState? state, string boardId,
        string workspacePath, CancellationToken cancellationToken) => state?.GateType switch
    {
        GateTypes.SystemMerge => await mergeRunner.ExecuteAsync(selected.Id, boardId, workspacePath, cancellationToken),
        GateTypes.ChildrenComplete => await completionRunner.ExecuteAsync(selected.Id, boardId, workspacePath, cancellationToken),
        GateTypes.StepLoop when stepLoopRunner is not null => await stepLoopRunner.ExecuteAsync(selected.Id, boardId, workspacePath, cancellationToken),
        GateTypes.StepLoop => new AgentRunResult(AgentOutcome.ERROR,
            "step_loop states need the DB board with a database (StepLoopRunner not registered)"),
        _ => await agentRunner.ExecuteAsync(selected.Id, boardId, workspacePath, cancellationToken),
    };

    public async Task RunAsync(
        string boardId,
        string workspacePath,
        TimeSpan pollInterval,
        CancellationToken cancellationToken)
    {
        // A card must never run unclaimed: refuse to start without a claim guard.
        if (claimGuard is null)
            throw new InvalidOperationException("PollingRunner needs a claim guard (the DB board's CardClaimGuard).");

        // The DB board scans DbBoard:Project whatever the board id says; listen for that project.
        var project = boardChanges is not null
            && dbBoardOptions?.Value.Project is { Length: > 0 } configured ? configured : boardId;

        if (boardChanges is not null)
        {
            boardChanges.Start(project);
            logger.LogInformation("Polling started: woken by board changes, safety poll every {Seconds}s",
                SafetyPollInterval.TotalSeconds);
        }
        else
        {
            logger.LogInformation(
                "Polling started, base interval={IntervalSeconds}s (adaptive backoff enabled)",
                pollInterval.TotalSeconds);
        }

        var totalCycles = 0;
        var consecutiveErrors = 0;
        var consecutiveIdleCycles = 0;

        // Create a linked token that is cancelled by either the hard-cancel token or the shutdown idle
        // token. Used for idle/error delays so they are interrupted promptly when graceful shutdown
        // is requested. Agent execution still receives only cancellationToken (hard-cancel only).
        using var idleCts = shutdownCoordinator is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdownCoordinator.IdleToken)
            : null;
        var idleToken = idleCts?.Token ?? cancellationToken;

        while (!cancellationToken.IsCancellationRequested && shutdownCoordinator?.IsShutdownRequested != true)
        {
            totalCycles++;
            try
            {
                var cards = await boardClient.GetBoardCardsAsync(boardId, cancellationToken, workflowConfig.GetPollingExcludedColumnNames());
                var selectionResult = CardSelector.SelectAll(cards, workflowConfig, executorResolver.AvailableProviders);
                var now = DateTime.UtcNow;
                foreach (var expired in _deferred.Where(d => d.Value <= now).Select(d => d.Key).ToList())
                    _deferred.Remove(expired);
                // A claimed card is being worked (or a dead worker's lease has not run out yet): leave it alone.
                var eligible = selectionResult.Eligible
                    .Where(c => c.ClaimedUntil is null && !_deferred.ContainsKey(c.Id)).ToList();

                // Selection gates (P4-2/P4-3): a card this worker can't run (capability), or that needs a provider whose usage
                // window is used up (quota), is skipped without a claim; other cards run.
                if (!_gates.IsEmpty)
                {
                    await _gates.RefreshAsync(cancellationToken);
                    eligible = eligible.Where(c => !IsHeld(c)).ToList();
                }

                foreach (var skipped in selectionResult.SkippedDueToProviders)
                {
                    logger.LogWarning(
                        "Card {CardId} ({Title}) in '{State}' is not claimable — missing providers: {MissingProviders}",
                        skipped.Card.Id, skipped.Card.Title, skipped.StateName,
                        string.Join(", ", skipped.MissingProviders));
                }

                BoardCard? selected = null;
                if (dependencyGuard is null)
                {
                    selected = eligible.FirstOrDefault();
                }
                else
                {
                    // Per-cycle blocker hydration cache: two enforced cards
                    // sharing a blocker only fetch the blocker's card body once.
                    var blockerCardCache = new Dictionary<string, BoardCard>(StringComparer.Ordinal);
                    foreach (var candidate in eligible)
                    {
                        var candidateState = workflowConfig.ResolveState(candidate);
                        if (candidateState is null)
                            continue;

                        var dependencyResult = await dependencyGuard.CheckAsync(
                            candidate, candidateState, "polling", cancellationToken, blockerCardCache);
                        if (!dependencyResult.IsBlocked)
                        {
                            selected = candidate;
                            break;
                        }

                        // Debug, not Info: same card stays blocked across many
                        // cycles until the blocker resolves. The persistent
                        // record lives in card_dependency_wait + the upserted
                        // blocked-comment on the card.
                        logger.LogDebug(
                            "Skipping blocked card {CardId} ({Title}); unresolved blockers: {Blockers}",
                            candidate.Id, candidate.Title,
                            string.Join(", ", dependencyResult.UnresolvedBlockers.Select(b => $"#{b.CardId}")));
                    }
                }

                // A probe-open account lets exactly one run through (it is the probe). Losing the slot to another run
                // means the account is busy being probed: skip this card for a while.
                var probes = QuotaProbes.None;
                if (selected is not null && quotaGate is not null && workflowConfig.ResolveState(selected) is { } probeState)
                {
                    probes = await quotaGate.TryTakeProbesAsync(selected, probeState, quotaGate.Evaluate(selected, probeState), cancellationToken);
                    if (!probes.Won)
                    {
                        logger.LogInformation("Card {CardId}: another run holds the quota probe; skipping it for {Seconds}s",
                            selected.Id, SafetyPollInterval.TotalSeconds);
                        _deferred[selected.Id] = DateTime.UtcNow + SafetyPollInterval;
                        continue;
                    }
                }

                if (selected is null)
                {
                    consecutiveIdleCycles++;
                    if (boardChanges is not null)
                    {
                        // Our own board tells us when something moves; no backoff needed.
                        if (consecutiveIdleCycles == 1)
                            logger.LogInformation("No eligible cards (cycle {Cycle}); waiting for a board change", totalCycles);
                        await boardChanges.WaitAsync(WithDeferralWake(WithQuotaWake(IdleWait(cards))), idleToken);
                    }
                    else
                    {
                        var idleDelay = WithDeferralWake(ComputeIdleDelay(pollInterval, consecutiveIdleCycles));
                        logger.LogInformation(
                            "No eligible cards found (cycle {Cycle}, idle streak {IdleStreak}), waiting {DelaySec}s",
                            totalCycles, consecutiveIdleCycles, idleDelay.TotalSeconds);
                        await Task.Delay(idleDelay, idleToken);
                    }
                }
                else
                {
                    consecutiveIdleCycles = 0;

                    logger.LogInformation(
                        "Selected card {CardId} ({Title}) in {ColumnId} (cycle {Cycle})",
                        selected.Id, selected.Title, selected.ColumnId, totalCycles);

                    var selectedState = workflowConfig.ResolveState(selected);
                    AgentRunResult result;
                    using var probeScope = probes.Episodes.Count > 0 ? QuotaProbeScope.Enter(probes.Episodes) : null;
                    try
                    {
                        result = await claimGuard.RunAsync(selected, selectedState,
                            runCt => DispatchAsync(selected, selectedState, boardId, workspacePath, runCt), cancellationToken);
                        _noSignalStreak.Remove(selected.Id);
                    }
                    catch (RateLimitException ex)
                    {
                        // The executor wrapper has recorded a usage-window limit. The card is held by the next snapshot; if
                        // it is not (no signal, the mark did not land, a fallback provider), defer THIS card, never the worker.
                        await DeferAfterRateLimitAsync(selected, ex, probes, cancellationToken);
                        continue;
                    }
                    catch (ResourceBusyException ex)
                    {
                        // P4-4 (H2): the Claude/Codex cap or the GPU was full for this card's first call. Defer THIS card only: no
                        // error count, no backoff sleep, the other cards keep going (the run is already closed, the claim released).
                        logger.LogInformation("Card {CardId} is waiting for a free resource ({Resource}); trying it again in {Seconds}s",
                            selected.Id, ex.Resource, ResourceBusyDeferral.TotalSeconds);
                        _deferred[selected.Id] = DateTime.UtcNow + ResourceBusyDeferral;
                        continue;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // A run that throws leaves the card in place; let other cards go first.
                        _deferred[selected.Id] = DateTime.UtcNow + SafetyPollInterval;
                        throw;
                    }
                    finally
                    {
                        if (probes.Episodes.Count > 0 && quotaGate is not null)
                            await quotaGate.ReleaseProbesAsync(probes, CancellationToken.None);
                    }

                    logger.LogInformation(
                        "Card {CardId} completed: {Outcome}",
                        selected.Id, result.Outcome);

                    if (result.Outcome == AgentOutcome.ERROR)
                        consecutiveErrors++;
                    else
                        consecutiveErrors = 0;

                    if (await ShouldDeferAsync(selected, result, cancellationToken))
                    {
                        logger.LogInformation("Card {CardId} is still in '{Column}' with nothing to do; skipping it for {Seconds}s",
                            selected.Id, selected.ColumnId, SafetyPollInterval.TotalSeconds);
                        _deferred[selected.Id] = DateTime.UtcNow + SafetyPollInterval;
                    }

                    // After completing work, poll again quickly to pick up any queued cards. With change
                    // notifications the run's own card move has already signalled, so this returns at once;
                    // if nothing moved (e.g. another worker holds the card) it waits instead of spinning.
                    if (boardChanges is not null)
                        await boardChanges.WaitAsync(WithDeferralWake(Min(pollInterval, IdleWait(cards), SafetyPollInterval)), idleToken);
                    else await Task.Delay(pollInterval, idleToken);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (AgentEnvironmentUnavailableException ex)
            {
                // Like a rate limit: the card stays in its column and the poller backs off. The owner fixes
                // the token file or starts the egress proxy (the next run checks again), so there is nothing to restart.
                consecutiveErrors++;
                var tokenDelay = ComputeErrorDelay(pollInterval, consecutiveErrors);
                logger.LogError(ex,
                    "The agent environment is unusable: {Message} (cycle {Cycle}, consecutive errors: {ConsecutiveErrors}). " +
                    "The card stays in its column. Waiting {DelaySec}s before retry",
                    ex.Message, totalCycles, consecutiveErrors, tokenDelay.TotalSeconds);

                try { await Task.Delay(tokenDelay, idleToken); }
                catch (OperationCanceledException) { break; }
            }
            catch (Exception ex)
            {
                consecutiveErrors++;
                var errorDelay = ComputeErrorDelay(pollInterval, consecutiveErrors);
                logger.LogError(ex,
                    "Poll cycle {Cycle} failed (consecutive errors: {ConsecutiveErrors}). " +
                    "Waiting {DelaySec}s before retry",
                    totalCycles, consecutiveErrors, errorDelay.TotalSeconds);

                try { await Task.Delay(errorDelay, idleToken); }
                catch (OperationCanceledException) { break; }
            }
        }

        var stopReason = shutdownCoordinator?.IsShutdownRequested == true ? "graceful shutdown" : "cancellation";
        logger.LogInformation("Polling stopped after {TotalCycles} cycles ({StopReason})", totalCycles, stopReason);
    }

    /// <summary>
    /// Re-reads the card after a run. A failed read (or a card that is gone) means "do not defer"; it is logged.
    /// </summary>
    private async Task<bool> ShouldDeferAsync(BoardCard picked, AgentRunResult result, CancellationToken ct)
    {
        BoardCard? now = null;
        try { now = await boardClient.GetCardAsync(picked.Id, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not re-read card {CardId} after its run; not deferring it", picked.Id);
        }
        return ShouldDefer(workflowConfig, picked, now, result);
    }

    /// <summary>
    /// Whether to skip the card for a while after its run, so it cannot busy-loop.
    /// No when the run asked to go again, or the re-read failed
    /// (<paramref name="now"/> null). Otherwise yes only if the card still resolves to the state it was picked
    /// from (also when another worker holds it: that is the case ClaimedElsewhere covers). A card that moved on, or
    /// that changed state inside a shared column, is not deferred.
    /// </summary>
    internal static bool ShouldDefer(WorkflowConfig config, BoardCard picked, BoardCard? now, AgentRunResult result)
    {
        if (result.RunAgain) return false;
        if (now is null) return false;
        try
        {
            var before = config.ResolveState(picked);
            var after = config.ResolveState(now);
            return before is not null && ReferenceEquals(before, after);
        }
        catch (InvalidOperationException)
        {
            return false; // ambiguous now: it has changed
        }
    }

    /// <summary>
    /// How long an idle worker waits for a board change: the safety poll, or until the earliest live claim on the
    /// board runs out (plus 2 s), whichever is sooner, but at least 1 s. A dead worker's card is then retried
    /// just after its lease ends. The remaining time comes from the database clock.
    /// </summary>
    internal static TimeSpan IdleWait(IEnumerable<BoardCard> cards)
    {
        var wait = SafetyPollInterval;
        foreach (var remaining in cards.Select(c => c.ClaimRemaining).Where(r => r is not null))
        {
            var until = remaining!.Value + TimeSpan.FromSeconds(2);
            if (until < wait) wait = until;
        }
        return wait < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b, TimeSpan c) => new[] { a, b, c }.Min();

    /// <summary>
    /// Idle delay grows with consecutive idle cycles: base * 1.5^idleStreak, capped at 10 minutes.
    /// Resets to base interval as soon as a card is found.
    /// </summary>
    private static TimeSpan ComputeIdleDelay(TimeSpan baseInterval, int consecutiveIdleCycles)
    {
        var capped = Math.Min(consecutiveIdleCycles, MaxConsecutiveIdleCycles);
        var seconds = baseInterval.TotalSeconds * Math.Pow(IdleBackoffMultiplier, capped);
        return TimeSpan.FromSeconds(Math.Min(seconds, MaxIdleDelaySeconds));
    }

    /// <summary>
    /// Error delay uses exponential backoff: base * 2^(errors-1), capped at 5 minutes.
    /// </summary>
    private static TimeSpan ComputeErrorDelay(TimeSpan baseInterval, int consecutiveErrors)
    {
        var seconds = baseInterval.TotalSeconds * Math.Pow(2, Math.Min(consecutiveErrors - 1, 5));
        return TimeSpan.FromSeconds(Math.Min(seconds, MaxErrorDelaySeconds));
    }

    /// <summary>
    /// Per-card defer for a rate limit that did not hold the card (H7, B1): 5 minutes doubling to 30 for a limit with no
    /// usage window behind it; one safety poll for a signalled limit whose hold did not show up (a failed mark, a
    /// fallback provider). The worker itself never sleeps for a rate limit and other cards keep running.
    /// </summary>
    internal static TimeSpan NoSignalDefer(int streak)
    {
        var seconds = NoSignalDeferBaseSeconds * Math.Pow(2, Math.Min(Math.Max(streak - 1, 0), 5));
        return TimeSpan.FromSeconds(Math.Min(seconds, NoSignalDeferMaxSeconds));
    }

    private async Task DeferAfterRateLimitAsync(BoardCard card, RateLimitException ex, QuotaProbes probes, CancellationToken ct)
    {
        var held = false;
        if (quotaGate is not null)
        {
            try
            {
                // A run that held a probe slot gives it back BEFORE the card is judged: otherwise the account reads ProbeTaken
                // (so "held"), the slot is released afterwards, and a failed mark would leave the card picked again at once.
                if (probes.Episodes.Count > 0) await quotaGate.ReleaseProbesAsync(probes, CancellationToken.None);
                await quotaGate.RefreshAsync(ct);
                held = workflowConfig.ResolveState(card) is { } st && quotaGate.Evaluate(card, st).Hold is not null;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "Quota: could not judge card {CardId} after its rate limit", card.Id);
            }
        }

        // A probe that just failed is never retried at once, whatever the store says: one safety poll at least.
        if (held && probes.Episodes.Count > 0) _deferred[card.Id] = DateTime.UtcNow + SafetyPollInterval;
        if (held)
        {
            _noSignalStreak.Remove(card.Id);
            logger.LogWarning("Card {CardId} hit a usage limit ({Message}); it is held until the quota clears. Other cards keep running.",
                card.Id, ex.Message);
            return;
        }

        TimeSpan delay;
        if (ex.Signal is null && !ex.AlreadyRecorded)
        {
            _noSignalStreak[card.Id] = _noSignalStreak.GetValueOrDefault(card.Id) + 1;
            delay = NoSignalDefer(_noSignalStreak[card.Id]);
        }
        else
        {
            delay = SafetyPollInterval;
        }
        _deferred[card.Id] = DateTime.UtcNow + delay;
        logger.LogWarning(
            "Card {CardId} was rate limited ({Message}); not held by the quota state, so it is skipped for {DelaySec}s. Other cards keep running.",
            card.Id, ex.Message, delay.TotalSeconds);
    }

    private bool IsHeld(BoardCard card)
    {
        WorkflowState? state;
        try { state = workflowConfig.ResolveState(card); }
        catch (InvalidOperationException) { return false; }
        if (state is null) return false;

        var hold = _gates.Evaluate(card, state);
        if (hold is null)
        {
            if (_heldLogged.Remove(card.Id, out var ended))
                logger.LogInformation("Card {CardId} is no longer held ({Kind})", card.Id, ended);
            return false;
        }
        // One line when a hold begins and one when it ends (or changes kind), never one per cycle.
        if (!_heldLogged.TryGetValue(card.Id, out var logged) || logged != hold.Kind)
        {
            if (logged != hold.Kind && _heldLogged.ContainsKey(card.Id))
                logger.LogInformation("Card {CardId} is no longer held ({Kind})", card.Id, logged);
            _heldLogged[card.Id] = hold.Kind;
            logger.LogInformation("Card {CardId} is held ({Kind}): {Reason}", card.Id, hold.Kind, hold.Reason);
        }
        return true;
    }

    /// <summary>The idle wait, cut short when a gate expects its answer to change (an out account becomes probe-open).</summary>
    /// <summary>
    /// The idle wait, cut short when a deferred card becomes eligible again (a first resource lease that was refused, a probe that
    /// was lost, a run that threw): without it a slot released during the deferral would be noticed only at the safety poll.
    /// One-second floor, like the other wakes.
    /// </summary>
    private TimeSpan WithDeferralWake(TimeSpan wait) => DeferralWake(_deferred.Values, wait, DateTime.UtcNow);

    internal static TimeSpan DeferralWake(IEnumerable<DateTime> expiries, TimeSpan wait, DateTime now)
    {
        var soonest = expiries.Select(e => e - now).DefaultIfEmpty(TimeSpan.MaxValue).Min();
        if (soonest >= wait) return wait;
        return soonest < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : soonest;
    }

    private TimeSpan WithQuotaWake(TimeSpan wait) =>
        _gates.NextWake is { } w && w < wait ? (w < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : w) : wait;
}
