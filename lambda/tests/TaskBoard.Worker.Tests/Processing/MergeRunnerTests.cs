using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TaskBoard.Board.Events;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Tests.Helpers;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;
using static TaskBoard.Worker.Tests.Helpers.TestGitHelper;

namespace TaskBoard.Worker.Tests.Processing;

public class MergeRunnerTests : IDisposable
{
    private const string CardId = "42";
    private const string CardTitle = "Add login feature";
    private const string BoardId = "board-1";
    private const string AcceptedCol = "Accepted";
    private const string DoneCol = "Done";
    private const string ErrorCol = "Error";

    private readonly string _bareRepoDir;
    private readonly string _workspaceDir;
    private readonly string _worktreeBase;
    private readonly ITaskBoardClient _boardClient;
    private readonly GitWorkspaceManager _gitManager;
    private readonly WorkflowConfig _config;

    public MergeRunnerTests()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        _bareRepoDir = Path.Combine(Path.GetTempPath(), $"mergerunner-bare-{suffix}");
        _workspaceDir = Path.Combine(Path.GetTempPath(), $"mergerunner-ws-{suffix}");
        _worktreeBase = _workspaceDir + "-worktrees";

        _boardClient = Substitute.For<ITaskBoardClient>();
        _gitManager = new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance);
        _config = BuildMergeWorkflowConfig();
    }

    public void Dispose()
    {
        CleanupDirectory(_worktreeBase);
        if (Directory.Exists(_workspaceDir))
        {
            try { RunGitSync(_workspaceDir, "worktree", "prune"); } catch { }
        }
        CleanupDirectory(_workspaceDir);
        CleanupDirectory(_bareRepoDir);
    }

    // ── Happy path ──────────────────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_CleanMerge_MergesAndMovesToDone()
    {
        SetupBareRepoWithWorkBranch();
        SetupBoardCards(AcceptedCol);

        var runner = CreateRunner();
        var result = await runner.ExecuteAsync(CardId, BoardId, _workspaceDir, CancellationToken.None);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Contains("Merged", result.ErrorDetail);

        // The card stays in its column while merging; the only move is to Done (COMPLETE)
        var moveCalls = _boardClient.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == "MoveCardToColumnAsync")
            .Select(c => (string)c.GetArguments()[1]!)
            .ToList();
        Assert.Equal([DoneCol], moveCalls);

        // Run event should be written
        Assert.Contains(_events.OfKind(CardEventKind.Run),
            e => e.CardId == CardId && e.Body.Contains("Merge Complete"));

        // Merge commit should exist on origin/main
        var logOutput = RunGitSyncWithOutput(_bareRepoDir, "log", "--oneline", "main");
        Assert.Contains($"Merge #{CardId}", logOutput);

        // Remote work branch should be deleted (best-effort, verify it's gone)
        var remoteBranches = RunGitSyncWithOutput(_bareRepoDir, "branch", "--list");
        Assert.DoesNotContain($"aiboard/{CardId}", remoteBranches);
    }

    // ── Merge receipt ───────────────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_WritesAMergeReceipt_BeforeTheWorkBranchIsDeleted()
    {
        SetupBareRepoWithWorkBranch();
        SetupBoardCards(AcceptedCol);

        var result = await CreateRunner().ExecuteAsync(CardId, BoardId, _workspaceDir, CancellationToken.None);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        var receipt = Assert.Single(_events.Added, e => e.Data?.GetValueOrDefault("merge_receipt") == "true");
        Assert.Equal(CardEventKind.Run, receipt.Kind);
        Assert.Equal(RunGitSyncWithOutput(_bareRepoDir, "rev-parse", "main").Trim(), receipt.Data!["merged_sha"]);
    }

    [Fact]
    public async Task ExecuteAsync_SuccessorWithNoBranchButAVerifiedReceipt_CompletesInsteadOfError()
    {
        SetupBareRepoWithWorkBranch();
        SetupBoardCards(AcceptedCol);
        await CreateRunner().ExecuteAsync(CardId, BoardId, _workspaceDir, CancellationToken.None); // pushed, branch deleted
        _boardClient.ClearReceivedCalls();

        var again = await CreateRunner().ExecuteAsync(CardId, BoardId, _workspaceDir, CancellationToken.None);

        Assert.Equal(AgentOutcome.COMPLETE, again.Outcome);
        await _boardClient.Received().MoveCardToColumnAsync(CardId, DoneCol, Arg.Any<CancellationToken>());
        await _boardClient.DidNotReceive().MoveCardToColumnAsync(CardId, ErrorCol, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_NoBranchAndAReceiptThatIsNotOnTheDefaultBranch_StillErrors()
    {
        SetupBareRepoWithWorkBranch();
        // The work branch is gone and the receipt names a commit origin/main does not contain.
        RunGitSync(_workspaceDir, "push", "origin", "--delete", $"aiboard/{CardId}-add-login-feature");
        RunGitSync(_workspaceDir, "branch", "-D", $"aiboard/{CardId}-add-login-feature");
        RunGitSync(_workspaceDir, "fetch", "--prune");
        _events.With(new CardEvent(CardId, CardEventKind.Run, "receipt", Data: new Dictionary<string, string>
            { ["merge_receipt"] = "true", ["merged_sha"] = new string('a', 40) }));
        SetupBoardCards(AcceptedCol);

        var result = await CreateRunner().ExecuteAsync(CardId, BoardId, _workspaceDir, CancellationToken.None);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        await _boardClient.Received().MoveCardToColumnAsync(CardId, ErrorCol, Arg.Any<CancellationToken>());
    }

    // ── Already merged ──────────────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_AlreadyMerged_SkipsMergeAndMovesToDone()
    {
        SetupBareRepoWithWorkBranch();

        // Merge the work branch into main on the bare repo directly
        // (simulating someone already merged it)
        var tempClone = Path.Combine(Path.GetTempPath(), $"mergerunner-tmp-{Guid.NewGuid():N}"[..30]);
        try
        {
            RunGitSync(Path.GetTempPath(), "clone", _bareRepoDir, tempClone);
            RunGitSync(tempClone, "config", "user.email", "test@test.com");
            RunGitSync(tempClone, "config", "user.name", "Test");
            RunGitSync(tempClone, "merge", "--no-ff", $"origin/aiboard/{CardId}-add-login-feature", "-m", "Pre-merge");
            RunGitSync(tempClone, "push", "origin", "main");
        }
        finally
        {
            CleanupDirectory(tempClone);
        }

        SetupBoardCards(AcceptedCol);

        var runner = CreateRunner();
        var result = await runner.ExecuteAsync(CardId, BoardId, _workspaceDir, CancellationToken.None);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Contains("already merged", result.ErrorDetail);

        await _boardClient.Received().MoveCardToColumnAsync(CardId, DoneCol, Arg.Any<CancellationToken>());
    }

    // ── No branch found ─────────────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_NoBranchFound_ReturnsError()
    {
        // Set up a bare repo and clone WITHOUT any work branch
        SetupBareRepo();
        RunGitSync(Path.GetTempPath(), "clone", _bareRepoDir, _workspaceDir);
        RunGitSync(_workspaceDir, "config", "user.email", "test@test.com");
        RunGitSync(_workspaceDir, "config", "user.name", "Test");

        SetupBoardCards(AcceptedCol);

        var runner = CreateRunner();
        var result = await runner.ExecuteAsync(CardId, BoardId, _workspaceDir, CancellationToken.None);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        Assert.Contains("No branch found", result.ErrorDetail);

        await _boardClient.Received().MoveCardToColumnAsync(CardId, ErrorCol, Arg.Any<CancellationToken>());
    }

    // ── Merge conflict ──────────────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_MergeConflict_ResolutionFails_TransitionsToMergeConflict()
    {
        SetupBareRepoWithWorkBranch();

        // Create a conflicting change on main via a temp clone
        var tempClone = Path.Combine(Path.GetTempPath(), $"mergerunner-conflict-{Guid.NewGuid():N}"[..30]);
        try
        {
            RunGitSync(Path.GetTempPath(), "clone", _bareRepoDir, tempClone);
            RunGitSync(tempClone, "config", "user.email", "test@test.com");
            RunGitSync(tempClone, "config", "user.name", "Test");
            // Write a conflicting change to the same file modified on the work branch
            File.WriteAllText(Path.Combine(tempClone, "feature.txt"), "conflicting content from main");
            RunGitSync(tempClone, "add", ".");
            RunGitSync(tempClone, "commit", "-m", "conflicting change on main");
            RunGitSync(tempClone, "push", "origin", "main");
        }
        finally
        {
            CleanupDirectory(tempClone);
        }

        SetupBoardCards(AcceptedCol);

        // Merge resolution will fail (system prompt file doesn't exist in merge worktree)
        // so it should fall through to MERGE_CONFLICT transition
        var runner = CreateRunner();
        var result = await runner.ExecuteAsync(CardId, BoardId, _workspaceDir, CancellationToken.None);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        Assert.Contains("conflict", result.ErrorDetail, StringComparison.OrdinalIgnoreCase);

        // Should use MERGE_CONFLICT transition (→ ReadyForImplCol), not ERROR (→ ErrorCol)
        await _boardClient.Received().MoveCardToColumnAsync(CardId, ReadyForImplCol, Arg.Any<CancellationToken>());
        await _boardClient.DidNotReceive().MoveCardToColumnAsync(CardId, ErrorCol, Arg.Any<CancellationToken>());

        // The page's Error headline (DecisionProof, A1) accepts a run event with outcome "result" or "error", like every other
        // merge refusal. A "complete" event would be skipped and the page would show an older failure.
        var failure = Assert.Single(_events.OfKind(CardEventKind.Run), e => e.Body.Contains("could not be resolved"));
        Assert.Equal("result", failure.Outcome);
    }

    // ── Conflict resolved by the agent, committed through the guarded path ────

    private void AddConflictingChangeToMain()
    {
        var tempClone = Path.Combine(Path.GetTempPath(), $"mergerunner-conflict-{Guid.NewGuid():N}"[..30]);
        try
        {
            RunGitSync(Path.GetTempPath(), "clone", _bareRepoDir, tempClone);
            RunGitSync(tempClone, "config", "user.email", "test@test.com");
            RunGitSync(tempClone, "config", "user.name", "Test");
            File.WriteAllText(Path.Combine(tempClone, "feature.txt"), "conflicting content from main");
            RunGitSync(tempClone, "add", ".");
            RunGitSync(tempClone, "commit", "-m", "conflicting change on main");
            RunGitSync(tempClone, "push", "origin", "main");
        }
        finally
        {
            CleanupDirectory(tempClone);
        }
    }

    private static IAgentExecutorResolver ResolverFor(IAgentExecutor executor)
    {
        var resolver = Substitute.For<IAgentExecutorResolver>();
        resolver.Resolve(Arg.Any<string>()).Returns(executor);
        return resolver;
    }

    [Fact]
    public async Task ExecuteAsync_ConflictResolvedByAgent_CommitsWithOurMessage_AndMerges()
    {
        SetupBareRepoWithWorkBranch();
        AddConflictingChangeToMain();
        SetupBoardCards(AcceptedCol);
        var executor = Substitute.For<IAgentExecutor>();
        executor.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                File.WriteAllText(Path.Combine(call.Arg<AgentExecutionContext>().WorkspacePath, "feature.txt"), "resolved by the agent\n");
                return new AgentResult(AgentOutcome.COMPLETE, "resolved");
            });

        var result = await CreateRunner(ResolverFor(executor))
            .ExecuteAsync(CardId, BoardId, _workspaceDir, CancellationToken.None);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Contains($"Merge #{CardId}: {CardTitle}", RunGitSyncWithOutput(_bareRepoDir, "log", "--format=%s", "main"));
        Assert.Equal("resolved by the agent", RunGitSyncWithOutput(_bareRepoDir, "show", "main:feature.txt").Trim());
    }

    [Fact]
    public async Task ExecuteAsync_ConflictResolver_GetsItsRolesBuiltInTools()
    {
        SetupBareRepoWithWorkBranch();
        AddConflictingChangeToMain();
        SetupBoardCards(AcceptedCol);
        var seen = new List<IReadOnlyList<string>?>();
        var executor = Substitute.For<IAgentExecutor>();
        executor.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var ctx = call.Arg<AgentExecutionContext>();
                seen.Add(ctx.BuiltInTools);
                File.WriteAllText(Path.Combine(ctx.WorkspacePath, "feature.txt"), "resolved\n");
                return new AgentResult(AgentOutcome.COMPLETE, "resolved");
            });
        var config = _config with
        {
            Roles = new Dictionary<string, WorkflowRole>
            {
                ["merge_resolver"] = new("claude-sonnet-4-6", "You are a merge resolver.", new List<string>(), BuiltInTools: ["Read", "Edit"]),
            },
        };
        var runner = new MergeRunner(_boardClient, _gitManager, config, new AgentIdentity("Agent", "TestMachine"),
            Substitute.For<ICrossReferenceResolver>(), ResolverFor(executor), NullLogger<MergeRunner>.Instance, cardEvents: _events);

        var result = await runner.ExecuteAsync(CardId, BoardId, _workspaceDir, CancellationToken.None);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal([["Read", "Edit"]], seen);
    }

    [Fact]
    public async Task ExecuteAsync_TokenInTheCardTitle_NothingIsCommittedOrPushed()
    {
        SetupBareRepoWithWorkBranch();
        var token = "sk-test-" + Guid.NewGuid().ToString("N");
        SecretRedactor.Register(token);
        _boardClient.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(Task.FromResult<IReadOnlyList<BoardCard>>(new List<BoardCard> { new(CardId, $"Fix {token}", "body", AcceptedCol) }));
        var before = RunGitSyncWithOutput(_bareRepoDir, "rev-parse", "main");

        var result = await CreateRunner().ExecuteAsync(CardId, BoardId, _workspaceDir, CancellationToken.None);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        Assert.DoesNotContain(token, result.ErrorDetail);
        Assert.Equal(before, RunGitSyncWithOutput(_bareRepoDir, "rev-parse", "main"));
    }

    [Fact]
    public async Task ExecuteAsync_ConflictResolverLeaksTheToken_NothingIsPushed()
    {
        SetupBareRepoWithWorkBranch();
        AddConflictingChangeToMain();
        SetupBoardCards(AcceptedCol);
        var token = "sk-test-" + Guid.NewGuid().ToString("N");
        SecretRedactor.Register(token);
        var executor = Substitute.For<IAgentExecutor>();
        executor.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                File.WriteAllText(Path.Combine(call.Arg<AgentExecutionContext>().WorkspacePath, "feature.txt"), $"resolved {token}\n");
                return new AgentResult(AgentOutcome.COMPLETE, "resolved");
            });
        var before = RunGitSyncWithOutput(_bareRepoDir, "rev-parse", "main");

        var result = await CreateRunner(ResolverFor(executor))
            .ExecuteAsync(CardId, BoardId, _workspaceDir, CancellationToken.None);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        Assert.Equal(before, RunGitSyncWithOutput(_bareRepoDir, "rev-parse", "main"));
    }

    [Fact]
    public async Task ExecuteAsync_ResolverTokenFileUnusable_CleansUpTheTemporaryMergeWorktree_AndRethrows()
    {
        SetupBareRepoWithWorkBranch();
        AddConflictingChangeToMain();
        SetupBoardCards(AcceptedCol);
        var executor = Substitute.For<IAgentExecutor>();
        executor.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns<Task<AgentResult>>(_ => throw new ClaudeTokenUnavailableException("token file unusable"));

        await Assert.ThrowsAsync<ClaudeTokenUnavailableException>(() => CreateRunner(ResolverFor(executor))
            .ExecuteAsync(CardId, BoardId, _workspaceDir, CancellationToken.None));

        Assert.DoesNotContain($"merge/{CardId}", RunGitSyncWithOutput(_workspaceDir, "branch", "--list"));
        Assert.DoesNotContain($"merge/{CardId}", RunGitSyncWithOutput(_workspaceDir, "worktree", "list"));
        await _boardClient.DidNotReceive().MoveCardToColumnAsync(CardId, ErrorCol, Arg.Any<CancellationToken>());
    }

    // ── Card not found ──────────────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_CardNotFound_ReturnsError()
    {
        _boardClient.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(Task.FromResult<IReadOnlyList<BoardCard>>(new List<BoardCard>()));

        var runner = CreateRunner();
        var result = await runner.ExecuteAsync(CardId, BoardId, "C:/fake/path", CancellationToken.None);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        Assert.Contains("not found", result.ErrorDetail);
    }

    // ── Wrong gate type ─────────────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_WrongGateType_ReturnsError()
    {
        _boardClient.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(Task.FromResult<IReadOnlyList<BoardCard>>(new List<BoardCard>
            {
                new(CardId, CardTitle, "body", "Ready for Design"),
            }));

        // Config has "Ready for Design" as agent_run, not system_merge
        var config = new WorkflowConfig(
            States: new Dictionary<string, WorkflowState>
            {
                ["Ready for Design"] = new("Ready for Design", "se", "agent_run",
                    "Design it.", new Dictionary<string, TransitionTarget>()),
            },
            Roles: new Dictionary<string, WorkflowRole>
            {
                ["se"] = new("model", "prompt", new List<string>()),
            });

        var runner = new MergeRunner(_boardClient, _gitManager, config, new AgentIdentity("Agent", "TestMachine"), Substitute.For<ICrossReferenceResolver>(), Substitute.For<IAgentExecutorResolver>(), NullLogger<MergeRunner>.Instance, cardEvents: _events);
        var result = await runner.ExecuteAsync(CardId, BoardId, "C:/fake/path", CancellationToken.None);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        Assert.Contains("not a system_merge", result.ErrorDetail);
    }

    // ── Cleanup failure is non-blocking ─────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_RemoteBranchAlreadyDeleted_MergeStillSucceeds()
    {
        SetupBareRepoWithWorkBranch();

        // Delete the remote work branch ahead of time so cleanup will fail
        RunGitSync(_bareRepoDir, "branch", "-D", $"aiboard/{CardId}-add-login-feature");

        SetupBoardCards(AcceptedCol);

        var runner = CreateRunner();
        var result = await runner.ExecuteAsync(CardId, BoardId, _workspaceDir, CancellationToken.None);

        // Merge should still succeed even though remote branch cleanup will fail
        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        await _boardClient.Received().MoveCardToColumnAsync(CardId, DoneCol, Arg.Any<CancellationToken>());
    }

    // ── Retry exhaustion (maxRetries=1, push always fails) ──────────────
    // Note: Push retry scenarios (NonFastForward recovery, externally merged during retry)
    // require intercepting between merge and push, which is not feasible without
    // extracting GitWorkspaceManager behind an interface. These are better validated
    // via manual E2E testing or future interface extraction.

    // ── Helpers ──────────────────────────────────────────────────────────

    private const string ReadyForImplCol = "ReadyForImpl";

    private MergeRunner CreateRunner(IAgentExecutorResolver? executorResolver = null) =>
        new(_boardClient, _gitManager, _config, new AgentIdentity("Agent", "TestMachine"),
            Substitute.For<ICrossReferenceResolver>(),
            executorResolver ?? Substitute.For<IAgentExecutorResolver>(),
            NullLogger<MergeRunner>.Instance,
            cardEvents: _events);

    private readonly FakeCardEvents _events = new();

    private void SetupBoardCards(string column)
    {
        _boardClient.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(Task.FromResult<IReadOnlyList<BoardCard>>(new List<BoardCard>
            {
                new(CardId, CardTitle, "body", column),
            }));
    }

    /// <summary>
    /// Creates a bare repo (acts as "origin") with a main branch.
    /// </summary>
    private void SetupBareRepo()
    {
        Directory.CreateDirectory(_bareRepoDir);
        RunGitSync(_bareRepoDir, "init", "--bare", "--initial-branch=main");

        // Create a temp clone to make the initial commit
        var initClone = _bareRepoDir + "-init";
        try
        {
            RunGitSync(Path.GetTempPath(), "clone", _bareRepoDir, initClone);
            RunGitSync(initClone, "config", "user.email", "test@test.com");
            RunGitSync(initClone, "config", "user.name", "Test");
            File.WriteAllText(Path.Combine(initClone, "README.md"), "initial");
            File.WriteAllText(Path.Combine(initClone, ".gitignore"), ".aiboard/\n");
            RunGitSync(initClone, "add", ".");
            RunGitSync(initClone, "commit", "-m", "initial commit");
            RunGitSync(initClone, "push", "origin", "main");
        }
        finally
        {
            CleanupDirectory(initClone);
        }
    }

    /// <summary>
    /// Sets up bare repo + clone workspace + work branch with a commit pushed to origin.
    /// </summary>
    private void SetupBareRepoWithWorkBranch()
    {
        SetupBareRepo();

        // Clone bare repo to workspace
        RunGitSync(Path.GetTempPath(), "clone", _bareRepoDir, _workspaceDir);
        RunGitSync(_workspaceDir, "config", "user.email", "test@test.com");
        RunGitSync(_workspaceDir, "config", "user.name", "Test");

        // Create work branch matching the convention aiboard/{cardId}-{slug}
        var workBranch = $"aiboard/{CardId}-add-login-feature";
        RunGitSync(_workspaceDir, "checkout", "-b", workBranch);
        File.WriteAllText(Path.Combine(_workspaceDir, "feature.txt"), "new feature code");
        RunGitSync(_workspaceDir, "add", ".");
        RunGitSync(_workspaceDir, "commit", "-m", "Add login feature");
        RunGitSync(_workspaceDir, "push", "origin", workBranch);

        // Return to main
        RunGitSync(_workspaceDir, "checkout", "main");
    }

    private static WorkflowConfig BuildMergeWorkflowConfig()
    {
        return new WorkflowConfig(
            States: new Dictionary<string, WorkflowState>
            {
                [AcceptedCol] = new("Accepted", null, "system_merge",
                    null,
                    new Dictionary<string, TransitionTarget>
                    {
                        ["COMPLETE"]       = TransitionTarget.ForColumn(DoneCol),
                        ["ERROR"]          = TransitionTarget.ForColumn(ErrorCol),
                        ["MERGE_CONFLICT"] = TransitionTarget.ForColumn(ReadyForImplCol),
                    },
                    ProviderParams: new Dictionary<string, string> { ["maxRetries"] = "3" },
                    PipelineOrder: 4),
                [DoneCol] = new("Done", null, "terminal",
                    null, new Dictionary<string, TransitionTarget>()),
                [ErrorCol] = new("Error", null, "holding",
                    null, new Dictionary<string, TransitionTarget>()),
                [ReadyForImplCol] = new("Ready for Implementation", null, "agent_run",
                    null, new Dictionary<string, TransitionTarget>()),
            },
            Roles: new Dictionary<string, WorkflowRole>
            {
                ["merge_resolver"] = new("claude-sonnet-4-6", "You are a merge resolver.", new List<string>()),
            },
            MergeResolution: new MergeResolutionConfig("merge_resolver"));
    }

    private static void CleanupDirectory(string path)
    {
        if (!Directory.Exists(path))
            return;

        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            var attrs = File.GetAttributes(file);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
        }

        Directory.Delete(path, recursive: true);
    }

}
