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
    Microsoft.Extensions.Options.IOptions<DbBoardOptions>? dbBoardOptions = null)
{
    /// <summary>With change notifications, polling is only a safety net for a missed notification.</summary>
    public static readonly TimeSpan SafetyPollInterval = TimeSpan.FromSeconds(60);

    // Adaptive polling constants
    private const int MaxConsecutiveIdleCycles = 10;   // idle stretch before hitting max delay
    private const double IdleBackoffMultiplier = 1.5;  // each idle cycle multiplies delay
    private const int MaxIdleDelaySeconds = 600;       // cap: 10 minutes
    private const int MaxErrorDelaySeconds = 300;      // cap: 5 minutes
    private const int AgentRateLimitDelaySeconds = 1800;    // base agent rate-limit backoff: 30 minutes
    private const int MaxAgentRateLimitDelaySeconds = 7200; // cap: 2 hours

    /// <summary>Cards that ran without leaving their column, skipped until the time shown (stops a busy loop).</summary>
    private readonly Dictionary<string, DateTime> _deferred = new(StringComparer.Ordinal);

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

                if (selected is null)
                {
                    consecutiveIdleCycles++;
                    if (boardChanges is not null)
                    {
                        // Our own board tells us when something moves; no backoff needed.
                        if (consecutiveIdleCycles == 1)
                            logger.LogInformation("No eligible cards (cycle {Cycle}); waiting for a board change", totalCycles);
                        await boardChanges.WaitAsync(IdleWait(cards), idleToken);
                    }
                    else
                    {
                        var idleDelay = ComputeIdleDelay(pollInterval, consecutiveIdleCycles);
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
                    try
                    {
                        result = await claimGuard.RunAsync(selected, selectedState,
                            runCt => DispatchAsync(selected, selectedState, boardId, workspacePath, runCt), cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not RateLimitException)
                    {
                        // A run that throws leaves the card in place; let other cards go first.
                        _deferred[selected.Id] = DateTime.UtcNow + SafetyPollInterval;
                        throw;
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
                        await boardChanges.WaitAsync(Min(pollInterval, IdleWait(cards), SafetyPollInterval), idleToken);
                    else await Task.Delay(pollInterval, idleToken);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (RateLimitException ex)
            {
                consecutiveErrors++;
                var rateLimitDelay = ComputeAgentRateLimitDelay(consecutiveErrors);
                logger.LogWarning(ex,
                    "Rate limit hit — source={Source} (cycle {Cycle}, consecutive errors: {ConsecutiveErrors}). " +
                    "Backing off for {DelaySec}s",
                    ex.Source, totalCycles, consecutiveErrors, rateLimitDelay.TotalSeconds);

                try { await Task.Delay(rateLimitDelay, idleToken); }
                catch (OperationCanceledException) { break; }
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
    /// Agent (Claude) rate limit backoff: 30 minutes * 2^(errors-1), capped at 2 hours.
    /// Subscription rate-limit windows are 5-hour/7-day/monthly, so short retries are wasteful.
    /// </summary>
    internal static TimeSpan ComputeAgentRateLimitDelay(int consecutiveErrors)
    {
        var seconds = AgentRateLimitDelaySeconds * Math.Pow(2, Math.Min(consecutiveErrors - 1, 3));
        return TimeSpan.FromSeconds(Math.Min(seconds, MaxAgentRateLimitDelaySeconds));
    }
}
