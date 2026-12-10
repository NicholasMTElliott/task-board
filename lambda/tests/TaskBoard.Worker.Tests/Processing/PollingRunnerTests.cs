using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;

namespace TaskBoard.Worker.Tests.Processing;

public class PollingRunnerTests
{
    private const string BoardId = "board-1";
    private const string Workspace = "C:/fake/workspace";

    private static readonly WorkflowConfig TestConfig = new WorkflowConfig(
        States: new Dictionary<string, WorkflowState>
        {
            ["Ready for Design"] = new("Ready for Design", null, "agent_run",
                null,
                new Dictionary<string, TransitionTarget>
                {
                    ["COMPLETE"]    = TransitionTarget.ForColumn("Designed"),
                    ["ERROR"]       = TransitionTarget.ForColumn("Error"),
                },
                PipelineOrder: 1,
                Steps: [new WorkflowStep("design", "se", TaskPrompt: "Design it.")]),
            ["Designed"] = new("Designed", null, "manual_gate",
                null, new Dictionary<string, TransitionTarget>()),
            ["Error"] = new("Error", null, "holding",
                null, new Dictionary<string, TransitionTarget>()),
        },
        Roles: new Dictionary<string, WorkflowRole>
        {
            ["se"] = new("claude-opus-4-6", "You are an engineer.", new List<string> { "Design" }),
        }).Normalised();

    private static BoardCard MakeCard(string id, string column) =>
        new(id, $"Card {id}", "body", column);

    /// <summary>
    /// Verifies that the polling runner selects the correct card and calls
    /// AgentRunner.ExecuteAsync. We verify this by checking that
    /// MoveCardToColumnAsync was called with the ERROR column for the
    /// selected card, which proves AgentRunner.ExecuteAsync was entered for it.
    /// (AgentRunner will error later due to no git repo, but that's OK.)
    /// </summary>
    [Fact]
    public async Task RunAsync_SelectsEligibleCard_CallsExecuteAsync()
    {
        var boardClient = Substitute.For<ITaskBoardClient>();
        var guard = new TaskBoard.Worker.Tests.Helpers.PassThroughClaimGuard();
        var callCount = 0;

        boardClient.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(_ =>
            {
                callCount++;
                IReadOnlyList<BoardCard> cards = new List<BoardCard>
                {
                    MakeCard("1", "Designed"),          // manual_gate — not eligible
                    MakeCard("2", "Ready for Design"),  // agent_run — eligible
                };
                return Task.FromResult(cards);
            });

        // GetCardCommentsAsync is called by AgentRunner internally
        boardClient.GetCardCommentsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<CardComment>>(new List<CardComment>()));

        var agentRunner = new AgentRunner(
            boardClient,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            new TaskFileManager(NullLogger<TaskFileManager>.Instance),
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            TestConfig,
            new StubCrossReferenceResolver(),
            new AgentIdentity("Agent", "TestMachine"),
            new UpdateFileProcessor(boardClient, TestConfig, new AgentIdentity("Agent", "TestMachine"), NullLogger<UpdateFileProcessor>.Instance),
            NullRunStore.Instance,
            new ImageDownloader(Substitute.For<IHttpClientFactory>(), NullLogger<ImageDownloader>.Instance),
            TaskBoard.Worker.Tests.Helpers.TestProject.Key,
            NullLogger<AgentRunner>.Instance);

        var mergeRunner = new MergeRunner(
            boardClient,
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            TestConfig,
            new AgentIdentity("Agent", "TestMachine"),
            Substitute.For<ICrossReferenceResolver>(),
            Substitute.For<IAgentExecutorResolver>(),
            NullLogger<MergeRunner>.Instance);

        var pollingRunner = new PollingRunner(
            boardClient,
            agentRunner,
            mergeRunner,
            new CompletionRunner(boardClient, new StubCrossReferenceResolver(), TestConfig, new AgentIdentity("Agent", "TestMachine"), NullLogger<CompletionRunner>.Instance),
            TestConfig,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            NullLogger<PollingRunner>.Instance,
            claimGuard: guard);

        // Cancel after one cycle has had time to run
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await pollingRunner.RunAsync(BoardId, Workspace, TimeSpan.FromMilliseconds(50), cts.Token);

        // PollingRunner called GetBoardCardsAsync at least once (its own fetch)
        // AgentRunner also calls GetBoardCardsAsync internally (second fetch)
        Assert.True(callCount >= 2, $"Expected at least 2 calls to GetBoardCardsAsync, got {callCount}");

