using TaskBoard.Board.Claims;
using TaskBoard.Board.Events;
using TaskBoard.Board.Sections;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Processing;

public sealed partial class AgentRunner(
    ITaskBoardClient boardClient,
    IAgentExecutorResolver executorResolver,
    TaskFileManager taskFileManager,
    GitWorkspaceManager gitWorkspaceManager,
    WorkflowConfig workflowConfig,
    ICrossReferenceResolver crossReferenceResolver,
    AgentIdentity agentIdentity,
    UpdateFileProcessor updateFileProcessor,
    IRunStore runStore,
    ImageDownloader imageDownloader,
    ProjectKey project,
    ILogger<AgentRunner> logger,
    DockerClaudeAgentOptions? dockerOptions = null,
    DockerClaudeMountBuilder? mountBuilder = null,
    ShutdownCoordinator? shutdownCoordinator = null,
    CandidateExecutor? candidateExecutor = null,
    DependencyGuard? dependencyGuard = null,
    // Rerun redesign Problem 1 + 3 wiring. Optional so existing tests that
    // don't inject these continue to work — non-cached single-agent steps
    // run identically to the pre-rerun-redesign flow.
    RerunCacheGate? cacheGate = null,
    // Run-log events (card_event): step output, gate verdicts, notices. Optional so older
    // tests can construct AgentRunner directly; null drops the entries.
    ICardEvents? cardEvents = null,
    TaskBoard.Board.Steps.PgStepStore? stepStore = null,
    Steps.QuestionRecorder? questionRecorder = null,
    // Agent output about the card lives in card sections, not in the description. Null (tests only) = no sections.
    ICardSections? cardSections = null,
    // Web tools (P3-3): copies the tool gateway's call log into the database after a step with tools. Null (tests) = not collected.
    ToolCallIngest? toolIngest = null,
    // Quota (P4-3): decides at the start of a run which roles go to a fallback. Null (tests) = never.
    IQuotaGate? quotaGate = null)
{
    private readonly ICardEvents _eventStore = cardEvents ?? NullCardEvents.Instance;

    /// <summary>
    /// Set for the whole run of a state that holds an untrusted step (R1): the fresh worktree to remove at the end.
    /// While set, every event the run writes carries the untrusted flag (<see cref="_events"/>).
    /// </summary>
    private static readonly AsyncLocal<UntrustedRun?> _untrustedRun = new();

    private sealed class UntrustedRun(string repoPath, string worktreePath, string cardId)
    {
        public string CardId { get; } = cardId;
        public string RepoPath { get; } = repoPath;
        public string WorktreePath { get; } = worktreePath;
        /// <summary>True once removal succeeded.</summary>
        public bool Removed { get; set; }
        /// <summary>The leftover warning was posted; don't post it again on a later attempt.</summary>
        public bool Warned { get; set; }
        /// <summary>A secret leak (or AIBOARD_PRESERVE_WORKTREE): the worktree stays for the owner to inspect.</summary>
        public bool Keep { get; set; }
    }

    /// <summary>Flags every event written during an untrusted run, so none of it reaches a later agent's history.</summary>
    internal sealed class UntrustedCardEvents(ICardEvents inner, string cardId) : ICardEvents
    {
        // Only the run's own card: a parent's progress event (written by a transition) is the worker's own text.
        public Task AddAsync(CardEvent e, CancellationToken ct) =>
            inner.AddAsync(e.CardId == cardId ? e with { Untrusted = true } : e, ct);
        public Task<IReadOnlyList<CardEventRecord>> ListAsync(string cardId, CancellationToken ct) => inner.ListAsync(cardId, ct);
    }

    private ICardEvents _events => _untrustedRun.Value is { } run ? new UntrustedCardEvents(_eventStore, run.CardId) : _eventStore;
    internal const string IsolatedStepQuestionsDetail =
        "An untrusted step can't ask questions. Edit the brief and move the card back.";
    private const string GateCheckStepName = "gate_check";

    private static readonly Regex PlaceholderRegex = PlaceholderPattern();

    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex PlaceholderPattern();

    private const string CommitFilePath = ".aiboard/commit.md";

    /// <summary>
    /// Maximum length for reference content before truncation.
    /// Matches the pattern used for conversation log truncation (50k) but with a higher limit
    /// for richer audit content.
    /// </summary>
    private const int MaxReferenceContentLength = 100_000;

    public async Task<AgentRunResult> ExecuteAsync(
        string cardId, string boardId, string workspacePath, CancellationToken cancellationToken)
    {
        var runId = $"run-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Random.Shared.Next(0x10000):x4}";

        using (logger.BeginScope(new Dictionary<string, object>
        {
            ["AgentName"] = agentIdentity.DisplayName,
            ["RunId"] = runId
        }))
        {

        logger.LogInformation("Starting agent run {RunId} for card {CardId} in workspace {Workspace}",
            runId, cardId, workspacePath);

        // 1. Fetch all board cards (exclude terminal-only states to keep the working set small)
        var cards = await boardClient.GetBoardCardsAsync(boardId, cancellationToken, workflowConfig.GetPollingExcludedColumnNames());
        logger.LogInformation("Fetched {Count} cards from board {BoardId}", cards.Count, boardId);

        // 2. Find the target card and determine its workflow state
        var targetCard = cards.FirstOrDefault(c => c.Id == cardId);
        if (targetCard is null)
        {
            logger.LogError("Card {CardId} not found on board {BoardId}", cardId, boardId);
            return new AgentRunResult(AgentOutcome.ERROR, "Card not found on board");
        }

        var state = workflowConfig.ResolveState(targetCard);
        if (state is null)
        {
            logger.LogError("Card {CardId} is in column {ColumnId} which is not in workflow config", cardId, targetCard.ColumnId);
            return new AgentRunResult(AgentOutcome.ERROR, "Card column not in workflow config");
        }

        if (state.Steps is not { Count: > 0 })
        {
            logger.LogError("State {StateName} has no steps configured", state.Name);
            return new AgentRunResult(AgentOutcome.ERROR, $"No steps configured for state {state.Name}");
        }

        // Validate all step roles exist up front
        foreach (var step in state.Steps)
        {
            if (!workflowConfig.Roles.ContainsKey(step.Role))
            {
                logger.LogError("State {StateName} step {StepName} references missing role {Role}",
                    state.Name, step.Name, step.Role);
                return new AgentRunResult(AgentOutcome.ERROR,
                    $"Step '{step.Name}' references missing role '{step.Role}' in state {state.Name}");
            }
        }

        if (dependencyGuard is not null)
        {
            var dependencyResult = await dependencyGuard.CheckAsync(
                targetCard, state, "agent", cancellationToken);
            if (dependencyResult.IsBlocked)
            {
                var blockers = string.Join(", ", dependencyResult.UnresolvedBlockers.Select(b => $"#{b.CardId}"));
                return new AgentRunResult(
                    AgentOutcome.NEEDS_INFO,
                    $"Card is blocked by unresolved dependencies: {blockers}");
            }
        }

        // Quota (P4-3): roles whose provider is out run on their fallback this pickup, by policy or the owner's choice.
        // The swap is the effective role (one seam), so the rerun hash and step_result.provider follow it.
        var quotaPlan = quotaGate is null
            ? QuotaRunPlan.None
            : await quotaGate.PlanRunAsync(targetCard, state, runId, cancellationToken);
        // P4-2 (H3): quota changed after selection and this worker can run none of the fallbacks: run nothing, release the claim.
        if (quotaPlan.IsHeld)
        {
            logger.LogInformation("Card {CardId} is held: its provider's quota is out and this worker cannot run a fallback. Not run.", cardId);
            return new AgentRunResult(AgentOutcome.COMPLETE, QuotaRunPlan.HeldMessage, Held: true);
        }
        using var quotaScope = QuotaRunPlan.Enter(quotaPlan);
        foreach (var swap in quotaPlan.Swaps.Values)
        {
            await PostEventAsync(new CardEvent(cardId, CardEventKind.Run,
                SubstitutionPlanText(swap.RoleKey, swap.FromProvider, swap.ToProvider, swap.Reason),
                State: state.Name, RunId: runId, Outcome: "substituted",
                Data: new Dictionary<string, string>
                {
                    ["role"] = swap.RoleKey, ["from"] = swap.FromProvider, ["to"] = swap.ToProvider, ["reason"] = swap.Reason,
                }), cancellationToken);
        }

        // Build template context once per run (resolves {{agent}}, etc.)
        var templateContext = await BuildTemplateContextAsync(cancellationToken);

        // 3. Resolve branch name (slug-based with prefix reuse)
        var gitBehavior = state.GitBehavior ?? "discard";
        // An untrusted step (R1) runs in an isolated workspace: a plain empty folder, no repository, and no git call at all.
        var untrustedRunState = state.Steps.Any(s => s.Untrusted);
        var (branchName, isExistingBranch) = untrustedRunState
            ? ($"aiboard/{cardId}-isolated", false)
            : await ResolveBranchNameAsync(workspacePath, cardId, targetCard.Title, cancellationToken);

        try
        {
            // 4. Create git worktree (isolated working directory for the agent).
            // An untrusted step (R1) gets a fresh folder at a path never used before, removed at the end:
            // nothing its agent leaves behind can reach a later agent, and it never sees the project's files.
            string worktreePath;
            if (untrustedRunState)
            {
                worktreePath = gitWorkspaceManager.CreateIsolatedWorkspace(workspacePath, cardId);
                _untrustedRun.Value = new UntrustedRun(workspacePath, worktreePath, cardId);
            }
            else
            {
                worktreePath = await gitWorkspaceManager.CreateWorktreeAsync(
                    workspacePath, branchName, cancellationToken);
            }
            WorktreeLinks.ScrubAiboard(worktreePath, logger); // an earlier run's agent may have left links

            // 4a. Merge main branch for existing branches (skip for discard states — changes are thrown away)
            string? mergePromptAugmentation = null;
            // Set when the merge step pulled (or began pulling) mainline into the
            // card branch — the merged mainline SHA, which is the new merge-base
            // and therefore the gate-check diff base (Approach D).
            string? mergedMainSha = null;
            if (isExistingBranch && gitBehavior != "discard")
            {
                var mergeOutcome = await HandleMergeStepAsync(
                    worktreePath, branchName, cardId, targetCard, state, cancellationToken);
                mergedMainSha = mergeOutcome.MergedMainSha;

                switch (mergeOutcome.Action)
                {
                    case MergeStepAction.KickBack:
                        await PostRunCommentAsync(
                            cardId, state, runId, "merge_kickback",
                            mergeOutcome.KickBackComment!, cancellationToken);
                        if (mergeOutcome.KickBackTarget is not null)
                        {
                            await TransitionExecutor.ExecuteAsync(
                                cardId, mergeOutcome.KickBackTarget, boardClient, logger,
                                cancellationToken, templateContext, crossReferenceResolver, workflowConfig, _events);
                        }
                        logger.LogInformation("Card {CardId} kicked back due to merge conflict", cardId);
                        return new AgentRunResult(AgentOutcome.ERROR,
                            "Merge conflict with upstream — card returned to implementation");

                    case MergeStepAction.ProceedWithConflictContext:
                        mergePromptAugmentation = mergeOutcome.PromptAugmentation;
                        break;

                    case MergeStepAction.Proceed:
                        break;
                }
            }

            // 4b. Capture canonical HEAD SHA after any merge but before any
            // step runs. This stable base is used as the gate-check diff base
            // so that, in candidate-evaluation flows, post-promotion `git
            // reset --hard` doesn't hide the run's committed work behind an
            // empty `git diff HEAD`. Falls back to null on failure (gate
            // check then defaults to HEAD — uncommitted-only — same behaviour
            // as before this change).
            var runStartCanonicalSha = untrustedRunState ? null : await gitWorkspaceManager.GetCurrentShaAsync(
                worktreePath, cancellationToken);

            // 4c. Resolve state-entry canonical SHA (rerun redesign Problem 3 +
            // Approach D). The state-entry SHA is the gate-check diff base: the
            // commit the gate diffs the worktree HEAD against. It should be the
            // merge-base between the card branch and mainline, so the gate sees
            // the card's own committed work (and any merge-conflict resolutions)
            // but NOT mainline's progress that was merged in along the way.
            //   • First run for (project, card, state): runStartCanonicalSha
            //     (HEAD after the optional merge step) — equals the merge-base
            //     when the branch was freshly cut from mainline.
            //   • Re-runs (Questions answered, gate fail, etc.): copy forward
            //     the earliest stored value so the gate sees CUMULATIVE work
            //     across runs, not just this run's possibly-empty diff.
            //   • Whenever this run merged mainline into the branch (Approach
            //     D): override with the merged mainline SHA — that IS the new
            //     merge-base, and the prior stored value is now stale (predates
            //     the just-merged mainline commits, so diffing against it would
            //     surface all of mainline's progress as "unrequested changes").
            // The column already exists on agent_run (V24). The persisting
            // UPDATE is deferred until AFTER CreateRunAsync below —
            // SetStateEntryShaAsync targets a row keyed by runId and would no-op
            // if invoked here.
            string? stateEntrySha = null;
            bool stateEntryCarriedForward = false;
            bool stateEntryAdvancedByMerge = false;
            try
            {
                var priorStateEntry = await runStore.GetEarliestStateEntryShaAsync(
                    cardId, state.Name, cancellationToken);
                if (priorStateEntry is not null)
                {
                    stateEntrySha = priorStateEntry;
                    stateEntryCarriedForward = true;
                }
                else
                {
                    stateEntrySha = runStartCanonicalSha;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Failed to resolve state-entry SHA for card {CardId} state {State}; gate diff will fall back to runStartCanonicalSha",
                    cardId, state.Name);
            }

            // Approach D: a mainline merge this run advances the merge-base.
            // Override any carried-forward (now stale) value with it.
            if (mergedMainSha is not null
                && !string.Equals(mergedMainSha, stateEntrySha, StringComparison.Ordinal))
            {
                stateEntrySha = mergedMainSha;
                stateEntryCarriedForward = false;
                stateEntryAdvancedByMerge = true;
            }

            // 5. Fetch comments (used for both cross-references and comments file)
            var comments = await boardClient.GetCardCommentsAsync(cardId, cancellationToken);
            var runStartEvents = await _events.ListAsync(cardId, cancellationToken);

            // 5.0 Card sections: agent output about the card. The target's live set is tracked in-process
            // for the rest of the run (each section write updates it).
            var runSections = new RunSections(
                cardSections is null ? [] : await cardSections.ListAsync(cardId, cancellationToken));

            // 5.1 Resolve cross-references for target card (the brief and the sections both mention tickets)
            // An isolated workspace (untrusted step) gets the target card alone: no referenced cards, no calibration card.
            var referenceContext = untrustedRunState ? null : await ResolveCrossReferencesAsync(
                targetCard, cards, comments, runStartEvents, runSections.Ordered, cancellationToken);

            // 5.2 Write filtered task files into the worktree (with reference annotations)
            var referencedCardIds = referenceContext?.References
                .Select(r => r.ReferencedCardId)
                .ToHashSet();
            IReadOnlyList<BoardCard> contextCards = untrustedRunState
                ? new List<BoardCard> { targetCard }
                : GetContextCards(cards, cardId, workflowConfig, referencedCardIds);

            // Fetch any referenced cards not already in allCards
            if (referenceContext is not null)
            {
                var existingIds = contextCards.Select(c => c.Id).ToHashSet();
                var additionalCards = new List<BoardCard>();
                foreach (var refCard in referenceContext.References)
                {
                    if (existingIds.Contains(refCard.ReferencedCardId))
                        continue;
                    try
                    {
                        var fetched = await boardClient.GetCardAsync(refCard.ReferencedCardId, cancellationToken);
                        additionalCards.Add(fetched);
                        existingIds.Add(fetched.Id);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Failed to fetch referenced card {CardId}", refCard.ReferencedCardId);
                    }
                }

                if (additionalCards.Count > 0)
                {
                    contextCards = [.. contextCards, .. additionalCards];
                }

                // Rebuild cardIdToFilePath with all context cards
                var cardIdToFilePath = new Dictionary<string, string>();
                foreach (var card in contextCards)
                {
                    var fileName = TaskFileManager.GetTaskFileName(card.Id, card.Title);
                    cardIdToFilePath[card.Id] = $".aiboard/tasks/{fileName}";
                }
                referenceContext = new ReferenceAnnotationContext(
                    referenceContext.TargetCardId, referenceContext.References, cardIdToFilePath);
            }

            // 5.4 Include calibration ticket in context cards if estimation is configured
            if (!untrustedRunState && workflowConfig.Estimation is { } estimationConfig)
            {
                var existingIds = contextCards.Select(c => c.Id).ToHashSet();
                if (!existingIds.Contains(estimationConfig.CalibrationTicketId))
                {
                    // First check if the calibration card was already fetched in allCards
                    var calibrationFromBoard = cards.FirstOrDefault(
                        c => c.Id == estimationConfig.CalibrationTicketId);
                    if (calibrationFromBoard is not null)
                    {
                        contextCards = [.. contextCards, calibrationFromBoard];
                    }
                    else
                    {
                        try
                        {
                            var calibrationCard = await boardClient.GetCardAsync(
                                estimationConfig.CalibrationTicketId, cancellationToken);
                            contextCards = [.. contextCards, calibrationCard];
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(ex,
                                "Failed to fetch calibration ticket {TicketId} — estimation step will run without calibration context",
                                estimationConfig.CalibrationTicketId);
                        }
                    }
                }
            }

            // 5.2a Download images referenced in the target card body
            var imageMapping = await imageDownloader.DownloadImagesAsync(
                cardId, targetCard.Body, worktreePath, cancellationToken);

            // The target's sections are the run's live set; context cards show whatever they have.
            var sectionsByCard = new Dictionary<string, IReadOnlyList<CardSection>>();
            if (cardSections is not null)
            {
                var otherIds = contextCards.Select(c => c.Id).Where(id => id != cardId).Distinct().ToList();
                if (otherIds.Count > 0)
                {
                    foreach (var (otherId, list) in await cardSections.ListForCardsAsync(otherIds, cancellationToken))
                        sectionsByCard[otherId] = list;
                }
            }
            sectionsByCard[cardId] = runSections.Ordered;

            await taskFileManager.WriteAllTaskFilesAsync(
                worktreePath, contextCards, sectionsByCard, workflowConfig, referenceContext,
                imageMapping.Count > 0 ? imageMapping : null,
                imageMapping.Count > 0 ? cardId : null,
                cancellationToken);

            // Rewrites the target's task file with the given sections and returns the text written.
            // Task files are read-only for agents: the next rewrite replaces whatever they did to it.
            Task<string> RewriteTaskFileAsync(IReadOnlyList<CardSection> visible) =>
                taskFileManager.WriteTaskFileAsync(
                    worktreePath, targetCard, state.Name, visible, referenceContext,
                    imageMapping.Count > 0 ? imageMapping : null,
                    imageMapping.Count > 0 ? cardId : null,
                    cancellationToken,
                    // An untrusted section a step named in `reads` shows up here, last, inside the fence.
                    SectionReads.UntrustedKeys(workflowConfig, runSections.Ordered));

            // 5.3 Write comments file for the active card
            string? commentsFilePath = null;
            // An isolated workspace gets people's comments (board_comment: the owner's change request on a redo) and NO Agent History
            // (card_event): the brief, the sections it reads and what the owner wrote are all it sees.
            if (comments.Count + (untrustedRunState ? 0 : runStartEvents.Count) > 0)
            {
                await taskFileManager.WriteCommentsFileAsync(
                    worktreePath, targetCard.Id, targetCard.Title, comments, untrustedRunState ? [] : runStartEvents, cancellationToken);
                commentsFilePath = TaskFileManager.GetCommentsFilePath(
                    worktreePath, targetCard.Id, targetCard.Title);
            }

            // 5.4 Create run record in DB and write prior step context
            var runRecord = new RunRecord(
                RunId: runId,
                CardId: cardId,
                StateName: state.Name,
                AgentIdentity: agentIdentity.DisplayName,
                GitBranch: branchName,
                TotalSteps: state.Steps.Count,
                StartedAtUtc: DateTimeOffset.UtcNow);
            await SafeDbCallAsync(() => runStore.CreateRunAsync(runRecord, cancellationToken));

            // Now that the agent_run row exists, persist the state-entry SHA
            // resolved above. Done after CreateRunAsync because SetStateEntryShaAsync
            // is an UPDATE keyed on (project, run_id) — running it before the row
            // exists silently no-ops and the SHA is lost.
            if (stateEntrySha is not null)
            {
                try
                {
                    await runStore.SetStateEntryShaAsync(runId, stateEntrySha, cancellationToken);

                    // Approach D: when a mainline merge advanced the merge-base
                    // this run, broadcast the new SHA to EVERY run row for this
                    // (card, state) so a later re-run that doesn't itself merge
                    // still carries the up-to-date base forward via
                    // GetEarliestStateEntryShaAsync (which otherwise returns the
                    // now-stale first run's value).
                    if (stateEntryAdvancedByMerge)
                    {
                        await runStore.UpdateStateEntryShaForCardStateAsync(
                            cardId, state.Name, stateEntrySha, cancellationToken);
                    }

                    logger.LogDebug(
                        "State-entry SHA for card {CardId} state {State}: {Sha} ({Origin})",
                        cardId, state.Name, stateEntrySha,
                        stateEntryAdvancedByMerge ? "advanced-by-merge"
                            : stateEntryCarriedForward ? "carried-forward" : "captured-now");
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex,
                        "Failed to persist state-entry SHA for card {CardId} state {State}; gate diff will fall back to runStartCanonicalSha",
                        cardId, state.Name);
                }
            }

            if (!untrustedRunState)
                await WritePriorStepContextAsync(worktreePath, cardId, state.Name, cancellationToken);

            // 5.5 Build mount context for Docker workspace/credential mounts (if builder is available).
            // Only a session uses it, so build it only when the primary executor can create one (none do today):
            // in token mode this would otherwise stage a second copy of the secret that nothing uses.
            DockerMountContext? mountContext = null;
            if (mountBuilder is not null && dockerOptions is not null && PrimaryExecutorIsSessionable(state))
            {
                try
                {
                    mountContext = await mountBuilder.BuildAsync(
                        worktreePath, dockerOptions, cancellationToken);
                    logger.LogDebug(
                        "Mount context built for run {RunId} card {CardId}: {MountCount} mount(s)",
                        runId, cardId, mountContext.Mounts.Count);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex,
                        "Failed to build mount context for run {RunId} card {CardId} — " +
                        "session will proceed without workspace mounts",
                        runId, cardId);
                }
            }

            // 5.6 Attempt to create a reusable container session (if a sessionable executor is available)
            IAgentExecutorSession? session = null;
            if (dockerOptions?.ReuseContainer == true)
            {
                var sessionCreatedAt = DateTimeOffset.UtcNow;
                try
                {
                    session = await TryCreateSessionAsync(
                        state, cardId, runId, mountContext, cancellationToken);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex,
                        "Session creation failed for run {RunId} card {CardId}, falling back to per-step execution",
                        runId, cardId);
                }

                if (session is not null)
                {
                    var startupMs = (int)(DateTimeOffset.UtcNow - sessionCreatedAt).TotalMilliseconds;
                    logger.LogInformation(
                        "Session {SessionId} created for run {RunId} card {CardId} in {StartupMs}ms",
                        session.SessionId, runId, cardId, startupMs);
                    await SafeDbCallAsync(() =>
                        runStore.UpdateRunSessionStartupMsAsync(runId, startupMs, cancellationToken));
                }
            }

            // 6. Variables needed both inside the session lifecycle and after it
            var commentPrefix = BuildCommentPrefix(state, workflowConfig, agentIdentity);
            AgentResult? lastResult = null;
            var reworkRequested = false; // code review added fix steps → REWORK transition
            var trustedQuestions = false; // orchestrator-authored questions may move the card when answered

            try // session lifecycle: dispose after all LLM invocations complete
            {

            // Build prompt context for estimation placeholders (null if estimation not configured)
            Dictionary<string, string>? promptContext = null;
            if (workflowConfig.Estimation is { } estConfig)
            {
                promptContext = new Dictionary<string, string>
                {
                    ["CalibrationTicketId"] = estConfig.CalibrationTicketId,
                    ["CalibrationSize"] = estConfig.CalibrationSize.ToString(),
                    ["EstimationScale"] = string.Join(", ", estConfig.Scale ?? [1, 2, 4, 8]),
                    ["EstimationFieldName"] = CardFields.Estimate,
                };
            }

            double? capturedEstimate = null;

            // Accumulator for tickets created across all steps. Forwarded to the
            // gate check as {CreatedTickets} so the gate sees what was actually
            // accomplished even after UpdateFileProcessor deletes the source
            // .aiboard/updates/new-*.md files. Without this, gate checks for
            // discard-mode generation states (story decomposition, epic
            // decomposition) inspect an empty updates dir and falsely conclude
            // "no work was done".
            var allCreatedTickets = new List<CreatedTicketInfo>();

            // Accumulator for `.md` files in `.aiboard/updates/` that didn't
            // match any recognized pattern (most commonly: agent forgot the
            // `new-` prefix on what was supposed to be a new-ticket file).
            // Surfaced to the gate as {UnrecognizedFiles} so the gate can
            // ERROR when the agent says "I made tickets" but actually wrote
            // unparseable filenames.
            var allUnrecognizedFiles = new List<UnrecognizedUpdateFile>();
            var allAppliedDependencyLinks = new List<DependencyLinkInfo>();
            var allFailedDependencyLinks = new List<DependencyLinkFailure>();

            for (var stepIndex = 0; stepIndex < state.Steps.Count; stepIndex++)
            {
                // Inter-step shutdown check: if graceful shutdown was requested after at least one step
                // completed, preserve partial work and restore the card to its trigger column so it can
                // be re-processed. Only applies from step 1 onwards — if shutdown is requested before
                // any work starts, the runner loop condition handles it without entering this path.
                if (stepIndex > 0 && shutdownCoordinator?.IsShutdownRequested == true)
                {
                    logger.LogWarning(
                        "Shutdown requested between steps at index {StepIndex}/{TotalSteps} for card {CardId} — " +
                        "preserving partial work and restoring to trigger column",
                        stepIndex, state.Steps.Count, cardId);

                    // For commit_and_push stages: commit partial work and push so future runs can
                    // resume from the existing branch (branch is found via FindBranchByPrefixAsync).
                    if (gitBehavior == "commit_and_push")
                    {
                        try
                        {
                            var partialCommitMsg = await ReadCommitMessageAsync(worktreePath, targetCard, state, cancellationToken);
                            await gitWorkspaceManager.CommitAsync(worktreePath, partialCommitMsg, cancellationToken);
                            try
                            {
                                await gitWorkspaceManager.PushAsync(worktreePath, branchName, cancellationToken);
                                logger.LogInformation(
                                    "Partial work pushed to branch {Branch} for card {CardId}",
                                    branchName, cardId);
                            }
                            catch (Exception pushEx)
                            {
                                logger.LogWarning(pushEx,
                                    "Failed to push partial work for card {CardId} during shutdown — branch exists locally for manual recovery",
                                    cardId);
                            }
                        }
                        catch (Exception commitEx)
                        {
                            logger.LogWarning(commitEx,
                                "Failed to commit partial work for card {CardId} during shutdown",
                                cardId);
                        }
                    }
                    else if (gitBehavior == "discard")
                    {
                        await CleanupWorktreeAsync(workspacePath, branchName, deleteBranch: !isExistingBranch, cancellationToken);
                    }

                    // The card never left its column; the claim is released when this run ends.
                    try
                    {
                        var shutdownComment = gitBehavior == "commit_and_push"
                            ? $"{commentPrefix}\n\n**Shutdown requested** — {stepIndex}/{state.Steps.Count} steps completed. " +
                              $"Partial work committed to branch `{branchName}`. " +
                              $"Card stays in **{targetCard.ColumnId}** and runs again."
                            : $"{commentPrefix}\n\n**Shutdown requested** — {stepIndex}/{state.Steps.Count} steps completed. " +
                              $"Card stays in **{targetCard.ColumnId}** and runs again.";
                        // kind:shutdown_notice: one per card, moved to the bottom each time.
                        await PostEventAsync(new CardEvent(cardId, CardEventKind.ShutdownNotice, shutdownComment,
                            ReplaceKey: CardEventKind.ShutdownNotice), cancellationToken);
                    }
                    catch (Exception restoreEx)
                    {
                        logger.LogWarning(restoreEx,
                            "Failed to post the shutdown notice for card {CardId}", cardId);
                    }

                    await SafeDbCallAsync(() => runStore.CompleteRunAsync(
                        runId, AgentOutcome.COMPLETE, "Shutdown requested — partial work preserved", null, cancellationToken));
                    return new AgentRunResult(AgentOutcome.COMPLETE,
                        "Shutdown requested — partial work preserved; card stays in its column for re-processing");
                }

                var step = state.Steps[stepIndex];
                var stepRole = QuotaRunPlan.Current.Effective(step.Role, workflowConfig.Roles[step.Role]);

                logger.LogInformation("Executing step {StepIndex}/{StepCount} '{StepName}' (role={Role}, provider={Provider}) for card {CardId}",
                    stepIndex + 1, state.Steps.Count, step.Name, step.Role, stepRole.Provider, cardId);

                var stepStartedAt = DateTimeOffset.UtcNow;

                // Which sections this step sees (task file) and depends on (cache hash).
                // Untrusted sections (R1) stay out unless the step names them in `reads`.
                var stepView = SectionReads.Resolve(state, stepIndex, SectionReads.UntrustedKeys(workflowConfig, runSections.Ordered));

                // 6a. Resolve system prompt file path for this step's role
                var systemPromptFilePath = await ResolveSystemPromptFileAsync(
                    stepRole, step.Role, worktreePath, workflowConfig.ConfigDirectory, cancellationToken);

                // 6b. Resolve task prompt for this step
                var resolvedPrompt = await ResolveStepTaskPromptAsync(
                    step, worktreePath, targetCard, workflowConfig.ConfigDirectory, cancellationToken, promptContext);

                // Capture the plain (pre-preamble, pre-augmentation) task prompt
                // for cache-hash purposes. The deterministic-skip cache must hash
                // the canonical task input, not run-specific scaffolding (re-run
                // preamble, merge advisory) — otherwise a re-run with identical
                // operator inputs always misses the cache because its hashed
                // prompt includes the "bail if unchanged" preamble that the
                // original run never saw.
                var cacheKeyPrompt = resolvedPrompt;

                // 6b-ii. Re-run fast-path: if the step's marker is already on the card AND the
                // 6b. Cache gate (rerun redesign Problem 1) — deterministic
                // skip cache. On hit, the entire step (single agent OR
                // candidate fan-out) is skipped without invoking the LLM.
                // On miss, the agent runs fresh against the new inputs.
                // For non-candidate single-agent steps, hash the input bundle
                // (operator content + comments + prior section hashes + step
                // config + prompts) and check whether a prior COMPLETE run
                // produced the same bundle. On hit, skip the executor entirely
                // and persist a cache_hit step_result pointing back at the
                // source row. The hash is computed regardless of cache
                // availability so the input_hash column gets populated on
                // miss too — that's what makes future runs' cache decisions
                // cheap. Cache check is opt-in via DI: omit the cacheGate
                // dependency to retain pre-rerun-redesign behaviour.
                CacheGateResult? cacheResult = null;
                bool cacheHit = false;
                var effectiveSlots = step.GetEffectiveSlots();
                // Rerun redesign Problem 1: cache decision applies to ALL step
                // shapes — single-agent AND slot-driven candidate groups. The
                // cache identity is the (state, step) pair; on a hit, the entire
                // step (including any candidate fan-out) is skipped because the
                // input bundle (operator content + comments + prior section
                // hashes + step config + prompts) hasn't changed since the
                // prior COMPLETE.
                // Contract and code-review steps read the code, not just the card, so an unchanged
                // card must not short-circuit them (round 2 of a review would otherwise be skipped).
                // An untrusted step reads the outside world: its result goes stale, so it is never cached (R1).
                if (cacheGate is not null && !step.ProducesContract && !step.ProducesFixes && !step.Untrusted)
                {
                    string systemPromptContents = "";
                    try
                    {
                        if (File.Exists(systemPromptFilePath))
                        {
                            systemPromptContents = await File.ReadAllTextAsync(
                                systemPromptFilePath, cancellationToken);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex,
                            "Could not read system prompt for hashing on step '{Step}'; using empty contents — cache key may differ from prior runs",
                            step.Name);
                    }

                    var stepConfigJson = RerunCacheGate.SerializeStepConfig(
                        step, stepRole, state.ProviderParams);

                    // The sections this step reads (own section excluded), as they are now: earlier steps'
                    // sections may have been written by prior runs, by earlier iterations of this run, or
                    // edited by the owner. Declared keys with no row hash as absent.
                    var hashedSections = stepView.Hashed(runSections.Ordered);

                    try
                    {
                        var cacheInputs = new InputHashInputs(
                            RerunHashBuilder.BuildBrief(targetCard.Title, targetCard.CardType, targetCard.Body),
                            comments.Select(c => c.Body).ToList(),
                            hashedSections,
                            stepConfigJson, systemPromptContents, cacheKeyPrompt);
                        cacheResult = await cacheGate.EvaluateAsync(
                            cardId, cacheInputs,
                            step.SectionKey is { } own ? runSections.Get(own) : null,
                            state, step, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex,
                            "Cache gate failed for step '{Step}' on card {CardId}; proceeding with executor",
                            step.Name, cardId);
                    }

                    if (cacheResult is not null && cacheResult.IsHit)
                    {
                        cacheHit = true;
                        logger.LogInformation(
                            "Cache HIT — skipping executor for step '{Step}' on card {CardId}",
                            step.Name, cardId);
                    }
                }

                // 6b-v. On cache MISS, augment the executor's prompt with the
                //       existing-branch advisory. This run-specific scaffolding
                //       intentionally does NOT participate in the cache-hash
                //       (see cacheKeyPrompt above) — a re-run with identical
                //       operator inputs must produce the same hash whether
                //       or not the advisory was injected.
                if (!cacheHit)
                {
                    // An untrusted run has a fresh detached worktree: there is no prior branch state to review.
                    if (isExistingBranch && stepIndex == 0 && !untrustedRunState)
                    {
                        resolvedPrompt += "\n\nNote: This task has been worked on previously. A branch with prior changes already exists. " +
                            "Review the existing state of the codebase and any changes already made before beginning new work. " +
                            "Avoid duplicating or overwriting prior progress.";

                        if (mergePromptAugmentation is not null)
                        {
                            resolvedPrompt += "\n\n" + mergePromptAugmentation;
                        }
                    }
                }

                // 6b-vi. On a miss, the agent's task file shows exactly the sections this step reads. Candidate
                //        worktrees copy .aiboard/tasks/ from here, so this happens before they are created.
                string? taskFileWritten = null;
                if (!cacheHit)
                    taskFileWritten = await RewriteTaskFileAsync(stepView.Visible(runSections.Ordered));

                // 6c. Execute agent for this step.
                // Two paths: slot-driven (parallel candidates per slot, sequential
                // fallback chain across slots) or single-agent (canonical worktree).
                // GetEffectiveSlots normalises legacy step.Candidates+step.Evaluator
                // to a single-element slot list so the same code path handles both.
                AgentResult stepResult;
                int? stepSessionExecMs;
                // Actual provider/model that produced the result. For the
                // single-agent path this defaults to the role's primary; the
                // role-fallback wrapper overrides when a fallback ran. For the
                // slot-driven path this stays at the role's primary (the
                // candidate-level metrics tell that story).
                string stepActualProvider = stepRole.Provider;
                string stepActualModel = stepRole.Model;
                if (cacheHit)
                {
                    // Cache hit: synthesize a COMPLETE AgentResult and skip the
                    // executor entirely. The detail / output_summary on the
                    // synthetic result mirrors what the prior run produced so
                    // downstream consumers (gate prompt, comment poster) see
                    // the cached narrative without re-invoking the LLM. The
                    // source run's estimate (when present) is carried forward
                    // so a cached estimator step still resolves the
                    // {{estimation}} template variable on this re-run.
                    var src = cacheResult!.Source!;
                    var cachedDetail = src.OutputSummary
                        ?? src.Detail
                        ?? $"Skipped: inputs unchanged since run {src.RunId} (completed {src.CompletedAtUtc:yyyy-MM-dd HH:mm 'UTC'}).";
                    stepResult = new AgentResult(
                        AgentOutcome.COMPLETE,
                        Detail: cachedDetail,
                        Estimate: src.Estimate);
                    stepSessionExecMs = null;
                }
                else if (effectiveSlots.Count > 0)
                {
                    if (candidateExecutor is null)
                    {
                        logger.LogError(
                            "Step '{StepName}' declares candidates/slots but CandidateExecutor is not registered — slot execution requires the optional service",
                            step.Name);
                        stepResult = new AgentResult(
                            AgentOutcome.ERROR,
                            "Slot execution unavailable: CandidateExecutor not registered.");
                        stepSessionExecMs = null;
                    }
                    else
                    {
                        var groupRequest = new CandidateGroupRequest(
                            RunId: runId,
                            CardId: cardId,
                            CardTitle: targetCard.Title,
                            StateName: state.Name,
                            StepIndex: stepIndex,
                            Step: step,
                            Role: stepRole,
                            WorkflowRoles: workflowConfig.Roles,
                            StateProviderParams: state.ProviderParams,
                            TaskPrompt: resolvedPrompt,
                            SystemPromptFilePath: systemPromptFilePath,
                            WorktreePath: worktreePath,
                            RepoPath: workspacePath,
                            GitBehavior: gitBehavior,
                            CommentsFilePath: commentsFilePath,
                            PromptBaseDirectory: workflowConfig.ConfigDirectory,
                            ExistingComments: comments);

                        // Walk slots in order: short-circuit on Won / NeedsInfo;
                        // fall through to the next slot only on Failed.
                        //
                        // Rate-limit propagation: a slot that failed because
                        // every candidate hit RATE_LIMIT (after retries
                        // exhausted) sets WasRateLimited=true. We track whether
                        // the ENTIRE chain failed that way — if so, after
                        // exhausting all slots, we re-raise a RateLimitException
                        // so the existing top-level handler restores the card to
                        // its trigger column and the poller backs off. This
                        // matches the user's stated semantics: "rate-limit
                        // triggers fallback to next slot; only triggers the
                        // handler if all levels rate-limit." A single non-rate-
                        // limit failure anywhere in the chain (e.g., a hard
                        // ERROR from a code-broken provider) means the chain
                        // had a real problem and we should surface that ERROR
                        // normally rather than pretending it's all capacity.
                        SlotResult? lastSlotResult = null;
                        var allFailedSlotsWereRateLimited = true;
                        for (var slotIdx = 0; slotIdx < effectiveSlots.Count; slotIdx++)
                        {
                            if (slotIdx > 0)
                            {
                                logger.LogInformation(
                                    "Slot {Prev} for step '{StepName}' on card {CardId} returned Failed (rateLimited={RateLimited}); falling back to slot {Next}/{Total}",
                                    slotIdx - 1, step.Name, cardId,
                                    lastSlotResult!.WasRateLimited,
                                    slotIdx, effectiveSlots.Count);
                            }
                            lastSlotResult = await candidateExecutor.ExecuteSlotAsync(
                                effectiveSlots[slotIdx], slotIdx, effectiveSlots.Count,
                                groupRequest, cancellationToken);

                            if (lastSlotResult.Outcome != SlotOutcome.Failed)
                                break;

                            // Slot Failed: track whether the chain so far has
                            // been pure rate-limit. Any non-rate-limit Failed
                            // slot poisons the flag for the rest of the chain.
                            if (!lastSlotResult.WasRateLimited)
                                allFailedSlotsWereRateLimited = false;
                        }

                        // If every slot in the chain Failed AND every Failed
                        // slot was rate-limited, surface that as a real
                        // RateLimitException so the top-level handler takes the
                        // card back to its trigger column and the poller backs
                        // off until the upstream limit clears.
                        if (lastSlotResult!.Outcome == SlotOutcome.Failed
                            && lastSlotResult.WasRateLimited
                            && allFailedSlotsWereRateLimited)
                        {
                            logger.LogWarning(
                                "Step '{StepName}' on card {CardId}: every slot in the {SlotCount}-slot chain failed with rate-limit; bubbling RateLimitException for card-restoration",
                                step.Name, cardId, effectiveSlots.Count);
                            throw new RateLimitException(
                                $"All {effectiveSlots.Count} slot(s) for step '{step.Name}' " +
                                $"on card {cardId} exhausted retries on RATE_LIMIT. " +
                                $"Last detail: {lastSlotResult.AgentResult.Detail}",
                                RateLimitSource.AgentCli)
                            {
                                // Each slot's own executor call was already recorded by the quota decorator.
                                AlreadyRecorded = true,
                            };
                        }

                        stepResult = lastSlotResult.AgentResult;
                        stepSessionExecMs = null;
                    }
                }
                else
                {
                    var toolRun = BuildToolRun(stepRole, targetCard, runId);
                    var context = new AgentExecutionContext(
                        TargetCardId: cardId,
                        TargetCardTitle: targetCard.Title,
                        WorkspacePath: worktreePath,
                        TaskPrompt: resolvedPrompt,
                        SystemPromptFilePath: systemPromptFilePath,
                        Model: stepRole.Model,
                        ProviderParams: state.ProviderParams,
                        CommentsFilePath: commentsFilePath,
                        BuiltInTools: stepRole.EffectiveBuiltInTools,
                        Tools: toolRun);

                    // Web tools: whatever the run does (completes, fails, times out, is cancelled), the gateway's call log is copied
                    // into the database afterwards, and a credential in it outranks the run's own outcome.
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
                    (AgentResult Result, int? SessionExecMs, string ActualProvider, string ActualModel)? executed = null;
                    try
                    {
                        executed = await ExecuteWithSessionAndRoleFallbackAsync(
                            session, stepRole, context, step.Name, runId, cancellationToken);
                    }
                    catch (Exception ex) when (toolRun is not null)
                    {
                        failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                    }
                    if (toolRun is not null)
                    {
                        var leaked = await IngestToolCallsAsync(toolRun, targetCard, state, step.Name, runId);
                        if (leaked)
                        {
                            const string leakMessage =
                                "The agent put one of the run's own credentials into a web tool call. The run was stopped; its tool calls are on the card.";
                            throw failure is null ? new SecretLeakException(leakMessage) : new SecretLeakException(leakMessage, failure.SourceException);
                        }
                        failure?.Throw();
                    }
                    var (sr, ms, actualProvider, actualModel) = executed!.Value;
                    stepResult = sr;
                    stepSessionExecMs = ms;
                    stepActualProvider = actualProvider;
                    stepActualModel = actualModel;
                }
                lastResult = stepResult;

                // R1: an untrusted step can't ask the owner anything. Its questions would be recorded and later copied into an
                // owner comment (FormatAnswers) that later agents read as authoritative, so NEEDS_INFO becomes ERROR and nothing is recorded.
                if (step.Untrusted && lastResult.Outcome == AgentOutcome.NEEDS_INFO)
                {
                    lastResult = lastResult with
                    {
                        Outcome = AgentOutcome.ERROR,
                        Detail = IsolatedStepQuestionsDetail,
                        Questions = null,
                    };
                }

                // Fast-path hit column is preserved on the schema for V22
                // metrics back-compat but is no longer populated — the
                // rerun-redesign deterministic cache (Problem 1) replaced
                // the LLM-judgment fast-path. Cache hits are signalled via
                // ExecutionKind = "cache_hit", not via this flag.
                bool? stepFastPathHit = null;

                // Capture estimate if this step returned one and persist it to DB
                if (lastResult.Estimate.HasValue)
                {
                    capturedEstimate = lastResult.Estimate;
                    logger.LogInformation("Step '{StepName}' produced estimate: {Estimate} story point(s)",
                        step.Name, capturedEstimate);
                    await SafeDbCallAsync(() =>
                        runStore.UpdateRunEstimateAsync(runId, capturedEstimate.Value, cancellationToken));
                }

                // 6d. Card sections (agent output about the card). The description is the owner's brief and is
                //     never written here. Three paths:
                //
                //   1. Cache hit: nothing ran. The step's own section is whatever it is now (an owner edit
                //      does not re-run the writer), and its hash is carried into the new step_result row.
                //
                //   2. section_update: the agent returned a directive; write it to this step's section
                //      (key = step.SectionKey, default the step name) and track the result for later steps.
                //
                //   3. Nothing: the agent returned no directive. Task-file edits are not read back.
                string? sectionOutputHash = null;
                // A failed section write leaves the step uncacheable (its input_hash is not persisted).
                var sectionWriteFailed = false;
                // writesDescriptionSection=false suppresses section_update at this site, so a misconfigured
                // step (e.g. a gate-style step wired into the main pipeline) can't write a section.
                var ownSectionKey = step.SectionKey;
                if (!cacheHit)
                {
                    if (lastResult.Section is not null && ownSectionKey is not null)
                    {
                        sectionWriteFailed = !await WriteSectionAsync(cardId, ownSectionKey, lastResult.Section, step.Name, runId,
                            runSections, cancellationToken, untrusted: step.Untrusted);
                    }
                    else if (lastResult.Section is not null)
                    {
                        // The directive is still captured raw in step_result.section_update_json for replay.
                        logger.LogInformation(
                            "Suppressed section_update for step '{Step}' on card {CardId}: writesDescriptionSection=false",
                            step.Name, cardId);
                    }

                    // The task file is read-only. Say so when an agent changed it (the change is dropped).
                    await WarnIfTaskFileEditedAsync(
                        worktreePath, targetCard, cardId, state, runId, step.Name, taskFileWritten, cancellationToken);
                }
                sectionOutputHash = ownSectionKey is null ? null : runSections.Get(ownSectionKey)?.ContentHash;

                // 6d-ii. Process update files (.aiboard/updates/) — handles both generation steps
                //        (step.GenerationConfig set) and ad-hoc ticket creation (no config).
                //        Skipped on cache hit because the cached step didn't run, and the
                //        prior run's update files already produced their tickets.
                UpdateProcessingResult updateResult = UpdateProcessingResult.Empty;
                // R1: an untrusted step creates no cards, comments, relationships or dependencies: its .aiboard/updates/ is ignored.
                if (!cacheHit && !step.Untrusted)
                {
                    try
                    {
                        updateResult = await updateFileProcessor.ProcessUpdatesAsync(
                            worktreePath, cardId, step.Name, cancellationToken,
                            step.GenerationConfig);
                    }
                    catch (SecretLeakException) { throw; }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Update file processing failed for step '{StepName}' on card {CardId}", step.Name, cardId);
                        updateResult = UpdateProcessingResult.Empty;
                    }
                }

                // 6d-ii-a. Contract steps (Phase 2): the agent wrote .aiboard/contract.json; store it
                //          as the card's proposed steps. A missing or invalid contract fails the step.
                if (step.ProducesContract && !cacheHit && lastResult.Outcome == AgentOutcome.COMPLETE)
                {
                    var contractError = await ProposeContractAsync(worktreePath, cardId, cancellationToken);
                    if (contractError is not null)
                    {
                        logger.LogWarning("Contract step '{Step}' on card {CardId} failed: {Error}", step.Name, cardId, contractError);
                        lastResult = lastResult with
                        {
                            Outcome = AgentOutcome.ERROR,
                            Detail = $"Contract rejected by the orchestrator: {contractError}\n\n{lastResult.Detail}",
                        };
                    }
                }

                // 6d-ii-a2. Code review (Phase 2 REWORK): problems become fix steps on the task.
                if (step.ProducesFixes && !cacheHit && lastResult.Outcome == AgentOutcome.COMPLETE)
                {
                    var (rework, fixError, ownerQuestion) = await AppendFixStepsAsync(worktreePath, cardId, cancellationToken);
                    if (fixError is not null)
                    {
                        logger.LogWarning("Fix step '{Step}' on card {CardId} failed: {Error}", step.Name, cardId, fixError);
                        lastResult = lastResult with
                        {
                            Outcome = AgentOutcome.ERROR,
                            Detail = $"Review result rejected by the orchestrator: {fixError}\n\n{lastResult.Detail}",
                        };
                    }
                    else if (ownerQuestion is not null)
                    {
                        lastResult = lastResult with
                        {
                            Outcome = AgentOutcome.NEEDS_INFO,
                            Questions = [ReviewCapQuestion(ownerQuestion, state)],
                        };
                        trustedQuestions = true;
                    }
                    else
                    {
                        reworkRequested = rework;
                    }
                }

                // 6d-ii-b. If update processing produced estimates (e.g., generate_tasks step),
                //          capture the total for use in the COMPLETE transition's setField action.
                if (updateResult.TotalEstimate.HasValue)
                {
                    capturedEstimate = updateResult.TotalEstimate;
                    logger.LogInformation("Update processing produced total estimate: {Estimate} (from {Count} tickets)",
                        capturedEstimate, updateResult.CreatedTickets.Count);
                }

                // 6d-ii-c. Accumulate created tickets so the gate check (which
                //          runs after UpdateFileProcessor deletes the source
                //          new-*.md files) can see what was actually produced.
                if (updateResult.CreatedTickets.Count > 0)
                {
                    allCreatedTickets.AddRange(updateResult.CreatedTickets);
                }

                // 6d-ii-d. Accumulate unrecognized .md files for the gate so it
                //          can detect the silent-failure mode where the agent
                //          produced files with bad filenames (e.g. missing
                //          `new-` prefix) and the orchestrator silently skipped
                //          them.
                if (updateResult.UnrecognizedFilesList.Count > 0)
                {
                    allUnrecognizedFiles.AddRange(updateResult.UnrecognizedFilesList);
                }

                if (updateResult.AppliedDependencyLinksList.Count > 0)
                {
                    allAppliedDependencyLinks.AddRange(updateResult.AppliedDependencyLinksList);
                }

                if (updateResult.FailedDependencyLinksList.Count > 0)
                {
                    allFailedDependencyLinks.AddRange(updateResult.FailedDependencyLinksList);
                }

                // 6d-iii. Resolve attempt count BEFORE the step row is persisted
                // so the COUNT predicate excludes the current attempt. The
                // canonical step name (slot/candidate/evaluator suffixes are
                // collapsed to the same identity at the IRunStore layer) is
                // used. Best effort — a DB hiccup defaults to 1 (current run
                // is at least attempt 1).
                int stepAttempt = await ResolveStepAttemptAsync(
                    cardId, state.Name, step.Name, cancellationToken);

                // 6d-iv. Save step result to DB.
                // ALWAYS persist a canonical step row keyed on step.Name (no
                // slot/candidate suffix, candidate_group_id NULL) so the cache
                // lookup at GetMostRecentCompleteForStepAsync (which matches
                // by exact step_name) finds it on subsequent runs. For
                // candidate-group steps this is in addition to the per-
                // candidate suffixed rows persisted by CandidateExecutor —
                // candidate-aware metrics views (v_provider_role_metrics,
                // v_candidate_outcomes, v_evaluator_reliability) filter on
                // `candidate_group_id IS NOT NULL` so the canonical row is
                // ignored there and per-(role, provider) attribution stays
                // pinned to concrete candidates.
                {
                    var stepCompletedAt = DateTimeOffset.UtcNow;

                    // The worker-rendered task file text (never what an agent may have left on disk); a cache hit
                    // reuses the cached step's own stored snapshot.
                    // A snapshot that holds a fenced untrusted section is not kept: step-history.md would carry it to later agents.
                    var snapshotHoldsUntrusted = stepView.Visible(runSections.Ordered)
                        .Any(s => s.Untrusted || workflowConfig.UntrustedSectionKeys().Contains(s.Key));
                    string? taskFileSnapshot = cacheHit
                        ? cacheResult!.Source!.Detail
                        : taskFileWritten is null || snapshotHoldsUntrusted ? null : TaskFileManager.ExtractBodyFromTaskFile(taskFileWritten);

                    var referenceContent = updateResult.ReferenceContent;
                    if (referenceContent is not null && referenceContent.Length > MaxReferenceContentLength)
                    {
                        logger.LogWarning("Truncating reference content from {Original} to {Max} chars for card {CardId}",
                            referenceContent.Length, MaxReferenceContentLength, cardId);
                        referenceContent = referenceContent[..MaxReferenceContentLength] + "\n...[truncated]";
                    }

                    var stepRecord = new StepResultRecord(
                        RunId: runId,
                        CardId: cardId,
                        StateName: state.Name,
                        StepName: step.Name,
                        StepIndex: stepIndex,
                        Role: step.Role,
                        Model: stepActualModel,
                        Outcome: lastResult.Outcome,
                        Summary: lastResult.Detail,
                        Detail: taskFileSnapshot,
                        ReferenceContent: referenceContent,
                        ConversationLog: lastResult.ConversationLog,
                        Questions: lastResult.Questions,
                        RequestedSteps: lastResult.RequestedSteps,
                        StartedAtUtc: stepStartedAt,
                        CompletedAtUtc: stepCompletedAt,
                        SessionExecMs: stepSessionExecMs,
                        Provider: stepActualProvider,
                        CostUsd: lastResult.Usage?.CostUsd,
                        InputTokens: lastResult.Usage?.InputTokens,
                        OutputTokens: lastResult.Usage?.OutputTokens,
                        CacheReadTokens: lastResult.Usage?.CacheReadTokens,
                        CacheCreationTokens: lastResult.Usage?.CacheCreationTokens,
                        FastPathHit: stepFastPathHit,
                        StructurerFallbackUsed: lastResult.StructurerFallbackUsed,
                        // Rerun redesign cache columns. input_hash is captured
                        // whenever the cache gate ran (hit OR miss) so future
                        // runs can match against this row. section_output_hash
                        // is set on Section-using steps and on cache hits;
                        // legacy steps that don't manage sections leave it null.
                        InputHash: sectionWriteFailed ? null : cacheResult?.CurrentInputHash,
                        SectionOutputHash: sectionOutputHash,
                        ExecutionKind: cacheHit ? "cache_hit" : "full_run",
                        SourceRunId: cacheHit ? cacheResult!.Source!.RunId : null,
                        SourceStepResultId: cacheHit ? cacheResult!.Source!.Id : null,
                        OutputSummary: cacheHit
                            ? cacheResult!.Source!.OutputSummary
                            : BuildOutputSummary(lastResult),
                        SectionUpdateJson: lastResult.SectionUpdateJson,
                        Untrusted: step.Untrusted);
                    await SafeDbCallAsync(() => runStore.SaveStepResultAsync(stepRecord, cancellationToken));
                }
                await SafeDbCallAsync(() => runStore.UpdateRunProgressAsync(runId, stepIndex + 1, cancellationToken));

                // 6e. Step history entry.
                // Cache hits post a cache_hit event so the operator can see
                // every cache decision in the history. Full-run steps post
                // step events.
                var stepPrefix = BuildCommentPrefix(state, workflowConfig, agentIdentity, step.Role, stepActualProvider, stepActualModel);

                if (cacheHit)
                {
                    var src = cacheResult!.Source!;
                    var cacheBody =
                        $"{stepPrefix}\n\n" +
                        $"**Step: {step.Name}** — cache hit\n\n" +
                        $"Skipped: inputs unchanged since run `{src.RunId}` (completed " +
                        $"{src.CompletedAtUtc.UtcDateTime:yyyy-MM-dd HH:mm} UTC). Prior result reused.";
                    await PostEventAsync(new CardEvent(cardId, CardEventKind.CacheHit, cacheBody,
                        State: state.Name, Step: step.Name, RunId: runId,
                        Outcome: AgentOutcome.COMPLETE.ToString(), Attempt: stepAttempt,
                        Data: new Dictionary<string, string> { ["source_run"] = src.RunId }),
                        cancellationToken);
                }
                else
                {
                    var stepBody = $"{stepPrefix}\n\n**Step: {step.Name}**\n\n{FormatComment(lastResult, includeConversationLog: runStore is NullRunStore)}";
                    if (updateResult.HasUpdates)
                        stepBody += FormatUpdateSummary(updateResult);
                    await PostEventAsync(new CardEvent(cardId, CardEventKind.Step, stepBody,
                        State: state.Name, Step: step.Name, RunId: runId,
                        Outcome: lastResult.Outcome.ToString(), Attempt: stepAttempt),
                        cancellationToken);
                }

                // 6e-ii. Refresh comments file so the next step sees this step's output
                comments = await boardClient.GetCardCommentsAsync(cardId, cancellationToken);
                var historyEvents = await _events.ListAsync(cardId, cancellationToken);
                if (comments.Count + (untrustedRunState ? 0 : historyEvents.Count) > 0)
                {
                    await taskFileManager.WriteCommentsFileAsync(
                        worktreePath, targetCard.Id, targetCard.Title, comments, untrustedRunState ? [] : historyEvents, cancellationToken);
                    commentsFilePath ??= TaskFileManager.GetCommentsFilePath(
                        worktreePath, targetCard.Id, targetCard.Title);
                }

                logger.LogInformation("Step '{StepName}' for card {CardId}: outcome={Outcome}",
                    step.Name, cardId, lastResult.Outcome);

                // 6f. If step did not complete, halt the chain and transition
                if (lastResult.Outcome != AgentOutcome.COMPLETE)
                {
                    if (lastResult.Outcome == AgentOutcome.NEEDS_INFO)
                        await RecordQuestionsAsync(cardId, state, step.Name, lastResult, worktreePath, trustedQuestions, cancellationToken);

                    var outcomeKey = lastResult.Outcome.ToString();
                    if (state.Transitions.TryGetValue(outcomeKey, out var stepOutcomeTarget))
                    {
                        await TransitionExecutor.ExecuteAsync(
                            cardId, stepOutcomeTarget, boardClient, logger, cancellationToken, templateContext, crossReferenceResolver, workflowConfig, _events);
                        logger.LogInformation("Step '{StepName}' returned {Outcome}, executed transition for card {CardId}",
                            step.Name, outcomeKey, cardId);
                    }

                    // Handle git for non-complete (still need to commit if applicable)
                    await HandleGitBehaviorAsync(
                        gitBehavior, worktreePath, branchName, targetCard, state, lastResult, cancellationToken);

                    if (gitBehavior == "discard")
                        await CleanupWorktreeAsync(workspacePath, branchName, deleteBranch: !isExistingBranch, cancellationToken);

                    await SafeDbCallAsync(() => runStore.CompleteRunAsync(runId, lastResult.Outcome, lastResult.Detail, null, cancellationToken));
                    return new AgentRunResult(lastResult.Outcome, lastResult.Detail, lastResult.Questions);
                }
            }

            // All steps complete
            // Add captured estimate to template context for transition actions (e.g., setField)
            if (capturedEstimate.HasValue)
            {
                templateContext["estimation"] = capturedEstimate.Value.ToString("G", CultureInfo.InvariantCulture);
            }
            else if (workflowConfig.Estimation is not null)
            {
                logger.LogWarning(
                    "Estimation is configured but no step returned a structured estimate for card {CardId}. " +
                    "The estimator agent may have described the estimate in the detail text without setting " +
                    "the 'estimate' field in its JSON output.",
                    cardId);
            }

            // 7. Run gate check if configured.
            // Diff base: state_entry_canonical_sha — the merge-base between the
            // card branch and mainline (rerun redesign Problem 3 + Approach D).
            // It already accounts for cumulative work across re-runs (carried
            // forward) and for mainline merges into the branch (advanced to the
            // merged mainline SHA above). Falls back to runStartCanonicalSha
            // only if resolution failed entirely (DB unavailable, etc.).
            var gateDiffBase = stateEntrySha ?? runStartCanonicalSha;
            var gateCheckResult = await RunGateCheckAsync(
                session, state, lastResult!, worktreePath, targetCard, runSections, RewriteTaskFileAsync, cardId, runId,
                gateDiffBase, allCreatedTickets, allUnrecognizedFiles,
                allAppliedDependencyLinks, allFailedDependencyLinks, cancellationToken);

            if (gateCheckResult.BlockingResult is not null)
            {
                // Gate blocked progression — handle git and return
                await HandleGitBehaviorAsync(
                    gitBehavior, worktreePath, branchName, targetCard, state, lastResult!, cancellationToken);

                if (gitBehavior == "discard")
                    await CleanupWorktreeAsync(workspacePath, branchName, deleteBranch: !isExistingBranch, cancellationToken);

                return gateCheckResult.BlockingResult;
            }

            // 7a. Execute optional steps if gate requested them
            if (gateCheckResult.RequestedSteps is { Count: > 0 } && state.OptionalSteps is { Count: > 0 })
            {
                var optionalResult = await ExecuteOptionalStepsAsync(
                    session, gateCheckResult.RequestedSteps, state, worktreePath, targetCard, cardId,
                    runId, commentsFilePath, runSections, RewriteTaskFileAsync, cancellationToken);

                if (optionalResult is not null)
                {
                    // An optional step halted progression
                    await HandleGitBehaviorAsync(
                        gitBehavior, worktreePath, branchName, targetCard, state,
                        new AgentResult(optionalResult.Outcome, optionalResult.ErrorDetail),
                        cancellationToken);

                    if (gitBehavior == "discard")
                        await CleanupWorktreeAsync(workspacePath, branchName, deleteBranch: !isExistingBranch, cancellationToken);

                    return optionalResult;
                }
            }

            } // end session try block
            finally
            {
                if (session is not null)
                {
                    await session.DisposeAsync();
                    logger.LogInformation(
                        "Session {SessionId} disposed for run {RunId} card {CardId}",
                        session.SessionId, runId, cardId);
                }

                // Dispose mount context after session (temp .git files must outlive the container)
                if (mountContext is not null)
                    await mountContext.DisposeAsync();
            }

            // 8. Handle git operations based on stage-specific behavior
            var gitNote = await HandleGitBehaviorAsync(
                gitBehavior, worktreePath, branchName, targetCard, state, lastResult!, cancellationToken);

            // 9. Post-process: upsert run-level comment (only when git note is present), move card to next state
            if (!string.IsNullOrEmpty(gitNote))
            {
                var runComment = $"{commentPrefix}\n\n---\n{gitNote}";
                await PostRunCommentAsync(cardId, state, runId, "git_note", runComment, cancellationToken);
            }

            await SafeDbCallAsync(() => runStore.CompleteRunAsync(runId, lastResult!.Outcome, null, null, cancellationToken));

            var completeKey = reworkRequested && lastResult!.Outcome == AgentOutcome.COMPLETE
                ? TransitionKeys.Rework
                : lastResult!.Outcome.ToString();
            if (state.Transitions.TryGetValue(completeKey, out var completeTarget))
            {
                await TransitionExecutor.ExecuteAsync(
                    cardId, completeTarget, boardClient, logger, cancellationToken, templateContext, crossReferenceResolver, workflowConfig, _events);
                logger.LogInformation("Executed {Outcome} transition for card {CardId}", completeKey, cardId);
            }

            // 10. Cleanup worktree for discard stages
            if (gitBehavior == "discard")
            {
                await CleanupWorktreeAsync(workspacePath, branchName, deleteBranch: !isExistingBranch, cancellationToken);
            }

            logger.LogInformation("Agent run complete for card {CardId}: outcome={Outcome}, detail={Detail}",
                cardId, lastResult.Outcome, lastResult.Detail ?? "(none)");
            return new AgentRunResult(lastResult.Outcome, lastResult.Detail, lastResult.Questions);
        }
        catch (RateLimitException rateLimitEx)
        {
            logger.LogWarning(rateLimitEx,
                "Rate limit hit during agent run for card {CardId} — releasing the claim; the card stays in {TriggerColumn} and retries in place",
                cardId, targetCard.ColumnId);

            // Increment rate_limit_events counter on agent_run. Best-effort: a DB
            // hiccup logs a warning but doesn't break the rate-limit recovery path.
            await SafeDbCallAsync(() =>
                runStore.IncrementRateLimitEventsAsync(runId, cancellationToken));

            // Cleanup worktree for discard stages only (best effort)
            if (gitBehavior == "discard")
            {
                try
                {
                    await CleanupWorktreeAsync(workspacePath, branchName, deleteBranch: !isExistingBranch, cancellationToken);
                }
                catch (Exception cleanupEx)
                {
                    logger.LogWarning(cleanupEx,
                        "Failed to cleanup worktree after rate limit for card {CardId}", cardId);
                }
            }

            // The card never left its column; post an informational notice (best effort)
            try
            {
                var rateLimitPrefix = BuildCommentPrefix(state, workflowConfig, agentIdentity);
                var signal = rateLimitEx.Signal;
                var rateLimitComment = signal is null
                    ? $"{rateLimitPrefix}\n\n" +
                      $"**Rate limited**: the card stays in **{targetCard.ColumnId}** and is tried again in a few minutes.\n\n" +
                      "This is not a problem with the ticket: the provider asked for a pause."
                    : $"{rateLimitPrefix}\n\n" +
                      $"**{TaskBoard.Board.Quota.QuotaFamily.Display(signal.Family)} usage limit reached** " +
                      // No clock time here: the worker's time zone is not the owner's. The card's status line shows it in theirs.
                      (signal.ResetsAt is not null
                          ? "(the card's status shows when it resets). "
                          : "(the reset time is not known; it is tried again later). ") +
                      $"The card stays in **{targetCard.ColumnId}** and waits. Other cards keep running.\n\n" +
                      "This is not a problem with the ticket: the agent's usage limit was reached.";
                // kind:rate_limit_notice: status notice; one per card, moved to the bottom each time. The one event line the
                // CLI printed is kept (redacted, cut) so the first real occurrence can become a test fixture.
                await PostEventAsync(new CardEvent(cardId, CardEventKind.RateLimitNotice, rateLimitComment,
                    ReplaceKey: CardEventKind.RateLimitNotice,
                    Data: RateLimitNoticeData(signal)), cancellationToken);
            }
            catch (Exception restoreEx)
            {
                logger.LogWarning(restoreEx,
                    "Failed to post the rate-limit notice for card {CardId}", cardId);
            }

            await SafeDbCallAsync(() => runStore.CompleteRunAsync(runId, AgentOutcome.ERROR, rateLimitEx.Message, FailureReason.RATE_LIMIT, cancellationToken));

            // Rethrow so PollingRunner can back off, or Program.cs can handle cleanly
            throw;
        }
        catch (ResourceBusyException busy)
        {
            // P4-4 (H2): a full Claude/Codex cap or a busy GPU is not a broken environment. The card stays, the claim is released
            // by the caller, the poller defers THIS card and carries on. No error log, no worktree removal (the next try reuses
            // it). The run row is closed INFRASTRUCTURE like the other environment exceptions: RATE_LIMIT would inflate
            // is_rate_limited and look like quota.
            logger.LogInformation(
                "Card {CardId} could not start: {Message} It stays in {TriggerColumn} and is tried again later.",
                cardId, busy.Message, targetCard.ColumnId);
            await SafeDbCallAsync(() => runStore.CompleteRunAsync(
                runId, AgentOutcome.ERROR, busy.Message, FailureReason.INFRASTRUCTURE, cancellationToken));
            throw;
        }
        catch (AgentEnvironmentUnavailableException tokenEx)
        {
            // Handled like a rate limit: the card never leaves its column, the claim is released
            // by the caller, and the poller backs off. It never sends the card to Error.
            // (The Claude token file or the egress proxy/network is unusable; the message names the fix.)
            logger.LogError(tokenEx,
                "The agent environment is unusable for card {CardId} — releasing the claim; the card stays in {TriggerColumn}. {Message}",
                cardId, targetCard.ColumnId, tokenEx.Message);

            if (gitBehavior == "discard")
            {
                try
                {
                    await CleanupWorktreeAsync(workspacePath, branchName, deleteBranch: !isExistingBranch, cancellationToken);
                }
                catch (Exception cleanupEx)
                {
                    logger.LogWarning(cleanupEx,
                        "Failed to cleanup worktree after a token file failure for card {CardId}", cardId);
                }
            }

            await SafeDbCallAsync(() => runStore.CompleteRunAsync(
                runId, AgentOutcome.ERROR, tokenEx.Message, FailureReason.INFRASTRUCTURE, cancellationToken));
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Agent run failed for card {CardId}", cardId);

            if (ex is SecretLeakException)
            {
                // The Claude token was found in the worktree: no partial commit, no cleanup. The worktree
                // stays so the owner can inspect it (the file is on the owner's own disk). An untrusted run's fresh worktree too.
                if (_untrustedRun.Value is { } leaked)
                    leaked.Keep = true;
                logger.LogWarning(
                    "Keeping the worktree of card {CardId} for inspection at {WorktreePath}; nothing was committed",
                    cardId, Path.GetFullPath(_untrustedRun.Value?.WorktreePath ?? gitWorkspaceManager.ResolveWorktreePath(workspacePath, branchName)));
            }
            // For commit-capable stages, try to record error in worktree
            else if (gitBehavior is "commit_and_push" or "commit_only")
            {
                try
                {
                    var worktreePath = gitWorkspaceManager.ResolveWorktreePath(workspacePath, branchName);
                    var taskFilePath = TaskFileManager.GetTaskFilePath(worktreePath, cardId, targetCard.Title);
                    if (File.Exists(taskFilePath))
                    {
                        var existing = await File.ReadAllTextAsync(taskFilePath, cancellationToken);
                        await File.WriteAllTextAsync(taskFilePath,
                            existing + $"\n\n## Error\n\n{ex.Message}", cancellationToken);
                    }

                    await gitWorkspaceManager.CommitAsync(worktreePath,
                        $"Agent: error processing {cardId}", cancellationToken);
                }
                catch
                {
                    // Best effort error recording
                }
            }
            else
            {
                var preserveWorktree = !string.IsNullOrEmpty(
                    Environment.GetEnvironmentVariable("AIBOARD_PRESERVE_WORKTREE"));

                if (preserveWorktree)
                {
                    var worktreePath = gitWorkspaceManager.ResolveWorktreePath(workspacePath, branchName);
                    logger.LogWarning(
                        "AIBOARD_PRESERVE_WORKTREE is set — keeping worktree for inspection at: {WorktreePath}",
                        Path.GetFullPath(worktreePath));
                }
                else
                {
                    // Discard stage: clean up the worktree
                    await CleanupWorktreeAsync(workspacePath, branchName, deleteBranch: !isExistingBranch, cancellationToken);
                }
            }

            // Best effort: post error comment and move card to error state
            try
            {
                var errorResult = new AgentResult(AgentOutcome.ERROR, ex.Message);
                var errorPrefix = BuildCommentPrefix(state, workflowConfig, agentIdentity);
                var comment = $"{errorPrefix}\n\n{FormatComment(errorResult)}";
                await PostRunCommentAsync(cardId, state, runId, "error", comment, cancellationToken);

                if (state.Transitions.TryGetValue(TransitionKeys.Error, out var errorTarget))
                {
                    await TransitionExecutor.ExecuteAsync(
                        cardId, errorTarget, boardClient, logger, cancellationToken, crossRefResolver: crossReferenceResolver, workflowConfig: workflowConfig, cardEvents: _events);
                }
            }
            catch (Exception postEx)
            {
                logger.LogWarning(postEx, "Failed to post error feedback to board for card {CardId}", cardId);
            }

            await SafeDbCallAsync(() => runStore.CompleteRunAsync(runId, AgentOutcome.ERROR, ex.Message, ClassifyFailure(ex), cancellationToken));
            return new AgentRunResult(AgentOutcome.ERROR, ex.Message);
        }
        finally
        {
            // An untrusted run's fresh worktree goes on every path (removal is idempotent).
            // Never cancelled: a leftover is the leak this guards against.
            if (_untrustedRun.Value is { } untrustedRun)
                await RemoveUntrustedWorktreeAsync(untrustedRun, CancellationToken.None);
        }
        } // using logger scope
    }

    /// <summary>
    /// Maps an exception type to a <see cref="FailureReason"/> for persistence.
    /// <see cref="RateLimitException"/> is handled separately (before this classifier
    /// is reached) because it also needs to restore the card.
    /// </summary>
    internal static FailureReason ClassifyFailure(Exception ex) => ex switch
    {
        TimeoutException => FailureReason.TIMEOUT,
        CliInfrastructureException => FailureReason.INFRASTRUCTURE,
        _ => FailureReason.AGENT_ERROR,
    };

    /// <summary>
    /// Stores NEEDS_INFO questions as structured owner questions (DB board). Answering them sends the
    /// card back to this state's trigger column. Best effort: the board comment is the fallback.
    /// </summary>
    private async Task RecordQuestionsAsync(string cardId, WorkflowState state, string stepName, AgentResult result,
        string worktreePath, bool trusted, CancellationToken cancellationToken)
    {
        if (questionRecorder is null || !long.TryParse(cardId, out var id)) return;
        try
        {
            var stateKey = workflowConfig.States.FirstOrDefault(kv => ReferenceEquals(kv.Value, state)).Key ?? state.Name;
            await questionRecorder.RecordAsync(id, $"{state.Name}: {stepName.Replace('_', ' ')}",
                workflowConfig.GetEffectiveColumn(stateKey), attemptId: null, result.Questions, worktreePath,
                cancellationToken, trustedOptions: trusted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not record owner questions for card {CardId}", cardId);
        }
    }

    /// <summary>The owner decision when code review keeps finding problems. Options are orchestrator-authored.</summary>
    private static AgentQuestion ReviewCapQuestion(string summary, WorkflowState state) => new(
        "Accept the work as it is, or send it back to code review?",
        Header: "Code review",
        Context: summary,
        Options:
        [
            new QuestionOption("Accept as it is",
                "Stop the review loop and move to your final approval.",
                Pros: ["No more agent time on this task", "You still approve before merge"],
                Cons: ["The listed problems stay unless you fix them later"],
                Ramifications: "The card moves to final approval. You can open new cards for the remaining problems.",
                MoveTo: state.Transitions.GetValueOrDefault(TransitionKeys.Complete)?.Column),
            new QuestionOption("Send back to code review",
                "Run review again, guided by your answer below.",
                Pros: ["The problems may get fixed"],
                Cons: ["Another round of agent time", "Review may still disagree"],
                Ramifications: "Type what the reviewer should focus on or ignore; it reads your answer first."),
        ]);

    /// <summary>Code-review rounds that may add fix steps before the owner is asked instead.</summary>
    internal const int MaxReworkRounds = 3;

    /// <summary>
    /// Reads the reviewer's <c>.aiboard/fixes.json</c> and appends the problems as fix steps.
    /// Returns Rework=true when steps were added; an Error for a missing/invalid file; or an
    /// OwnerQuestion when review keeps finding problems after <see cref="MaxReworkRounds"/> rounds.
    /// </summary>
    private async Task<(bool Rework, string? Error, string? OwnerQuestion)> AppendFixStepsAsync(
        string worktreePath, string cardId, CancellationToken cancellationToken)
    {
        if (stepStore is null) return (false, "Fix steps need the DB board (BoardProvider=db with a database).", null);
        if (!long.TryParse(cardId, out var id)) return (false, $"Card id '{cardId}' is not numeric.", null);
        var (fixes, error) = Steps.StepFiles.ReadFixes(worktreePath);
        if (fixes is null) return (false, error, null);
        if (fixes.Count == 0) return (false, null, null);

        var done = await stepStore.GetReworkRoundAsync(id, cancellationToken);
        var titles = string.Join("; ", fixes.Select(f => f.Title));
        if (done >= MaxReworkRounds)
            return (false, null,
                $"Code review still found {fixes.Count} problem(s) after {done} rounds of fixes: {titles}. " +
                "Accept the work as it is, or send it back to code review with guidance?");

        var (round, labels) = await stepStore.AppendFixRoundAsync(id, fixes, cancellationToken);
        logger.LogInformation("Code review round {Round} added fix steps {Labels} to card {CardId}", round, string.Join(", ", labels), cardId);
        try
        {
            var lines = string.Join("\n", labels.Zip(fixes, (l, f) => $"- {l}: {f.Title}"));
            await PostEventAsync(new CardEvent(cardId, CardEventKind.StepLoop,
                $"Code review round {round} found {fixes.Count} problem(s). Added fix steps:\n{lines}",
                Step: "rework"), cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not post the rework comment on card {CardId}", cardId);
        }
        return (true, null, null);
    }

    /// <summary>Reads the agent's contract and stores it as proposed steps. Returns an error message, or null on success.</summary>
    private async Task<string?> ProposeContractAsync(string worktreePath, string cardId, CancellationToken cancellationToken)
    {
        if (stepStore is null) return "Contract steps need the DB board (BoardProvider=db with a database).";
        if (!long.TryParse(cardId, out var id)) return $"Card id '{cardId}' is not numeric.";
        var (specs, error) = Steps.StepFiles.ReadContract(worktreePath);
        if (specs is null) return error;
        await stepStore.ProposeContractAsync(id, specs, cancellationToken);
        logger.LogInformation("Proposed a {Count}-step contract for card {CardId}", specs.Count, cardId);
        return null;
    }

    private async Task<(string BranchName, bool IsExisting)> ResolveBranchNameAsync(
        string repoPath, string cardId, string title, CancellationToken cancellationToken)
    {
        // Check for existing branch with this card's prefix
        var existingBranch = await gitWorkspaceManager.FindBranchByPrefixAsync(
            repoPath, cardId, cancellationToken);

        if (existingBranch is not null)
        {
            logger.LogInformation("Reusing existing branch {Branch} for card {CardId}", existingBranch, cardId);
            return (existingBranch, true);
        }

        // Create new branch name with slug
        var slug = SlugHelper.Sanitize(title);
        var branchName = string.IsNullOrEmpty(slug)
            ? $"aiboard/{cardId}"
            : $"aiboard/{cardId}-{slug}";

        logger.LogInformation("Using new branch name {Branch} for card {CardId}", branchName, cardId);
        return (branchName, false);
    }

    /// <summary>
    /// Handles git operations based on the stage's gitBehavior config.
    /// Returns an optional note to include in the agent comment.
    /// </summary>
    /// <remarks>
    /// This method runs on the orchestrator host AFTER the agent (and any Docker container)
    /// has exited. All git write operations (commit, push) are intentionally orchestrator-side —
    /// agents must not run git write commands during execution. For Docker execution, the base
    /// .git directory is mounted read-only, physically enforcing this constraint.
    /// </remarks>
    private async Task<string?> HandleGitBehaviorAsync(
        string gitBehavior,
        string worktreePath,
        string branchName,
        BoardCard card,
        WorkflowState state,
        AgentResult agentResult,
        CancellationToken cancellationToken)
    {
        switch (gitBehavior)
        {
            case "commit_and_push":
            {
                var commitMsg = await ReadCommitMessageAsync(worktreePath, card, state, cancellationToken);
                await gitWorkspaceManager.CommitAsync(worktreePath, commitMsg, cancellationToken);

                if (agentResult.Outcome == AgentOutcome.COMPLETE)
                {
                    try
                    {
                        await gitWorkspaceManager.PushAsync(worktreePath, branchName, cancellationToken);
                        return $"Branch `{branchName}` pushed to origin.";
                    }
                    catch (GitOperationException ex)
                    {
                        logger.LogWarning(ex, "Failed to push branch {Branch} — no remote configured?", branchName);
                        return $"Branch `{branchName}` committed locally (push failed).";
                    }
                }

                return $"Changes committed to branch `{branchName}`.";
            }

            case "commit_only":
            {
                var commitMsg = await ReadCommitMessageAsync(worktreePath, card, state, cancellationToken);
                await gitWorkspaceManager.CommitAsync(worktreePath, commitMsg, cancellationToken);
                return $"Changes committed to branch `{branchName}`.";
            }

            case "discard":
            default:
            {
                // An isolated workspace has no repository to ask: it is deleted whole at the end of the run.
                if (_untrustedRun.Value is not null) return null;
                if (await gitWorkspaceManager.HasUncommittedChangesAsync(worktreePath, cancellationToken))
                {
                    logger.LogWarning(
                        "Discarding unexpected code changes in {State} stage for card {CardId}",
                        state.Name, card.Id);
                    return "Note: agent made unexpected code changes which were discarded.";
                }

                return null;
            }
        }
    }

    private static async Task<string> ReadCommitMessageAsync(
        string worktreePath, BoardCard card, WorkflowState state, CancellationToken cancellationToken)
    {
        var commitFilePath = Path.Combine(worktreePath, CommitFilePath);
        if (File.Exists(commitFilePath))
        {
            var msg = (await File.ReadAllTextAsync(commitFilePath, cancellationToken)).Trim();
            SecretTripwire.ThrowIfDecodedLeak(msg, CommitFilePath);
            if (!string.IsNullOrWhiteSpace(msg))
                return msg;
        }

        // Fallback: auto-generated message
        return $"Agent: {state.Name} complete for {card.Title}";
    }

    /// <summary>
    /// Removes a discard stage's worktree. The branch is deleted only when this run created it:
    /// an existing card branch holds earlier work (implementation, accepted step commits) that a
    /// read-only stage such as test or code review must not destroy.
    /// </summary>
    private async Task CleanupWorktreeAsync(
        string repoPath, string branchName, bool deleteBranch, CancellationToken cancellationToken)
    {
        // An untrusted run has no branch worktree: remove its fresh one (R1).
        if (_untrustedRun.Value is { } untrusted)
        {
            await RemoveUntrustedWorktreeAsync(untrusted, cancellationToken);
            return;
        }

        try
        {
            await gitWorkspaceManager.RemoveWorktreeAsync(
                repoPath, branchName, deleteBranch, cancellationToken);
            logger.LogInformation("Cleaned up worktree for branch {Branch}", branchName);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to clean up worktree for branch {Branch}", branchName);
        }
    }

    /// <summary>
    /// Removes the fresh worktree of an untrusted run (idempotent). A failed removal is a <c>run</c> warning on the card:
    /// the path is never reused, so a leftover can't reach a later agent either way.
    /// </summary>
    private async Task RemoveUntrustedWorktreeAsync(UntrustedRun run, CancellationToken cancellationToken)
    {
        if (run.Removed || run.Keep) return;
        // Cleanup is never cancelled: a leftover is the leak this guards against.
        _ = cancellationToken;
        bool gone;
        try
        {
            gone = gitWorkspaceManager.RemoveIsolatedWorkspace(run.WorktreePath);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to remove the untrusted worktree {Path}", run.WorktreePath);
            gone = false;
        }
        if (gone)
        {
            run.Removed = true;
            return;
        }
        if (run.Warned) return;
        run.Warned = true;

        try
        {
            await PostEventAsync(new CardEvent(run.CardId, CardEventKind.Run,
                $"The temporary workspace of an untrusted step could not be removed: `{run.WorktreePath}`. Delete it by hand; it is never reused.",
                Outcome: "warning"), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not post the untrusted-worktree warning");
        }
    }

    // ── Template context ──────────────────────────────────────────────

    /// <summary>
    /// Builds the template variable context for transition action resolution.
    /// Currently resolves: {{agent}} → authenticated board user (with optional config override).
    /// </summary>
    private async Task<Dictionary<string, string>> BuildTemplateContextAsync(CancellationToken ct)
    {
        var context = new Dictionary<string, string>();
        try
        {
            var agentUsername = await boardClient.GetCurrentUserAsync(ct);
            if (!string.IsNullOrEmpty(agentUsername))
                context["agent"] = agentUsername;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not resolve {{agent}} template variable — assign actions using {{agent}} will not be resolved");
        }
        return context;
    }

    // ── Gate check logic ─────────────────────────────────────────────

    /// <summary>
    /// Returned by RunGateCheckAsync. BlockingResult is non-null when the gate blocked
    /// progression; RequestedSteps carries optional steps requested when the gate passed.
    /// </summary>
    private sealed record GateCheckResult(
        AgentRunResult? BlockingResult,
        IReadOnlyList<string>? RequestedSteps);

    /// <summary>
    /// Runs an optional gate check after all agent steps complete successfully.
    /// Returns a GateCheckResult with null BlockingResult if the gate passes (or no gate configured).
    /// Returns a GateCheckResult with non-null BlockingResult if the gate blocks progression.
    /// </summary>
    private async Task<GateCheckResult> RunGateCheckAsync(
        IAgentExecutorSession? session,
        WorkflowState state,
        AgentResult lastStepResult,
        string worktreePath,
        BoardCard targetCard,
        RunSections runSections,
        Func<IReadOnlyList<CardSection>, Task<string>> rewriteTaskFile,
        string cardId,
        string runId,
        string? runStartCanonicalSha,
        IReadOnlyList<CreatedTicketInfo> createdTickets,
        IReadOnlyList<UnrecognizedUpdateFile> unrecognizedFiles,
        IReadOnlyList<DependencyLinkInfo> appliedDependencyLinks,
        IReadOnlyList<DependencyLinkFailure> failedDependencyLinks,
        CancellationToken cancellationToken)
    {
        if (state.GateCheck is null)
            return new GateCheckResult(null, null);

        var gateCheck = state.GateCheck;

        // Resolve gate role
        var gateRoleFound = workflowConfig.Roles.TryGetValue(gateCheck.Role, out var gateRole);
        if (gateRoleFound) gateRole = QuotaRunPlan.Current.Effective(gateCheck.Role, gateRole!);
        if (!gateRoleFound)
        {
            logger.LogError("Gate check role '{Role}' not found in workflow config — skipping gate", gateCheck.Role);
            return new GateCheckResult(null, null);
        }

        // The gate (and any optional step it requests) sees the full card: every section except this state's
        // optional-step sections, which a re-run gate must not see differently from the first one.
        // The on-disk task file is the full view; only the inline {TaskBody} (below) and the cache inputs use the gate view.
        // Untrusted sections (R1) are in neither view: a gate never sees outside content.
        var untrustedKeys = SectionReads.UntrustedKeys(workflowConfig, runSections.Ordered);
        var gateSections = SectionReads.GateView(state, untrustedKeys).Visible(runSections.Ordered);
        var gateTaskFile = await rewriteTaskFile(SectionReads.TrustedView(untrustedKeys).Visible(runSections.Ordered));

        // Capture diff based on git behavior
        var gitBehavior = state.GitBehavior ?? "discard";
        string changes;

        if (gitBehavior is "commit_and_push" or "commit_only")
        {
            // Diff against the canonical SHA captured at run start. Without
            // this base, a candidate-group step's `git reset --hard` promotion
            // resets the canonical working tree to match HEAD, so a subsequent
            // `git diff HEAD` returns empty even though real committed work is
            // present. The captured SHA predates any in-run promotion and so
            // surfaces the cumulative work for this run. Falls back to HEAD
            // (uncommitted-only) when the SHA capture failed.
            //
            // Problem 4 (rerun redesign): when the diff exceeds the configured
            // threshold, switch to a structured summary packet instead of
            // returning a "...truncated..." marker. The packet includes a
            // per-file table, top-K files inline, and an omitted list — enough
            // for the gate to judge intent without seeing every byte.
            //
            // Threshold precedence (rerun redesign): workflow-level
            // rerun.diff.summaryThresholdBytes (when set) takes priority over
            // the per-gate gateCheck.MaxDiffChars. The rerun config is the
            // intended single source of truth; gateCheck.MaxDiffChars stays as
            // the legacy fallback so existing workflow.json files keep working.
            var diffThresholdBytes =
                workflowConfig.Rerun?.Diff?.SummaryThresholdBytes
                ?? gateCheck.MaxDiffChars;
            var packet = await gitWorkspaceManager.GetDiffPacketAsync(
                worktreePath,
                thresholdBytes: diffThresholdBytes,
                cancellationToken,
                baseRef: runStartCanonicalSha);
            changes = packet.Content;
            if (packet.Mode == DiffMode.Summary)
            {
                logger.LogInformation(
                    "Gate diff in summary mode for card {CardId} state {State}: raw={RawBytes:N0}B, threshold={Threshold:N0}B, files={Files}, inline={Inline}",
                    cardId, state.Name, packet.RawByteSize, diffThresholdBytes,
                    packet.FilesChanged, packet.FilesIncludedInline);
            }
        }
        else
        {
            // For discard stages, the agent output is the task file content: the brief and every section. The
            // gate view leaves out this state's optional-step sections, so a re-run gate sees the same text.
            changes = gateTaskFile;
        }

        // Skip gate check if no changes AND no tickets created AND no
        // unrecognized files (the third case is the silent-failure shape we
        // explicitly want to surface — running the gate so it can ERROR on it).
        // For decomposition / generation states the per-step new-*.md files
        // have already been deleted by UpdateFileProcessor by the time we get
        // here, so the only artifact of work done is the createdTickets list
        // and the unrecognizedFiles list.
        if (string.IsNullOrWhiteSpace(changes)
            && createdTickets.Count == 0
            && unrecognizedFiles.Count == 0
            && appliedDependencyLinks.Count == 0
            && failedDependencyLinks.Count == 0)
        {
            logger.LogWarning("Gate check skipped: no changes detected for card {CardId}", cardId);
            return new GateCheckResult(null, null);
        }

        // Build a {CreatedTickets} block for the gate prompt. Format chosen so
        // it reads naturally inside a markdown prompt section.
        string createdTicketsBlock;
        if (createdTickets.Count == 0)
        {
            createdTicketsBlock = "_(no tickets created during this run)_";
        }
        else
        {
            var sb = new StringBuilder();
            foreach (var t in createdTickets)
            {
                sb.Append("- #").Append(t.NewCardId).Append(' ').Append(t.Title);
                if (!string.IsNullOrEmpty(t.Slug))
                {
                    sb.Append(" (slug: `").Append(t.Slug).Append("`)");
                }
                if (t.Estimate.HasValue)
                {
                    sb.Append(" — est ").Append(t.Estimate.Value.ToString("0.##", CultureInfo.InvariantCulture));
                }
                sb.AppendLine();
            }
            createdTicketsBlock = sb.ToString().TrimEnd();
        }

        // Build a {UnrecognizedFiles} block. Empty case is the cheery "all
        // good" message; non-empty is a flagged failure with rename hints.
        string unrecognizedFilesBlock;
        if (unrecognizedFiles.Count == 0)
        {
            unrecognizedFilesBlock = "_(all `.md` files in `.aiboard/updates/` were recognized — none rejected)_";
        }
        else
        {
            var sb = new StringBuilder();
            sb.AppendLine("**FAILURE SIGNAL**: ").Append(unrecognizedFiles.Count)
                .AppendLine(" `.md` file(s) in `.aiboard/updates/` were not recognized by the orchestrator and were silently skipped:");
            foreach (var u in unrecognizedFiles)
            {
                sb.Append("- `").Append(u.FileName).Append('`');
                if (u.LikelyMissingNewPrefix)
                {
                    sb.Append(" — looks like the agent forgot the `new-` prefix; should have been `new-").Append(u.FileName).Append('`');
                }
                sb.AppendLine();
            }
            sb.AppendLine();
            sb.AppendLine("If the agent's self-report claims work that should have produced these files, this is a silent-failure mode. Return `outcome=ERROR` so the operator can re-run.");
            unrecognizedFilesBlock = sb.ToString().TrimEnd();
        }

        string dependencyUpdatesBlock;
        if (appliedDependencyLinks.Count == 0 && failedDependencyLinks.Count == 0)
        {
            dependencyUpdatesBlock = "_(no dependency relationship updates requested during this run)_";
        }
        else
        {
            var sb = new StringBuilder();
            foreach (var link in appliedDependencyLinks)
            {
                sb.Append("- ").Append(link.Operation)
                    .Append(": #").Append(link.BlockedCardId)
                    .Append(" blocked by #").Append(link.BlockerCardId)
                    .Append(" (`").Append(link.Source).AppendLine("`)");
            }
            if (failedDependencyLinks.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("**FAILURE SIGNAL**: requested dependency relationship update(s) failed:");
                foreach (var failure in failedDependencyLinks)
                {
                    sb.Append("- ").Append(failure.Operation)
                        .Append(": #").Append(failure.BlockedCardId)
                        .Append(" blocked by #").Append(failure.BlockerCardId)
                        .Append(" (`").Append(failure.Source).Append("`) — ")
                        .AppendLine(failure.Error);
                }
                sb.AppendLine();
                sb.AppendLine("Return `outcome=ERROR` unless the failed relationship is clearly invalid and intentionally ignored.");
            }
            dependencyUpdatesBlock = sb.ToString().TrimEnd();
        }

        // Build gate prompt
        string gatePromptTemplate;
        if (gateCheck.TaskPromptFile is not null)
        {
            var basePath = workflowConfig.ConfigDirectory ?? worktreePath;
            var path = Path.GetFullPath(Path.Combine(basePath, gateCheck.TaskPromptFile));
            if (!File.Exists(path))
            {
                logger.LogError("Gate check prompt file not found: {Path} — skipping gate", path);
                return new GateCheckResult(null, null);
            }
            gatePromptTemplate = await File.ReadAllTextAsync(path, cancellationToken);
        }
        else
        {
            gatePromptTemplate = gateCheck.TaskPrompt ?? "";
        }

        var agentReport = lastStepResult.Detail ?? "(no self-report provided)";
        // Build a step-history block from persisted step records for THIS run
        // (rerun redesign Problem 3, Finding 3): the gate sees each step's
        // outcome, role/provider, execution kind (full_run vs cache_hit), and
        // a short summary. Empty when no DB or no rows yet — the placeholder
        // resolves to a friendly "(none)" so prompt templates that reference
        // it don't break for fresh cards.
        var stepHistoryBlock = await BuildStepHistoryBlockAsync(cardId, runId, cancellationToken);
        var cacheStepHistoryBlock = await BuildStepHistoryBlockAsync(
            cardId, runId, cancellationToken, includeExecutionKind: false);
        // {TaskBody} is the brief plus the card's sections as they are now (the run's live set; the sections
        // the just-completed steps wrote are not on targetCard). This state's optional-step sections are left
        // out, so a re-run gate sees the same text as the first one.
        var gateTaskBody = CardDocument.Render(targetCard, gateSections);
        string BuildGatePrompt(string historyBlock)
        {
            var prompt = ResolvePromptPlaceholders(gatePromptTemplate, targetCard);
            prompt = prompt
                .Replace("{TaskBody}", gateTaskBody)
                .Replace("{Diff}", changes)
                .Replace("{AgentReport}", agentReport)
                .Replace("{CreatedTickets}", createdTicketsBlock)
                .Replace("{UnrecognizedFiles}", unrecognizedFilesBlock)
                .Replace("{DependencyUpdates}", dependencyUpdatesBlock)
                .Replace("{StepHistory}", historyBlock);

            // Append the step history at the end of the prompt when the template
            // didn't reference {StepHistory} explicitly — keeps backward-compat
            // with existing gate templates while still surfacing the records.
            if (!gatePromptTemplate.Contains("{StepHistory}", StringComparison.Ordinal)
                && !string.IsNullOrEmpty(historyBlock)
                && historyBlock != "(no prior step records)")
            {
                prompt += "\n\n## Step History (this run)\n\n" + historyBlock;
            }

            return prompt;
        }

        var gatePrompt = BuildGatePrompt(stepHistoryBlock);
        var gatePromptForCache = BuildGatePrompt(cacheStepHistoryBlock);

        string AppendOptionalStepCatalog(string prompt)
        {
            if (state.OptionalSteps is not { Count: > 0 })
                return prompt;

            var sb = new StringBuilder(prompt);
            sb.AppendLine("\n\n## Available Optional Review Steps\n");
            sb.AppendLine("The following specialist review steps are available. Request any that are clearly "
                + "warranted by the changes above. Only request steps whose trigger criteria match.\n");
            sb.AppendLine("| Step Name | Description | When to Request |");
            sb.AppendLine("|-----------|-------------|----------------|");

            foreach (var opt in state.OptionalSteps)
            {
                sb.AppendLine($"| `{opt.Name}` | {opt.Description} | {opt.Triggers} |");
            }

            sb.AppendLine("\nTo request optional steps, include a `requestedSteps` array in your output "
                + "with the step names. You may request steps alongside a COMPLETE verdict.");
            return sb.ToString();
        }

        gatePrompt = AppendOptionalStepCatalog(gatePrompt);
        gatePromptForCache = AppendOptionalStepCatalog(gatePromptForCache);

        // Resolve system prompt
        string gateSystemPromptPath;
        try
        {
            gateSystemPromptPath = await ResolveSystemPromptFileAsync(
                gateRole, gateCheck.Role, worktreePath, workflowConfig.ConfigDirectory, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to resolve gate check system prompt — skipping gate");
            return new GateCheckResult(null, null);
        }

        // Gate-check caching (rerun redesign Round-8). When the gate's input
        // bundle is byte-identical to the prior gate's COMPLETE row, skip the
        // executor — the verdict would be identical. Avoids paying gate-check
        // tokens on every re-run that didn't change inputs.
        //
        // The hashed bundle is the operator-authored prefix + people's
        // comments (events are excluded) + every prior step's section_output_hash + gate config JSON
        // + gate system prompt + the fully resolved gate prompt with
        // {StepHistory} normalized to omit execution_kind (full_run vs
        // cache_hit is audit metadata, not semantic input). The prompt still
        // folds in {Diff}, {AgentReport}, {CreatedTickets}, and
        // {UnrecognizedFiles}. On hit we skip execution and
        // do NOT replay any prior optional-step requests — those already ran
        // on the cached source run; this re-run inherits a clean PASS verdict.
        //
        // gateInputHash is captured here so the full-run gate row persisted
        // below can record it for future re-runs to match against.
        string? gateInputHash = null;
        if (cacheGate is not null)
        {
            string gateSystemPromptContents = "";
            try
            {
                if (File.Exists(gateSystemPromptPath))
                {
                    gateSystemPromptContents = await File.ReadAllTextAsync(
                        gateSystemPromptPath, cancellationToken);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Could not read gate system prompt for hashing on state '{State}'; using empty contents — cache key may differ from prior runs",
                    state.Name);
            }

            var diffThresholdForCache =
                workflowConfig.Rerun?.Diff?.SummaryThresholdBytes ?? gateCheck.MaxDiffChars;
            var gateConfigJson = RerunCacheGate.SerializeGateConfig(
                gateCheck, gateRole, state.ProviderParams, diffThresholdForCache);

            // Sections the gate depends on: every section it sees (gate view), plus this state's main-step
            // keys that don't exist yet (hashed as absent, so a later write invalidates).
            var gateHashed = gateSections
                .Select(s => (s.Key, (string?)SectionView.HashToken(s)))
                .ToList();
            foreach (var s in state.Steps ?? [])
            {
                if (s.SectionKey is { } k && gateHashed.All(h => h.Key != k))
                    gateHashed.Add((k, null));
            }

            // Refresh comments: gate runs after every main step's comment was
            // already posted, so the cached comment set must include them
            // (kind:step rows are filtered out as agent-generated, so they
            // don't poison the operator-comment leg of the hash, but a fresh
            // fetch ensures any human comments posted mid-run are included).
            IReadOnlyList<CardComment> commentsForGateCache;
            try
            {
                commentsForGateCache = await boardClient.GetCardCommentsAsync(cardId, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Could not refresh comments for gate cache hash on card {Card}; falling back to empty list",
                    cardId);
                commentsForGateCache = [];
            }

            CacheGateResult? gateCacheResult = null;
            try
            {
                gateCacheResult = await cacheGate.EvaluateGateAsync(
                    cardId, state,
                    new InputHashInputs(
                        RerunHashBuilder.BuildBrief(targetCard.Title, targetCard.CardType, targetCard.Body),
                        commentsForGateCache.Select(c => c.Body).ToList(),
                        gateHashed,
                        gateConfigJson, gateSystemPromptContents, gatePromptForCache),
                    cancellationToken);
                gateInputHash = gateCacheResult.CurrentInputHash;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Gate cache evaluation failed for state '{State}' on card {Card}; proceeding with executor",
                    state.Name, cardId);
            }

            if (gateCacheResult is { IsHit: true })
            {
                var src = gateCacheResult.Source!;
                var cachedDetail = src.OutputSummary
                    ?? src.Detail
                    ?? "Gate skipped: inputs unchanged since prior COMPLETE.";
                logger.LogInformation(
                    "Gate cache HIT — skipping executor for state '{State}' on card {Card}",
                    state.Name, cardId);

                // Persist a synthetic gate step_result row so attempt counts,
                // metrics, and the v_cache_hit_rate view all see the cache
                // decision. ExecutionKind = "cache_hit" excludes it from
                // duration / cost averages by intent.
                var gateAttempt = await ResolveStepAttemptAsync(
                    cardId, state.Name, "gate_check", cancellationToken);
                var nowUtc = DateTimeOffset.UtcNow;
                var cacheGateRecord = new StepResultRecord(
                    RunId: runId,
                    CardId: cardId,
                    StateName: state.Name,
                    StepName: "gate_check",
                    StepIndex: state.Steps?.Count ?? 0,
                    Role: gateCheck.Role,
                    Model: gateRole.Model,
                    Outcome: AgentOutcome.COMPLETE,
                    Summary: cachedDetail,
                    Detail: null,
                    ReferenceContent: null,
                    ConversationLog: null,
                    Questions: null,
                    RequestedSteps: null,
                    StartedAtUtc: nowUtc,
                    CompletedAtUtc: nowUtc,
                    SessionExecMs: null,
                    Provider: gateRole.Provider,
                    InputHash: gateCacheResult.CurrentInputHash,
                    SectionOutputHash: null,
                    ExecutionKind: "cache_hit",
                    SourceRunId: src.RunId,
                    SourceStepResultId: src.Id,
                    OutputSummary: src.OutputSummary,
                    SectionUpdateJson: null);
                await SafeDbCallAsync(() => runStore.SaveStepResultAsync(cacheGateRecord, cancellationToken));

                // Post a kind:cache_hit event so the operator can see the
                // gate decision in the history. Same shape as main-step
                // cache hits.
                var cachePrefix = BuildCommentPrefix(state, workflowConfig, agentIdentity, gateCheck.Role, gateRole.Provider, gateRole.Model);
                var cacheBody =
                    $"{cachePrefix}\n\n" +
                    $"**Gate check** — cache hit\n\n" +
                    $"Skipped: gate inputs unchanged since run `{src.RunId}` (completed " +
                    $"{src.CompletedAtUtc.UtcDateTime:yyyy-MM-dd HH:mm} UTC). Prior verdict reused.";
                await PostEventAsync(new CardEvent(cardId, CardEventKind.CacheHit, cacheBody,
                    State: state.Name, Step: GateCheckStepName, RunId: runId,
                    Outcome: AgentOutcome.COMPLETE.ToString(), Attempt: gateAttempt,
                    Data: new Dictionary<string, string> { ["source_run"] = src.RunId }),
                    cancellationToken);

                // PASS with no requested optional steps — the cached gate's
                // optional steps already ran on the source run; this re-run
                // doesn't replay them.
                return new GateCheckResult(null, null);
            }
        }

        // Resolve attempt before the full-run gate row is persisted so the
        // marker and persisted attempt line up with the same current attempt.
        var fullRunGateAttempt = await ResolveStepAttemptAsync(
            cardId, state.Name, "gate_check", cancellationToken);

        // Execute gate check.
        //
        // gateActualProvider / gateActualModel are hoisted out of the try so
        // the catch block can reference them — the role-fallback wrapper
        // overrides them when a fallback ran, but if the very first attempt
        // throws (no fallback survives) the catch sees the role's primary.
        AgentResult gateResult;
        var gateActualProvider = gateRole.Provider;
        var gateActualModel = gateRole.Model;
        try
        {
            var gateContext = new AgentExecutionContext(
                TargetCardId: targetCard.Id,
                TargetCardTitle: targetCard.Title,
                WorkspacePath: worktreePath,
                TaskPrompt: gatePrompt,
                SystemPromptFilePath: gateSystemPromptPath,
                Model: gateRole.Model,
                ProviderParams: new Dictionary<string, string>
                {
                    ["permissionMode"] = "none",
                    ["effort"] = "low",
                },
                BuiltInTools: gateRole.EffectiveBuiltInTools);

            logger.LogInformation("Running gate check for card {CardId} in state {State}", cardId, state.Name);
            var gateStartedAt = DateTimeOffset.UtcNow;
            var (gateResult2, gateSessionExecMs, ap, am) =
                await ExecuteWithSessionAndRoleFallbackAsync(
                    session, gateRole, gateContext, "gate_check", runId, cancellationToken);
            gateResult = gateResult2;
            gateActualProvider = ap;
            gateActualModel = am;
            logger.LogInformation("Gate check result for card {CardId}: {Outcome}", cardId, gateResult.Outcome);

            // Save gate check result to DB.
            // Gate runs after main steps (or directly if no steps configured); fall back to 0
            // when Steps is null so the gate still records cleanly. fast_path_hit
            // is no longer populated post-rerun-redesign; cache hits are
            // surfaced via ExecutionKind = "cache_hit" instead.
            // input_hash is populated when the cache gate evaluated this run
            // (whether hit or miss) so the next re-run can match against it.
            var gateFastPathHit = (bool?)null;
            var gateRecord = new StepResultRecord(
                RunId: runId,
                CardId: cardId,
                StateName: state.Name,
                StepName: "gate_check",
                StepIndex: state.Steps?.Count ?? 0,
                Role: gateCheck.Role,
                Model: gateActualModel,
                Outcome: gateResult.Outcome,
                Summary: gateResult.Detail,
                Detail: null,
                ReferenceContent: null,
                ConversationLog: gateResult.ConversationLog,
                Questions: gateResult.Questions,
                RequestedSteps: gateResult.RequestedSteps,
                StartedAtUtc: gateStartedAt,
                CompletedAtUtc: DateTimeOffset.UtcNow,
                SessionExecMs: gateSessionExecMs,
                Provider: gateActualProvider,
                CostUsd: gateResult.Usage?.CostUsd,
                InputTokens: gateResult.Usage?.InputTokens,
                OutputTokens: gateResult.Usage?.OutputTokens,
                CacheReadTokens: gateResult.Usage?.CacheReadTokens,
                CacheCreationTokens: gateResult.Usage?.CacheCreationTokens,
                FastPathHit: gateFastPathHit,
                StructurerFallbackUsed: gateResult.StructurerFallbackUsed,
                SectionUpdateJson: gateResult.SectionUpdateJson,
                // A verdict that requested optional reviews is not reusable: the reviews may not have completed, and a
                // cache hit replays nothing. The re-run asks the gate again (and so runs the reviews again).
                InputHash: gateResult.RequestedSteps is { Count: > 0 } ? null : gateInputHash,
                ExecutionKind: "full_run",
                OutputSummary: BuildOutputSummary(gateResult));
            await SafeDbCallAsync(() => runStore.SaveStepResultAsync(gateRecord, cancellationToken));
        }
        catch (Exception ex) when (ex is not (SecretLeakException or AgentEnvironmentUnavailableException or OperationCanceledException))
        {
            // Gate check infrastructure failure is non-blocking.
            // A leaked token and an unusable token file are not: they propagate (SecretLeakException sends
            // the card to Error; AgentEnvironmentUnavailableException leaves it in its column). Neither is
            // cancellation or a lost claim (ClaimLostException is an OperationCanceledException): the run stops.
            logger.LogError(ex, "Gate check failed to execute for card {CardId} — proceeding without verification", cardId);
            var gateIdentity = $"(via {agentIdentity.FormatAgentName(gateActualProvider, gateActualModel)})";
            var warningBody =
                $"## Gate Check Warning {gateIdentity}\n\nGate check failed to execute: {ex.Message}\nProceeding without verification.";
            await PostGateCommentAsync(cardId, state, runId, "warning", warningBody, cancellationToken, fullRunGateAttempt);
            return new GateCheckResult(null, null);
        }

        // Interpret result
        switch (gateResult.Outcome)
        {
            case AgentOutcome.COMPLETE:
                // PASS — proceed with normal flow (possibly with optional step requests)
                logger.LogInformation("Gate check PASSED for card {CardId}", cardId);
                var gateIdentityPass = $"(via {agentIdentity.FormatAgentName(gateActualProvider, gateActualModel)})";
                var passBody =
                    $"## Gate Check: Passed {gateIdentityPass}\n\n{gateResult.Detail ?? "The gate check passed."}";
                await PostGateCommentAsync(cardId, state, runId, "COMPLETE",
                    passBody, cancellationToken, fullRunGateAttempt);
                return new GateCheckResult(null, gateResult.RequestedSteps);

            case AgentOutcome.NEEDS_INFO:
            {
                // CONCERNS — route to questions column
                var gateIdentityConcerns = $"(via {agentIdentity.FormatAgentName(gateActualProvider, gateActualModel)})";
                var concernsBody =
                    $"## Gate Check: Concerns {gateIdentityConcerns}\n\n{gateResult.Detail ?? "The gate check raised concerns."}";
                await PostGateCommentAsync(cardId, state, runId, "NEEDS_INFO",
                    concernsBody, cancellationToken, fullRunGateAttempt);

                if (state.Transitions.TryGetValue(TransitionKeys.NeedsInfo, out var questionsTarget))
                    await TransitionExecutor.ExecuteAsync(
                        cardId, questionsTarget, boardClient, logger, cancellationToken, crossRefResolver: crossReferenceResolver, workflowConfig: workflowConfig, cardEvents: _events);

                return new GateCheckResult(
                    new AgentRunResult(AgentOutcome.NEEDS_INFO, gateResult.Detail, gateResult.Questions),
                    null);
            }

            case AgentOutcome.ERROR:
            default:
            {
                // Gate returned ERROR → flag any candidate-group winners from this
                // run as winner_regressed. The evaluator's verdict didn't survive
                // downstream scrutiny — useful signal for evaluator-reliability
                // metrics (v_evaluator_reliability).
                //
                // Why this isn't conflated with infrastructure errors: gate-check
                // executor crashes (TimeoutException, RateLimitException,
                // CliInfrastructureException) propagate as exceptions and bypass
                // this switch entirely. AgentOutcome.ERROR is only returned when
                // the gate agent ran to completion AND its structured response
                // declared the work has issues. So this branch is the genuine
                // "gate said no" signal; a regression flag here is meaningful.
                await SafeDbCallAsync(() =>
                    runStore.FlagWinnersRegressedForRunAsync(runId, cancellationToken));

                // FAIL — check retry count for infinite loop guard
                var previousFailures = await CountGateCheckFailuresAsync(
                    cardId, state.Name, cancellationToken);

                if (previousFailures >= gateCheck.MaxRetries)
                {
                    // Escalate to NEEDS_INFO for human intervention
                    logger.LogWarning("Gate check for card {CardId} has failed {Count} times — escalating to NEEDS_INFO",
                        cardId, previousFailures + 1);
                    var gateIdentityEscalate = $"(via {agentIdentity.FormatAgentName(gateActualProvider, gateActualModel)})";
                    var escalateBody =
                        $"## Gate Check: Escalated to Human Review {gateIdentityEscalate}\n\n" +
                        $"The gate check has failed {previousFailures + 1} consecutive times. Escalating for human review.\n\n" +
                        $"**Latest failure reason:**\n{gateResult.Detail ?? "No detail provided."}";
                    await PostGateCommentAsync(cardId, state, runId, "escalated",
                        escalateBody, cancellationToken, fullRunGateAttempt);

                    if (state.Transitions.TryGetValue(TransitionKeys.NeedsInfo, out var questionsCol))
                        await TransitionExecutor.ExecuteAsync(
                            cardId, questionsCol, boardClient, logger, cancellationToken, crossRefResolver: crossReferenceResolver, workflowConfig: workflowConfig, cardEvents: _events);

                    return new GateCheckResult(
                        new AgentRunResult(AgentOutcome.NEEDS_INFO, gateResult.Detail, gateResult.Questions),
                        null);
                }

                // Route via GATE_FAIL (re-trigger) or fall back to ERROR
                var gateIdentityFail = $"(via {agentIdentity.FormatAgentName(gateActualProvider, gateActualModel)})";
                var failBody =
                    $"## Gate Check: Failed {gateIdentityFail}\n\n{gateResult.Detail ?? "The gate check detected issues with the agent's output."}";
                await PostGateCommentAsync(cardId, state, runId, "ERROR",
                    failBody, cancellationToken, fullRunGateAttempt);

                var transitionKey = state.Transitions.ContainsKey(TransitionKeys.GateFail) ? TransitionKeys.GateFail : TransitionKeys.Error;
                if (state.Transitions.TryGetValue(transitionKey, out var gateFailTarget))
                    await TransitionExecutor.ExecuteAsync(
                        cardId, gateFailTarget, boardClient, logger, cancellationToken, crossRefResolver: crossReferenceResolver, workflowConfig: workflowConfig, cardEvents: _events);

                return new GateCheckResult(new AgentRunResult(AgentOutcome.ERROR, gateResult.Detail), null);
            }
        }
    }

    /// <summary>
    /// Posts a gate-check event (kind gate). Centralises
    /// the gate's four emit sites (warning / NEEDS_INFO / escalate / ERROR).
    /// </summary>
    private async Task PostGateCommentAsync(
        string cardId,
        WorkflowState state,
        string runId,
        string outcomeLabel,
        string body,
        CancellationToken cancellationToken,
        int attempt)
    {
        await PostEventAsync(new CardEvent(cardId, CardEventKind.Gate, body,
            State: state.Name, Step: GateCheckStepName, RunId: runId, Outcome: outcomeLabel, Attempt: attempt),
            cancellationToken);
    }

    /// <summary>
    /// Validates and executes optional steps requested by the gate check.
    /// Returns null if all optional steps completed successfully.
    /// Returns an AgentRunResult if any step halted progression.
    /// </summary>
    private async Task<AgentRunResult?> ExecuteOptionalStepsAsync(
        IAgentExecutorSession? session,
        IReadOnlyList<string> requestedStepNames,
        WorkflowState state,
        string worktreePath,
        BoardCard targetCard,
        string cardId,
        string runId,
        string? commentsFilePath,
        RunSections runSections,
        Func<IReadOnlyList<CardSection>, Task<string>> rewriteTaskFile,
        CancellationToken cancellationToken)
    {
        // Build lookup of available optional steps
        var catalog = state.OptionalSteps!
            .ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);

        // Validate requested step names against catalog; skip unknowns
        var stepsToExecute = new List<OptionalStepDefinition>();
        foreach (var name in requestedStepNames)
        {
            if (catalog.TryGetValue(name, out var stepDef))
            {
                stepsToExecute.Add(stepDef);
            }
            else
            {
                logger.LogWarning(
                    "Gate check requested optional step '{StepName}' for card {CardId} " +
                    "but it is not in the state's optional step catalog. Skipping.",
                    name, cardId);
            }
        }

        if (stepsToExecute.Count == 0)
        {
            logger.LogInformation("No valid optional steps to execute for card {CardId}", cardId);
            return null;
        }

        logger.LogInformation(
            "Executing {Count} optional step(s) for card {CardId}: {StepNames}",
            stepsToExecute.Count, cardId, string.Join(", ", stepsToExecute.Select(s => s.Name)));

        for (var i = 0; i < stepsToExecute.Count; i++)
        {
            var step = stepsToExecute[i];

            if (!workflowConfig.Roles.TryGetValue(step.Role, out var stepRole))
            {
                logger.LogWarning(
                    "Optional step '{StepName}' references missing role '{Role}' for card {CardId}. Skipping.",
                    step.Name, step.Role, cardId);
                continue;
            }
            stepRole = QuotaRunPlan.Current.Effective(step.Role, stepRole);

            logger.LogInformation(
                "Executing optional step {Index}/{Count} '{StepName}' (role={Role}) for card {CardId}",
                i + 1, stepsToExecute.Count, step.Name, step.Role, cardId);

            var systemPromptFilePath = await ResolveSystemPromptFileAsync(
                stepRole, step.Role, worktreePath, workflowConfig.ConfigDirectory, cancellationToken);

            var resolvedPrompt = await ResolveTaskPromptFromFileOrInlineAsync(
                step.TaskPromptFile, step.TaskPrompt, step.Name, worktreePath, targetCard, cancellationToken);
            // The optional reviewer sees the full card inline too: brief plus every section, including earlier optional ones.
            var optionalVisible = SectionReads.TrustedView(SectionReads.UntrustedKeys(workflowConfig, runSections.Ordered))
                .Visible(runSections.Ordered);
            resolvedPrompt = resolvedPrompt.Replace(
                "{TaskBody}", CardDocument.Render(targetCard, optionalVisible));

            var effectiveParams = MergeProviderParams(state.ProviderParams, step.ProviderParams);

            var context = new AgentExecutionContext(
                TargetCardId: cardId,
                TargetCardTitle: targetCard.Title,
                WorkspacePath: worktreePath,
                TaskPrompt: resolvedPrompt,
                SystemPromptFilePath: systemPromptFilePath,
                Model: stepRole.Model,
                ProviderParams: effectiveParams,
                CommentsFilePath: commentsFilePath,
                BuiltInTools: stepRole.EffectiveBuiltInTools);

            // The optional reviewer sees the full card: every section, including earlier optional ones.
            var optionalTaskFile = await rewriteTaskFile(optionalVisible);

            var optionalStepStartedAt = DateTimeOffset.UtcNow;
            var (result, optionalSessionExecMs, optionalActualProvider, optionalActualModel) =
                await ExecuteWithSessionAndRoleFallbackAsync(
                    session, stepRole, context, $"optional:{step.Name}", runId, cancellationToken);

            // Resolve attempt count BEFORE the optional step row is persisted
            // so the COUNT predicate excludes the current attempt (rerun
            // redesign Round-5 Finding 1 — symmetric with main-step fix).
            int optionalAttempt = await ResolveStepAttemptAsync(
                cardId, state.Name, $"optional:{step.Name}", cancellationToken);

            // Card section: an optional reviewer writes `optional:{name}` through section_update, unless the
            // operator set writesDescriptionSection=false on its definition (review-only specialists whose
            // verdict belongs in comments).
            var optionalKey = SectionReads.OptionalKey(step);
            if (result.Section is not null && step.WritesDescriptionSection != false)
            {
                await WriteSectionAsync(cardId, optionalKey, result.Section, $"optional:{step.Name}", runId,
                    runSections, cancellationToken);
            }
            else if (result.Section is not null)
            {
                logger.LogInformation(
                    "Suppressed section_update for optional step '{Step}' on card {CardId}: writesDescriptionSection=false",
                    step.Name, cardId);
            }
            await WarnIfTaskFileEditedAsync(
                worktreePath, targetCard, cardId, state, runId, $"optional:{step.Name}", optionalTaskFile, cancellationToken);
            var optionalSectionOutputHash = step.WritesDescriptionSection == false
                ? null
                : runSections.Get(optionalKey)?.ContentHash;

            // Save optional step result to DB.
            // Optional steps come after main steps + gate; base index on Steps.Count,
            // with 0 as a safe default when Steps is null.
            var optionalStepRecord = new StepResultRecord(
                RunId: runId,
                CardId: cardId,
                StateName: state.Name,
                StepName: $"optional:{step.Name}",
                StepIndex: (state.Steps?.Count ?? 0) + 1 + i,
                Role: step.Role,
                Model: optionalActualModel,
                Outcome: result.Outcome,
                Summary: result.Detail,
                Detail: null,
                ReferenceContent: null,
                ConversationLog: result.ConversationLog,
                Questions: result.Questions,
                RequestedSteps: result.RequestedSteps,
                StartedAtUtc: optionalStepStartedAt,
                CompletedAtUtc: DateTimeOffset.UtcNow,
                SessionExecMs: optionalSessionExecMs,
                Provider: optionalActualProvider,
                CostUsd: result.Usage?.CostUsd,
                InputTokens: result.Usage?.InputTokens,
                OutputTokens: result.Usage?.OutputTokens,
                CacheReadTokens: result.Usage?.CacheReadTokens,
                CacheCreationTokens: result.Usage?.CacheCreationTokens,
                FastPathHit: null,
                StructurerFallbackUsed: result.StructurerFallbackUsed,
                SectionUpdateJson: result.SectionUpdateJson,
                SectionOutputHash: optionalSectionOutputHash,
                OutputSummary: BuildOutputSummary(result));
            await SafeDbCallAsync(() => runStore.SaveStepResultAsync(optionalStepRecord, cancellationToken));

            // Post step-specific comment with optional: prefix to avoid marker collision.
            // Build a per-step prefix so the header reflects the actual specialist-reviewer role.
            var optionalStepPrefix = BuildCommentPrefix(state, workflowConfig, agentIdentity, step.Role, optionalActualProvider, optionalActualModel);
            var stepBody = $"{optionalStepPrefix}\n\n**Optional Step: {step.Name}**\n\n{FormatComment(result, includeConversationLog: runStore is NullRunStore)}";
            // kind:optional → appended history entry; attempt carried for cross-run correlation.
            await PostEventAsync(new CardEvent(cardId, CardEventKind.Optional, stepBody,
                State: state.Name, Step: step.Name, RunId: runId,
                Outcome: result.Outcome.ToString(), Attempt: optionalAttempt),
                cancellationToken);

            // Refresh comments file for the next step
            var comments = await boardClient.GetCardCommentsAsync(cardId, cancellationToken);
            var events = await _events.ListAsync(cardId, cancellationToken);
            if (comments.Count + events.Count > 0)
            {
                await taskFileManager.WriteCommentsFileAsync(
                    worktreePath, targetCard.Id, targetCard.Title, comments, events, cancellationToken);
                commentsFilePath ??= TaskFileManager.GetCommentsFilePath(
                    worktreePath, targetCard.Id, targetCard.Title);
            }

            if (result.Outcome != AgentOutcome.COMPLETE)
            {
                logger.LogWarning(
                    "Optional step '{StepName}' returned {Outcome} for card {CardId}. Halting.",
                    step.Name, result.Outcome, cardId);

                var outcomeKey = result.Outcome.ToString();
                if (state.Transitions.TryGetValue(outcomeKey, out var optOutcomeTarget))
                    await TransitionExecutor.ExecuteAsync(
                        cardId, optOutcomeTarget, boardClient, logger, cancellationToken, crossRefResolver: crossReferenceResolver, workflowConfig: workflowConfig, cardEvents: _events);

                return new AgentRunResult(result.Outcome, result.Detail, result.Questions);
            }
        }

        logger.LogInformation("All optional steps completed for card {CardId}", cardId);
        return null;
    }

    // ── Session-aware execution ───────────────────────────────────────

    private bool PrimaryExecutorIsSessionable(WorkflowState state)
    {
        try
        {
            if (state.Steps is not { Count: > 0 }) return false;
            if (!workflowConfig.Roles.TryGetValue(state.Steps[0].Role, out var role)) return false;
            return executorResolver.Resolve(role.Provider) is ISessionableAgentExecutor;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Attempts to create a reusable container session for the primary executor of this run.
    /// Returns null if: no sessionable executor is registered, ReuseContainer is false,
    /// or session creation is not possible (executor returns null from TryCreateSessionAsync).
    /// </summary>
    private async Task<IAgentExecutorSession?> TryCreateSessionAsync(
        WorkflowState state,
        string cardId,
        string runId,
        DockerMountContext? mountContext,
        CancellationToken cancellationToken)
    {
        if (state.Steps is not { Count: > 0 })
            return null;

        var firstStep = state.Steps[0];
        if (!workflowConfig.Roles.TryGetValue(firstStep.Role, out var firstRole))
            return null;

        var executor = executorResolver.Resolve(firstRole.Provider);
        if (executor is not ISessionableAgentExecutor sessionableExecutor)
            return null;

        var containerName = $"aiboard-{project.ShortHash}-{cardId}";
        var imageName = dockerOptions?.ImageName ?? "aiboard-agent:latest";
        var request = new SessionRequest(
            CardId: cardId,
            RunId: runId,
            ContainerName: containerName,
            ImageName: imageName,
            Mounts: mountContext?.Mounts,
            EnvironmentVariables: mountContext?.EnvironmentVariables);

        logger.LogInformation(
            "Creating session for run {RunId} card {CardId} (container={ContainerName}, image={ImageName}, mounts={MountCount})",
            runId, cardId, containerName, imageName, request.Mounts?.Count ?? 0);

        return await sessionableExecutor.TryCreateSessionAsync(request, cancellationToken);
    }

    /// <summary>
    /// Executes an agent invocation using the session if alive and provider matches;
    /// falls back to direct per-step execution transparently.
    /// Returns the result and the session execution time in ms (null if not executed via session).
    /// </summary>
    /// <summary>
    /// Wraps <see cref="ExecuteWithSessionAsync"/> with role-level fallback.
    /// When the role's primary provider throws an exception classified to a
    /// <see cref="FailureReason"/> in the role's effective <c>FallbackOn</c>
    /// set, walks <see cref="WorkflowRole.Fallbacks"/> in order and tries each
    /// fallback as a fresh direct (no-session) invocation. The default set
    /// covers every non-cancellation exception category before a valid
    /// <see cref="AgentResult"/> exists; an in-band
    /// <see cref="AgentOutcome.ERROR"/> result returns normally and does not
    /// invoke fallback.
    ///
    /// <para>
    /// Sessions are tied to the primary provider's image, so fallback attempts
    /// always pass <c>session=null</c> to <see cref="ExecuteWithSessionAsync"/>
    /// (which then falls through to the executor-resolver direct path). The
    /// init-mirror and provider-mismatch fall-through
    /// inside <see cref="ExecuteWithSessionAsync"/> all run unchanged for each
    /// attempt.
    /// </para>
    ///
    /// <para>
    /// Returns the actual provider/model that produced the result, so callers
    /// persist the fallback's identity to <c>step_result</c> rather than the
    /// role's primary — that's what makes a future
    /// <c>v_role_fallback_rate</c> view possible.
    /// </para>
    /// </summary>
    private async Task<(AgentResult Result, int? SessionExecMs, string ActualProvider, string ActualModel)>
        ExecuteWithSessionAndRoleFallbackAsync(
            IAgentExecutorSession? session,
            WorkflowRole role,
            AgentExecutionContext primaryContext,
            string stepLabel,
            string runId,
            CancellationToken cancellationToken)
    {
        var attempts = RoleInvoker.BuildAttempts(role, primaryContext.ProviderParams);
        var fallbackOn = RoleInvoker.EffectiveFallbackOn(role);
        Exception? lastException = null;

        for (var i = 0; i < attempts.Count; i++)
        {
            var attempt = attempts[i];
            var attemptContext = RoleInvoker.BuildAttemptContext(primaryContext, attempt);
            // Sessions belong to the primary provider's image; for fallbacks
            // pass null so ExecuteWithSessionAsync falls through to direct.
            var attemptSession = i == 0 ? session : null;

            try
            {
                var (result, execMs) = await ExecuteWithSessionAsync(
                    attemptSession, attempt.Provider, attemptContext, stepLabel, runId, cancellationToken);

                if (i > 0)
                {
                    logger.LogWarning(
                        "Role fallback succeeded on attempt {Index} ({Provider}/{Model}) for '{StepLabel}'",
                        i, attempt.Provider, attempt.Model, stepLabel);
                }

                return (result, execMs, attempt.Provider, attempt.Model);
            }
            catch (Exception ex) when (
                ex is not OperationCanceledException
                && i < attempts.Count - 1
                && RoleInvoker.ShouldFallback(ex, fallbackOn))
            {
                var nextAttempt = attempts[i + 1];
                logger.LogWarning(ex,
                    "Role primary {Provider}/{Model} hit {Reason} on '{StepLabel}'; falling back to {NextProvider}/{NextModel} (attempt {Next}/{Total})",
                    attempt.Provider, attempt.Model, RoleInvoker.Classify(ex), stepLabel,
                    nextAttempt.Provider, nextAttempt.Model, i + 1, attempts.Count - 1);
                lastException = ex;

                // M3: a fallback is never silent. The reason is "usage limit" under `substitute`, else a plain failure.
                try
                {
                    var why = ex is RateLimitException ? "policy" : "failure";
                    await PostEventAsync(new CardEvent(primaryContext.TargetCardId, CardEventKind.Run,
                        SubstitutionText(stepLabel, attempt.Provider, nextAttempt.Provider, why),
                        Step: stepLabel, RunId: runId, Outcome: "substituted",
                        Data: new Dictionary<string, string>
                        {
                            ["role"] = stepLabel, ["from"] = attempt.Provider, ["to"] = nextAttempt.Provider, ["reason"] = why,
                        }), cancellationToken);
                }
                catch (Exception postEx) when (postEx is not OperationCanceledException)
                {
                    logger.LogWarning(postEx, "Could not record the fallback for '{StepLabel}' in the history", stepLabel);
                }
            }
        }

        // Unreachable when at least one attempt exists and didn't either throw
        // a non-fallback exception or return — defensive guard.
        throw lastException
            ?? new InvalidOperationException(
                $"RoleInvoker exhausted attempts for '{stepLabel}' with no captured exception (provider chain length {attempts.Count}).");
    }

    /// <summary>
    /// Runs one agent invocation, then scans what it left in the worktree for the Claude token
    /// (<see cref="SecretTripwire.AfterAgentAsync"/>). A hit throws <see cref="SecretLeakException"/> before
    /// anything is committed, stored or pushed. When the invocation itself failed, the worktree is scanned too and a
    /// hit replaces the failure (original kept as the inner exception).
    /// </summary>
    private async Task<(AgentResult Result, int? SessionExecMs)> ExecuteWithSessionAsync(
        IAgentExecutorSession? session,
        string providerKey,
        AgentExecutionContext context,
        string stepName,
        string runId,
        CancellationToken cancellationToken)
    {
        // On a failing call a confirmed hit replaces the failure (SecretLeakException, original as inner):
        // no retry, partial commit or gate follows it.
        return await SecretTripwire.GuardAgentCallAsync(
            context.WorkspacePath, logger,
            () => ExecuteWithSessionCoreAsync(session, providerKey, context, stepName, runId, cancellationToken),
            cancellationToken);
    }

    private async Task<(AgentResult Result, int? SessionExecMs)> ExecuteWithSessionCoreAsync(
        IAgentExecutorSession? session,
        string providerKey,
        AgentExecutionContext context,
        string stepName,
        string runId,
        CancellationToken cancellationToken)
    {
        // Mirror CLAUDE.md ↔ AGENTS.md so this provider has the project init
        // file regardless of which name the repo committed. Cleaned up after
        // the agent returns so the mirror doesn't leak into post-step git
        // commits or the evaluator's diff prompt.
        var initMirror = AgentInitFileResolver.EnsureInitFile(
            context.WorkspacePath, providerKey, logger);

        // Resource leases (Claude cap, Codex login, local model) are taken inside the executor the resolver returns
        // (ResourceLeasingExecutor, P4-4), so no call site here takes them.
        try
        {
            // Provider mismatch: step uses a different provider than the session
            if (session is not null
                && !string.Equals(session.ProviderKey, providerKey, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogDebug(
                    "Step '{StepName}' provider '{Provider}' does not match session provider '{SessionProvider}', " +
                    "using direct execution",
                    stepName, providerKey, session.ProviderKey);
            }
            else if (session is not null && session.IsAlive)
            {
                // Session is alive and provider matches — execute via container
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var sessionResult = await session.ExecuteInSessionAsync(context, cancellationToken);
                    sw.Stop();
                    logger.LogDebug(
                        "Step '{StepName}' executed via session {SessionId} run {RunId} in {ExecMs}ms",
                        stepName, session.SessionId, runId, sw.ElapsedMilliseconds);
                    return (sessionResult, (int)sw.ElapsedMilliseconds);
                }
                catch (Exception ex) when (ex is not OperationCanceledException
                    and not SecretLeakException and not AgentEnvironmentUnavailableException)
                {
                    sw.Stop();
                    logger.LogWarning(ex,
                        "Session {SessionId} execution failed for step '{StepName}' run {RunId}, " +
                        "falling back to direct execution",
                        session.SessionId, stepName, runId);
                    // Fall through to direct execution
                }
            }
            else if (session is not null && !session.IsAlive)
            {
                logger.LogWarning(
                    "Session {SessionId} is no longer alive for step '{StepName}' run {RunId}, " +
                    "falling back to direct execution",
                    session.SessionId, stepName, runId);
            }

            // Direct execution (no session, provider mismatch, or session dead/failed)
            var directExecutor = executorResolver.Resolve(providerKey);
            var directResult = await directExecutor.ExecuteAsync(context, cancellationToken);
            return (directResult, null);
        }
        finally
        {
            AgentInitFileResolver.CleanupInitFile(initMirror, logger);
            // The agent is done; remove any links it left before the worker reads or writes .aiboard/.
            WorktreeLinks.ScrubAiboard(context.WorkspacePath, logger);
        }
    }

    /// <summary>
    /// Merges step-level providerParams over state-level defaults.
    /// Step values override state values for matching keys; state values fill gaps.
    /// </summary>
    private static IReadOnlyDictionary<string, string>? MergeProviderParams(
        Dictionary<string, string>? stateParams,
        Dictionary<string, string>? stepParams)
    {
        if (stepParams is null or { Count: 0 }) return stateParams;
        if (stateParams is null or { Count: 0 }) return stepParams;

        var merged = new Dictionary<string, string>(stateParams);
        foreach (var (key, value) in stepParams)
            merged[key] = value; // step overrides state

        return merged;
    }

    /// <summary>
    /// Resolves a task prompt from a file path or inline text, then applies card placeholders.
    /// Shared by mandatory step resolution and optional step resolution.
    /// </summary>
    private async Task<string> ResolveTaskPromptFromFileOrInlineAsync(
        string? taskPromptFile, string? taskPrompt, string stepName,
        string worktreePath, BoardCard card, CancellationToken cancellationToken)
    {
        string template;
        if (taskPromptFile is not null)
        {
            var basePath = workflowConfig.ConfigDirectory ?? worktreePath;
            var path = Path.GetFullPath(Path.Combine(basePath, taskPromptFile));
            if (!File.Exists(path))
                throw new FileNotFoundException(
                    $"Optional step '{stepName}' task prompt file not found: {path}", path);
            template = await File.ReadAllTextAsync(path, cancellationToken);
        }
        else if (taskPrompt is not null)
        {
            template = taskPrompt;
        }
        else
        {
            throw new InvalidOperationException(
                $"Optional step '{stepName}' has neither taskPrompt nor taskPromptFile.");
        }

        return ResolvePromptPlaceholders(template, card);
    }

    /// <summary>
    /// Counts the card's consecutive gate-check failures for this state: gate ERROR events since the
    /// last gate event for the state that was not an ERROR (a pass, concerns, a warning, an
    /// escalation, a section_diagnostic event or a cached gate_check ends the streak). Events are matched on the state name as stored, spaces included.
    /// </summary>
    private async Task<int> CountGateCheckFailuresAsync(
        string cardId, string stateName, CancellationToken cancellationToken)
    {
        try
        {
            var events = await _events.ListAsync(cardId, cancellationToken);
            var failures = 0;
            for (var i = events.Count - 1; i >= 0; i--)
            {
                var e = events[i];
                if (e.State != stateName)
                    continue;
                // Gate-check decisions: the gate event itself, or a cache-hit event for the gate step.
                // Any gate event for the state (including section_diagnostic, whose Step is the diagnosed
                // step) that is not a gate_check ERROR ends the streak.
                var isGateCheckError = e.Kind == CardEventKind.Gate && e.Step == GateCheckStepName && e.Outcome == "ERROR";
                var isGateEvent = e.Kind == CardEventKind.Gate
                    || (e.Kind == CardEventKind.CacheHit && e.Step == GateCheckStepName);
                if (!isGateEvent)
                    continue;
                if (!isGateCheckError)
                    break;
                failures++;
            }
            return failures;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to count gate check failures for card {CardId}", cardId);
            return 0;
        }
    }

    // ── Merge step logic ──────────────────────────────────────────────

    private enum MergeStepAction { Proceed, KickBack, ProceedWithConflictContext }

    private sealed record MergeStepOutcome(
        MergeStepAction Action,
        string? PromptAugmentation = null,
        string? KickBackComment = null,
        TransitionTarget? KickBackTarget = null,
        // Set when this run merged (or began merging, in the conflict-context
        // case) origin/{defaultBranch} into the card branch. Carries the
        // mainline SHA that was merged so the gate-check diff base can advance
        // to it (Approach D). Null when no merge happened (fetch failed,
        // up-to-date with no SHA resolved, or the merge was aborted/kicked back).
        string? MergedMainSha = null);

    private async Task<MergeStepOutcome> HandleMergeStepAsync(
        string worktreePath,
        string branchName,
        string cardId,
        BoardCard targetCard,
        WorkflowState state,
        CancellationToken cancellationToken)
    {
        // 1. Fetch origin
        try
        {
            await gitWorkspaceManager.FetchAsync(worktreePath, cancellationToken);
        }
        catch (GitOperationException ex)
        {
            logger.LogWarning(ex, "Failed to fetch origin — skipping merge step");
            return new MergeStepOutcome(MergeStepAction.Proceed);
        }

        // 2. Pull work branch
        await gitWorkspaceManager.PullWorkBranchAsync(worktreePath, branchName, cancellationToken);

        // 3. Detect default branch — honours rerun.defaultBranch override
        // when set (rerun redesign Finding 10). Detection failure now
        // hard-fails so operators see misconfigured remotes immediately
        // rather than silently skipping the merge step.
        string defaultBranch;
        try
        {
            defaultBranch = await gitWorkspaceManager.GetDefaultBranchAsync(
                worktreePath, cancellationToken,
                configuredOverride: workflowConfig.Rerun?.DefaultBranch);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Cannot detect default branch for card {CardId}: {Message}. "
                + "Set rerun.defaultBranch in workflow.json or run `git remote set-head origin --auto`.",
                cardId, ex.Message);
            throw;
        }

        // 4. Attempt merge
        var mergeResult = await gitWorkspaceManager.MergeMainBranchAsync(worktreePath, defaultBranch, cancellationToken);

        if (mergeResult.Status == MergeMainStatus.UpToDate)
        {
            logger.LogInformation("Branch {Branch} is up to date with origin/{Default}", branchName, defaultBranch);
            // Even when nothing was merged, origin/{defaultBranch} is fully
            // contained in the branch's history, so it IS the merge-base —
            // surfacing it lets a re-run advance a stale gate diff base to the
            // true merge-base without having to merge anything.
            return new MergeStepOutcome(MergeStepAction.Proceed, MergedMainSha: mergeResult.MergedMainSha);
        }

        logger.LogInformation("Merge from origin/{Default}: status={Status}, {ChangedCount} changed, {ConflictCount} conflicts",
            defaultBranch, mergeResult.Status, mergeResult.ChangedFiles.Count, mergeResult.ConflictFiles.Count);

        var hasMergeConflictTransition = state.Transitions.ContainsKey(TransitionKeys.MergeConflict);

        // 5. Handle based on stage type
        if (!hasMergeConflictTransition)
        {
            // Implementation-style: handle inline
            if (mergeResult.Status == MergeMainStatus.Merged)
            {
                // Clean merge — commit directly
                await gitWorkspaceManager.CommitMergeAsync(worktreePath, defaultBranch, branchName, cancellationToken);
                logger.LogInformation("Committed clean merge of origin/{Default} into {Branch}", defaultBranch, branchName);
                return new MergeStepOutcome(MergeStepAction.Proceed, MergedMainSha: mergeResult.MergedMainSha);
            }
            else
            {
                // Conflicts — leave them for the implementing agent. The agent
                // resolves and commits the merge, so origin/{defaultBranch}
                // still becomes the merge-base; surface its SHA for the gate
                // diff base.
                var conflictContext = BuildConflictPromptAugmentation(mergeResult);
                return new MergeStepOutcome(MergeStepAction.ProceedWithConflictContext, PromptAugmentation: conflictContext, MergedMainSha: mergeResult.MergedMainSha);
            }
        }
        else
        {
            // Non-implementation: run merge validation/resolution agent
            var mergeAgentResult = await RunMergeResolutionAgentAsync(
                mergeResult, worktreePath, cardId, targetCard, cancellationToken);

            if (mergeAgentResult.Outcome == AgentOutcome.COMPLETE)
            {
                // Agent validated/resolved — commit the merge
                await gitWorkspaceManager.CommitMergeAsync(worktreePath, defaultBranch, branchName, cancellationToken);

                // Push if the state's gitBehavior supports it
                var mergeGitBehavior = state.GitBehavior ?? "discard";
                if (mergeGitBehavior is "commit_and_push")
                {
                    await gitWorkspaceManager.PushAsync(worktreePath, branchName, cancellationToken);
                }

                logger.LogInformation("Merge validated and committed for {Branch}", branchName);
                return new MergeStepOutcome(MergeStepAction.Proceed, MergedMainSha: mergeResult.MergedMainSha);
            }
            else
            {
                // Agent couldn't resolve — abort and kick back
                try
                {
                    await gitWorkspaceManager.AbortMergeAsync(worktreePath, cancellationToken);
                }
                catch (GitOperationException abortEx)
                {
                    logger.LogWarning(abortEx, "merge --abort failed (no merge in progress?)");
                }

                state.Transitions.TryGetValue(TransitionKeys.MergeConflict, out var kickBackTarget);
                var comment = BuildMergeKickBackComment(mergeResult, mergeAgentResult, defaultBranch, branchName);
                return new MergeStepOutcome(MergeStepAction.KickBack, KickBackComment: comment, KickBackTarget: kickBackTarget);
            }
        }
    }

    private async Task<AgentResult> RunMergeResolutionAgentAsync(
        MergeMainResult mergeResult,
        string worktreePath,
        string cardId,
        BoardCard targetCard,
        CancellationToken cancellationToken)
    {
        var mergeResolution = workflowConfig.MergeResolution;
        if (mergeResolution is null)
        {
            logger.LogWarning("No mergeResolution config — cannot run merge agent");
            return new AgentResult(AgentOutcome.ERROR, "No merge resolution agent configured");
        }

        if (!workflowConfig.Roles.TryGetValue(mergeResolution.Role, out var mergeRole))
        {
            logger.LogError("Merge resolution role {Role} not found in workflow config", mergeResolution.Role);
            return new AgentResult(AgentOutcome.ERROR, $"Merge resolution role '{mergeResolution.Role}' not found");
        }

        var systemPromptPath = await ResolveSystemPromptFileAsync(
            mergeRole, mergeResolution.Role, worktreePath, workflowConfig.ConfigDirectory, cancellationToken);

        var taskPrompt = BuildMergeAgentTaskPrompt(mergeResult);

        var context = new AgentExecutionContext(
            TargetCardId: cardId,
            TargetCardTitle: targetCard.Title,
            WorkspacePath: worktreePath,
            TaskPrompt: taskPrompt,
            SystemPromptFilePath: systemPromptPath,
            Model: mergeRole.Model,
            ProviderParams: mergeResolution.ProviderParams,
            CommentsFilePath: null,
            BuiltInTools: mergeRole.EffectiveBuiltInTools);

        logger.LogInformation("Running merge resolution agent for card {CardId}", cardId);
        var mergeExecutor = executorResolver.Resolve(mergeRole.Provider);
        return await SecretTripwire.GuardAgentCallAsync(
            worktreePath, logger, () => mergeExecutor.ExecuteAsync(context, cancellationToken), cancellationToken);
    }

    private static string BuildMergeAgentTaskPrompt(MergeMainResult mergeResult)
    {
        var sb = new StringBuilder();

        if (mergeResult.Status == MergeMainStatus.Merged)
        {
            sb.AppendLine($"The default branch (origin/{mergeResult.DefaultBranch}) has been merged into the work branch.");
            sb.AppendLine($"{mergeResult.CommitCount} new commit(s) were merged.");
            sb.AppendLine();
            sb.AppendLine("Changed files:");
            foreach (var f in mergeResult.ChangedFiles)
                sb.AppendLine($"- {f}");
            sb.AppendLine();
            sb.AppendLine("Verify the build passes and the merged changes do not introduce regressions or conflicts with the existing work on this branch.");
        }
        else
        {
            sb.AppendLine($"A merge of origin/{mergeResult.DefaultBranch} into the work branch resulted in conflicts.");
            sb.AppendLine();
            sb.AppendLine("Conflicted files:");
            foreach (var f in mergeResult.ConflictFiles)
                sb.AppendLine($"- {f}");
            if (mergeResult.ChangedFiles.Count > mergeResult.ConflictFiles.Count)
            {
                sb.AppendLine();
                sb.AppendLine("Auto-merged files (no conflicts):");
                foreach (var f in mergeResult.ChangedFiles.Except(mergeResult.ConflictFiles))
                    sb.AppendLine($"- {f}");
            }
            sb.AppendLine();
            sb.AppendLine("Resolve all conflict markers (<<<<<<< / ======= / >>>>>>>), verify the build passes, and confirm the merged result is correct.");
        }

        return sb.ToString();
    }

    private static string BuildConflictPromptAugmentation(MergeMainResult mergeResult)
    {
        var sb = new StringBuilder();
        sb.AppendLine("IMPORTANT: A merge of the main branch into your work branch has resulted in conflicts.");
        sb.AppendLine("The following files have merge conflict markers that you MUST resolve before proceeding:");
        foreach (var f in mergeResult.ConflictFiles)
            sb.AppendLine($"- {f}");
        sb.AppendLine();
        sb.AppendLine("Resolve all conflict markers (<<<<<<< / ======= / >>>>>>>), verify the build passes, then proceed with your assigned task.");
        return sb.ToString();
    }

    private static string BuildMergeKickBackComment(
        MergeMainResult mergeResult, AgentResult agentResult,
        string defaultBranch, string branchName)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## Merge Conflict: upstream changes could not be resolved");
        sb.AppendLine();
        sb.AppendLine($"Merging `origin/{defaultBranch}` into `{branchName}` resulted in issues that the merge resolution agent could not automatically resolve.");
        sb.AppendLine();

        if (mergeResult.ConflictFiles.Count > 0)
        {
            sb.AppendLine("**Conflicted files:**");
            foreach (var f in mergeResult.ConflictFiles)
                sb.AppendLine($"- `{f}`");
            sb.AppendLine();
        }

        if (agentResult.Detail is not null)
        {
            sb.AppendLine("**Agent assessment:**");
            sb.AppendLine(agentResult.Detail);
            sb.AppendLine();
        }

        sb.AppendLine("The implementation needs to be reworked to incorporate the upstream changes. Re-trigger this card once the conflicts are addressed.");
        return sb.ToString();
    }

    private static IReadOnlyList<BoardCard> GetContextCards(
        IReadOnlyList<BoardCard> allCards,
        string activeCardId,
        WorkflowConfig config,
        IReadOnlySet<string>? additionalCardIds = null)
    {
        return allCards.Where(card =>
            card.Id == activeCardId
            || (config.ResolveState(card) is { IncludeInAgentContext: true })
            || (additionalCardIds?.Contains(card.Id) == true))
        .ToList();
    }

    private async Task<ReferenceAnnotationContext?> ResolveCrossReferencesAsync(
        BoardCard targetCard,
        IReadOnlyList<BoardCard> allCards,
        IReadOnlyList<CardComment> comments,
        IReadOnlyList<CardEventRecord> events,
        IReadOnlyList<CardSection> sections,
        CancellationToken cancellationToken)
    {
        // Parse the brief and the sections for text references (a design mentions the tickets it touches)
        // Untrusted text (R1) is not parsed: a #N inside research must not pull another card into a later agent's context.
        var untrustedKeys = SectionReads.UntrustedKeys(workflowConfig, sections);
        var bodyRefs = await crossReferenceResolver.ParseTextReferencesAsync(
            CardDocument.Render(targetCard, SectionReads.TrustedView(untrustedKeys).Visible(sections)), cancellationToken);

        // Parse comments for text references, then tag them for the cross-references section
        // Agent output (events) is scanned too, so #N mentions in earlier steps still resolve.
        // Candidate events (losers and the evaluator's audit trail) are excluded, same as the comments file
        // TaskFileManager writes: a card mentioned only by a losing candidate must not be pulled in.
        var commentText = string.Join("\n", comments.Select(c => c.Body)
            .Concat(events.Where(e => e.Kind != CardEventKind.Candidate && !e.Untrusted).Select(e => e.Body)));
        var rawCommentRefs = await crossReferenceResolver.ParseTextReferencesAsync(
            commentText, cancellationToken);
        var commentRefs = rawCommentRefs
            .Select(r => new CardReference(r.ReferencedCardId, "mentioned_in_comments", null, r.Title))
            .ToList();

        // Fetch structured references
        var structuredRefs = await crossReferenceResolver.GetStructuredReferencesAsync(
            targetCard.Id, cancellationToken);

        // Merge + deduplicate by ReferencedCardId (structured wins over text)
        var merged = new Dictionary<string, CardReference>();
        foreach (var r in bodyRefs)
            merged.TryAdd(r.ReferencedCardId, r);
        foreach (var r in commentRefs)
            merged.TryAdd(r.ReferencedCardId, r);
        foreach (var r in structuredRefs)
            merged[r.ReferencedCardId] = r; // Structured overwrites

        // Exclude self-references
        merged.Remove(targetCard.Id);

        if (merged.Count == 0)
            return null;

        // Populate Title from allCards where missing
        var cardLookup = allCards.ToDictionary(c => c.Id);
        var allReferences = new List<CardReference>();
        foreach (var r in merged.Values)
        {
            var refWithTitle = r;
            if (r.Title is null && cardLookup.TryGetValue(r.ReferencedCardId, out var card))
            {
                refWithTitle = r with { Title = card.Title };
            }
            allReferences.Add(refWithTitle);
        }

        // Build initial cardIdToFilePath (will be rebuilt after fetching additional cards)
        var cardIdToFilePath = new Dictionary<string, string>();
        foreach (var card in allCards)
        {
            var fileName = TaskFileManager.GetTaskFileName(card.Id, card.Title);
            cardIdToFilePath[card.Id] = $".aiboard/tasks/{fileName}";
        }

        return new ReferenceAnnotationContext(targetCard.Id, allReferences, cardIdToFilePath);
    }

    /// <summary>
    /// Reads the latest run's persisted step records for this (card, state) and
    /// renders them as a structured block for the gate prompt. Surfaces each
    /// step's outcome, role/provider, execution kind (full_run vs cache_hit),
    /// and a short summary so the gate can reason about what happened — including
    /// the cache decisions for steps that were skipped (rerun redesign Problem 3
    /// / Finding 3).
    /// </summary>
    private async Task<string> BuildStepHistoryBlockAsync(
        string cardId, string runId, CancellationToken ct, bool includeExecutionKind = true)
    {
        if (runStore is NullRunStore)
            return "(no prior step records)";

        IReadOnlyList<StepResultRecord> rows;
        try
        {
            rows = await runStore.GetStepResultsForCardAsync(cardId, null, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Failed to read step records for gate-prompt history on card {Card}",
                cardId);
            return "(step history unavailable)";
        }

        // Filter to this run only — the gate is judging THIS run's work, not
        // the entire card's history. (Cross-run context for the agent is
        // already piped via WritePriorStepContextAsync.)
        var thisRun = rows
            .Where(r => r.RunId == runId)
            .Where(ShouldIncludeStepResultInAgentContext)
            .ToList();
        if (thisRun.Count == 0)
            return "(no prior step records)";

        var sb = new StringBuilder();
        if (includeExecutionKind)
        {
            sb.AppendLine("| Step | Role | Provider | Outcome | Kind | Summary |");
            sb.AppendLine("|------|------|----------|---------|------|---------|");
        }
        else
        {
            sb.AppendLine("| Step | Role | Provider | Outcome | Summary |");
            sb.AppendLine("|------|------|----------|---------|---------|");
        }
        foreach (var r in thisRun)
        {
            var summary = r.OutputSummary ?? r.Summary ?? "";
            // Single-line summary: clamp newlines and length to keep the table tidy.
            summary = summary.Replace('\n', ' ').Replace('\r', ' ').Replace('|', '∣');
            if (summary.Length > 160) summary = summary[..160] + "…";
            if (includeExecutionKind)
            {
                sb.AppendLine(
                    $"| `{r.StepName}` | {r.Role} | {r.Provider ?? "(?)"} | {r.Outcome} | "
                    + $"{r.ExecutionKind ?? "full_run"} | {summary} |");
            }
            else
            {
                sb.AppendLine(
                    $"| `{r.StepName}` | {r.Role} | {r.Provider ?? "(?)"} | {r.Outcome} | {summary} |");
            }
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Builds a concise <c>output_summary</c> from an <see cref="AgentResult"/> for
    /// persistence on <c>step_result.output_summary</c>. Used by cache-hit
    /// comments on subsequent runs as the "what happened last time" callback
    /// (Problem 1, Finding 11). When detail is short (≤ 600 chars), uses it
    /// directly; longer details are truncated to the first non-empty line(s)
    /// up to 600 chars so cache-hit comments stay scannable.
    /// </summary>
    private static string? BuildOutputSummary(AgentResult result)
    {
        if (result.Outcome != AgentOutcome.COMPLETE)
            return null;
        var detail = result.Detail;
        if (string.IsNullOrWhiteSpace(detail))
            return null;
        var trimmed = detail.Trim();
        if (trimmed.Length <= 600)
            return trimmed;
        // Keep the first paragraph; cap at 600 chars so log comments stay short.
        var paraEnd = trimmed.IndexOf("\n\n", StringComparison.Ordinal);
        var firstPara = paraEnd > 0 ? trimmed[..paraEnd] : trimmed;
        if (firstPara.Length > 600)
            firstPara = firstPara[..600] + "…";
        return firstPara;
    }

    /// <summary>
    /// Resolves the attempt count (1-based) for the current step on this card.
    /// Predicate: count of prior persisted rows for (card, state, step) PLUS 1
    /// for the current attempt. Best-effort — a DB lookup failure logs and
    /// returns 1 so the run continues.
    /// </summary>
    private async Task<int> ResolveStepAttemptAsync(
        string cardId, string stateName, string stepName, CancellationToken ct)
    {
        try
        {
            var prior = await runStore.GetStepAttemptCountAsync(cardId, stateName, stepName, ct);
            return prior + 1;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Failed to resolve attempt count for card {Card} state {State} step {Step}; defaulting to 1",
                cardId, stateName, stepName);
            return 1;
        }
    }

    /// <summary>Writes one run-log entry (card_event). Callers decide whether a failure is fatal.</summary>
    private Task PostEventAsync(CardEvent e, CancellationToken ct) => _events.AddAsync(e, ct);

    /// <summary>The history line for a role that ran on a fallback (P4-3): who, instead of whom, and why.</summary>
    /// <summary>The notice's data: the reset time as ISO UTC (the UI formats it in the owner's time zone) and the matched event line.</summary>
    private static Dictionary<string, string>? RateLimitNoticeData(RateLimitSignal? signal)
    {
        if (signal is null) return null;
        var d = new Dictionary<string, string> { ["family"] = signal.Family };
        if (signal.ResetsAt is { } at) d["resets_at"] = at.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        if (signal.Evidence is { Length: > 0 } evidence) d["rate_limit_event"] = evidence;
        return d;
    }

    /// <summary>
    /// The history line written when a run STARTS with a role swapped by the quota plan: it says what the run will do, not what it
    /// did (an early return or a cache hit may follow before the call is made).
    /// </summary>
    internal static string SubstitutionPlanText(string roleKey, string from, string to, string reason) => reason == "owner"
        ? $"This run will use **{to}** for role **{roleKey}** instead of **{from}**, as you chose: the {from} usage limit was reached."
        : $"This run will use **{to}** for role **{roleKey}** instead of **{from}**: the {from} usage limit was reached and this role substitutes.";

    internal static string SubstitutionText(string roleKey, string from, string to, string reason) => reason switch
    {
        "owner" => $"Ran role **{roleKey}** on **{to}** instead of **{from}**, as you chose: the {from} usage limit was reached.",
        "policy" => $"Ran role **{roleKey}** on **{to}** instead of **{from}**: the {from} usage limit was reached and this role substitutes.",
        _ => $"Ran role **{roleKey}** on **{to}** instead of **{from}**: {from} failed on this call and the role's fallback took over.",
    };

    /// <summary>
    /// The web tools of one step (P3-3): null unless the step's role has any. Seeds are the URLs in the card's brief. The
    /// run id is the budget's key, so a role fallback in the same run does not get a fresh budget.
    /// </summary>
    private ToolRun? BuildToolRun(WorkflowRole role, BoardCard card, string runId)
    {
        if (role.Tools is not { Any: true } tools) return null;
        _ = long.TryParse(card.Id, out var cardNumber);
        // Seeds come only from a brief a person wrote: an agent-created card's brief holds text an agent produced (B7).
        var seeds = string.Equals(card.CreatedKind, "owner", StringComparison.Ordinal) ? ToolSeeds.FromBrief(card.Body) : [];
        return new ToolRun(runId, project.Id, cardNumber, tools.Allow!, tools.SearchBudget, tools.FetchBudget, seeds);
    }

    /// <summary>
    /// Copies the run's tool calls into the database and posts the one <c>tool</c> summary event (always untrusted: it holds
    /// URLs and queries an agent chose). Returns true when a credential showed up in the calls. The call log is the run's audit
    /// trail and its credential check, so this fails closed: a container whose log could not be collected, or whose collected
    /// log could not be stored, throws <see cref="ToolLogUnavailableException"/> after a <c>tool</c> event says so (the card
    /// goes to Error and no section is written). A log that is only incomplete (cut, or lines skipped) is a warning event.
    /// </summary>
    private async Task<bool> IngestToolCallsAsync(ToolRun run, BoardCard card, WorkflowState state, string stepName, string runId)
    {
        ToolIngestResult? result = null;
        string? storeFailure = null;
        if (toolIngest is not null)
        {
            try { result = await toolIngest.IngestAsync(run, card.Id, CancellationToken.None); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not store the tool calls of run {RunId} for card {CardId}", runId, card.Id);
                storeFailure = "The tool calls of this run could not be stored (" + ex.GetType().Name + ").";
            }
        }

        if (result?.Summary is not null)
            await PostToolEventAsync(card, state, stepName, runId, result.Summary, result.Leaked ? "leak" : null, result.SeedData);
        if (result?.Warning is not null)
            await PostToolEventAsync(card, state, stepName, runId, "Web tools warning: " + result.Warning, "warning");

        var failure = run.ExportFailure ?? storeFailure;
        if (failure is not null)
        {
            await PostToolEventAsync(card, state, stepName, runId,
                "Web tools: the call log of this run could not be collected, so the run was stopped and its output was not kept. " + failure, "error");
            throw new ToolLogUnavailableException(failure);
        }
        return result?.Leaked ?? false;
    }

    private async Task PostToolEventAsync(
        BoardCard card, WorkflowState state, string stepName, string runId, string body, string? outcome,
        IReadOnlyDictionary<string, string>? data = null)
    {
        try
        {
            await PostEventAsync(new CardEvent(card.Id, CardEventKind.Tool, body,
                State: state.Name, Step: stepName, RunId: runId, Outcome: outcome, Data: data, Untrusted: true), CancellationToken.None);
        }
        catch (TaskBoard.Board.Claims.ClaimLostException)
        {
            logger.LogWarning("The claim on card {CardId} was lost; a tool event was not written", card.Id);
        }
    }

    private async Task PostRunCommentAsync(
        string cardId,
        WorkflowState state,
        string runId,
        string outcome,
        string body,
        CancellationToken ct)
    {
        await PostEventAsync(new CardEvent(cardId, CardEventKind.Run, body,
            State: state.Name, RunId: runId, Outcome: outcome), ct);
    }

    /// <summary>
    /// Writes an agent's <c>section_update</c> to card section <paramref name="key"/> and tracks the result in
    /// <paramref name="runSections"/>. <c>leave</c> and blank content write nothing. A failed write is logged and the
    /// run continues without it; a lost claim propagates.
    /// </summary>
    /// <returns>False when the write was attempted and failed (the step's result must not be cached); true otherwise, including an intentional <c>leave</c>.</returns>
    private async Task<bool> WriteSectionAsync(
        string cardId, string key, SectionUpdate update, string stepName, string runId,
        RunSections runSections, CancellationToken cancellationToken, bool untrusted = false)
    {
        if (cardSections is null)
        {
            logger.LogWarning("No section store is registered; section_update for step '{Step}' on card {CardId} was dropped", stepName, cardId);
            return true;
        }
        var content = SectionContent.Build(update);
        if (content is null)
            return true;

        try
        {
            var written = await cardSections.WriteAgentAsync(
                cardId, key, content, agentIdentity.DisplayName, stepName, runId, cancellationToken, untrusted);
            if (written is not null)
            {
                runSections.Set(written);
                logger.LogInformation(
                    "Applied section_update (strategy={Strategy}) to section '{Key}' for step '{Step}' on card {CardId}",
                    update.Strategy, key, stepName, cardId);
            }
            return true;
        }
        catch (ClaimLostException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Failed to write section '{Key}' for step '{Step}' on card {CardId}; the section is unchanged",
                key, stepName, cardId);
            return false;
        }
    }

    /// <summary>
    /// The task file is read-only: its text is whatever the worker last wrote. When an agent changed it, the change is
    /// dropped (the next rewrite replaces it); log a warning and add a <c>run</c> event so the owner can see why.
    /// </summary>
    private async Task WarnIfTaskFileEditedAsync(
        string worktreePath, BoardCard card, string cardId, WorkflowState state, string runId, string stepName,
        string? written, CancellationToken cancellationToken)
    {
        if (written is null)
            return;
        try
        {
            var path = TaskFileManager.GetTaskFilePath(worktreePath, card.Id, card.Title);
            if (!File.Exists(path))
                return;
            var now = await File.ReadAllTextAsync(path, cancellationToken);
            if (string.Equals(now, written, StringComparison.Ordinal))
                return;

            logger.LogWarning(
                "Step '{Step}' on card {CardId} edited its task file; the change was dropped", stepName, cardId);
            await PostRunCommentAsync(cardId, state, runId, "warning",
                $"Step `{stepName}`: The agent edited its task file; that file is read-only and the change was dropped. " +
                "Sections change only through section_update.",
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ClaimLostException)
        {
            logger.LogWarning(ex, "Could not check the task file of card {CardId} after step '{Step}'", cardId, stepName);
        }
    }

    /// <summary>The target card's sections during a run, by key. Each section write replaces the entry.</summary>
    private sealed class RunSections(IEnumerable<CardSection> initial)
    {
        private readonly Dictionary<string, CardSection> _byKey = initial.ToDictionary(s => s.Key, StringComparer.Ordinal);

        internal IReadOnlyList<CardSection> Ordered =>
            _byKey.Values.OrderBy(s => s.Position).ThenBy(s => s.Key, StringComparer.Ordinal).ToList();

        internal CardSection? Get(string key) => _byKey.GetValueOrDefault(key);

        internal void Set(CardSection section) => _byKey[section.Key] = section;
    }

    /// <summary>
    /// Wraps a DB call so that any exception is logged as a warning and the run continues.
    /// A DB failure must never interrupt an agent run.
    /// </summary>
    private async Task SafeDbCallAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            // Includes ClaimLostException: a lost claim must stop the run, not be logged and ignored.
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Database operation failed - continuing without DB persistence");
        }
    }

    /// <summary>
    /// Queries the DB for prior step results for this card and writes them to
    /// .aiboard/context/step-history.md in the worktree so agents have cross-run context.
    /// Skips silently when using NullRunStore or when no prior results exist.
    /// </summary>
    private async Task WritePriorStepContextAsync(
        string worktreePath, string cardId, string currentStateName, CancellationToken cancellationToken)
    {
        if (runStore is NullRunStore)
            return;

        IReadOnlyList<StepResultRecord> priorResults;
        try
        {
            priorResults = await runStore.GetStepResultsForCardAsync(cardId, null, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to read prior step results from DB for card {CardId}", cardId);
            return;
        }

        var contextResults = priorResults
            .Where(ShouldIncludeStepResultInAgentContext)
            .ToList();

        if (contextResults.Count == 0)
            return;

        var contextDir = Path.Combine(worktreePath, ".aiboard", "context");
        Directory.CreateDirectory(contextDir);

        var sb = new StringBuilder();
        sb.AppendLine("# Prior Step Results");
        sb.AppendLine();
        sb.AppendLine("These are results from prior agent runs on this card. Use them for context.");
        sb.AppendLine();

        foreach (var result in contextResults)
        {
            sb.AppendLine($"## {result.StateName} / {result.StepName} ({result.Outcome})");
            sb.AppendLine($"*Run: {result.RunId} | Role: {result.Role} | {result.CompletedAtUtc:u}*");
            sb.AppendLine();

            if (result.Detail is not null)
            {
                sb.AppendLine(result.Detail);
                sb.AppendLine();
            }
            else if (result.Summary is not null)
            {
                sb.AppendLine(result.Summary);
                sb.AppendLine();
            }

            if (result.ReferenceContent is not null)
            {
                sb.AppendLine("### Reference Content");
                sb.AppendLine(result.ReferenceContent);
                sb.AppendLine();
            }

            sb.AppendLine("---");
            sb.AppendLine();
        }

        await File.WriteAllTextAsync(
            Path.Combine(contextDir, "step-history.md"), sb.ToString(), cancellationToken);

        logger.LogInformation("Wrote prior step context for card {CardId} ({Count} results)", cardId, contextResults.Count);
    }

    private static bool ShouldIncludeStepResultInAgentContext(StepResultRecord result)
    {
        // R1: nothing an untrusted step produced reaches a later agent through step-history.md or {StepHistory}.
        if (result.Untrusted)
            return false;

        if (result.CandidateGroupId is not null || result.CandidateIndex is not null)
            return false;

        if (result.StepName.Contains(":cand-", StringComparison.OrdinalIgnoreCase))
            return false;

        if (result.StepName.EndsWith(":evaluator", StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    internal static async Task<string> ResolveStepTaskPromptAsync(
        WorkflowStep step, string worktreePath, BoardCard card, string? configDirectory, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? extraContext = null)
    {
        string template;

        if (step.TaskPromptFile is not null)
        {
            var basePath = configDirectory ?? worktreePath;
            var path = Path.GetFullPath(Path.Combine(basePath, step.TaskPromptFile));
            if (!File.Exists(path))
                throw new FileNotFoundException(
                    $"Task prompt file not found: {path} (configured as '{step.TaskPromptFile}' for step '{step.Name}')",
                    path);
            template = await File.ReadAllTextAsync(path, cancellationToken);
        }
        else
        {
            template = step.TaskPrompt ?? "";
        }

        return ResolvePromptPlaceholders(template, card, extraContext);
    }

    private static string BuildCommentPrefix(WorkflowState state, WorkflowConfig config, AgentIdentity identity, string? roleOverride = null, string? providerKey = null, string? model = null)
    {
        var activeStateName = state.Name;

        // For multi-step states, prefer the explicit per-step role; otherwise fall back to
        // the first step's role, then the legacy state-level role.
        var roleName = roleOverride
            ?? (state.Steps is { Count: > 0 } ? state.Steps[0].Role : state.Role)
            ?? "agent";
        var agentName = identity.FormatAgentName(providerKey, model);
        return $"**{roleName} in {activeStateName} ({agentName}):**";
    }

    internal static string FormatUpdateSummary(UpdateProcessingResult result)
    {
        var sb = new StringBuilder("\n\n---\n**Update file actions:**\n");

        foreach (var ticket in result.CreatedTickets)
            sb.AppendLine($"- Created #{ticket.NewCardId} — {ticket.Title}");

        foreach (var comment in result.PostedComments)
            sb.AppendLine($"- Posted cross-card comment on #{comment.TargetCardId}");

        foreach (var link in result.AppliedDependencyLinksList)
            sb.AppendLine($"- Dependency {link.Operation}: #{link.BlockedCardId} blocked by #{link.BlockerCardId}");

        foreach (var failure in result.FailedDependencyLinksList)
            sb.AppendLine($"- Dependency {failure.Operation} failed: #{failure.BlockedCardId} blocked by #{failure.BlockerCardId} — {failure.Error}");

        return sb.ToString();
    }

    internal static string FormatComment(AgentResult result, string? gitNote = null, bool includeConversationLog = true)
    {
        var comment = result.Outcome switch
        {
            AgentOutcome.COMPLETE => $"## Agent Complete\n\n{result.Detail ?? "Task completed successfully."}",
            AgentOutcome.NEEDS_INFO => FormatQuestionsComment(result),
            AgentOutcome.ERROR => $"## Agent Error\n\n{result.Detail ?? "The agent returned ERROR with no detail. This may indicate a timeout, budget exhaustion, or a failure to produce structured output."}",
            _ => $"## Agent: {result.Outcome}\n\n{result.Detail ?? ""}"
        };

        if (!string.IsNullOrEmpty(gitNote))
            comment += $"\n\n---\n{gitNote}";

        // Conversation log: include in comment only when no DB is available (includeConversationLog = true)
        if (includeConversationLog && !string.IsNullOrEmpty(result.ConversationLog))
        {
            var log = result.ConversationLog.Length > 50_000
                ? result.ConversationLog[..50_000] + "\n...[truncated]"
                : result.ConversationLog;
            comment += $"\n\n<details>\n<summary>Agent conversation log</summary>\n\n{log}\n\n</details>";
        }

        return comment;
    }

    private static string FormatQuestionsComment(AgentResult result)
    {
        var sb = new StringBuilder("## Questions\n\nThe agent needs more information:\n\n");

        if (result.Questions is { Count: > 0 })
        {
            foreach (var q in result.Questions)
            {
                sb.AppendLine(q.Header is null ? $"- **{q.Question}**" : $"- **{q.Header}: {q.Question}**");
                if (q.Context is not null)
                    sb.AppendLine($"  {q.Context}");
                foreach (var o in q.EffectiveOptions)
                {
                    sb.AppendLine($"  - {(o.Recommended ? "(Recommended) " : "")}{o.Label}{(o.Description is null ? "" : $": {o.Description}")}");
                    if (o.Pros is { Count: > 0 }) sb.AppendLine($"    - Pros: {string.Join("; ", o.Pros)}");
                    if (o.Cons is { Count: > 0 }) sb.AppendLine($"    - Cons: {string.Join("; ", o.Cons)}");
                    if (o.Ramifications is not null) sb.AppendLine($"    - Then: {o.Ramifications}");
                }
            }
        }

        if (result.Detail is not null)
            sb.AppendLine($"\n{result.Detail}");

        return sb.ToString();
    }

    internal static async Task<string> ResolveSystemPromptFileAsync(
        WorkflowRole role, string roleName, string worktreePath, string? configDirectory, CancellationToken cancellationToken)
    {
        if (role.SystemPromptFile is not null)
        {
            var basePath = configDirectory ?? worktreePath;
            var path = Path.GetFullPath(Path.Combine(basePath, role.SystemPromptFile));
            if (!File.Exists(path))
                throw new FileNotFoundException(
                    $"System prompt file not found: {path} (configured as '{role.SystemPromptFile}' for role '{roleName}')",
                    path);
            return path;
        }

        if (string.IsNullOrWhiteSpace(role.SystemPrompt))
            throw new InvalidOperationException(
                $"Role '{roleName}' has no SystemPromptFile and no inline SystemPrompt.");

        var tempPath = Path.Combine(worktreePath, ".aiboard", $"system-prompt-{roleName}.md");
        Directory.CreateDirectory(Path.GetDirectoryName(tempPath)!);
        await File.WriteAllTextAsync(tempPath, role.SystemPrompt, cancellationToken);
        return tempPath;
    }

    internal static async Task<string> ResolveTaskPromptAsync(
        WorkflowState state, string worktreePath, BoardCard card, string? configDirectory, CancellationToken cancellationToken)
    {
        string template;

        if (state.TaskPromptFile is not null)
        {
            var basePath = configDirectory ?? worktreePath;
            var path = Path.GetFullPath(Path.Combine(basePath, state.TaskPromptFile));
            if (!File.Exists(path))
                throw new FileNotFoundException(
                    $"Task prompt file not found: {path} (configured as '{state.TaskPromptFile}' for state '{state.Name}')",
                    path);
            template = await File.ReadAllTextAsync(path, cancellationToken);
        }
        else
        {
            template = state.TaskPrompt ?? "";
        }

        return ResolvePromptPlaceholders(template, card);
    }

    internal static string ResolvePromptPlaceholders(
        string template, BoardCard card,
        IReadOnlyDictionary<string, string>? extraContext = null)
    {
        return PlaceholderRegex.Replace(template, match =>
        {
            var key = match.Groups[1].Value;
            return key switch
            {
                "TaskName" => card.Title,
                "TaskId" => card.Id,
                _ => extraContext is not null && extraContext.TryGetValue(key, out var value)
                    ? value
                    : match.Value
            };
        });
    }
}

public sealed record AgentRunResult(
    AgentOutcome Outcome,
    string? ErrorDetail,
    IReadOnlyList<AgentQuestion>? Questions = null,
    bool RunAgain = false, // the card stays where it is on purpose and should run again now
    bool Held = false); // P4-2: quota changed after selection and this worker can't run the card: nothing ran, the claim is released
