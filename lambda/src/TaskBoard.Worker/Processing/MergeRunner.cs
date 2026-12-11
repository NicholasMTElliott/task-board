using System.Text;
using TaskBoard.Board.Claims;
using TaskBoard.Board.Events;
using TaskBoard.Board.Steps;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Processing;

public sealed class MergeRunner(
    ITaskBoardClient boardClient,
    GitWorkspaceManager gitWorkspaceManager,
    WorkflowConfig workflowConfig,
    AgentIdentity agentIdentity,
    ICrossReferenceResolver crossReferenceResolver,
    IAgentExecutorResolver executorResolver,
    ILogger<MergeRunner> logger,
    DependencyGuard? dependencyGuard = null,
    ICardEvents? cardEvents = null,
    PgStepStore? stepStore = null)
{
    private readonly ICardEvents _events = cardEvents ?? NullCardEvents.Instance;
    private const int DefaultMaxRetries = 3;

    public async Task<AgentRunResult> ExecuteAsync(
        string cardId, string boardId, string workspacePath, CancellationToken cancellationToken)
    {
        var runId = $"merge-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Random.Shared.Next(0x10000):x4}";

        using (logger.BeginScope(new Dictionary<string, object>
        {
            ["AgentName"] = agentIdentity.DisplayName,
            ["RunId"] = runId
        }))
        {

        logger.LogInformation("Starting merge run {RunId} for card {CardId}", runId, cardId);

        // 1. Fetch card and validate state
        var cards = await boardClient.GetBoardCardsAsync(boardId, cancellationToken, workflowConfig.GetPollingExcludedColumnNames());
        var card = cards.FirstOrDefault(c => c.Id == cardId);
        if (card is null)
        {
            logger.LogError("Card {CardId} not found on board {BoardId}", cardId, boardId);
            return new AgentRunResult(AgentOutcome.ERROR, "Card not found on board");
        }

        var state = workflowConfig.ResolveState(card);
        if (state is null)
        {
            logger.LogError("Card {CardId} is in column {ColumnId} which is not in workflow config", cardId, card.ColumnId);
            return new AgentRunResult(AgentOutcome.ERROR, "Card column not in workflow config");
        }

        if (!string.Equals(state.GateType, GateTypes.SystemMerge, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogError("Card {CardId} is in state {State} with gateType {GateType}, expected system_merge",
                cardId, state.Name, state.GateType);
            return new AgentRunResult(AgentOutcome.ERROR, $"State {state.Name} is not a system_merge state");
        }

        if (dependencyGuard is not null)
        {
            var dependencyResult = await dependencyGuard.CheckAsync(
                card, state, "merge", cancellationToken);
            if (dependencyResult.IsBlocked)
            {
                var blockers = string.Join(", ", dependencyResult.UnresolvedBlockers.Select(b => $"#{b.CardId}"));
                return new AgentRunResult(
                    AgentOutcome.NEEDS_INFO,
                    $"Card is blocked by unresolved dependencies: {blockers}");
            }
        }

        var maxRetries = ParseMaxRetries(state.ProviderParams);

        // 2. (no move: the card stays in its column while the claim marks it as being worked)

        // 3. Find the work branch
        var workBranch = await gitWorkspaceManager.FindBranchByPrefixAsync(workspacePath, cardId, cancellationToken);
        if (workBranch is null)
        {
            // A worker may have died after pushing the merge and deleting the branch, before the transition.
            // For a card with steps the receipt must cover the current accepted tip and no step may be open.
            var (isStepCard, receiptExpected) = await ReceiptExpectationAsync(cardId, cancellationToken);
            if ((!isStepCard || receiptExpected is not null)
                && await FindVerifiedMergeReceiptAsync(cardId, workspacePath, cancellationToken, isStepCard, receiptExpected) is { } receipt)
            {
                var done = $"The merge of this card was already pushed (merge commit `{receipt.Sha}` is on `{receipt.Branch}`). Finishing the transition.";
                logger.LogInformation("Card {CardId}: merge receipt {Sha} is on {Branch}; completing", cardId, receipt.Sha, receipt.Branch);
                await PostComment(cardId, done, card, state, runId, cancellationToken);
                await TransitionBestEffort(cardId, state, TransitionKeys.Complete, cancellationToken);
                return new AgentRunResult(AgentOutcome.COMPLETE, done);
            }
            var detail = $"No branch found for card {cardId}. The work branch may have been deleted or the card may not have gone through implementation.";
            logger.LogError("No branch found for card {CardId}", cardId);
            await PostCommentBestEffort(cardId, state, runId, detail, cancellationToken);
            await TransitionBestEffort(cardId, state, TransitionKeys.Error, cancellationToken);
            return new AgentRunResult(AgentOutcome.ERROR, detail);
        }

        try
        {
            // 4. Fetch latest remote state
            await gitWorkspaceManager.FetchAsync(workspacePath, cancellationToken);

            // 5. Detect default branch (honour rerun.defaultBranch override)
            var defaultBranch = await gitWorkspaceManager.GetDefaultBranchAsync(
                workspacePath, cancellationToken, workflowConfig.Rerun?.DefaultBranch);
            logger.LogInformation("Default branch: {DefaultBranch}, work branch: {WorkBranch}", defaultBranch, workBranch);

            // 5b. Step guard (D14): only the last accepted step commit may merge. Merge that SHA, not the ref.
            string? expectedSha = null;

            async Task<bool> IsMergedAsync() => expectedSha is null
                ? await gitWorkspaceManager.IsAncestorAsync(workspacePath, workBranch, defaultBranch, cancellationToken)
                : await gitWorkspaceManager.IsCommitOnRemoteBranchAsync(workspacePath, expectedSha, defaultBranch, cancellationToken);

            // Runs the whole step guard (chain, tip, self-heal) and the already-merged check. Returns a finished result
            // (refusal, or nothing left to merge), or null when the merge should go ahead with expectedSha. Runs before
            // every merge attempt, so a retry never merges on an old verdict.
            async Task<AgentRunResult> FinishAsync(AgentRunResult finished)
            {
                if (finished.Outcome == AgentOutcome.COMPLETE)
                {
                    await PostComment(cardId, finished.ErrorDetail ?? "Already merged.", card, state, runId, cancellationToken);
                    await TransitionBestEffort(cardId, state, TransitionKeys.Complete, cancellationToken);
                }
                else
                {
                    await PostCommentBestEffort(cardId, state, runId, finished.ErrorDetail ?? "Not merged.", cancellationToken);
                    await TransitionBestEffort(cardId, state, TransitionKeys.Error, cancellationToken);
                }
                return finished;
            }

            // A Git failure while reading the remote state is a refusal (Error), never something the generic retry
            // handler swallows. Caller cancellation still propagates.
            async Task<AgentRunResult?> GuardAsync(bool refetch = false)
            {
                expectedSha = null;
                try
                {
                    if (refetch) await gitWorkspaceManager.FetchAsync(workspacePath, cancellationToken);
                    if (stepStore is null)
                        logger.LogDebug("No step store: the step commit guard is off");
                    else if (long.TryParse(cardId, out var numericCardId))
                    {
                        var guard = await CheckStepGuardAsync(numericCardId, cardId, workBranch, workspacePath, defaultBranch, cancellationToken);
                        if (guard.Done is { } finished) return await FinishAsync(finished);
                        expectedSha = guard.Expected;
                    }

                    // 6. Check if already merged. The receipt is written before the branch goes, here too.
                    if (await IsMergedAsync())
                    {
                        logger.LogInformation("Branch {WorkBranch} already merged into {DefaultBranch}", workBranch, defaultBranch);
                        var mergedTip = expectedSha ?? await TryResolveSha(workspacePath, $"refs/remotes/origin/{workBranch}", cancellationToken);
                        var receipt = mergedTip is not null && await WriteReceiptAsync(cardId, state, runId, mergedTip, defaultBranch, expectedSha,
                            $"Merge receipt: `{mergedTip}` is already on `{defaultBranch}`.", cancellationToken);
                        var deleted = receipt && await CleanupBranchesAsync(workspacePath, workBranch, expectedSha, cancellationToken);
                        var detail = $"Branch `{workBranch}` is already merged into `{defaultBranch}`. "
                            + (deleted ? "Cleaned up branches." : $"The branch `{workBranch}` was kept ({(receipt ? "it could not be deleted safely" : "no receipt could be saved")}).");
                        await PostComment(cardId, detail, card, state, runId, cancellationToken);
                        await TransitionBestEffort(cardId, state, TransitionKeys.Complete, cancellationToken);
                        return new AgentRunResult(AgentOutcome.COMPLETE, detail);
                    }
                    return null;
                }
                catch (GitOperationException ex)
                {
                    logger.LogWarning(ex, "Card {CardId}: Git could not read the remote state; refusing to merge", cardId);
                    return await FinishAsync(new AgentRunResult(AgentOutcome.ERROR,
                        $"Not merged. Git could not read the branch or its history from origin: {ex.Message}"));
                }
            }

            if (await GuardAsync() is { } early) return early;

            // 7. Retry loop
            var guardedAfterPush = false;
            for (var attempt = 1; attempt <= maxRetries; attempt++)
            {
                logger.LogInformation("Merge attempt {Attempt}/{MaxRetries} for card {CardId}",
                    attempt, maxRetries, cardId);

                var mergeBranch = $"merge/{cardId}";
                var mergePath = gitWorkspaceManager.ResolveWorktreePath(workspacePath, mergeBranch);

                try
                {
                    // A retry starts from fresh remote state and the full guard, whatever made the last attempt fail
                    // (after a rejected push this was already done below).
                    if (attempt > 1 && !guardedAfterPush)
                    {
                        if (await GuardAsync(refetch: true) is { } retryDone) return retryDone;
                    }
                    guardedAfterPush = false;

                    // A leftover merge worktree (a stopped run, or a failed attempt) still has the merge branch checked
                    // out, and git will not delete a checked-out branch: remove the registration first.
                    if (Directory.Exists(mergePath))
                        await CleanupMergeWorktreeAsync(workspacePath, mergePath, mergeBranch, cancellationToken);

                    // Clean up stale merge branch if it exists
                    await DeleteLocalBranchBestEffort(workspacePath, mergeBranch, cancellationToken);

                    // Create temp worktree from origin/{defaultBranch}
                    await CreateMergeWorktreeAsync(workspacePath, mergePath, mergeBranch, defaultBranch, cancellationToken);

                    // Merge work branch
                    var mergeMessage = $"Merge #{cardId}: {card.Title}";
                    var mergeResult = await gitWorkspaceManager.MergeNoFfAsync(
                        mergePath, expectedSha ?? $"origin/{workBranch}", mergeMessage, cancellationToken);

                    if (mergeResult == MergeStatus.Conflict)
                    {
                        logger.LogInformation("Merge conflicts between {WorkBranch} and {DefaultBranch} — attempting resolution",
                            workBranch, defaultBranch);

                        // Attempt merge resolution via agent before giving up
                        var resolved = await TryResolveMergeConflictsAsync(
                            mergePath, cardId, card, workBranch, defaultBranch, mergeMessage, cancellationToken);

                        if (!resolved)
                        {
                            try { await gitWorkspaceManager.AbortMergeAsync(mergePath, cancellationToken); }
                            catch (GitOperationException) { /* best effort */ }
                            await CleanupMergeWorktreeAsync(workspacePath, mergePath, mergeBranch, cancellationToken);

                            var transitionKey = state.Transitions.ContainsKey(TransitionKeys.MergeConflict)
                                ? TransitionKeys.MergeConflict
                                : TransitionKeys.Error;

                            var detail = $"Merge conflicts between `{workBranch}` and `{defaultBranch}` could not be resolved automatically.";
                            // A failure is a "result" event like every other merge refusal, so the page's Error headline finds it.
                            await PostCommentBestEffort(cardId, state, runId, detail, cancellationToken);
                            await TransitionBestEffort(cardId, state, transitionKey, cancellationToken);
                            return new AgentRunResult(AgentOutcome.ERROR, detail);
                        }

                        logger.LogInformation("Merge conflicts resolved by agent for {WorkBranch}", workBranch);
                    }

                    // Push merge result to main
                    var pushResult = await gitWorkspaceManager.PushRefAsync(
                        workspacePath, mergeBranch, defaultBranch, cancellationToken);

                    if (pushResult == PushStatus.Success)
                    {
                        logger.LogInformation("Successfully merged and pushed {WorkBranch} into {DefaultBranch}",
                            workBranch, defaultBranch);
                        // The receipt must be durable before the work branch goes: a successor that finds no branch
                        // uses it to finish the transition instead of reporting an error.
                        var mergedSha = await gitWorkspaceManager.GetCurrentShaAsync(mergePath, cancellationToken);
                        var receiptWritten = mergedSha is not null && await WriteReceiptAsync(cardId, state, runId, mergedSha, defaultBranch,
                            expectedSha, $"Merge receipt: `{mergedSha}` pushed to `{defaultBranch}`.", cancellationToken);
                        await CleanupMergeWorktreeAsync(workspacePath, mergePath, mergeBranch, cancellationToken);
                        var branchDeleted = receiptWritten && await CleanupBranchesAsync(workspacePath, workBranch, expectedSha, cancellationToken);

                        var detail = $"Merged `{workBranch}` into `{defaultBranch}` and pushed to origin.\n"
                            + (branchDeleted
                                ? $"Remote branch `{workBranch}` deleted."
                                : $"Remote branch `{workBranch}` was kept ({(receiptWritten ? "it moved since the merge was checked, or could not be deleted" : "no receipt could be saved")}).");
                        await PostComment(cardId, detail, card, state, runId, cancellationToken);
                        await TransitionBestEffort(cardId, state, TransitionKeys.Complete, cancellationToken);
                        return new AgentRunResult(AgentOutcome.COMPLETE, detail);
                    }

                    // Push failed (non-fast-forward) — retry
                    logger.LogWarning("Push failed for card {CardId} (main advanced), attempt {Attempt}/{MaxRetries}",
                        cardId, attempt, maxRetries);
                    await CleanupMergeWorktreeAsync(workspacePath, mergePath, mergeBranch, cancellationToken);
                    // Reconcile now, also after the last rejection: someone else may have merged it (COMPLETE), or the
                    // branch may have moved (refused). Step cards run the full guard.
                    if (await GuardAsync(refetch: true) is { } reconciled) return reconciled;
                    guardedAfterPush = true;
                }
                catch (OperationCanceledException) { throw; }
                catch (AgentEnvironmentUnavailableException)
                {
                    // The card stays and the poller retries later: do not leave this attempt's temporary
                    // worktree and merge branch behind to collide with the next one.
                    await CleanupMergeWorktreeAsync(workspacePath, mergePath, mergeBranch, CancellationToken.None);
                    throw;
                }
                catch (Exception ex) when (attempt < maxRetries
                    && ex is not SecretLeakException and not AgentEnvironmentUnavailableException)
                {
                    // Unexpected error during this attempt — clean up and retry
                    logger.LogWarning(ex, "Merge attempt {Attempt} failed unexpectedly for card {CardId}, will retry",
                        attempt, cardId);
                    await CleanupMergeWorktreeAsync(workspacePath, mergePath, mergeBranch, cancellationToken);
                }
            }

            // Exhausted retries
            var exhaustedDetail = $"Failed to merge after {maxRetries} attempts (main keeps advancing).";
            logger.LogError("Exhausted {MaxRetries} merge retries for card {CardId}", maxRetries, cardId);
            await PostCommentBestEffort(cardId, state, runId, exhaustedDetail, cancellationToken);
            await TransitionBestEffort(cardId, state, TransitionKeys.Error, cancellationToken);
            return new AgentRunResult(AgentOutcome.ERROR, exhaustedDetail);
        }
        catch (OperationCanceledException) { throw; }
        catch (AgentEnvironmentUnavailableException) { throw; } // the card stays in its column; the poller backs off
        catch (Exception ex)
        {
            logger.LogError(ex, "Merge failed for card {CardId}: {Message}", cardId, ex.Message);
            await PostCommentBestEffort(cardId, state, runId, $"Merge error: {ex.Message}", cancellationToken);
            await TransitionBestEffort(cardId, state, TransitionKeys.Error, cancellationToken);
            return new AgentRunResult(AgentOutcome.ERROR, ex.Message);
        }
        } // using logger scope
    }

    /// <summary>
    /// D14. For a card with steps, the branch tip on origin must be the last accepted step commit. A stale tip the worker
    /// made itself is pushed back to the expected commit; anything else refuses. Returns the commit to merge, or a
    /// finished result (refusal, or a merge already received).
    /// </summary>
    private async Task<(AgentRunResult? Done, string? Expected)> CheckStepGuardAsync(
        long numericCardId, string cardId, string workBranch, string workspacePath, string defaultBranch, CancellationToken ct)
    {
        var plan = await stepStore!.GetMergeExpectationAsync(numericCardId, ct);
        if (!plan.HasStepRows) return (null, null); // classic card: no step data

        static AgentRunResult Refuse(string text) => new(AgentOutcome.ERROR, text);

        if (!plan.HasLiveSteps)
            return (Refuse("Not merged. This card's steps are out of date; re-run the contract."), null);
        if (plan.UnacceptedLabel is { } open)
            return (Refuse($"Not merged. Step {open} is not accepted yet. Accept or finish it, then approve again."), null);
        if (plan.Problem is { } broken)
            return (Refuse($"Not merged. The accepted steps do not form a chain: {broken}"), null);
        if (plan.ExpectedSha is not { } expected || plan.FirstBase is not { } firstBase)
            return (Refuse("Not merged. The card has steps but no starting commit or accepted step commit is recorded."), null);

        // The first step must start on the default branch, so no foreign history rides along.
        try
        {
            await GitWorkspaceManager.RunGitAsync(workspacePath,
                ["merge-base", "--is-ancestor", firstBase, $"origin/{defaultBranch}"], ct);
        }
        catch (GitOperationException)
        {
            return (Refuse($"Not merged. Step {plan.FirstLabel} started from `{firstBase[..Math.Min(12, firstBase.Length)]}`, which is not on `{defaultBranch}`."), null);
        }

        // Git must agree with the record: each accepted commit's first parent is the base its attempt recorded
        // (an intervening commit would ride along in a merge of the SHA even if the net diff hides it).
        foreach (var link in plan.AcceptedLinks.Where(l => l.Commit is not null))
        {
            string? parent;
            var commit = link.Commit!;
            try
            {
                var (_, p, _) = await GitWorkspaceManager.RunGitAsync(workspacePath, ["rev-parse", "--verify", "-q", $"{commit}^"], ct);
                parent = p.Trim();
            }
            catch (GitOperationException) { parent = null; }
            if (!string.Equals(parent, link.Base, StringComparison.OrdinalIgnoreCase))
                return (Refuse($"Not merged. Step {link.Label}: its commit `{commit[..Math.Min(12, commit.Length)]}` does not sit directly on its recorded start `{link.Base[..Math.Min(12, link.Base.Length)]}` "
                    + $"(its parent is {(parent is null ? "unknown here" : "`" + parent[..Math.Min(12, parent.Length)] + "`")}). History that nobody reviewed may be in between."), null);
        }

        // Presence and tip come from origin itself, not from a tracking ref a fetch without pruning can leave behind.
        // A failed lookup throws (the caller reports an error); an empty answer means the branch is gone.
        var remoteRef = $"origin/{workBranch}";
        var (_, listed, _) = await GitWorkspaceManager.RunGitAsync(workspacePath, ["ls-remote", "origin", $"refs/heads/{workBranch}"], ct, 120);
        string? actual = listed.Split('\t', '\n')[0].Trim();
        if (actual.Length == 0) actual = null;

        var shortExpected = expected[..Math.Min(12, expected.Length)];
        var fix = $"Push `{shortExpected}` to the branch or re-run the step, then approve again.";
        if (actual is null)
        {
            if (await FindVerifiedMergeReceiptAsync(cardId, workspacePath, ct, requireExpected: true, expected) is { } receipt)
                return (new AgentRunResult(AgentOutcome.COMPLETE,
                    $"The merge of this card was already pushed (merge commit `{receipt.Sha}` is on `{receipt.Branch}`). Finishing the transition."), null);
            return (Refuse($"Not merged: `{remoteRef}` does not exist, but the last accepted step commit is `{shortExpected}`. "
                + "The branch has no accepted work on the remote. " + fix), null);
        }

        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            var message = $"Not merged: `{remoteRef}` is at `{actual[..Math.Min(12, actual.Length)]}`, but the last accepted step commit is `{shortExpected}`. "
                + "The branch has work nobody accepted, or is missing accepted work. " + fix;
            if (!plan.OwnedShas.Contains(actual) || !await CommitExistsLocallyAsync(workspacePath, expected, ct))
                return (Refuse(message), null);

            // A stale tip the worker made itself (an unaccepted or lost attempt): put the accepted commit back.
            try
            {
                await GitWorkspaceManager.RunGitAsync(workspacePath,
                    ["push", $"--force-with-lease=refs/heads/{workBranch}:{actual}", "origin", $"{expected}:refs/heads/{workBranch}"], ct, 120);
                logger.LogWarning("Card {CardId}: reset {Ref} from {Actual} to the accepted step commit {Expected}", cardId, remoteRef, actual, expected);
            }
            catch (GitOperationException ex)
            {
                logger.LogWarning(ex, "Could not push the accepted step commit to {Ref}", remoteRef);
                return (Refuse(message), null);
            }
        }
        return (null, expected);
    }

    private static async Task<bool> CommitExistsLocallyAsync(string repoPath, string sha, CancellationToken ct)
    {
        try
        {
            await GitWorkspaceManager.RunGitAsync(repoPath, ["cat-file", "-e", $"{sha}^{{commit}}"], ct);
            return true;
        }
        catch (GitOperationException) { return false; }
    }

    private async Task CreateMergeWorktreeAsync(
        string repoPath, string mergePath, string mergeBranch, string defaultBranch,
        CancellationToken cancellationToken)
    {
        var fullMergePath = Path.GetFullPath(mergePath);

        // Clean up stale directory if it exists
        if (Directory.Exists(fullMergePath))
        {
            logger.LogWarning("Stale merge worktree at {Path} — removing", fullMergePath);
            Directory.Delete(fullMergePath, recursive: true);
            try { await GitWorkspaceManager.RunWorktreeGitAsync(repoPath, ["worktree", "prune"], cancellationToken); }
            catch (GitOperationException) { /* best effort */ }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(fullMergePath)!);

        await GitWorkspaceManager.RunWorktreeGitAsync(repoPath,
            ["worktree", "add", fullMergePath, "-b", mergeBranch, $"origin/{defaultBranch}"],
            cancellationToken);
    }

    private async Task<bool> TryResolveMergeConflictsAsync(
        string mergePath, string cardId, BoardCard card,
        string workBranch, string defaultBranch, string mergeMessage, CancellationToken cancellationToken)
    {
        var mergeResolution = workflowConfig.MergeResolution;
        if (mergeResolution is null)
        {
            logger.LogWarning("No mergeResolution config — cannot attempt merge conflict resolution");
            return false;
        }

        if (!workflowConfig.Roles.TryGetValue(mergeResolution.Role, out var mergeRole))
        {
            logger.LogError("Merge resolution role {Role} not found in workflow config", mergeResolution.Role);
            return false;
        }

        // Gather conflict file list from the merge worktree
        IReadOnlyList<string> conflictFiles;
        try
        {
            var (_, conflictOutput, _) = await GitWorkspaceManager.RunGitAsync(mergePath,
                ["diff", "--name-only", "--diff-filter=U"], cancellationToken);
            conflictFiles = conflictOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(f => f.Trim()).ToArray();
        }
        catch (GitOperationException ex)
        {
            logger.LogWarning(ex, "Failed to enumerate conflict files — skipping resolution");
            return false;
        }

        try
        {
            var systemPromptPath = await AgentRunner.ResolveSystemPromptFileAsync(
                mergeRole, mergeResolution.Role, mergePath, workflowConfig.ConfigDirectory, cancellationToken);

            var taskPrompt = BuildMergeResolutionTaskPrompt(workBranch, defaultBranch, conflictFiles);

            var context = new AgentExecutionContext(
                TargetCardId: cardId,
                TargetCardTitle: card.Title,
                WorkspacePath: mergePath,
                TaskPrompt: taskPrompt,
                SystemPromptFilePath: systemPromptPath,
                Model: mergeRole.Model,
                ProviderParams: mergeResolution.ProviderParams,
                CommentsFilePath: null,
                BuiltInTools: mergeRole.EffectiveBuiltInTools);

            logger.LogInformation("Running merge resolution agent for card {CardId} ({ConflictCount} conflicts)",
                cardId, conflictFiles.Count);

            var mergeExecutor = executorResolver.Resolve(mergeRole.Provider);
            var result = await SecretTripwire.GuardAgentCallAsync(
                mergePath, logger, () => mergeExecutor.ExecuteAsync(context, cancellationToken), cancellationToken);

            if (result.Outcome == AgentOutcome.COMPLETE)
            {
                // Agent resolved conflicts — stage and commit the resolution with the message we chose
                // (checked for the token, together with the staged objects, before Git runs).
                await GitWorkspaceManager.RunGitAsync(mergePath, ["add", "."], cancellationToken);
                await gitWorkspaceManager.CommitPreparedMergeAsync(mergePath, mergeMessage, cancellationToken);
                return true;
            }

            logger.LogWarning("Merge resolution agent returned {Outcome} for card {CardId}: {Detail}",
                result.Outcome, cardId, result.Detail);
            return false;
        }
        catch (OperationCanceledException) { throw; }
        // A leaked token or an unusable token file is not a merge conflict: let the caller decide.
        catch (Exception ex) when (ex is SecretLeakException or AgentEnvironmentUnavailableException) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Merge resolution failed for card {CardId} — falling back to conflict transition", cardId);
            return false;
        }
    }

    private static string BuildMergeResolutionTaskPrompt(
        string workBranch, string defaultBranch, IReadOnlyList<string> conflictFiles)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"A merge of `{workBranch}` into `{defaultBranch}` resulted in conflicts.");
        sb.AppendLine();
        sb.AppendLine("Conflicted files:");
        foreach (var f in conflictFiles)
            sb.AppendLine($"- {f}");
        sb.AppendLine();
        sb.AppendLine("Resolve all conflict markers (<<<<<<< / ======= / >>>>>>>), verify the build passes, and confirm the merged result is correct.");
        return sb.ToString();
    }

    /// <summary>
    /// The newest merge receipt on the card whose commit is verifiably on the default branch (after a fetch), or null.
    /// A receipt that cannot be verified (no fetch, unknown commit, branch moved away) counts as none.
    /// </summary>
    private async Task<(string Sha, string Branch)?> FindVerifiedMergeReceiptAsync(
        string cardId, string workspacePath, CancellationToken ct, bool requireExpected = false, string? expected = null)
    {
        try
        {
            var events = await _events.ListAsync(cardId, ct);
            // For a card with steps the receipt must name the accepted tip it merged (expected_sha), so a receipt
            // from an earlier round of work never certifies newer work.
            var receipt = events.LastOrDefault(e => e.Kind == CardEventKind.Run
                && e.Data.TryGetValue("merge_receipt", out var r) && r == "true" && e.Data.ContainsKey("merged_sha")
                && (!requireExpected || (expected is not null
                    && e.Data.TryGetValue("expected_sha", out var tip) && string.Equals(tip, expected, StringComparison.OrdinalIgnoreCase))));
            if (receipt is null) return null;
            var sha = receipt.Data["merged_sha"];
            await gitWorkspaceManager.FetchAsync(workspacePath, ct);
            if (requireExpected)
            {
                // The merged commit must actually contain the accepted tip.
                try { await GitWorkspaceManager.RunGitAsync(workspacePath, ["merge-base", "--is-ancestor", expected!, sha], ct); }
                catch (GitOperationException) { return null; }
            }
            var branch = await gitWorkspaceManager.GetDefaultBranchAsync(workspacePath, ct, workflowConfig.Rerun?.DefaultBranch);
            return await gitWorkspaceManager.IsCommitOnRemoteBranchAsync(workspacePath, sha, branch, ct) ? (sha, branch) : null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not verify a merge receipt for card {CardId}", cardId);
            return null;
        }
    }

    /// <summary>(isStepCard, the accepted tip a receipt must cover, or null when no receipt may be trusted).</summary>
    private async Task<(bool IsStepCard, string? Expected)> ReceiptExpectationAsync(string cardId, CancellationToken ct)
    {
        if (stepStore is null || !long.TryParse(cardId, out var id)) return (false, null);
        var plan = await stepStore.GetMergeExpectationAsync(id, ct);
        if (!plan.HasStepRows) return (false, null);
        return (true, plan.HasLiveSteps && plan.UnacceptedLabel is null && plan.Problem is null ? plan.ExpectedSha : null);
    }

    /// <summary>Saves the merge receipt (a run event). Returns false, after a warning, when it could not be saved.</summary>
    private async Task<bool> WriteReceiptAsync(string cardId, WorkflowState state, string runId, string sha, string defaultBranch,
        string? expectedSha, string text, CancellationToken ct)
    {
        try
        {
            var data = new Dictionary<string, string>
            {
                ["merged_sha"] = sha, ["merge_receipt"] = "true", ["branch"] = defaultBranch,
            };
            if (expectedSha is not null) data["expected_sha"] = expectedSha;
            await _events.AddAsync(new CardEvent(cardId, CardEventKind.Run, text,
                State: state.Name, RunId: runId, Outcome: "merge_receipt", Data: data), ct);
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record the merge receipt for card {CardId}; keeping the work branch", cardId);
            return false;
        }
    }

    private async Task<string?> TryResolveSha(string repoPath, string rev, CancellationToken ct)
    {
        try
        {
            var (_, sha, _) = await GitWorkspaceManager.RunGitAsync(repoPath, ["rev-parse", "--verify", "-q", $"{rev}^{{commit}}"], ct);
            return sha.Trim() is { Length: > 0 } s ? s : null;
        }
        catch (GitOperationException) { return null; }
    }

    private async Task CleanupMergeWorktreeAsync(
        string repoPath, string mergePath, string mergeBranch,
        CancellationToken cancellationToken)
    {
        try
        {
            await gitWorkspaceManager.RemoveWorktreeAsync(repoPath, mergeBranch, deleteBranch: true, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to clean up merge worktree {Path}", mergePath);
        }
    }

    /// <summary>
    /// Deletes the work branch after a merge. With <paramref name="leaseSha"/> (cards with steps) the remote delete only
    /// succeeds while the branch is still at that commit, so a push that landed after the guard is never deleted:
    /// the branch is then kept (local copy too) and a warning is logged. The merge itself is already done.
    /// </summary>
    private async Task<bool> CleanupBranchesAsync(
        string repoPath, string workBranch, string? leaseSha, CancellationToken cancellationToken)
    {
        var remoteDeleted = true;
        // Delete remote work branch (best-effort)
        try
        {
            if (leaseSha is null)
                await gitWorkspaceManager.DeleteRemoteBranchAsync(repoPath, workBranch, cancellationToken);
            else
                await GitWorkspaceManager.RunGitAsync(repoPath,
                    ["push", $"--force-with-lease=refs/heads/{workBranch}:{leaseSha}", "origin", $":refs/heads/{workBranch}"], cancellationToken, 120);
            logger.LogInformation("Deleted remote branch {Branch}", workBranch);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to delete remote branch {Branch} (it may already be deleted, or it moved since the merge was checked)", workBranch);
            remoteDeleted = false;
            if (leaseSha is not null) return false;
        }

        // Remove work branch worktree + local branch (best-effort)
        try
        {
            await gitWorkspaceManager.RemoveWorktreeAsync(repoPath, workBranch, deleteBranch: true, cancellationToken);
            logger.LogInformation("Removed worktree and local branch for {Branch}", workBranch);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to clean up work branch worktree for {Branch}", workBranch);
        }
        return remoteDeleted;
    }

    private async Task DeleteLocalBranchBestEffort(
        string repoPath, string branchName, CancellationToken cancellationToken)
    {
        try
        {
            await GitWorkspaceManager.RunWorktreeGitAsync(repoPath, ["branch", "-D", branchName], cancellationToken);
        }
        catch (GitOperationException) { /* branch doesn't exist — fine */ }
    }

    private async Task PostComment(
        string cardId, string detail, BoardCard card, WorkflowState state, string runId,
        CancellationToken cancellationToken)
    {
        var comment = $"**system in Merging ({agentIdentity.DisplayName}):**\n\n## Merge Complete\n\n{detail}";
        await PostMergeRunCommentAsync(cardId, state, runId, "complete", comment, cancellationToken);
    }

    private async Task PostCommentBestEffort(
        string cardId, WorkflowState state, string runId, string detail,
        CancellationToken cancellationToken)
    {
        try
        {
            var comment = $"**system in Merging ({agentIdentity.DisplayName}):**\n\n## Merge Result\n\n{detail}";
            await PostMergeRunCommentAsync(cardId, state, runId, "result", comment, cancellationToken);
        }
        catch (ClaimLostException) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to post merge comment for card {CardId}", cardId);
        }
    }

    private async Task PostMergeRunCommentAsync(
        string cardId,
        WorkflowState state,
        string runId,
        string outcome,
        string body,
        CancellationToken cancellationToken)
    {
        await _events.AddAsync(new CardEvent(cardId, CardEventKind.Run, body,
            State: state.Name, RunId: runId, Outcome: outcome), cancellationToken);
    }

    private async Task TransitionBestEffort(
        string cardId, WorkflowState state, string outcome,
        CancellationToken cancellationToken)
    {
        if (!state.Transitions.TryGetValue(outcome, out var target))
        {
            logger.LogWarning("No {Outcome} transition defined for state {State}", outcome, state.Name);
            return;
        }

        try
        {
            await TransitionExecutor.ExecuteAsync(cardId, target, boardClient, logger, cancellationToken,
                crossRefResolver: crossReferenceResolver, workflowConfig: workflowConfig, cardEvents: _events);
            logger.LogInformation("Executed {Outcome} transition actions for card {CardId}", outcome, cardId);
        }
        catch (ClaimLostException) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to execute transition actions for card {CardId} ({Outcome})", cardId, outcome);
        }
    }

    private static int ParseMaxRetries(Dictionary<string, string>? providerParams)
    {
        if (providerParams is not null
            && providerParams.TryGetValue("maxRetries", out var value)
            && int.TryParse(value, out var parsed)
            && parsed > 0)
        {
            return parsed;
        }

        return DefaultMaxRetries;
    }
}
