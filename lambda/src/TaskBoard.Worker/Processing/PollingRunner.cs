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
    CardClaimGuard? claimGuard = null,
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
    private const int RateLimitDelaySeconds = 120;     // base board-API rate-limit backoff: 2 minutes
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
        // The DB board scans DbBoard:Project whatever the board id says; listen and recover for that project.
        var project = (claimGuard is not null || boardChanges is not null)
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
                if (claimGuard is not null)
                {
                    // Cards a stopped worker left in a working column go back for a retry.
                    try { await claimGuard.RecoverAbandonedAsync(project, cancellationToken); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "Could not recover abandoned cards");
                    }
                }

                var cards = await boardClient.GetBoardCardsAsync(boardId, cancellationToken, workflowConfig.GetPollingExcludedColumnNames());
                var selectionResult = CardSelector.SelectAll(cards, workflowConfig, executorResolver.AvailableProviders);
                var now = DateTime.UtcNow;
                foreach (var expired in _deferred.Where(d => d.Value <= now).Select(d => d.Key).ToList())
                    _deferred.Remove(expired);
                var eligible = selectionResult.Eligible.Where(c => !_deferred.ContainsKey(c.Id)).ToList();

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
                        await boardChanges.WaitAsync(SafetyPollInterval, idleToken);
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
                        result = claimGuard is null
                            ? await DispatchAsync(selected, selectedState, boardId, workspacePath, cancellationToken)
                            : await claimGuard.RunAsync(selected, selectedState,
                                () => DispatchAsync(selected, selectedState, boardId, workspacePath, cancellationToken), cancellationToken);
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

                    if (await MadeNoProgressAsync(selected, result, cancellationToken))
                    {
                        logger.LogInformation("Card {CardId} did not leave '{Column}'; skipping it for {Seconds}s",
                            selected.Id, selected.ColumnId, SafetyPollInterval.TotalSeconds);
                        _deferred[selected.Id] = DateTime.UtcNow + SafetyPollInterval;
                    }

                    // After completing work, poll again quickly to pick up any queued cards. With change
                    // notifications the run's own card move has already signalled, so this returns at once;
                    // if nothing moved (e.g. another worker holds the card) it waits instead of spinning.
                    if (boardChanges is not null) await boardChanges.WaitAsync(pollInterval < SafetyPollInterval ? pollInterval : SafetyPollInterval, idleToken);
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
                var rateLimitDelay = ex.Source == RateLimitSource.AgentCli
                    ? ComputeAgentRateLimitDelay(consecutiveErrors)
                    : ComputeRateLimitDelay(consecutiveErrors);
                logger.LogWarning(ex,
                    "Rate limit hit — source={Source} (cycle {Cycle}, consecutive errors: {ConsecutiveErrors}). " +
                    "Backing off for {DelaySec}s",
                    ex.Source, totalCycles, consecutiveErrors, rateLimitDelay.TotalSeconds);

                try { await Task.Delay(rateLimitDelay, idleToken); }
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
    /// True when another worker holds the card, or it is still in the column it was picked from.
    /// A failed re-read counts as "moved".
    /// </summary>
    private async Task<bool> MadeNoProgressAsync(BoardCard picked, AgentRunResult result, CancellationToken ct)
    {
        if (result.ErrorDetail == CardClaimGuard.ClaimedElsewhere) return true;
        try
        {
            var now = await boardClient.GetCardAsync(picked.Id, ct);
            return now is not null && string.Equals(now.ColumnId, picked.ColumnId, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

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
    /// Board-API rate limit backoff: 2 minutes * 2^(errors-1), capped at 5 minutes.
    /// More aggressive than generic errors since rate limits need time to reset.
    /// </summary>
    private static TimeSpan ComputeRateLimitDelay(int consecutiveErrors)
    {
        var seconds = RateLimitDelaySeconds * Math.Pow(2, Math.Min(consecutiveErrors - 1, 3));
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
