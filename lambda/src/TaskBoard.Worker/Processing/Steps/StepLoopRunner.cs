using System.Text.Json;
using System.Text.RegularExpressions;
using TaskBoard.Board.Artifacts;
using TaskBoard.Board.Claims;
using TaskBoard.Board.Events;
using TaskBoard.Board.Steps;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Processing.Steps;

/// <summary>
/// Runs one attempt of a task's current step per pickup (gate type <c>step_loop</c>).
///
/// Flow: find the first step that is not accepted → run the agent on just that step → commit
/// "Step {label}: {title}" → keep the attempt reachable under refs/aiboard/attempts/… → store the
/// diff and the agent's evidence → re-run the step's check in a clean, offline container →
/// present. In checkpoints mode an unflagged step whose check passed (and with no BLOCKER) is
/// accepted automatically and the card stays where it is (<c>RunAgain</c>) for the next step;
/// otherwise the card moves to the review column (the state's NEEDS_INFO target) for the owner.
/// When every step is accepted the state's COMPLETE transition runs.
///
/// A rejected attempt (CYCLE) re-queues the step: the next attempt starts from the step's
/// original base commit, with the owner's note in the prompt.
///
/// The card never leaves the step-loop column while this runs. <see cref="CardClaimGuard"/> claims it
/// before <see cref="ExecuteAsync"/> is called; the claim is the "working" flag. A rate limit or a stop
/// re-queues the attempt and rethrows; the card stays. A dead worker's leftover attempt is re-queued by
/// the next pickup.
/// </summary>
public sealed partial class StepLoopRunner(
    ITaskBoardClient boardClient,
    IAgentExecutorResolver executorResolver,
    TaskFileManager taskFileManager,
    GitWorkspaceManager git,
    WorkflowConfig workflowConfig,
    PgStepStore steps,
    FileArtifactStore artifacts,
    StepCheckRunner checks,
    ILogger<StepLoopRunner> logger,
    ICrossReferenceResolver? crossRefs = null,
    QuestionRecorder? questionRecorder = null,
    ICardEvents? cardEvents = null,
    TaskBoard.Board.Sections.ICardSections? cardSections = null,
    // Quota (P4-3): the step loop has no role fallback of its own; this moves the step's role to a fallback for one pickup.
    IQuotaGate? quotaGate = null)
{
    private readonly ICardEvents _events = cardEvents ?? NullCardEvents.Instance;

    public const string AutoAcceptedBy = "aiboard (auto)";
    private const long MaxPatchBytes = 5L * 1024 * 1024;

    public async Task<AgentRunResult> ExecuteAsync(string cardId, string boardId, string workspacePath, CancellationToken ct)
    {
        var card = await boardClient.GetCardAsync(cardId, ct);
        var (stateKey, state) = ResolveStepLoopState(card);
        if (state is null)
            return new AgentRunResult(AgentOutcome.ERROR, $"Card {cardId} is not in a step_loop state.");
        if (state.Steps is not { Count: > 0 } || !workflowConfig.Roles.TryGetValue(state.Steps[0].Role, out var role))
            return new AgentRunResult(AgentOutcome.ERROR, $"State {state.Name} needs one step with a known role.");
        if (!long.TryParse(cardId, out var id))
            return new AgentRunResult(AgentOutcome.ERROR, "Step loops need a numeric card id (DB board).");
        var loopColumn = workflowConfig.GetEffectiveColumn(stateKey!);

        // P4-3: a role whose provider is out runs on its fallback this pickup (policy `substitute`, or the owner's
        // one-run choice, consumed here under the claim). Said in the history; the attempt records the provider that ran.
        var roleKey = state.Steps[0].Role;
        var plan = quotaGate is null
            ? QuotaRunPlan.None
            : await quotaGate.PlanRunAsync(card, state, $"steploop-{cardId}-{Guid.NewGuid():N}"[..40], ct);
        // P4-2 (H3): held after selection (this worker can run no fallback): no attempt starts; the claim is released by the caller.
        if (plan.IsHeld)
            return new AgentRunResult(AgentOutcome.COMPLETE, QuotaRunPlan.HeldMessage, Held: true);
        using var quotaScope = QuotaRunPlan.Enter(plan);
        if (plan.Swaps.TryGetValue(roleKey, out var swap))
        {
            role = swap.Role;
            await _events.AddAsync(new CardEvent(cardId, CardEventKind.Run,
                AgentRunner.SubstitutionPlanText(roleKey, swap.FromProvider, swap.ToProvider, swap.Reason),
                State: state.Name, Outcome: "substituted",
                Data: new Dictionary<string, string>
                {
                    ["role"] = roleKey, ["from"] = swap.FromProvider, ["to"] = swap.ToProvider, ["reason"] = swap.Reason,
                }), ct);
        }
        return await RunAsync(card, cardId, id, state, role, loopColumn, workspacePath, ct);
    }

    private async Task<AgentRunResult> RunAsync(BoardCard card, string cardId, long id, WorkflowState state, WorkflowRole role,
        string loopColumn, string workspacePath, CancellationToken ct)
    {
        var stepDef = state.Steps![0];
        var current = await steps.GetCurrentStepAsync(id, ct);
        if (current is null)
        {
            var all = await steps.GetStepsAsync(id, includeStale: false, ct);
            if (all.Count == 0)
                return await HaltAsync(cardId, state, TransitionKeys.Error, AgentOutcome.ERROR,
                    "This task has no steps. Approve a contract first.", ct);
            await CommentAsync(cardId, "done", $"All {all.Count} steps accepted.", ct);
            await TransitionAsync(cardId, state, TransitionKeys.Complete, ct);
            return new AgentRunResult(AgentOutcome.COMPLETE, null);
        }

        if (current.Status is StepStatus.Presented or StepStatus.Failed)
        {
            // Waiting on the owner (accept, or reject with a note). Put it back in front of them.
            await TransitionAsync(cardId, state, TransitionKeys.NeedsInfo, ct);
            return new AgentRunResult(AgentOutcome.NEEDS_INFO, $"Step {current.Label} is waiting for the owner.");
        }

        var lastAttempt = current.Attempts.LastOrDefault();
        if (lastAttempt is { Status: StepStatus.Running or StepStatus.Verifying })
        {
            // The requeue leads to a stash and a reset on the reused worktree. If the stopped attempt left the
            // Claude token there (working files or the index), stop here: no requeue, no Git write.
            try
            {
                var reused = await git.FindBranchByPrefixAsync(workspacePath, cardId, ct)
                    ?? (SlugHelper.Sanitize(card.Title) is { Length: > 0 } s ? $"aiboard/{cardId}-{s}" : $"aiboard/{cardId}");
                var reusedPath = git.ResolveWorktreePath(workspacePath, reused);
                if (Directory.Exists(reusedPath))
                    await SecretTripwire.PreGitWriteScanAsync(reusedPath, logger, ct);
            }
            catch (SecretLeakException ex)
            {
                logger.LogError(ex, "Step {Label} on card {CardId}: the Claude token was found in the worktree of a stopped attempt", current.Label, cardId);
                await steps.FailAttemptAfterLeakAsync(lastAttempt.Id, "The worker hit an error: " + ex.Message, CancellationToken.None);
                return await HaltAsync(cardId, state, TransitionKeys.Error, AgentOutcome.ERROR,
                    $"Step {current.Label} failed: {ex.Message}", CancellationToken.None);
            }

            logger.LogWarning("Step {Label} on card {CardId} had an unfinished attempt from a stopped worker; re-queuing", current.Label, cardId);
            await steps.RequeueAsync(lastAttempt.Id, "The worker stopped during this attempt. Retried automatically.", ct);
            current = await steps.GetCurrentStepAsync(id, ct) ?? current;
        }

        // Everything from here on is one attempt. Whatever fails — git, the agent, the commit, the check —
        // the attempt is closed, so nothing is left stuck.
        long? attemptId = null;
        try
        {
            return await RunAttemptAsync(card, cardId, id, state, role, stepDef, current, loopColumn, workspacePath,
                a => attemptId = a, ct);
        }
        catch (SecretLeakException ex)
        {
            // A confirmed leak outranks everything below, cancellation included: it is never a requeue.
            logger.LogError(ex, "Step {Label} on card {CardId} stopped: the Claude token was found", current.Label, cardId);
            // Fail-only and outside the claim fence: if the claim was just taken over, the successor still finds a
            // failed attempt (owner review), never a running one it would requeue and run the agent on again.
            if (attemptId is { } a) await steps.FailAttemptAfterLeakAsync(a, "The worker hit an error: " + ex.Message, CancellationToken.None);
            return await HaltAsync(cardId, state, TransitionKeys.Error, AgentOutcome.ERROR,
                $"Step {current.Label} failed: {ex.Message}", CancellationToken.None);
        }
        catch (RateLimitException)
        {
            if (attemptId is { } a) await steps.RequeueAsync(a, "Rate limited. Will retry when quota returns.", CancellationToken.None);
            throw;
        }
        catch (ResourceBusyException busy)
        {
            // P4-4: every slot of the Claude login (or the local model) is in use. The attempt is requeued; the poller defers the card.
            logger.LogInformation("Card {CardId}: step {Label} waits for a free resource. {Message}", cardId, current.Label, busy.Message);
            if (attemptId is { } a) await steps.RequeueAsync(a, "Waiting for a free agent slot. Will retry.", CancellationToken.None);
            throw;
        }
        catch (AgentEnvironmentUnavailableException ex)
        {
            // Like a rate limit: the card stays, the attempt is requeued, the poller backs off.
            logger.LogError(ex, "The agent environment is unusable for card {CardId}; step {Label} will retry. {Message}",
                cardId, current.Label, ex.Message);
            if (attemptId is { } a) await steps.RequeueAsync(a, "The agent environment (Claude token file or egress proxy) is unusable. Will retry.", CancellationToken.None);
            throw;
        }
        catch (ClaimLostException)
        {
            // Another worker owns the card now: no writes from here. Its pickup requeues the unfinished attempt.
            throw;
        }
        catch (OperationCanceledException)
        {
            if (attemptId is { } a) await steps.RequeueAsync(a, "Stopped before finishing. Will retry.", CancellationToken.None);
            throw;
        }
        catch (Exception ex) when (ct.IsCancellationRequested)
        {
            // The run was cancelled (shutdown or a lost claim) and surfaced as another exception type: not a step failure.
            logger.LogWarning(ex, "Step {Label} on card {CardId} stopped by cancellation", current.Label, cardId);
            throw new OperationCanceledException("The step was cancelled.", ex, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Step {Label} failed on card {CardId}", current.Label, cardId);
            if (attemptId is { } a) await steps.FailAttemptAsync(a, "The worker hit an error: " + ex.Message, CancellationToken.None);
            return await HaltAsync(cardId, state, TransitionKeys.Error, AgentOutcome.ERROR,
                $"Step {current.Label} failed: {ex.Message}", CancellationToken.None);
        }
    }

    /// <summary>The commit the previous live step left (its accepted commit, else its base), or null for the first step.</summary>
    private async Task<string?> PreviousStepTipAsync(long cardId, StepView current, CancellationToken ct)
    {
        var previous = (await steps.GetStepsAsync(cardId, includeStale: false, ct))
            .Where(s => s.Seq < current.Seq).OrderByDescending(s => s.Seq).FirstOrDefault();
        if (previous is null) return null;
        return StepChain.TipAfter(previous)
            ?? throw new InvalidOperationException($"Step {previous.Label} has no recorded commit or base, so step {current.Label} has no starting point.");
    }

    private async Task<bool> HasOriginAsync(string repo, CancellationToken ct)
    {
        var (_, remotes, _) = await GitWorkspaceManager.RunGitAsync(repo, ["remote"], ct);
        return remotes.Split('\n').Any(r => r.Trim() == "origin");
    }

    /// <summary>The default branch name when origin has it (fetched); null when it cannot be told (no origin/HEAD, empty origin).</summary>
    private async Task<string?> TryDefaultBranchAsync(string repo, CancellationToken ct)
    {
        try
        {
            var name = await git.GetDefaultBranchAsync(repo, ct, workflowConfig.Rerun?.DefaultBranch);
            return await TryRevParseAsync(repo, $"refs/remotes/origin/{name}", ct) is not null ? name : null;
        }
        catch (GitOperationException) { return null; }
    }

    private static async Task<string?> TryRevParseAsync(string repo, string rev, CancellationToken ct)
    {
        try
        {
            var (_, sha, _) = await GitWorkspaceManager.RunGitAsync(repo, ["rev-parse", "--verify", "-q", $"{rev}^{{commit}}"], ct);
            return sha.Trim() is { Length: > 0 } s ? s : null;
        }
        catch (GitOperationException) { return null; }
    }

    private static async Task<bool> IsAncestorAsync(string repo, string ancestor, string descendant, CancellationToken ct)
    {
        try { await GitWorkspaceManager.RunGitAsync(repo, ["merge-base", "--is-ancestor", ancestor, descendant], ct); return true; }
        catch (GitOperationException) { return false; }
    }

    /// <summary>
    /// Before a rewind: if HEAD is a commit nobody recorded (not an attempt or base of this card) and not the target,
    /// keep it under <c>refs/aiboard/recovery/{card}/{time}</c> and say so on the card. Nothing committed locally is lost.
    /// </summary>
    private async Task SaveRecoveryRefAsync(string worktree, string target, WorkflowState state, string cardId, long id, CancellationToken ct)
    {
        var head = await git.GetCurrentShaAsync(worktree, ct);
        if (head is null || string.Equals(head, target, StringComparison.OrdinalIgnoreCase)) return;
        var recorded = (await steps.GetStepsAsync(id, includeStale: true, ct)).SelectMany(s => s.Attempts)
            .SelectMany(a => new[] { a.CommitSha, a.BaseSha }).Where(s => s is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (recorded.Contains(head)) return;
        var recovery = $"refs/aiboard/recovery/{cardId}/{DateTime.UtcNow:yyyyMMddHHmmss}";
        await GitWorkspaceManager.RunGitAsync(worktree, ["update-ref", recovery, head], ct);
        logger.LogWarning("Card {CardId}: the worktree held an unrecorded commit {Head}; kept it as {Ref} before rewinding", cardId, head, recovery);
        await _events.AddAsync(new CardEvent(cardId, CardEventKind.Run,
            $"The card's worktree held a commit the worker did not record (`{head[..Math.Min(12, head.Length)]}`). It is kept as `{recovery}` before the step starts from `{target[..Math.Min(12, target.Length)]}`.",
            State: state.Name, Outcome: "warning"), ct);
    }

    /// <summary>Makes sure <paramref name="sha"/> exists in the repository, fetching the live card branch and the pushed attempt refs if it does not.</summary>
    private async Task EnsureCommitLocalAsync(string worktree, string sha, string cardId, string branch, CancellationToken ct)
    {
        async Task<bool> ExistsAsync()
        {
            try { await GitWorkspaceManager.RunGitAsync(worktree, ["cat-file", "-e", $"{sha}^{{commit}}"], ct); return true; }
            catch (GitOperationException) { return false; }
        }
        if (await ExistsAsync()) return;
        // The live branch first (origin may refuse custom refs), then the attempt refs.
        foreach (var refspec in new[] { $"+refs/heads/{branch}:refs/aiboard/fetched/{cardId}", $"+refs/aiboard/attempts/{cardId}/*:refs/aiboard/attempts/{cardId}/*" })
        {
            try { await GitWorkspaceManager.RunGitAsync(worktree, ["fetch", "origin", refspec], ct, 120); }
            catch (GitOperationException ex) { logger.LogWarning(ex, "Could not fetch {Refspec} for card {CardId}", refspec, cardId); }
            if (await ExistsAsync()) return;
        }
        if (!await ExistsAsync())
            throw new InvalidOperationException(
                $"The commit {sha[..Math.Min(12, sha.Length)]} that the previous step left is not in this repository and could not be fetched from origin. No step was started.");
    }

    private async Task<AgentRunResult> RunAttemptAsync(BoardCard card, string cardId, long id, WorkflowState state, WorkflowRole role,
        WorkflowStep stepDef, StepView current, string loopColumn, string workspacePath, Action<long> started, CancellationToken ct)
    {
        // Fresh remote state first: the live card branch (a commit another worker pushed) and the default branch.
        var hasOrigin = await HasOriginAsync(workspacePath, ct);
        if (hasOrigin)
        {
            try { await git.FetchAsync(workspacePath, ct); }
            catch (GitOperationException ex) { logger.LogWarning(ex, "Could not fetch origin before step {Label} of card {CardId}", current.Label, cardId); }
        }
        var existingBranch = await git.FindBranchByPrefixAsync(workspacePath, cardId, ct);
        var branch = existingBranch
            ?? (SlugHelper.Sanitize(card.Title) is { Length: > 0 } slug ? $"aiboard/{cardId}-{slug}" : $"aiboard/{cardId}");
        string? defaultBranch = null;
        if (hasOrigin && await TryDefaultBranchAsync(workspacePath, ct) is { } resolvedDefault) defaultBranch = resolvedDefault;
        string worktree;
        if (existingBranch is null && defaultBranch is not null)
        {
            // A new card branch starts at the fetched default branch, never at the workspace's current HEAD or topic branch.
            try { worktree = await git.CreateWorktreeFromStartPointAsync(workspacePath, branch, $"origin/{defaultBranch}", ct); }
            catch (GitOperationException ex)
            {
                logger.LogWarning(ex, "Could not start {Branch} at origin/{Default}; using the default worktree setup", branch, defaultBranch);
                worktree = await git.CreateWorktreeAsync(workspacePath, branch, ct);
            }
        }
        else
            worktree = await git.CreateWorktreeAsync(workspacePath, branch, ct);

        var n = (current.Attempts.Count == 0 ? 0 : current.Attempts.Max(a => a.N)) + 1;

        // Never destroy changes the worker didn't expect (someone edited the worktree, or a stopped
        // attempt left work behind): stash them, then start clean. .aiboard/ scratch is ignored, not stashed.
        // A reused worktree may hold the Claude token from an earlier attempt: scan before ANY git write
        // (a stash would copy it into repository objects and refs/stash).
        // Working files AND staged blobs, failing closed if Git cannot be read.
        await SecretTripwire.PreGitWriteScanAsync(worktree, logger, ct);

        var (_, dirty, _) = await GitWorkspaceManager.RunGitAsync(worktree, ["status", "--porcelain"], ct);
        if (dirty.Trim().Length > 0)
        {
            await GitWorkspaceManager.RunGitAsync(worktree,
                ["stash", "push", "--include-untracked", "-m", $"aiboard: changes found before step {current.Label} attempt {n} on card {cardId}"], ct);
            logger.LogWarning("Card {CardId}: stashed unexpected changes in {Worktree} before step {Label} attempt {N}",
                cardId, worktree, current.Label, n);
        }

        // CYCLE: every attempt of a step starts from the same base commit.
        var stepBase = current.Attempts.OrderBy(a => a.N).Select(a => a.BaseSha).FirstOrDefault(s => s is not null);
        if (stepBase is not null)
        {
            await SaveRecoveryRefAsync(worktree, stepBase, state, cardId, id, ct);
            await GitWorkspaceManager.RunGitAsync(worktree, ["reset", "--hard", stepBase], ct);
            await GitWorkspaceManager.RunGitAsync(worktree, ["clean", "-fd"], ct);
        }
        else if (await PreviousStepTipAsync(id, current, ct) is { } previousTip)
        {
            // D14: a step's first attempt starts from the commit the previous step left, never from whatever the
            // worktree happens to hold (a fresh clone can get a foreign tip from the remote branch).
            var head = await git.GetCurrentShaAsync(worktree, ct);
            if (!string.Equals(head, previousTip, StringComparison.OrdinalIgnoreCase))
            {
                await EnsureCommitLocalAsync(worktree, previousTip, cardId, branch, ct);
                logger.LogWarning("Card {CardId}: step {Label} would have started from {Head}; starting from the previous step's commit {Tip}",
                    cardId, current.Label, head, previousTip);
                await SaveRecoveryRefAsync(worktree, previousTip, state, cardId, id, ct);
                await GitWorkspaceManager.RunGitAsync(worktree, ["reset", "--hard", previousTip], ct);
                await GitWorkspaceManager.RunGitAsync(worktree, ["clean", "-fd"], ct);
            }
            stepBase = previousTip;
        }
        else if (defaultBranch is not null)
        {
            // The first step must start on the default branch: otherwise every step would pass review and the merge would refuse it.
            var head = await git.GetCurrentShaAsync(worktree, ct);
            if (head is not null && !await IsAncestorAsync(worktree, head, $"refs/remotes/origin/{defaultBranch}", ct))
                throw new InvalidOperationException(
                    $"Step {current.Label} would start from {head[..Math.Min(12, head.Length)]}, which is not on {defaultBranch}. "
                    + $"The card branch {branch} has history that is not on {defaultBranch}. Remove or reset that branch, then run the step again. No step was started.");
        }
        var baseSha = stepBase ?? await git.GetCurrentShaAsync(worktree, ct);

        var ownerNote = current.Attempts.OrderBy(a => a.N).LastOrDefault(a => a.Status == StepStatus.Rejected)?.RejectNote;
        var attemptId = await steps.StartAttemptAsync(current.Id, baseSha, ct);
        started(attemptId);
        logger.LogInformation("Card {CardId}: step {Label} attempt {N} started (base {Base})", cardId, current.Label, n, baseSha);

        await PrepareWorkspaceAsync(worktree, card, current, n, ownerNote, id, ct);
        var prompt = await AgentRunner.ResolveStepTaskPromptAsync(
            stepDef, worktree, card, workflowConfig.ConfigDirectory, ct, PromptContext(current, n, ownerNote));
        var systemPrompt = await AgentRunner.ResolveSystemPromptFileAsync(
            role, stepDef.Role, worktree, workflowConfig.ConfigDirectory, ct);
        var commentsFile = TaskFileManager.GetCommentsFilePath(worktree, card.Id, card.Title);

        // On success or failure, a Claude token the agent left in the worktree stops the attempt
        // (SecretLeakException: the attempt fails, nothing is requeued, committed or stored).
        var executor = executorResolver.Resolve(role.Provider);
        // A quota substitute (P4-3) brings its own params, which overlay the state's.
        IReadOnlyDictionary<string, string>? providerParams = state.ProviderParams;
        if (role.SubstitutedParams is { Count: > 0 } own)
        {
            var merged = new Dictionary<string, string>(state.ProviderParams ?? new Dictionary<string, string>(), StringComparer.Ordinal);
            foreach (var (k, v) in own) merged[k] = v;
            providerParams = merged;
        }
        var agentContext = new AgentExecutionContext(
            cardId, card.Title, worktree, prompt, systemPrompt, role.Model, providerParams,
            File.Exists(commentsFile) ? commentsFile : null,
            BuiltInTools: role.EffectiveBuiltInTools);
        var result = await SecretTripwire.GuardAgentCallAsync(
            worktree, logger, () => executor.ExecuteAsync(agentContext, ct), ct);

        // The agent is done; drop any links it left before reading its files or writing new ones.
        WorktreeLinks.ScrubAiboard(worktree, logger);

        if (result.Outcome != AgentOutcome.COMPLETE)
        {
            var text = result.Outcome == AgentOutcome.NEEDS_INFO
                ? "The agent has questions:\n" + string.Join("\n", (result.Questions ?? []).Select(q => "- " + q.Question))
                : "The agent reported an error: " + (result.Detail ?? "(no detail)");
            await steps.FailAttemptAsync(attemptId, Truncate(text, 500), ct);
            if (result.Outcome == AgentOutcome.NEEDS_INFO && questionRecorder is not null)
            {
                // Answering these rejects the failed attempt with the answers as the note → attempt n+1.
                try
                {
                    await questionRecorder.RecordAsync(id, $"Step {current.Label}: {current.Title}", loopColumn, attemptId,
                        result.Questions, worktree, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Could not record owner questions for card {CardId}", cardId);
                }
            }
            // Owner answers by rejecting the failed attempt with a note; that queues attempt n+1.
            return await HaltAsync(cardId, state,
                result.Outcome == AgentOutcome.NEEDS_INFO ? TransitionKeys.NeedsInfo : TransitionKeys.Error,
                result.Outcome, $"Step {current.Label}, attempt {n}. {text}", ct);
        }

        // ── record the attempt ───────────────────────────────────────────
        var (verdict, callouts) = StepFiles.ReadStepResult(worktree);
        verdict ??= FirstLine(result.Detail) ?? "Done.";
        var allCallouts = callouts.ToList();

        var (items, problems) = StepFiles.ReadManifest(worktree, current.DoneCriteria.Count);
        allCallouts.AddRange(problems.Select(p => new Callout("CAUTION", p)));

        await git.CommitAsync(worktree, $"Step {current.Label}: {current.Title}", ct);
        var commitSha = await git.GetCurrentShaAsync(worktree, ct);
        var committed = commitSha is not null && commitSha != baseSha;
        string? attemptRef = null;
        int? files = 0, added = 0, removed = 0;
        if (committed)
        {
            attemptRef = $"refs/aiboard/attempts/{cardId}/{current.Label}/{n}";
            await GitWorkspaceManager.RunGitAsync(worktree, ["update-ref", attemptRef, commitSha!], ct);
            // D14: the commit is saved before anything is pushed, so a worker that dies after the push can
            // still recognise the remote tip as its own.
            await steps.RecordAttemptCommitAsync(attemptId, commitSha!, attemptRef, ct);
        }
        // Every attempt pushes the branch (also one that changed nothing), so a rejected commit never stays on the remote.
        var pushProblems = await PushAsync(worktree, branch, committed ? attemptRef : null, id, ct);
        if (pushProblems.Branch is { } branchProblem)
            allCallouts.Add(new Callout("BLOCKER", branchProblem));
        if (pushProblems.Ref is { } refProblem)
            allCallouts.Add(new Callout("CAUTION", refProblem));
        if (committed)
        {
            (files, added, removed) = await NumstatAsync(worktree, baseSha!, commitSha!, ct);
        }
        else
        {
            allCallouts.Add(new Callout("NOTE", "This step changed no files."));
        }

        await steps.RecordAttemptResultAsync(attemptId, committed ? commitSha : null, attemptRef, verdict, result.Detail,
            allCallouts, files, added, removed, ct);

        if (committed) await StoreDiffAsync(attemptId, worktree, baseSha!, commitSha!, ct);
        foreach (var item in items)
        {
            var (sha, bytes) = await artifacts.PutFileAsync(item.FullPath, ct);
            await steps.AddEvidenceAsync(attemptId, item.Kind, item.Caption, item.CriterionIndex, sha, item.ContentType, bytes, ct);
        }

        var check = await checks.RunAsync(workspacePath, commitSha ?? "HEAD", current.CheckCommand,
            DockerSafe($"{cardId}-{current.Label}-{n}"), ct);
        await steps.RecordCheckAsync(attemptId, check.Status, check.ExitCode, check.Output, ct);
        if (check.Output.Length > 0)
        {
            var (sha, bytes) = await artifacts.PutAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(check.Output)), ct);
            await steps.AddEvidenceAsync(attemptId, "log", $"Server check: {current.CheckCommand} → {check.Status.ToUpperInvariant()}",
                null, sha, "text/plain", bytes, ct);
        }

        await steps.PresentAsync(attemptId, ct);

        var mode = await steps.GetApprovalModeAsync(id, ct);
        var autoAccept = mode == ApprovalModes.Checkpoints
            && !current.NeedsOwner
            && check.Status == "pass"
            && !allCallouts.Any(c => c.Level == "BLOCKER");

        var checkText = check.Status switch
        {
            "pass" => "Check PASS",
            "fail" => "Check FAIL",
            "error" => "Check could not run",
            _ => "No check",
        };

        if (autoAccept && await steps.AcceptAsync(attemptId, AutoAcceptedBy, auto: true, ct))
        {
            await CommentAsync(cardId, current.Label, $"Step {current.Label} accepted automatically ({checkText}). {verdict}", ct);
            return new AgentRunResult(AgentOutcome.COMPLETE, null, RunAgain: true);
        }

        await CommentAsync(cardId, current.Label, $"Step {current.Label} is ready for your review ({checkText}). {verdict}", ct);
        await TransitionAsync(cardId, state, TransitionKeys.NeedsInfo, ct);
        return new AgentRunResult(AgentOutcome.NEEDS_INFO, $"Step {current.Label} presented for review.");
    }

    private (string? Key, WorkflowState? State) ResolveStepLoopState(BoardCard card)
    {
        var state = workflowConfig.ResolveState(card);
        if (state?.GateType != GateTypes.StepLoop) return (null, null);
        var key = workflowConfig.States.First(kv => ReferenceEquals(kv.Value, state)).Key;
        return (key, state);
    }

    private async Task PrepareWorkspaceAsync(string worktree, BoardCard card, StepView step, int n, string? ownerNote, long id, CancellationToken ct)
    {
        WorktreeLinks.ScrubAiboard(worktree, logger); // never write through a link an earlier agent left
        var aiboard = Path.Combine(worktree, ".aiboard");
        Directory.CreateDirectory(aiboard);
        // Keep agent scratch files out of the step commit even if the repo doesn't ignore .aiboard/.
        await File.WriteAllTextAsync(Path.Combine(aiboard, ".gitignore"), "*\n", ct);

        var evidence = Path.Combine(worktree, StepFiles.EvidenceDir);
        if (Directory.Exists(evidence)) Directory.Delete(evidence, recursive: true);
        Directory.CreateDirectory(evidence);
        File.Delete(Path.Combine(worktree, StepFiles.StepResultPath));

        var all = await steps.GetStepsAsync(id, includeStale: false, ct);
        var spec = new
        {
            card = card.Id,
            label = step.Label,
            title = step.Title,
            doneCriteria = step.DoneCriteria,
            check = step.CheckCommand,
            proof = step.Proof,
            attempt = n,
            ownerNote,
            accepted = all.Where(s => s.Status == StepStatus.Accepted).Select(s => new { s.Label, s.Title }),
            after = all.Where(s => s.Seq > step.Seq).Select(s => new { s.Label, s.Title }),
        };
        await File.WriteAllTextAsync(Path.Combine(worktree, StepFiles.StepSpecPath),
            JsonSerializer.Serialize(spec, new JsonSerializerOptions { WriteIndented = true }), ct);

        // The step loop is not cached: the task file shows every trusted section. Untrusted sections (R1) are left out
        // (WriteAllTaskFilesAsync): the step loop's agent never reads them.
        IReadOnlyList<TaskBoard.Board.Sections.CardSection> cardSectionList =
            cardSections is null ? [] : await cardSections.ListAsync(card.Id, ct);
        await taskFileManager.WriteAllTaskFilesAsync(worktree, [card],
            new Dictionary<string, IReadOnlyList<TaskBoard.Board.Sections.CardSection>> { [card.Id] = cardSectionList },
            workflowConfig, cancellationToken: ct);
        var comments = await boardClient.GetCardCommentsAsync(card.Id, ct);
        var events = await _events.ListAsync(card.Id, ct);
        if (comments.Count + events.Count > 0)
            await taskFileManager.WriteCommentsFileAsync(worktree, card.Id, card.Title, comments, events, ct);
    }

    private static Dictionary<string, string> PromptContext(StepView step, int n, string? ownerNote) => new()
    {
        ["StepLabel"] = step.Label,
        ["StepTitle"] = step.Title,
        ["DoneCriteria"] = string.Join("\n", step.DoneCriteria.Select((c, i) => $"{i}. {c}")),
        ["CheckCommand"] = step.CheckCommand ?? "(none)",
        ["Proof"] = step.Proof,
        ["Attempt"] = n.ToString(),
        ["OwnerNote"] = ownerNote ?? "(none — first attempt or retry)",
    };

    /// <summary>
    /// Pushes the branch and the attempt ref. The branch is rewound on CYCLE, so this is a forced push —
    /// but only over a remote tip the worker made (an earlier attempt or step base of this card), pinned
    /// with an explicit lease. Anything else on the remote is someone else's work: the push is refused.
    /// A branch problem is a BLOCKER for the owner (the step is not on the branch, so merge would refuse); an
    /// attempt-ref problem is only a CAUTION. The ref is pushed only after the branch push worked.
    /// </summary>
    private async Task<(string? Branch, string? Ref)> PushAsync(string worktree, string branch, string? attemptRef, long cardId, CancellationToken ct)
    {
        var (_, remotes, _) = await GitWorkspaceManager.RunGitAsync(worktree, ["remote"], ct);
        if (!remotes.Split('\n').Any(r => r.Trim() == "origin")) return (null, null);
        const string NotOnBranch = " Accepting this step will not put it on the branch; merge will refuse until the branch matches.";
        try
        {
            var (_, listed, _) = await GitWorkspaceManager.RunGitAsync(worktree, ["ls-remote", "origin", $"refs/heads/{branch}"], ct, 120);
            var remoteTip = listed.Split('\t', '\n')[0].Trim();
            var ours = (await steps.GetMergeExpectationAsync(cardId, ct)).OwnedShas;
            if (remoteTip.Length > 0 && !ours.Contains(remoteTip))
            {
                logger.LogWarning("Not pushing {Branch}: the remote tip {Tip} was not made by the worker", branch, remoteTip);
                return ($"Not pushed: origin/{branch} has commits the worker didn't make ({remoteTip[..Math.Min(12, remoteTip.Length)]}). The attempt is kept locally." + NotOnBranch, null);
            }
            await GitWorkspaceManager.RunGitAsync(worktree,
                ["push", $"--force-with-lease=refs/heads/{branch}:{remoteTip}", "-u", "origin", $"HEAD:refs/heads/{branch}"], ct, 120);
        }
        catch (GitOperationException ex)
        {
            logger.LogWarning(ex, "Push failed for {Branch}; the attempt is committed locally", branch);
            return ("Push to origin failed; the attempt is committed locally." + NotOnBranch, null);
        }
        if (attemptRef is null) return (null, null);
        try
        {
            await GitWorkspaceManager.RunGitAsync(worktree, ["push", "origin", $"{attemptRef}:{attemptRef}"], ct, 120);
            return (null, null);
        }
        catch (GitOperationException ex)
        {
            logger.LogWarning(ex, "Pushing the attempt ref {Ref} failed; the branch was pushed", attemptRef);
            return (null, "The attempt ref could not be pushed to origin; the branch itself was pushed.");
        }
    }

    private static async Task<(int Files, int Added, int Removed)> NumstatAsync(string worktree, string from, string to, CancellationToken ct)
    {
        var (_, stdout, _) = await GitWorkspaceManager.RunGitAsync(worktree, ["diff", "--numstat", from, to], ct);
        int files = 0, added = 0, removed = 0;
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\t');
            if (parts.Length < 3) continue;
            files++;
            if (int.TryParse(parts[0], out var a)) added += a; // "-" for binary files
            if (int.TryParse(parts[1], out var r)) removed += r;
        }
        return (files, added, removed);
    }

    private async Task StoreDiffAsync(long attemptId, string worktree, string from, string to, CancellationToken ct)
    {
        var (_, patch, _) = await GitWorkspaceManager.RunGitAsync(worktree, ["diff", "--stat", "--patch", from, to], ct);
        var bytes = System.Text.Encoding.UTF8.GetBytes(patch);
        if (bytes.LongLength > MaxPatchBytes)
            bytes = System.Text.Encoding.UTF8.GetBytes(patch[..(int)(MaxPatchBytes / 2)] + "\n… diff truncated …\n");
        var (sha, size) = await artifacts.PutAsync(new MemoryStream(bytes), ct);
        await steps.AddEvidenceAsync(attemptId, "diff", "Code changes in this step", null, sha, "text/x-diff", size, ct);
    }

    private async Task<AgentRunResult> HaltAsync(string cardId, WorkflowState state, string key, AgentOutcome outcome, string text, CancellationToken ct)
    {
        await CommentAsync(cardId, "halt", text, ct);
        await TransitionAsync(cardId, state, key, ct);
        return new AgentRunResult(outcome, text);
    }

    private async Task TransitionAsync(string cardId, WorkflowState state, string key, CancellationToken ct)
    {
        if (!state.Transitions.TryGetValue(key, out var target))
        {
            logger.LogWarning("State {State} has no {Key} transition", state.Name, key);
            return;
        }
        await TransitionExecutor.ExecuteAsync(cardId, target, boardClient, logger, ct, crossRefResolver: crossRefs, workflowConfig: workflowConfig, cardEvents: _events);
    }

    private async Task CommentAsync(string cardId, string step, string text, CancellationToken ct)
    {
        try { await _events.AddAsync(new CardEvent(cardId, CardEventKind.StepLoop, text, Step: step), ct); }
        catch (Exception ex) { logger.LogWarning(ex, "Could not post step comment on card {CardId}", cardId); }
    }

    private static string? FirstLine(string? s) =>
        s?.Split('\n').Select(l => l.Trim().TrimStart('#', ' ')).FirstOrDefault(l => l.Length > 0) is { } l ? Truncate(l, 500) : null;

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    [GeneratedRegex("[^a-zA-Z0-9_.-]")]
    private static partial Regex UnsafeName();

    private static string DockerSafe(string s) => UnsafeName().Replace(s, "-");
}
