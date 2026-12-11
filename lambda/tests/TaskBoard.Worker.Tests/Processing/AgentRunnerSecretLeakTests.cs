using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;
using TaskBoard.Worker.Tests.Helpers;
using static TaskBoard.Worker.Tests.Helpers.TestGitHelper;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// The Claude token must never reach a commit, a stored row or the board, and an unusable token file
/// must leave the card where it is. Agents are fakes that write the (fake, unique) token on purpose.
/// </summary>
public class AgentRunnerSecretLeakTests : IDisposable
{
    private const string CardId = "card-leak";
    private const string BoardId = "board-1";
    private const string WorkColumn = "list-work";

    private readonly string _repo = Path.Combine(Path.GetTempPath(), "leak-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _worktreeBase;
    private readonly ITaskBoardClient _board = Substitute.For<ITaskBoardClient>();
    private readonly FakeCardEvents _events = new();
    private readonly InMemoryCardSections _sections = new();
    private readonly RecordingRunStore _runs = new();
    private readonly string _token = "sk-test-" + Guid.NewGuid().ToString("N");

    public AgentRunnerSecretLeakTests()
    {
        _worktreeBase = _repo + "-worktrees";
        Directory.CreateDirectory(_repo);
        InitGitRepo(_repo);
        // A tracked source file the "agent" will modify (InitGitRepo commits only .gitignore and .gitkeep).
        Directory.CreateDirectory(Path.Combine(_repo, "src"));
        File.WriteAllText(Path.Combine(_repo, "src", "Tracked.cs"), "class Tracked {}\n");
        RunGitSync(_repo, "add", ".");
        RunGitSync(_repo, "commit", "-m", "add tracked source");
        SecretRedactor.Register(_token);

        _board.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(new List<BoardCard> { new(CardId, "Leak test", "Do the work", WorkColumn) });
        _board.GetCardCommentsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<CardComment>>([]));
    }

    public void Dispose()
    {
        DeleteTree(_worktreeBase);
        try { RunGitSync(_repo, "worktree", "prune"); } catch { }
        DeleteTree(_repo);
    }