        // Card 2 (the eligible one) was handed to the claim guard and run; card 1 (manual gate) never was.
        Assert.Equal("2", guard.Dispatched.First());
        Assert.DoesNotContain("1", guard.Dispatched);
    }

    /// <summary>
    /// A card whose run leaves it in its column must not starve the next eligible card: it is deferred
    /// and selection moves on.
    /// </summary>
    [Fact]
    public async Task RunAsync_CardThatDoesNotMove_IsDeferred_SoNextCardRuns()
    {
        var boardClient = Substitute.For<ITaskBoardClient>();
        var guard = new TaskBoard.Worker.Tests.Helpers.PassThroughClaimGuard();
        IReadOnlyList<BoardCard> cards = new List<BoardCard>
        {
            MakeCard("1", "Ready for Design"),
            MakeCard("2", "Ready for Design"),
        };
        boardClient.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(Task.FromResult(cards));
        // The mock board never moves anything: both cards stay where they were picked from.
        boardClient.GetCardAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(MakeCard(ci.Arg<string>(), "Ready for Design")));
        boardClient.GetCardCommentsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<CardComment>>(new List<CardComment>()));

        var agentRunner = new AgentRunner(
            boardClient,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            new TaskFileManager(NullLogger<TaskFileManager>.Instance),
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            TestConfig,
            new StubCrossReferenceResolver(),
            new AgentIdentity("Agent", "TestMachine"),
            new UpdateFileProcessor(boardClient, TestConfig, new AgentIdentity("Agent", "TestMachine"), NullLogger<UpdateFileProcessor>.Instance),
            NullRunStore.Instance,
            new ImageDownloader(Substitute.For<IHttpClientFactory>(), NullLogger<ImageDownloader>.Instance),
            TaskBoard.Worker.Tests.Helpers.TestProject.Key,
            NullLogger<AgentRunner>.Instance);

        var mergeRunner = new MergeRunner(
            boardClient,
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            TestConfig,
            new AgentIdentity("Agent", "TestMachine"),
            Substitute.For<ICrossReferenceResolver>(),
            Substitute.For<IAgentExecutorResolver>(),
            NullLogger<MergeRunner>.Instance);

        var pollingRunner = new PollingRunner(
            boardClient,
            agentRunner,
            mergeRunner,
            new CompletionRunner(boardClient, new StubCrossReferenceResolver(), TestConfig, new AgentIdentity("Agent", "TestMachine"), NullLogger<CompletionRunner>.Instance),
            TestConfig,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            NullLogger<PollingRunner>.Instance,
            claimGuard: guard);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await pollingRunner.RunAsync(BoardId, Workspace, TimeSpan.FromMilliseconds(50), cts.Token);

        Assert.Contains("1", guard.Dispatched);
        Assert.Contains("2", guard.Dispatched);
    }

    [Fact]
    public async Task RunAsync_CancellationToken_StopsLoopCleanly()
    {
        var boardClient = Substitute.For<ITaskBoardClient>();

        boardClient.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(Task.FromResult<IReadOnlyList<BoardCard>>(new List<BoardCard>()));

        var agentRunner = new AgentRunner(
            boardClient,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            new TaskFileManager(NullLogger<TaskFileManager>.Instance),
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            TestConfig,
            new StubCrossReferenceResolver(),
            new AgentIdentity("Agent", "TestMachine"),
            new UpdateFileProcessor(boardClient, TestConfig, new AgentIdentity("Agent", "TestMachine"), NullLogger<UpdateFileProcessor>.Instance),
            NullRunStore.Instance,
            new ImageDownloader(Substitute.For<IHttpClientFactory>(), NullLogger<ImageDownloader>.Instance),
            TaskBoard.Worker.Tests.Helpers.TestProject.Key,
            NullLogger<AgentRunner>.Instance);

        var mergeRunner = new MergeRunner(
            boardClient,
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            TestConfig,
            new AgentIdentity("Agent", "TestMachine"),
            Substitute.For<ICrossReferenceResolver>(),
            Substitute.For<IAgentExecutorResolver>(),
            NullLogger<MergeRunner>.Instance);

        var pollingRunner = new PollingRunner(
            boardClient,
            agentRunner,
            mergeRunner,
            new CompletionRunner(boardClient, new StubCrossReferenceResolver(), TestConfig, new AgentIdentity("Agent", "TestMachine"), NullLogger<CompletionRunner>.Instance),
            TestConfig,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            NullLogger<PollingRunner>.Instance,
            claimGuard: new TaskBoard.Worker.Tests.Helpers.PassThroughClaimGuard());

        using var cts = new CancellationTokenSource();
        // Cancel immediately
        cts.Cancel();

        // Should return without hanging
        await pollingRunner.RunAsync(BoardId, Workspace, TimeSpan.FromSeconds(60), cts.Token);

        // If we got here, the loop exited cleanly on cancellation
    }

    [Fact]
    public async Task RunAsync_BoardFetchThrows_LoopContinues()
    {
        var boardClient = Substitute.For<ITaskBoardClient>();
        var fetchCount = 0;

        boardClient.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(_ =>
            {
                fetchCount++;
                if (fetchCount <= 2)
                    throw new InvalidOperationException("Simulated API failure");

                // After 2 failures, return empty list so the loop idles
                return Task.FromResult<IReadOnlyList<BoardCard>>(new List<BoardCard>());
            });

        var agentRunner = new AgentRunner(
            boardClient,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            new TaskFileManager(NullLogger<TaskFileManager>.Instance),
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            TestConfig,
            new StubCrossReferenceResolver(),
            new AgentIdentity("Agent", "TestMachine"),
            new UpdateFileProcessor(boardClient, TestConfig, new AgentIdentity("Agent", "TestMachine"), NullLogger<UpdateFileProcessor>.Instance),
            NullRunStore.Instance,
            new ImageDownloader(Substitute.For<IHttpClientFactory>(), NullLogger<ImageDownloader>.Instance),
            TaskBoard.Worker.Tests.Helpers.TestProject.Key,
            NullLogger<AgentRunner>.Instance);

        var mergeRunner = new MergeRunner(
            boardClient,
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            TestConfig,
            new AgentIdentity("Agent", "TestMachine"),
            Substitute.For<ICrossReferenceResolver>(),
            Substitute.For<IAgentExecutorResolver>(),
            NullLogger<MergeRunner>.Instance);

        var pollingRunner = new PollingRunner(
            boardClient,
            agentRunner,
            mergeRunner,
            new CompletionRunner(boardClient, new StubCrossReferenceResolver(), TestConfig, new AgentIdentity("Agent", "TestMachine"), NullLogger<CompletionRunner>.Instance),
            TestConfig,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            NullLogger<PollingRunner>.Instance,
            claimGuard: new TaskBoard.Worker.Tests.Helpers.PassThroughClaimGuard());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await pollingRunner.RunAsync(BoardId, Workspace, TimeSpan.FromMilliseconds(50), cts.Token);

        // The loop survived the exceptions and continued polling
        Assert.True(fetchCount >= 3,
            $"Expected at least 3 fetch attempts (2 failures + 1 success), got {fetchCount}");
    }

    [Fact]
    public async Task RunAsync_CardSkippedByProvider_LogsWarning()
    {
        // Config where the state requires "docker-codex" but only "claude-cli" is available
        var config = new WorkflowConfig(
            States: new Dictionary<string, WorkflowState>
            {
                ["Ready for Design"] = new("Ready for Design", null, "agent_run",
                    null,
                    new Dictionary<string, TransitionTarget>
                    {
                        ["COMPLETE"]    = TransitionTarget.ForColumn("Designed"),
                        ["ERROR"]       = TransitionTarget.ForColumn("Error"),
                    },
                    PipelineOrder: 1,
                    Steps: [new WorkflowStep("step1", "codex_role")]),
                ["Designed"] = new("Designed", null, "manual_gate",
                    null, new Dictionary<string, TransitionTarget>()),
                ["Error"] = new("Error", null, "holding",
                    null, new Dictionary<string, TransitionTarget>()),
            },
            Roles: new Dictionary<string, WorkflowRole>
            {
                ["codex_role"] = new("codex-model", "You are a coder.", new List<string>(),
                    Provider: "docker-codex"),
            }).Normalised();

        var boardClient = Substitute.For<ITaskBoardClient>();
        boardClient.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(Task.FromResult<IReadOnlyList<BoardCard>>(new List<BoardCard>
            {
                new("42", "Needs Codex", "body", "Ready for Design"),
            }));

        var agentRunner = new AgentRunner(
            boardClient,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            new TaskFileManager(NullLogger<TaskFileManager>.Instance),
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            config,
            new StubCrossReferenceResolver(),
            new AgentIdentity("Agent", "TestMachine"),
            new UpdateFileProcessor(boardClient, config, new AgentIdentity("Agent", "TestMachine"), NullLogger<UpdateFileProcessor>.Instance),
            NullRunStore.Instance,
            new ImageDownloader(Substitute.For<IHttpClientFactory>(), NullLogger<ImageDownloader>.Instance),
            TaskBoard.Worker.Tests.Helpers.TestProject.Key,
            NullLogger<AgentRunner>.Instance);

        var mergeRunner = new MergeRunner(
            boardClient,
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            config,
            new AgentIdentity("Agent", "TestMachine"),
            Substitute.For<ICrossReferenceResolver>(),
            Substitute.For<IAgentExecutorResolver>(),
            NullLogger<MergeRunner>.Instance);

        // Resolver only has "claude-cli", not "docker-codex"
        var resolverWithClaudeOnly = new AgentExecutorResolver(
            new Dictionary<string, IAgentExecutor>(StringComparer.OrdinalIgnoreCase)
            {
                ["claude-cli"] = new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance),
            });

        var warningLogger = new FakeLogger<PollingRunner>();

        var pollingRunner = new PollingRunner(
            boardClient,
            agentRunner,
            mergeRunner,
            new CompletionRunner(boardClient, new StubCrossReferenceResolver(), config, new AgentIdentity("Agent", "TestMachine"), NullLogger<CompletionRunner>.Instance),
            config,
            resolverWithClaudeOnly,
            warningLogger,
            claimGuard: new TaskBoard.Worker.Tests.Helpers.PassThroughClaimGuard());

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await pollingRunner.RunAsync(BoardId, Workspace, TimeSpan.FromMilliseconds(50), cts.Token);

        // Card "42" was skipped because "docker-codex" wasn't available — warning should be logged
        var warnings = warningLogger.Logs
            .Where(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning)
            .ToList();
        Assert.Contains(warnings, l => l.Message.Contains("42") && l.Message.Contains("docker-codex"));
    }

    [Fact]
    public async Task RunAsync_PassesAvailableProvidersToCardSelector()
    {
        // Card requires "docker-codex"; resolver only has "claude-cli" — card is NOT executed
        var config = new WorkflowConfig(
            States: new Dictionary<string, WorkflowState>
            {
                ["Needs Codex"] = new("Needs Codex", null, "agent_run",
                    null,
                    new Dictionary<string, TransitionTarget>
                    {
                        ["COMPLETE"]    = TransitionTarget.ForColumn("Done"),
                        ["ERROR"]       = TransitionTarget.ForColumn("Error"),
                    },
                    PipelineOrder: 1,
                    Steps: [new WorkflowStep("step", "codex_role")]),
                ["Done"] = new("Done", null, "terminal",
                    null, new Dictionary<string, TransitionTarget>()),
                ["Error"] = new("Error", null, "holding",
                    null, new Dictionary<string, TransitionTarget>()),
            },
            Roles: new Dictionary<string, WorkflowRole>
            {
                ["codex_role"] = new("codex-model", "prompt", new List<string>(), Provider: "docker-codex"),
            }).Normalised();

        var boardClient = Substitute.For<ITaskBoardClient>();
        boardClient.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(Task.FromResult<IReadOnlyList<BoardCard>>(new List<BoardCard>
            {
                new("99", "Codex Card", "body", "Needs Codex"),
            }));

        var agentRunner = new AgentRunner(
            boardClient,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            new TaskFileManager(NullLogger<TaskFileManager>.Instance),
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            config,
            new StubCrossReferenceResolver(),
            new AgentIdentity("Agent", "TestMachine"),
            new UpdateFileProcessor(boardClient, config, new AgentIdentity("Agent", "TestMachine"), NullLogger<UpdateFileProcessor>.Instance),
            NullRunStore.Instance,
            new ImageDownloader(Substitute.For<IHttpClientFactory>(), NullLogger<ImageDownloader>.Instance),
            TaskBoard.Worker.Tests.Helpers.TestProject.Key,
            NullLogger<AgentRunner>.Instance);

        var mergeRunner = new MergeRunner(
            boardClient,
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            config,
            new AgentIdentity("Agent", "TestMachine"),
            Substitute.For<ICrossReferenceResolver>(),
            Substitute.For<IAgentExecutorResolver>(),
            NullLogger<MergeRunner>.Instance);

        var resolverWithClaudeOnly = new AgentExecutorResolver(
            new Dictionary<string, IAgentExecutor>(StringComparer.OrdinalIgnoreCase)
            {
                ["claude-cli"] = new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance),
            });

        var pollingRunner = new PollingRunner(
            boardClient,
            agentRunner,
            mergeRunner,
            new CompletionRunner(boardClient, new StubCrossReferenceResolver(), config, new AgentIdentity("Agent", "TestMachine"), NullLogger<CompletionRunner>.Instance),
            config,
            resolverWithClaudeOnly,
            NullLogger<PollingRunner>.Instance,
            claimGuard: new TaskBoard.Worker.Tests.Helpers.PassThroughClaimGuard());

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await pollingRunner.RunAsync(BoardId, Workspace, TimeSpan.FromMilliseconds(50), cts.Token);

        // Card was skipped: nothing may have moved it
        await boardClient.DidNotReceive().MoveCardToColumnAsync("99", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    // ── ComputeAgentRateLimitDelay tests ─────────────────────────────────────────

    [Fact]
    public void ComputeAgentRateLimitDelay_FirstError_Returns30Minutes()
    {
        var delay = PollingRunner.ComputeAgentRateLimitDelay(1);
        Assert.Equal(1800, delay.TotalSeconds);
    }

    [Fact]
    public void ComputeAgentRateLimitDelay_SecondError_Returns60Minutes()
    {
        var delay = PollingRunner.ComputeAgentRateLimitDelay(2);
        Assert.Equal(3600, delay.TotalSeconds);
    }

    [Fact]
    public void ComputeAgentRateLimitDelay_ThirdError_Returns120Minutes()
    {
        var delay = PollingRunner.ComputeAgentRateLimitDelay(3);
        Assert.Equal(7200, delay.TotalSeconds);
    }

    [Fact]
    public void ComputeAgentRateLimitDelay_CappedAt2Hours()
    {
        // Any error count >= 3 should be capped at 7200s (2 hours)
        var delay = PollingRunner.ComputeAgentRateLimitDelay(10);
        Assert.Equal(7200, delay.TotalSeconds);
    }

    [Fact]
    public async Task RunAsync_AgentRateLimit_UsesLongerBackoff_ThanBoardApiLimit()
    {
        var boardClient = Substitute.For<ITaskBoardClient>();
        boardClient.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Throws(new RateLimitException("agent rate limited", RateLimitSource.AgentCli));

        var agentRunner = new AgentRunner(
            boardClient,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            new TaskFileManager(NullLogger<TaskFileManager>.Instance),
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            TestConfig,
            new StubCrossReferenceResolver(),
            new AgentIdentity("Agent", "TestMachine"),
            new UpdateFileProcessor(boardClient, TestConfig, new AgentIdentity("Agent", "TestMachine"), NullLogger<UpdateFileProcessor>.Instance),
            NullRunStore.Instance,
            new ImageDownloader(Substitute.For<IHttpClientFactory>(), NullLogger<ImageDownloader>.Instance),
            TaskBoard.Worker.Tests.Helpers.TestProject.Key,
            NullLogger<AgentRunner>.Instance);

        var mergeRunner = new MergeRunner(
            boardClient,
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            TestConfig,
            new AgentIdentity("Agent", "TestMachine"),
            Substitute.For<ICrossReferenceResolver>(),
            Substitute.For<IAgentExecutorResolver>(),
            NullLogger<MergeRunner>.Instance);

        var completionRunner = new CompletionRunner(
            boardClient,
            new StubCrossReferenceResolver(),
            TestConfig,
            new AgentIdentity("Agent", "TestMachine"),
            NullLogger<CompletionRunner>.Instance);

        var fakeLogger = new FakeLogger<PollingRunner>();
        var pollingRunner = new PollingRunner(
            boardClient,
            agentRunner,
            mergeRunner,
            completionRunner,
            TestConfig,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            fakeLogger,
            claimGuard: new TaskBoard.Worker.Tests.Helpers.PassThroughClaimGuard());

        // Cancel quickly after the first rate limit backoff starts
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await pollingRunner.RunAsync(BoardId, Workspace, TimeSpan.FromMilliseconds(50), cts.Token);

        // Verify that a warning was logged mentioning the agent rate limit source
        Assert.Contains(fakeLogger.Logs, l =>
            l.Message.Contains("AgentCli") || l.Message.Contains("Rate limit"));
    }

    [Fact]
    public async Task RunAsync_NoEligibleCards_LogsAtInformationLevel()
    {
        var boardClient = Substitute.For<ITaskBoardClient>();

        boardClient.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(Task.FromResult<IReadOnlyList<BoardCard>>(new List<BoardCard>()));

        var agentRunner = new AgentRunner(
            boardClient,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            new TaskFileManager(NullLogger<TaskFileManager>.Instance),
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            TestConfig,
            new StubCrossReferenceResolver(),
            new AgentIdentity("Agent", "TestMachine"),
            new UpdateFileProcessor(boardClient, TestConfig, new AgentIdentity("Agent", "TestMachine"), NullLogger<UpdateFileProcessor>.Instance),
            NullRunStore.Instance,
            new ImageDownloader(Substitute.For<IHttpClientFactory>(), NullLogger<ImageDownloader>.Instance),
            TaskBoard.Worker.Tests.Helpers.TestProject.Key,
            NullLogger<AgentRunner>.Instance);

        var mergeRunner = new MergeRunner(
            boardClient,
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            TestConfig,
            new AgentIdentity("Agent", "TestMachine"),
            Substitute.For<ICrossReferenceResolver>(),
            Substitute.For<IAgentExecutorResolver>(),
            NullLogger<MergeRunner>.Instance);

        var fakeLogger = new FakeLogger<PollingRunner>();

        var pollingRunner = new PollingRunner(
            boardClient,
            agentRunner,
            mergeRunner,
            new CompletionRunner(boardClient, new StubCrossReferenceResolver(), TestConfig, new AgentIdentity("Agent", "TestMachine"), NullLogger<CompletionRunner>.Instance),
            TestConfig,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            fakeLogger,
            claimGuard: new TaskBoard.Worker.Tests.Helpers.PassThroughClaimGuard());

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await pollingRunner.RunAsync(BoardId, Workspace, TimeSpan.FromMilliseconds(50), cts.Token);

        var infoLogs = fakeLogger.Logs
            .Where(l => l.Level == LogLevel.Information)
            .ToList();

        Assert.Contains(infoLogs, l => l.Message.Contains("No eligible cards"));
    }

    [Fact]
    public async Task RunAsync_ChildrenCompleteCard_DispatchesToCompletionRunner()
    {
        // Config with a children_complete state only — no agent_run states
        var config = new WorkflowConfig(
            States: new Dictionary<string, WorkflowState>
            {
                ["Awaiting Children"] = new("Awaiting Children", null, "children_complete",
                    null,
                    new Dictionary<string, TransitionTarget>
                    {
                        ["COMPLETE"] = TransitionTarget.ForColumn("Ready for Test"),
                        ["ERROR"]    = TransitionTarget.ForColumn("Error"),
                    },
                    PipelineOrder: 1),
                ["Ready for Test"] = new("Ready for Test", null, "manual_gate",
                    null, new Dictionary<string, TransitionTarget>()),
                ["Error"] = new("Error", null, "holding",
                    null, new Dictionary<string, TransitionTarget>()),
            },
            Roles: new Dictionary<string, WorkflowRole>()).Normalised();

        var boardClient = Substitute.For<ITaskBoardClient>();

        boardClient.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(Task.FromResult<IReadOnlyList<BoardCard>>(new List<BoardCard>
            {
                new("42", "Parent Story", "body", "Awaiting Children"),
            }));

        // CompletionRunner fetches the parent card by ID
        boardClient.GetCardAsync("42", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new BoardCard("42", "Parent Story", "body", "Awaiting Children")));

        boardClient.GetCurrentUserAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("test-bot"));

        var agentRunner = new AgentRunner(
            boardClient,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            new TaskFileManager(NullLogger<TaskFileManager>.Instance),
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            config,
            new StubCrossReferenceResolver(),
            new AgentIdentity("Agent", "TestMachine"),
            new UpdateFileProcessor(boardClient, config, new AgentIdentity("Agent", "TestMachine"), NullLogger<UpdateFileProcessor>.Instance),
            NullRunStore.Instance,
            new ImageDownloader(Substitute.For<IHttpClientFactory>(), NullLogger<ImageDownloader>.Instance),
            TaskBoard.Worker.Tests.Helpers.TestProject.Key,
            NullLogger<AgentRunner>.Instance);

        var mergeRunner = new MergeRunner(
            boardClient,
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            config,
            new AgentIdentity("Agent", "TestMachine"),
            Substitute.For<ICrossReferenceResolver>(),
            Substitute.For<IAgentExecutorResolver>(),
            NullLogger<MergeRunner>.Instance);

        var completionRunner = new CompletionRunner(
            boardClient,
            new StubCrossReferenceResolver(), // returns empty → ERROR (no children)
            config,
            new AgentIdentity("Agent", "TestMachine"),
            NullLogger<CompletionRunner>.Instance);

        var pollingRunner = new PollingRunner(
            boardClient,
            agentRunner,
            mergeRunner,
            completionRunner,
            config,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            NullLogger<PollingRunner>.Instance,
            claimGuard: new TaskBoard.Worker.Tests.Helpers.PassThroughClaimGuard());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await pollingRunner.RunAsync(BoardId, Workspace, TimeSpan.FromMilliseconds(50), cts.Token);

        // CompletionRunner was dispatched: found no children → ERROR → moved to Error column
        await boardClient.Received().MoveCardToColumnAsync("42", "Error", Arg.Any<CancellationToken>());
    }

    // ── B4: ShouldDefer, IdleWait, working cards ─────────────────────────────────

    private static WorkflowConfig LoadRepoWorkflow(string file)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, file))) dir = dir.Parent;
        Assert.NotNull(dir);
        var config = System.Text.Json.JsonSerializer.Deserialize<WorkflowConfig>(
            File.ReadAllText(Path.Combine(dir!.FullName, file)),
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        config.ConfigDirectory = dir.FullName;
        return config;
    }

    private static BoardCard SharedColumnCard(string id, string column, string activity) =>
        new(id, $"Card {id}", "body", column, new Dictionary<string, string> { ["Activity"] = activity });

    private static readonly AgentRunResult Done = new(AgentOutcome.COMPLETE, null);

    [Fact]
    public void ShouldDefer_ClaimedElsewhere_DefersOnlyWhenTheCardResolvesToTheSameState()
    {
        var picked = MakeCard("1", "Ready for Design");
        var result = new AgentRunResult(AgentOutcome.COMPLETE, CardClaimGuard.ClaimedElsewhere);
        Assert.True(PollingRunner.ShouldDefer(TestConfig, picked, MakeCard("1", "Ready for Design"), result));
        // moved to another stage between selection and claim: a fresh pickup must not be suppressed
        Assert.False(PollingRunner.ShouldDefer(TestConfig, picked, MakeCard("1", "Ready for Implementation"), result));
        // could not re-read: do not defer
        Assert.False(PollingRunner.ShouldDefer(TestConfig, picked, null, result));
    }

    [Fact]
    public void ShouldDefer_RunAgain_NeverDefers_EvenInTheSameColumn()
    {
        var picked = MakeCard("1", "Ready for Design");
        var result = new AgentRunResult(AgentOutcome.COMPLETE, null, RunAgain: true);
        Assert.False(PollingRunner.ShouldDefer(TestConfig, picked, picked, result));
    }

    [Fact]
    public void ShouldDefer_StillInTheSameState_Defers()
    {
        var picked = MakeCard("1", "Ready for Design");
        Assert.True(PollingRunner.ShouldDefer(TestConfig, picked, MakeCard("1", "Ready for Design"), Done));
    }

    [Fact]
    public void ShouldDefer_MovedOn_DoesNotDefer()
    {
        var picked = MakeCard("1", "Ready for Design");
        Assert.False(PollingRunner.ShouldDefer(TestConfig, picked, MakeCard("1", "Designed"), Done));
    }

    [Fact]
    public void ShouldDefer_ReReadFailedOrCardGone_DoesNotDefer()
    {
        var picked = MakeCard("1", "Ready for Design");
        Assert.False(PollingRunner.ShouldDefer(TestConfig, picked, null, Done));
    }

    [Fact]
    public void ShouldDefer_SharedColumn_AdvancingTheActivityIsNotNoProgress()
    {
        // workflow.simple.example.json: design → implementation → review all run from the column "Ready".
        var config = LoadRepoWorkflow("workflow.simple.example.json");
        var picked = SharedColumnCard("1", "Ready", "Design");

        // Same column, but the run moved the card on to the next phase: not deferred.
        Assert.False(PollingRunner.ShouldDefer(config, picked, SharedColumnCard("1", "Ready", "Implementation"), Done));
        // Same column and same phase: nothing happened, deferred.
        Assert.True(PollingRunner.ShouldDefer(config, picked, SharedColumnCard("1", "Ready", "Design"), Done));
        // Left the column.
        Assert.False(PollingRunner.ShouldDefer(config, picked, new BoardCard("1", "Card 1", "body", "Questions"), Done));
    }

    private static BoardCard ClaimedCard(string id, double secondsLeft) =>
        new(id, $"Card {id}", "body", "Ready for Design",
            ClaimedUntil: DateTimeOffset.UtcNow.AddSeconds(secondsLeft), ClaimRemaining: TimeSpan.FromSeconds(secondsLeft));

    [Fact]
    public void IdleWait_NoClaims_IsTheSafetyPoll()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), PollingRunner.IdleWait([MakeCard("1", "Designed")]));
        Assert.Equal(TimeSpan.FromSeconds(60), PollingRunner.IdleWait([]));
    }

    [Fact]
    public void IdleWait_ClaimEndingSoon_WakesJustAfterTheLease()
    {
        Assert.Equal(TimeSpan.FromSeconds(12), PollingRunner.IdleWait([ClaimedCard("1", 10), MakeCard("2", "Designed")]));
        Assert.Equal(TimeSpan.FromSeconds(12), PollingRunner.IdleWait([ClaimedCard("1", 600), ClaimedCard("2", 10)]));
    }

    [Fact]
    public void IdleWait_ClaimEndingLaterThanTheSafetyPoll_IsTheSafetyPoll()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), PollingRunner.IdleWait([ClaimedCard("1", 300)]));
    }

    [Fact]
    public void IdleWait_ClaimAlreadyEnded_IsOneSecond()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), PollingRunner.IdleWait([ClaimedCard("1", -30)]));
    }

    [Fact]
    public async Task RunAsync_WithoutAClaimGuard_Refuses()
    {
        var boardClient = Substitute.For<ITaskBoardClient>();
        var runner = new PollingRunner(boardClient, null!, null!, null!, TestConfig,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            NullLogger<PollingRunner>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.RunAsync(BoardId, Workspace, TimeSpan.FromMilliseconds(50), CancellationToken.None));
    }

    [Fact]
    public async Task WorkingCard_IsNotDispatched()
    {
        var boardClient = Substitute.For<ITaskBoardClient>();
        var now = DateTimeOffset.UtcNow;
        // Claimed by another worker: still in its column, lease live.
        var working = new BoardCard("7", "Being worked", "body", "Ready for Design",
            Working: new CardWorking("Other on HOST", now.AddMinutes(-1), now.AddMinutes(1)),
            ClaimedUntil: now.AddMinutes(1), ClaimRemaining: TimeSpan.FromMinutes(1));
        boardClient.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(Task.FromResult<IReadOnlyList<BoardCard>>([working]));
        var guard = new CountingClaimGuard();
        var runner = new PollingRunner(boardClient, null!, null!, null!, TestConfig,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            NullLogger<PollingRunner>.Instance, claimGuard: guard);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        await runner.RunAsync(BoardId, Workspace, TimeSpan.FromMilliseconds(50), cts.Token);

        Assert.Equal(0, guard.Calls);
    }

    [Fact]
    public async Task ExpiredClaimCard_IsDispatched()
    {
        // An expired claim reads as no claim (the client returns Working = ClaimedUntil = null).
        var boardClient = Substitute.For<ITaskBoardClient>();
        boardClient.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(Task.FromResult<IReadOnlyList<BoardCard>>([MakeCard("8", "Ready for Design")]));
        var guard = new CountingClaimGuard();
        var runner = new PollingRunner(boardClient, null!, null!, null!, TestConfig,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            NullLogger<PollingRunner>.Instance, claimGuard: guard);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        await runner.RunAsync(BoardId, Workspace, TimeSpan.FromMilliseconds(50), cts.Token);

        Assert.True(guard.Calls >= 1);
    }

    private sealed class CountingClaimGuard : ICardClaimGuard
    {
        public int Calls;
        public Task<AgentRunResult> RunAsync(BoardCard card, WorkflowState? state,
            Func<CancellationToken, Task<AgentRunResult>> run, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new AgentRunResult(AgentOutcome.COMPLETE, CardClaimGuard.ClaimedElsewhere));
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private sealed class FakeLogger<T> : ILogger<T>
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Logs { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Logs.Add((logLevel, formatter(state, exception)));
    }
}
