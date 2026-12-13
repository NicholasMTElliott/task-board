using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using TaskBoard.Board.Events;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;
using static TaskBoard.Worker.Tests.Helpers.TestGitHelper;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// Integration tests for role-level fallback wiring in <see cref="AgentRunner"/>.
/// Pinned behaviour:
/// <list type="bullet">
///   <item>Main step: primary throws <see cref="RateLimitException"/> →
///         fallback runs and produces the result; the run COMPLETEs and the
///         persisted <c>step_result</c> records the FALLBACK's provider/model,
///         not the role's primary.</item>
///   <item><c>CliInfrastructureException</c> from the primary triggers fallback.</item>
///   <item>Generic exception (classifies AGENT_ERROR) triggers fallback because
///         it happened before a valid AgentResult existed.</item>
///   <item>When all attempts hit RATE_LIMIT, the runner restores the card to the
///         trigger column (existing top-level handler).</item>
///   <item>Cancellation is never a fallback trigger — propagates immediately.</item>
/// </list>
/// </summary>
public class AgentRunnerRoleFallbackTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _worktreeBase;
    private readonly ITaskBoardClient _boardClient;

    private const string TriggerColumn = "Ready for Design";
    private const string CompletedColumn = "Designed";
    private const string CardId = "card-42";
    private const string CardTitle = "Auth Feature";
    private const string BoardId = "board-1";

    public AgentRunnerRoleFallbackTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "rfb-tests-" + Guid.NewGuid().ToString("N")[..8]);
        _worktreeBase = _tempDir + "-worktrees";
        Directory.CreateDirectory(_tempDir);
        InitTestGitRepo(_tempDir);

        _boardClient = Substitute.For<ITaskBoardClient>();
        _boardClient.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(new List<BoardCard>
            {
                new(CardId, CardTitle, "Description", TriggerColumn),
            });
        _boardClient.GetCardCommentsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<CardComment>>(new List<CardComment>()));
    }

    public void Dispose()
    {
        CleanupDirectory(_worktreeBase);
        try { RunGitSync(_tempDir, "worktree", "prune"); } catch { }
        CleanupDirectory(_tempDir);
    }

    private static void CleanupDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            var attrs = File.GetAttributes(file);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
        }
        Directory.Delete(path, recursive: true);
    }

    private static void InitTestGitRepo(string path)
    {
        RunGitSync(path, "init");
        RunGitSync(path, "config", "user.email", "test@test.com");
        RunGitSync(path, "config", "user.name", "Test");
        File.WriteAllText(Path.Combine(path, ".gitignore"), ".aiboard/\n");
        File.WriteAllText(Path.Combine(path, ".gitkeep"), "");
        RunGitSync(path, "add", ".");
        RunGitSync(path, "commit", "-m", "initial");
    }

    private static AgentResult CompleteResult(string detail = "ok") =>
        new(AgentOutcome.COMPLETE, Detail: detail);

    private WorkflowConfig BuildConfig(List<RoleFallback>? fallbacks = null,
        List<FailureReason>? fallbackOn = null, string? onQuotaOut = null)
    {
        return new WorkflowConfig(
            States: new Dictionary<string, WorkflowState>
            {
                [TriggerColumn] = new("Ready for Design", null, "agent_run",
                    null,
                    new Dictionary<string, TransitionTarget>
                    {
                        ["COMPLETE"]    = TransitionTarget.ForColumn(CompletedColumn),
                        ["NEEDS_INFO"]  = TransitionTarget.ForColumn("Design Questions"),
                        ["ERROR"]       = TransitionTarget.ForColumn("Error"),
                    },
                    GitBehavior: "discard",
                    Steps: new List<WorkflowStep>
                    {
                        new("design", "senior_engineer", TaskPrompt: "Design {TaskName} ({TaskId})"),
                    }),
                [CompletedColumn] = new(CompletedColumn, null, "manual_gate", null,
                    new Dictionary<string, TransitionTarget>()),
                ["Design Questions"] = new("Design Questions", null, "holding", null,
                    new Dictionary<string, TransitionTarget>()),
                ["Error"] = new("Error", null, "holding", null,
                    new Dictionary<string, TransitionTarget>()),
            },
            Roles: new Dictionary<string, WorkflowRole>
            {
                ["senior_engineer"] = new(
                    "claude-opus-4-6", "You are a Senior Engineer.",
                    new List<string> { "Technical Design" },
                    Provider: "docker-claude-cli",
                    Fallbacks: fallbacks,
                    FallbackOn: fallbackOn,
                    OnQuotaOut: onQuotaOut),
            });
    }

    private sealed class PlanGate(Func<WorkflowConfig, QuotaRunPlan> plan, WorkflowConfig config) : IQuotaGate
    {
        public TaskBoard.Board.Quota.QuotaSnapshot Snapshot => TaskBoard.Board.Quota.QuotaSnapshot.Empty;
        public TimeSpan? NextWake => null;
        public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;
        public TaskBoard.Board.Quota.QuotaVerdict Evaluate(BoardCard card, WorkflowState state) => TaskBoard.Board.Quota.QuotaVerdict.Free;
        public Task<QuotaProbes> TryTakeProbesAsync(BoardCard card, WorkflowState state, TaskBoard.Board.Quota.QuotaVerdict v, CancellationToken ct) => Task.FromResult(QuotaProbes.None);
        public Task ReleaseProbesAsync(QuotaProbes probes, CancellationToken ct) => Task.CompletedTask;
        public Task<QuotaRunPlan> PlanRunAsync(BoardCard card, WorkflowState state, string runId, CancellationToken ct) =>
            Task.FromResult(plan(config));
    }

    /// <summary>The plan the real gate builds for a blocked claude: the role's first fallback becomes its provider.</summary>
    private static QuotaRunPlan SwapPlan(WorkflowConfig config, string reason)
    {
        var role = config.Roles["senior_engineer"];
        var fb = role.Fallbacks![0];
        var effective = role with
        {
            Provider = fb.Provider, Model = fb.Model ?? role.Model,
            Fallbacks = role.Fallbacks.Skip(1).ToList(), SubstitutedParams = fb.ProviderParams,
        };
        return new QuotaRunPlan(new Dictionary<string, QuotaSwap>
        {
            ["senior_engineer"] = new("senior_engineer", effective, role.Provider, fb.Provider, reason),
        });
    }

    [Fact]
    public async Task OnQuotaOutWait_RateLimitStaysARateLimit_NoFallbackRuns()
    {
        var primary = Substitute.For<IAgentExecutor>();
        primary.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Throws(new RateLimitException("limit", signal: new RateLimitSignal("claude")));
        var fallback = Substitute.For<IAgentExecutor>();
        var config = BuildConfig(fallbacks: [new("docker-codex", Model: "gpt-5.5")]); // default policy: wait

        await Assert.ThrowsAsync<RateLimitException>(() =>
            CreateRunner(primary, fallback, config).ExecuteAsync(CardId, BoardId, _tempDir, CancellationToken.None));
        await fallback.DidNotReceive().ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("policy")]
    public async Task QuotaPlanSwap_RunsTheFallbackAsThePrimary_AndSaysSoInTheHistory(string reason)
    {
        var primary = Substitute.For<IAgentExecutor>();
        AgentExecutionContext? seen = null;
        var fallback = Substitute.For<IAgentExecutor>();
        fallback.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call => { seen = call.Arg<AgentExecutionContext>(); return CompleteResult(); });
        var config = BuildConfig(fallbacks: [new("docker-codex", Model: "gpt-5.5", ProviderParams: new() { ["sandbox"] = "read-only" })],
            onQuotaOut: reason == "policy" ? "substitute" : "ask");
        var events = new Helpers.FakeCardEvents();

        var runner = CreateRunner(primary, fallback, config, gate: new PlanGate(c => SwapPlan(c, reason), config), events: events);
        var run = await runner.ExecuteAsync(CardId, BoardId, _tempDir, CancellationToken.None);

        Assert.True(run.Outcome == AgentOutcome.COMPLETE, run.ErrorDetail ?? run.Outcome.ToString());
        await primary.DidNotReceive().ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>());
        Assert.Equal("gpt-5.5", seen!.Model);
        Assert.Equal("read-only", seen.ProviderParams!["sandbox"]);
        var note = Assert.Single(events.Added, e => e.Outcome == "substituted");
        Assert.Equal(reason, note.Data!["reason"]);
        Assert.Equal("docker-codex", note.Data["to"]);
        Assert.Contains("docker-codex", note.Body);
    }

    [Fact]
    public async Task HeldPlan_RunsNothing_AndLeavesTheCardWhereItIs()
    {
        // P4-2 (H3): quota changed after selection and this worker can run no fallback: no executor starts, the card is not moved,
        // and the run returns at once so the claim guard releases the claim.
        var primary = Substitute.For<IAgentExecutor>();
        var fallback = Substitute.For<IAgentExecutor>();
        var config = BuildConfig(fallbacks: [new("docker-codex", Model: "gpt-5.5")], onQuotaOut: "substitute");
        var events = new Helpers.FakeCardEvents();

        var result = await CreateRunner(primary, fallback, config, gate: new PlanGate(_ => QuotaRunPlan.Held(), config), events: events)
            .ExecuteAsync(CardId, BoardId, _tempDir, CancellationToken.None);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.True(result.Held); // an explicit status, not message text
        await primary.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
        await fallback.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
        await _boardClient.DidNotReceiveWithAnyArgs().MoveCardToColumnAsync(default!, default!, default);
        Assert.DoesNotContain(events.Added, e => e.Outcome == "substituted");
    }

    [Fact]
    public async Task FallbackOnFailure_IsNeverSilent_TheHistoryNamesIt()
    {
        var primary = Substitute.For<IAgentExecutor>();
        primary.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Throws(new CliInfrastructureException("docker daemon not running"));
        var fallback = Substitute.For<IAgentExecutor>();
        fallback.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>()).Returns(CompleteResult());
        var events = new Helpers.FakeCardEvents();

        await CreateRunner(primary, fallback, BuildConfig(fallbacks: [new("docker-codex", Model: "gpt-5.5")]), events: events)
            .ExecuteAsync(CardId, BoardId, _tempDir, CancellationToken.None);

        var note = Assert.Single(events.Added, e => e.Outcome == "substituted");
        Assert.Equal("failure", note.Data!["reason"]);
    }

    private AgentRunner CreateRunner(
        IAgentExecutor primaryExec,
        IAgentExecutor fallbackExec,
        WorkflowConfig config,
        IRunStore? runStore = null,
        IQuotaGate? gate = null,
        ICardEvents? events = null)
    {
        var resolver = new AgentExecutorResolver(
            new Dictionary<string, IAgentExecutor>(StringComparer.OrdinalIgnoreCase)
            {
                ["docker-claude-cli"] = primaryExec,
                ["docker-codex"]      = fallbackExec,
                ["stub"]              = primaryExec, // for any incidental resolves
            });

        return new AgentRunner(
            _boardClient,
            resolver,
            new TaskFileManager(NullLogger<TaskFileManager>.Instance),
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            config,
            new StubCrossReferenceResolver(),
            new AgentIdentity("Agent", "TestMachine"),
            new UpdateFileProcessor(_boardClient, config, new AgentIdentity("Agent", "TestMachine"), NullLogger<UpdateFileProcessor>.Instance),
            runStore ?? NullRunStore.Instance,
            new ImageDownloader(Substitute.For<IHttpClientFactory>(), NullLogger<ImageDownloader>.Instance),
            TaskBoard.Worker.Tests.Helpers.TestProject.Key,
            NullLogger<AgentRunner>.Instance,
            cardEvents: events,
            quotaGate: gate);
    }

    // ── Tests ──────────────────────────────────────────────────────────

    [Fact]
    public async Task PrimaryRateLimit_FallbackSucceeds_RunCompletesAndCardMovesToCompletedColumn()
    {
        // Primary throws RATE_LIMIT; the role says onQuotaOut substitute (the only automatic path, P4-3). Fallback
        // returns COMPLETE. Run should complete normally — operator never sees
        // a card-back-to-Ready bounce just because the primary's quota was hit.
        var primary = Substitute.For<IAgentExecutor>();
        primary.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Throws(new RateLimitException("Claude rate limited", RateLimitSource.AgentCli));

        var fallback = Substitute.For<IAgentExecutor>();
        fallback.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(CompleteResult("Designed by codex"));

        var config = BuildConfig(fallbacks: new List<RoleFallback>
        {
            new("docker-codex", Model: "gpt-5.5"),
        }, onQuotaOut: "substitute");

        var runner = CreateRunner(primary, fallback, config);

        await runner.ExecuteAsync(CardId, BoardId, _tempDir, CancellationToken.None);

        // Fallback executor was invoked exactly once.
        await fallback.Received(1).ExecuteAsync(
            Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>());
        // Card moved to the COMPLETE column (fallback succeeded → the run
        // succeeded → the orchestrator transitioned forward).
        await _boardClient.Received().MoveCardToColumnAsync(
            CardId, CompletedColumn, Arg.Any<CancellationToken>());
        // And not to Error / Design Questions.
        await _boardClient.DidNotReceive().MoveCardToColumnAsync(
            CardId, "Error", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PrimaryRateLimit_FallbackContextHasFallbackModel()
    {
        // The fallback's executor must see the FALLBACK model in its
        // AgentExecutionContext, not the role's primary model — that's how
        // the right CLI flag (--model) gets passed through.
        var primary = Substitute.For<IAgentExecutor>();
        primary.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Throws(new RateLimitException("RL", RateLimitSource.AgentCli));

        AgentExecutionContext? capturedFallbackContext = null;
        var fallback = Substitute.For<IAgentExecutor>();
        fallback.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedFallbackContext = call.Arg<AgentExecutionContext>();
                return CompleteResult();
            });

        var config = BuildConfig(fallbacks: new List<RoleFallback>
        {
            new("docker-codex", Model: "gpt-5.5"),
        }, onQuotaOut: "substitute");

        var runner = CreateRunner(primary, fallback, config);
        await runner.ExecuteAsync(CardId, BoardId, _tempDir, CancellationToken.None);

        Assert.NotNull(capturedFallbackContext);
        Assert.Equal("gpt-5.5", capturedFallbackContext!.Model);
    }

    [Fact]
    public async Task PrimaryInfrastructureFailure_FallbackSucceeds_RunCompletes()
    {
        // CliInfrastructureException is in the default fallback set. Should fire.
        var primary = Substitute.For<IAgentExecutor>();
        primary.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Throws(new CliInfrastructureException("docker daemon not running"));

        var fallback = Substitute.For<IAgentExecutor>();
        fallback.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(CompleteResult());

        var config = BuildConfig(fallbacks: new List<RoleFallback>
        {
            new("docker-codex", Model: "gpt-5.5"),
        });

        var runner = CreateRunner(primary, fallback, config);
        await runner.ExecuteAsync(CardId, BoardId, _tempDir, CancellationToken.None);

        await fallback.Received(1).ExecuteAsync(
            Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>());
        await _boardClient.Received().MoveCardToColumnAsync(
            CardId, CompletedColumn, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PrimaryGenericException_FallbackSucceeds_RunCompletes()
    {
        // A generic InvalidOperationException classifies as AGENT_ERROR, but it
        // happened before the primary produced a valid AgentResult. Default
        // role fallback now treats that as provider redundancy and tries Codex.
        var primary = Substitute.For<IAgentExecutor>();
        primary.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Throws(new InvalidOperationException("parser blew up"));

        var fallback = Substitute.For<IAgentExecutor>();
        fallback.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(CompleteResult("fallback recovered"));

        var config = BuildConfig(fallbacks: new List<RoleFallback>
        {
            new("docker-codex", Model: "gpt-5.5"),
        });

        var runner = CreateRunner(primary, fallback, config);
        await runner.ExecuteAsync(CardId, BoardId, _tempDir, CancellationToken.None);

        await fallback.Received(1).ExecuteAsync(
            Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>());
        await _boardClient.Received().MoveCardToColumnAsync(
            CardId, CompletedColumn, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PrimaryTimeout_DefaultFallbackOn_FallbackRuns()
    {
        // TIMEOUT is also a pre-result executor failure. Default fallbackOn
        // covers every non-cancellation exception category.
        var primary = Substitute.For<IAgentExecutor>();
        primary.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Throws(new TimeoutException("CLI inactivity timer fired"));

        var fallback = Substitute.For<IAgentExecutor>();
        fallback.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(CompleteResult());

        var config = BuildConfig(fallbacks: new List<RoleFallback>
        {
            new("docker-codex", Model: "gpt-5.5"),
        });

        var runner = CreateRunner(primary, fallback, config);
        await runner.ExecuteAsync(CardId, BoardId, _tempDir, CancellationToken.None);

        await fallback.Received(1).ExecuteAsync(
            Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PrimaryTimeout_TimeoutOptedIn_FallbackRuns()
    {
        var primary = Substitute.For<IAgentExecutor>();
        primary.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Throws(new TimeoutException("inactivity"));

        var fallback = Substitute.For<IAgentExecutor>();
        fallback.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(CompleteResult());

        var config = BuildConfig(
            fallbacks: new List<RoleFallback> { new("docker-codex", Model: "gpt-5.5") },
            fallbackOn: new List<FailureReason>
            {
                FailureReason.RATE_LIMIT,
                FailureReason.INFRASTRUCTURE,
                FailureReason.TIMEOUT, // explicit opt-in
            });

        var runner = CreateRunner(primary, fallback, config);
        await runner.ExecuteAsync(CardId, BoardId, _tempDir, CancellationToken.None);

        await fallback.Received(1).ExecuteAsync(
            Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AllAttemptsRateLimited_PropagatesRateLimitException()
    {
        // Primary AND fallback both rate-limited. The orchestrator's outer
        // top-level handler should still take the card back to the trigger
        // column (existing behaviour); the test verifies the wrapper doesn't
        // swallow the final exception.
        var primary = Substitute.For<IAgentExecutor>();
        primary.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Throws(new RateLimitException("primary RL", RateLimitSource.AgentCli));

        var fallback = Substitute.For<IAgentExecutor>();
        fallback.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Throws(new RateLimitException("fallback RL", RateLimitSource.AgentCli));

        var config = BuildConfig(fallbacks: new List<RoleFallback>
        {
            new("docker-codex", Model: "gpt-5.5"),
        });

        var runner = CreateRunner(primary, fallback, config);

        await Assert.ThrowsAsync<RateLimitException>(
            () => runner.ExecuteAsync(CardId, BoardId, _tempDir, CancellationToken.None));

        // The card never left the trigger column, so nothing moves it (existing rate-limit handler).
        await _boardClient.DidNotReceiveWithAnyArgs().MoveCardToColumnAsync(default!, default!, default);
    }

    [Fact]
    public async Task PrimaryAgentReturnsErrorOutcome_FallbackNotInvoked()
    {
        // The agent returned a successful run that DECLARED outcome=ERROR
        // (its in-band quality verdict). This must NOT trigger fallback —
        // fallback is for runtime exceptions, not quality signals.
        var primary = Substitute.For<IAgentExecutor>();
        primary.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(new AgentResult(AgentOutcome.ERROR, Detail: "I cannot complete this task"));

        var fallback = Substitute.For<IAgentExecutor>();

        var config = BuildConfig(fallbacks: new List<RoleFallback>
        {
            new("docker-codex", Model: "gpt-5.5"),
        });

        var runner = CreateRunner(primary, fallback, config);
        await runner.ExecuteAsync(CardId, BoardId, _tempDir, CancellationToken.None);

        await fallback.DidNotReceive().ExecuteAsync(
            Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>());
        // The agent's ERROR outcome routes via the workflow's ERROR transition.
        await _boardClient.Received().MoveCardToColumnAsync(
            CardId, "Error", Arg.Any<CancellationToken>());
    }

    /// <summary>The real quota gate, except that the account goes out right before a run is planned (the race: free at selection, out at the plan).</summary>
    private sealed class RaceGate(IQuotaGate inner, Func<Task> goOut) : IQuotaGate
    {
        public int Plans;
        public TaskBoard.Board.Quota.QuotaSnapshot Snapshot => inner.Snapshot;
        public TimeSpan? NextWake => inner.NextWake;
        public Task RefreshAsync(CancellationToken ct) => inner.RefreshAsync(ct);
        public TaskBoard.Board.Quota.QuotaVerdict Evaluate(BoardCard card, WorkflowState state) => inner.Evaluate(card, state);
        public Task<QuotaProbes> TryTakeProbesAsync(BoardCard card, WorkflowState state, TaskBoard.Board.Quota.QuotaVerdict v, CancellationToken ct) =>
            inner.TryTakeProbesAsync(card, state, v, ct);
        public Task ReleaseProbesAsync(QuotaProbes probes, CancellationToken ct) => inner.ReleaseProbesAsync(probes, ct);
        public async Task<QuotaRunPlan> PlanRunAsync(BoardCard card, WorkflowState state, string runId, CancellationToken ct)
        {
            Interlocked.Increment(ref Plans);
            await goOut();
            return await inner.PlanRunAsync(card, state, runId, ct);
        }
    }

    [Theory]
    [InlineData("wait")] // waiting is the policy: held
    [InlineData("ask")]  // the owner has not chosen the alternative: held (and asked)
    [InlineData("substitute")] // the fallback's own account is out too (loaded although Codex is no role's primary): held
    public async Task QuotaGoingOutBetweenSelectionAndPlan_HoldsTheRun_ReleasesTheClaim_AndDefersTheCard(string policy)
    {
        // The whole path on the scratch database: the poller selects the card (quota free), the real claim guard claims it, the run
        // plans and finds the account out. It must run nothing, release the claim, leave the card where it is and not be picked again
        // at once.
        var project = "held-" + Guid.NewGuid().ToString("N")[..8];
        var account = "h-" + Guid.NewGuid().ToString("N")[..8];
        using var ds = Npgsql.NpgsqlDataSource.Create(TaskBoard.Worker.Tests.Helpers.TestDatabase.ConnectionString);
        try { await using var probe = ds.CreateCommand("SELECT 1 FROM harness_quota LIMIT 1"); await probe.ExecuteScalarAsync(); }
        catch (Exception e) { TaskBoard.Worker.Tests.Helpers.TestDb.FailIfRequired(e); return; }
        try
        {
            var db = new DbTaskBoardClient(ds,
                Microsoft.Extensions.Options.Options.Create(new DbBoardOptions { Project = project }),
                NullLogger<DbTaskBoardClient>.Instance);
            var id = await db.CreateCardAsync(new CreateCardRequest("Held card", "", TargetColumn: TriggerColumn), CancellationToken.None);
            var card = new BoardCard(id, "Held card", "Description", TriggerColumn);
            _boardClient.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
                .Returns(new List<BoardCard> { card });
            _boardClient.GetCardAsync(id, Arg.Any<CancellationToken>()).Returns(card);

            var config = BuildConfig(fallbacks: [new("docker-codex", Model: "gpt-5.5")], onQuotaOut: policy);
            var store = new TaskBoard.Board.Quota.PgHarnessQuota(ds);
            var accounts = new TaskBoard.Board.Quota.QuotaAccounts(new Dictionary<string, string>
                { ["claude"] = account, ["codex"] = account + "-codex" });
            var real = new QuotaGateService(config, store, new TaskBoard.Board.Quota.PgQuotaDecisions(ds), accounts,
                new ProjectKey(project), NullLogger<QuotaGateService>.Instance);
            var gate = new RaceGate(real, async () =>
            {
                await store.MarkOutAsync("claude", account, null, null, null, default);
                if (policy == "substitute") await store.MarkOutAsync("codex", account + "-codex", null, null, null, default);
            });

            var primary = Substitute.For<IAgentExecutor>();
            var fallback = Substitute.For<IAgentExecutor>();
            var runner = CreateRunner(primary, fallback, config, gate: gate);
            var guard = new CardClaimGuard(new TaskBoard.Board.Claims.PgCardClaims(ds), new AgentIdentity("Test", "HOST"),
                NullLogger<CardClaimGuard>.Instance);
            var polling = new PollingRunner(_boardClient, runner, null!, null!, config,
                AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
                NullLogger<PollingRunner>.Instance, claimGuard: guard, quotaGate: gate);
            using var cts = new CancellationTokenSource(2500);
            await polling.RunAsync(BoardId, _tempDir, TimeSpan.FromMilliseconds(20), cts.Token);

            Assert.Equal(1, gate.Plans);                                   // planned once, then held (no second pickup)
            await primary.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
            await fallback.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
            await _boardClient.DidNotReceiveWithAnyArgs().MoveCardToColumnAsync(default!, default!, default);
            await using var claim = ds.CreateCommand("SELECT claim_token, column_name FROM board_card WHERE card_id = $1");
            claim.Parameters.AddWithValue(long.Parse(id));
            await using var r = await claim.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.True(r.IsDBNull(0), "the claim is released");
            Assert.Equal(TriggerColumn, r.GetString(1));
        }
        finally
        {
            await using (var c = ds.CreateCommand("DELETE FROM harness_quota WHERE account_key LIKE $1")) { c.Parameters.AddWithValue(account + "%"); await c.ExecuteNonQueryAsync(); }
            await TaskBoard.Worker.Tests.Helpers.TestDb.DeleteProjectAsync(ds, project);
        }
    }

    [Fact]
    public async Task PrimarySuccess_FallbackNotInvoked()
    {
        // Sanity baseline: primary succeeds → fallback is never resolved.
        var primary = Substitute.For<IAgentExecutor>();
        primary.ExecuteAsync(Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(CompleteResult("primary did the work"));

        var fallback = Substitute.For<IAgentExecutor>();

        var config = BuildConfig(fallbacks: new List<RoleFallback>
        {
            new("docker-codex", Model: "gpt-5.5"),
        });

        var runner = CreateRunner(primary, fallback, config);
        await runner.ExecuteAsync(CardId, BoardId, _tempDir, CancellationToken.None);

        await primary.Received(1).ExecuteAsync(
            Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>());
        await fallback.DidNotReceive().ExecuteAsync(
            Arg.Any<AgentExecutionContext>(), Arg.Any<CancellationToken>());
    }
}