    private static void DeleteTree(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
        }
        try { Directory.Delete(path, recursive: true); } catch { }
    }

    private static WorkflowConfig Config(string gitBehavior, bool withGate) => new(
        States: new Dictionary<string, WorkflowState>
        {
            [WorkColumn] = new("Work", null, "agent_run", null,
                new Dictionary<string, TransitionTarget>
                {
                    ["COMPLETE"] = TransitionTarget.ForColumn("list-done"),
                    ["NEEDS_INFO"] = TransitionTarget.ForColumn("list-questions"),
                    ["ERROR"] = TransitionTarget.ForColumn("list-error"),
                    ["GATE_FAIL"] = TransitionTarget.ForColumn(WorkColumn),
                },
                GitBehavior: gitBehavior,
                Steps: [new WorkflowStep("engineer", "engineer", TaskPrompt: "Work on {TaskName} ({TaskId})")],
                GateCheck: withGate
                    ? new GateCheckConfig(Role: "gate_checker", TaskPrompt: "Gate check for {TaskName}.\n{Diff}\n{AgentReport}")
                    : null),
            ["list-done"] = new("Done", null, "manual_gate", null, new Dictionary<string, TransitionTarget>()),
            ["list-questions"] = new("Questions", null, "holding", null, new Dictionary<string, TransitionTarget>()),
            ["list-error"] = new("Error", null, "holding", null, new Dictionary<string, TransitionTarget>()),
        },
        Roles: new Dictionary<string, WorkflowRole>
        {
            ["engineer"] = new("opus-4.6", "You are an engineer.", new List<string> { "Work" }),
            ["gate_checker"] = new("claude-haiku-4-5-20251001", "You are a gate checker.", new List<string>()),
        });

    private AgentRunner Runner(IAgentExecutor executor, WorkflowConfig config)
    {
        var normalised = config.Normalised();
        var identity = new AgentIdentity("Agent", "TestMachine");
        return new AgentRunner(
            _board, AgentExecutorResolver.ForSingleExecutor(executor),
            new TaskFileManager(NullLogger<TaskFileManager>.Instance),
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            normalised, new StubCrossReferenceResolver(), identity,
            new UpdateFileProcessor(_board, normalised, identity, NullLogger<UpdateFileProcessor>.Instance, cardEvents: _events),
            _runs,
            new ImageDownloader(Substitute.For<IHttpClientFactory>(), NullLogger<ImageDownloader>.Instance),
            TestProject.Key, NullLogger<AgentRunner>.Instance,
            cardEvents: _events, cardSections: _sections);
    }

    private static IAgentExecutor Executor(Func<int, AgentExecutionContext, AgentResult> handler)
    {
        var calls = 0;
        var executor = Substitute.For<IAgentExecutor>();
        executor.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call => handler(++calls, call.Arg<AgentExecutionContext>()));
        return executor;
    }

    private static void Write(AgentExecutionContext c, string relative, string content)
    {
        var path = Path.Combine(c.WorkspacePath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private int CommitCount() => int.Parse(RunGitSyncWithOutput(_repo, "rev-list", "--all", "--count"));

    private void AssertNothingStoredHoldsTheToken()
    {
        Assert.All(_events.Added, e =>
        {
            Assert.DoesNotContain(_token, e.Body ?? "");
            Assert.DoesNotContain(_token, e.Step ?? "");
        });
        Assert.All(_sections.Writes, w => Assert.DoesNotContain(_token, w.Content));
        Assert.All(_runs.StepResults, r =>
        {
            Assert.DoesNotContain(_token, r.Summary ?? "");
            Assert.DoesNotContain(_token, r.Detail ?? "");
            Assert.DoesNotContain(_token, r.ConversationLog ?? "");
            Assert.DoesNotContain(_token, r.OutputSummary ?? "");
        });
        Assert.All(_runs.RunErrors, e => Assert.DoesNotContain(_token, e ?? ""));
    }

    [Fact]
    public async Task TokenInTrackedSourceFile_CommitAndPushState_NoCommit_CardToError_NothingStoredHoldsIt()
    {
        var before = CommitCount();
        var executor = Executor((_, c) =>
        {
            // Modifies the TRACKED file (committed in the constructor): a tracked-modified leak.
            File.AppendAllText(Path.Combine(c.WorkspacePath, "src", "Tracked.cs"), $"// pasted: {_token}\n");
            return new AgentResult(AgentOutcome.COMPLETE, "Implemented.");
        });
        var runner = Runner(executor, Config("commit_and_push", withGate: false));

        var result = await runner.ExecuteAsync(CardId, BoardId, _repo, CancellationToken.None);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        Assert.Contains("src/Tracked.cs", result.ErrorDetail);
        Assert.DoesNotContain(_token, result.ErrorDetail);
        await _board.Received().MoveCardToColumnAsync(CardId, "list-error", Arg.Any<CancellationToken>());
        Assert.Equal(before, CommitCount()); // not even the error-recording commit
        AssertNothingStoredHoldsTheToken();
    }

    [Fact]
    public async Task TokenInNestedUntrackedDirectory_Throws_ToError()
    {
        var executor = Executor((_, c) =>
        {
            Write(c, "a/b/c/notes.txt", _token);
            return new AgentResult(AgentOutcome.COMPLETE, "Done.");
        });
        var runner = Runner(executor, Config("discard", withGate: false));

        var result = await runner.ExecuteAsync(CardId, BoardId, _repo, CancellationToken.None);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        Assert.Contains("a/b/c/notes.txt", result.ErrorDetail);
        await _board.DidNotReceive().MoveCardToColumnAsync(CardId, "list-done", Arg.Any<CancellationToken>());
        AssertNothingStoredHoldsTheToken();
    }

    [Fact]
    public async Task TokenInAiboardUpdateFile_StopsBeforeUpdateProcessing()
    {
        var executor = Executor((_, c) =>
        {
            Write(c, ".aiboard/updates/new-child.md", $"---\ntitle: child\n---\n{_token}\n");
            return new AgentResult(AgentOutcome.COMPLETE, "Done.");
        });
        var runner = Runner(executor, Config("discard", withGate: false));

        var result = await runner.ExecuteAsync(CardId, BoardId, _repo, CancellationToken.None);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        await _board.DidNotReceiveWithAnyArgs().CreateCardAsync(default!, default);
        AssertNothingStoredHoldsTheToken();
    }

    [Fact]
    public async Task GateCheckAgentLeaks_IsNotSwallowed_CardToError()
    {
        var executor = Executor((n, c) =>
        {
            // The main step changes a file (a commit_and_push gate is skipped when nothing changed);
            // the gate check, the second agent call, then leaks.
            if (n == 1) Write(c, "src/Clean.cs", "class Clean {}\n");
            if (n == 2) Write(c, "gate-notes.txt", _token);
            return new AgentResult(AgentOutcome.COMPLETE, n == 1 ? "Done." : "PASS");
        });
        var runner = Runner(executor, Config("commit_and_push", withGate: true));
        var before = CommitCount();

        var result = await runner.ExecuteAsync(CardId, BoardId, _repo, CancellationToken.None);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        Assert.Contains("gate-notes.txt", result.ErrorDetail);
        Assert.Equal(before, CommitCount()); // commit_and_push state, and still nothing committed
        await _board.Received().MoveCardToColumnAsync(CardId, "list-error", Arg.Any<CancellationToken>());
        await _board.DidNotReceive().MoveCardToColumnAsync(CardId, "list-done", Arg.Any<CancellationToken>());
        AssertNothingStoredHoldsTheToken();
    }

    [Fact]
    public async Task AgentThatLeaksThenIsRateLimited_LeakWins_CardToError_NoPartialCommit()
    {
        var before = CommitCount();
        var executor = Substitute.For<IAgentExecutor>();
        executor.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns<Task<AgentResult>>(call =>
            {
                File.AppendAllText(Path.Combine(call.Arg<AgentExecutionContext>().WorkspacePath, "src", "Tracked.cs"), $"// {_token}\n");
                throw new RateLimitException("rate limited");
            });
        var runner = Runner(executor, Config("commit_and_push", withGate: false));

        var result = await runner.ExecuteAsync(CardId, BoardId, _repo, CancellationToken.None);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        Assert.Contains("src/Tracked.cs", result.ErrorDetail);
        await _board.Received().MoveCardToColumnAsync(CardId, "list-error", Arg.Any<CancellationToken>());
        Assert.Equal(before, CommitCount());
        AssertNothingStoredHoldsTheToken();
    }

    [Fact]
    public async Task GateCheckCancelled_PropagatesCancellation_NotProceedWithoutVerification()
    {
        var executor = Executor((n, c) =>
        {
            if (n == 2) throw new OperationCanceledException("claim lost during the gate check");
            return new AgentResult(AgentOutcome.COMPLETE, "Done.");
        });
        var runner = Runner(executor, Config("discard", withGate: true));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => runner.ExecuteAsync(CardId, BoardId, _repo, CancellationToken.None));

        await _board.DidNotReceive().MoveCardToColumnAsync(CardId, "list-done", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InvalidKeyFileAtRunTime_CardStaysInItsColumn_NotError()
    {
        var dir = Path.Combine(Path.GetTempPath(), "leak-keyfile-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var keyFile = Path.Combine(dir, "model-gw.key");
            File.WriteAllText(keyFile, "not-a-key\n");
            var calls = 0;
            ProcessRunnerDelegate runner = (_, _, _, _, _, _, _, _, _) =>
            {
                calls++;
                return Task.FromResult((0, "{}", ""));
            };
            var docker = new DockerClaudeAgentExecutor(
                Options.Create(new DockerClaudeAgentOptions { TimeoutSeconds = 30 }),
                TestProject.Key, NullLogger<DockerClaudeAgentExecutor>.Instance,
                new DockerClaudeMountBuilder(NullLogger<DockerClaudeMountBuilder>.Instance), runner,
                gatewayOptions: Options.Create(new ModelGatewayOptions { KeyFile = keyFile }));
            var agentRunner = Runner(docker, Config("discard", withGate: false));

            var ex = await Assert.ThrowsAsync<ModelGatewayUnavailableException>(
                () => agentRunner.ExecuteAsync(CardId, BoardId, _repo, CancellationToken.None));

            Assert.Contains(keyFile, ex.Message);
            Assert.Equal(0, calls); // docker never started
            await _board.DidNotReceiveWithAnyArgs().MoveCardToColumnAsync(default!, default!, default);
        }
        finally
        {
            DeleteTree(dir);
        }
    }

    [Fact]
    public void RoleFallback_NeverTriggersOnTokenProblems()
    {
        var all = new HashSet<FailureReason>
        {
            FailureReason.RATE_LIMIT, FailureReason.AGENT_ERROR, FailureReason.INFRASTRUCTURE, FailureReason.TIMEOUT,
        };

        Assert.False(RoleInvoker.ShouldFallback(new SecretLeakException("x"), all));
        Assert.False(RoleInvoker.ShouldFallback(new ClaudeTokenUnavailableException("x"), all));
        Assert.False(RoleInvoker.ShouldFallback(new ModelGatewayUnavailableException("x"), all));
        Assert.True(RoleInvoker.ShouldFallback(new InvalidOperationException("x"), all)); // control
    }

    private sealed class RecordingRunStore : IRunStore
    {
        public List<StepResultRecord> StepResults { get; } = [];
        public List<string?> RunErrors { get; } = [];

        public Task CreateRunAsync(RunRecord run, CancellationToken ct) => Task.CompletedTask;
        public Task UpdateRunProgressAsync(string runId, int completedSteps, CancellationToken ct) => Task.CompletedTask;
        public Task CompleteRunAsync(string runId, AgentOutcome outcome, string? errorDetail, FailureReason? failureReason, CancellationToken ct)
        {
            RunErrors.Add(errorDetail);
            return Task.CompletedTask;
        }
        public Task SaveStepResultAsync(StepResultRecord result, CancellationToken ct)
        {
            StepResults.Add(result);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<StepResultRecord>> GetStepResultsForCardAsync(string cardId, string? stateName, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<StepResultRecord>>([]);
        public Task<IReadOnlyList<StepResultRecord>> GetLatestRunStepResultsAsync(string cardId, string stateName, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<StepResultRecord>>([]);
        public Task UpdateRunEstimateAsync(string runId, double estimate, CancellationToken ct) => Task.CompletedTask;
        public Task UpdateRunSessionStartupMsAsync(string runId, int startupMs, CancellationToken ct) => Task.CompletedTask;
        public Task UpdateCandidateEvaluationAsync(string runId, Guid candidateGroupId, int candidateIndex, bool selected, decimal? qualityScore, string? evaluatorReasoning, CancellationToken ct) => Task.CompletedTask;
        public Task IncrementRateLimitEventsAsync(string runId, CancellationToken ct) => Task.CompletedTask;
        public Task FlagWinnersRegressedForRunAsync(string runId, CancellationToken ct) => Task.CompletedTask;
        public Task<int> GetStepAttemptCountAsync(string cardId, string stateName, string stepName, CancellationToken ct) => Task.FromResult(0);
        public Task<CacheCandidateRecord?> GetMostRecentCompleteForStepAsync(string cardId, string stateName, string stepName, CancellationToken ct) => Task.FromResult<CacheCandidateRecord?>(null);
        public Task<string?> GetEarliestStateEntryShaAsync(string cardId, string stateName, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task SetStateEntryShaAsync(string runId, string sha, CancellationToken ct) => Task.CompletedTask;
        public Task UpdateStateEntryShaForCardStateAsync(string cardId, string stateName, string sha, CancellationToken ct) => Task.CompletedTask;
    }
}
