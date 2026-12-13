using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TaskBoard.Board.Capabilities;
using TaskBoard.Board.Quota;
using TaskBoard.Board.Resources;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>P4-4 slice 3: the resource hold in the selection chain, and the poller using it.</summary>
public class ResourceGateTests
{
    private const string BoardId = "board-1";
    private const string Claude = "claude:subscription";
    private const string Codex = "codex:default";

    private static WorkflowState Agent(string name, int order, params WorkflowStep[] steps) =>
        new(name, null, "agent_run", null,
            new Dictionary<string, TransitionTarget> { ["COMPLETE"] = TransitionTarget.ForColumn("Designed") },
            PipelineOrder: order, Steps: steps.ToList());

    private static readonly WorkflowConfig Config = new WorkflowConfig(
        States: new Dictionary<string, WorkflowState>
        {
            ["Ready for Design"] = Agent("Ready for Design", 1, new WorkflowStep("design", "claude", TaskPrompt: "x")),
            ["Ready for Review"] = Agent("Ready for Review", 2, new WorkflowStep("review", "codex", TaskPrompt: "x")),
            ["Ready for Stub"] = Agent("Ready for Stub", 3, new WorkflowStep("stub", "stub", TaskPrompt: "x")),
            ["Ready for Race"] = Agent("Ready for Race", 4, new WorkflowStep("race", "claude", TaskPrompt: "x",
                Candidates: [new CandidateOverride("docker-claude-cli"), new CandidateOverride("docker-claude-qwen")],
                Evaluator: new EvaluatorConfig("claude", TaskPrompt: "judge"))),
            ["Ready for Local"] = Agent("Ready for Local", 5, new WorkflowStep("local", "qwen", TaskPrompt: "x")),
            ["Ready for Swap"] = Agent("Ready for Swap", 7, new WorkflowStep("swap", "swapper", TaskPrompt: "x")),
            ["Ready for Render"] = Agent("Ready for Render", 6, new WorkflowStep("render", "qwen", TaskPrompt: "x")) with { Requires = ["vram>=12"] },
            ["Designed"] = new("Designed", null, "manual_gate", null, new Dictionary<string, TransitionTarget>()),
        },
        Roles: new Dictionary<string, WorkflowRole>
        {
            ["claude"] = new("m", "x", new List<string>(), Provider: "docker-claude-cli"),
            ["codex"] = new("m", "x", new List<string>(), Provider: "docker-codex"),
            ["stub"] = new("m", "x", new List<string>(), Provider: "stub"),
            ["qwen"] = new("m", "x", new List<string>(), Provider: "docker-claude-qwen"),
            ["swapper"] = new("m", "x", new List<string>(), Provider: "docker-claude-cli", OnQuotaOut: "substitute",
                Fallbacks: [new RoleFallback("docker-codex", "gpt-5.5")]),
        }).Normalised();

    private static readonly ResourcePlan Plan = ResourceConfig.Resolve(
        new ConfigurationBuilder().Build(), new QuotaAccounts(), Config.GetAllReferencedProviders());

    private static FakeResourceStore Store() =>
        new FakeResourceStore().With(Claude, 2).With(Codex, 1).With("local-llm", 1).With("gpu", 1);

    private static ResourceSelectionGate Gate(FakeResourceStore store, GpuSignalPublisher? gpu = null) =>
        new(store, Config, Plan.For, Plan.Defs.Select(d => d.Name).ToList(), "host-a", gpu, NullLogger.Instance);

    private static async Task Fill(FakeResourceStore store, string name, int n)
    {
        for (var i = 0; i < n; i++)
            Assert.True((await store.TryAcquireAsync([name], new LeaseOwner("p", 100 + i, "t", null, "host-a"), TimeSpan.FromMinutes(5), default)).Acquired);
    }

    private static SelectionHold? Eval(ResourceSelectionGate gate, string state) =>
        gate.Evaluate(new BoardCard("1", "t", "b", state), Config.States[state]);

    // ── The gate ────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AFullClaudeCap_HoldsAClaudeCard_AndOnlyThat()
    {
        var store = Store();
        var gate = Gate(store);
        await Fill(store, Claude, 2);
        await gate.RefreshAsync(default);

        var hold = Eval(gate, "Ready for Design");

        Assert.Equal(SelectionHoldKind.Resource, hold!.Kind);
        Assert.Contains("Claude slots are full (2 of 2 in use)", hold.Reason);
        Assert.Null(Eval(gate, "Ready for Review")); // another login
        Assert.Null(Eval(gate, "Ready for Stub"));     // no resource at all
        Assert.Equal(ResourceSelectionGate.Recheck, gate.NextWake);
    }

    [Fact]
    public async Task OneFreeSlot_HoldsNothing_AndNoHoldMeansNoWake()
    {
        var store = Store();
        var gate = Gate(store);
        await Fill(store, Claude, 1);
        await gate.RefreshAsync(default);

        Assert.Null(Eval(gate, "Ready for Design"));
        Assert.Null(gate.NextWake);
    }

    [Fact]
    public async Task TheHoldEnds_WhenASlotIsReleased()
    {
        var store = Store();
        var gate = Gate(store);
        await Fill(store, Codex, 1);
        await gate.RefreshAsync(default);
        Assert.NotNull(Eval(gate, "Ready for Review"));

        store.DropAllLeases();
        await gate.RefreshAsync(default);

        Assert.Null(Eval(gate, "Ready for Review"));
    }

    [Fact]
    public async Task ASlotState_IsHeldOnlyWhenEveryCandidateIsBlocked()
    {
        var store = Store();
        var gate = Gate(store);
        await Fill(store, Claude, 2);
        await gate.RefreshAsync(default);
        Assert.Null(Eval(gate, "Ready for Race")); // the local-model candidate can start

        await Fill(store, "local-llm", 1);
        await gate.RefreshAsync(default);
        Assert.NotNull(Eval(gate, "Ready for Race")); // both families full
    }

    [Fact]
    public async Task OutsideUseOfTheGpu_HoldsAGatedCard_AndSaysSo()
    {
        var store = Store();
        var gate = Gate(store);
        store.SetExternal("local-llm", "hold-file");
        await gate.RefreshAsync(default);

        var hold = Eval(gate, "Ready for Local");

        Assert.Contains("in use outside the board", hold!.Reason);
        Assert.Null(Eval(gate, "Ready for Design"));
    }

    [Fact]
    public async Task AFailingStore_KeepsTheLastView_AndDoesNotThrow()
    {
        var failing = new ThrowingPeekStore();
        var gate = new ResourceSelectionGate(failing, Config, Plan.For, [Claude], "host-a", null, NullLogger.Instance);

        await gate.RefreshAsync(default); // must not throw
        Assert.Null(Eval(gate, "Ready for Design"));
    }

    private sealed class ThrowingPeekStore : IResourceStore
    {
        public Task<IReadOnlyList<ResourceUpsertResult>> UpsertAsync(IReadOnlyList<ResourceDef> d, string u, CancellationToken ct) => throw new NotSupportedException();
        public Task<AcquireResult> TryAcquireAsync(IReadOnlyList<string> n, LeaseOwner o, TimeSpan t, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<Guid>> RenewAsync(IReadOnlyList<LeaseHandle> i, TimeSpan t, CancellationToken ct) => throw new NotSupportedException();
        public Task ReleaseAsync(IReadOnlyList<LeaseHandle> i, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<ResourceUsage>> PeekAsync(IReadOnlyList<string> n, string h, CancellationToken ct) => throw new InvalidOperationException("db down");
        public Task<int> CleanupAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SetExternalAsync(string k, TimeSpan d, string r, string? de, string u, CancellationToken ct) => throw new NotSupportedException();
        public Task ClearExternalAsync(string k, CancellationToken ct) => throw new NotSupportedException();
    }

    // ── Quota moves the first call's role to its fallback (P4-2 effective needs): the slot that matters is the fallback's ─────

    private sealed class OutClaude(bool claudeOut = true) : IQuotaGate
    {
        public QuotaSnapshot Snapshot { get; } = claudeOut
            ? new QuotaSnapshot(new Dictionary<string, QuotaFamilyState>
            {
                ["claude"] = new("claude", "claude:subscription", QuotaStatus.Out, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddHours(2), null, DateTime.UtcNow.AddHours(2), 7200),
            })
            : QuotaSnapshot.Empty;
        public TimeSpan? NextWake => null;
        public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;
        public QuotaVerdict Evaluate(BoardCard card, WorkflowState state) => QuotaVerdict.Free;
        public Task<QuotaProbes> TryTakeProbesAsync(BoardCard card, WorkflowState state, QuotaVerdict v, CancellationToken ct) => Task.FromResult(QuotaProbes.None);
        public Task ReleaseProbesAsync(QuotaProbes probes, CancellationToken ct) => Task.CompletedTask;
        public Task<QuotaRunPlan> PlanRunAsync(BoardCard card, WorkflowState state, string runId, CancellationToken ct) => Task.FromResult(QuotaRunPlan.None);
    }

    private static ResourceSelectionGate SwapGate(FakeResourceStore store, IQuotaGate? quota, WorkerCapabilities? caps = null) =>
        new(store, Config, Plan.For, Plan.Defs.Select(d => d.Name).ToList(), "host-a", null, NullLogger.Instance, new QuotaAccounts(),
            quota, caps is null ? null : new FixedCapabilities(caps));

    [Fact]
    public async Task AQuotaSwappedRole_IsJudgedByTheFallbacksSlot_NotThePrimarys()
    {
        var store = Store();
        await Fill(store, Claude, 2); // the primary's cap is full ...
        var gate = SwapGate(store, new OutClaude());
        await gate.RefreshAsync(default);
        Assert.Null(Eval(gate, "Ready for Swap")); // ... but the role runs on Codex this pickup, and Codex is free

        await Fill(store, Codex, 1); // now the fallback's cap is full
        await gate.RefreshAsync(default);
        var hold = Eval(gate, "Ready for Swap");
        Assert.Equal(SelectionHoldKind.Resource, hold!.Kind);
        Assert.Contains("Codex slots are full (1 of 1 in use)", hold.Reason);
    }

    [Fact]
    public async Task WithoutASwap_ThePrimarysSlotDecides()
    {
        var store = Store();
        await Fill(store, Claude, 2);
        await Fill(store, Codex, 1);
        var open = SwapGate(store, new OutClaude(claudeOut: false)); // no quota out: no swap
        await open.RefreshAsync(default);
        Assert.Contains("Claude slots are full", Eval(open, "Ready for Swap")!.Reason);

        var noQuota = SwapGate(store, null); // no quota gate at all
        await noQuota.RefreshAsync(default);
        Assert.Contains("Claude slots are full", Eval(noQuota, "Ready for Swap")!.Reason);
    }

    [Fact]
    public async Task AFallbackThisWorkerCannotRun_IsNotAWayOut()
    {
        var store = Store();
        await Fill(store, Claude, 2);
        // A worker with Docker and Claude but no Codex harness: the fallback is not an option, so the primary's full cap holds the card.
        var noCodex = new WorkerCapabilities("linux", 16, 8, null, ["docker", "harness:claude"], DateTimeOffset.UtcNow);
        var gate = SwapGate(store, new OutClaude(), noCodex);
        await gate.RefreshAsync(default);

        Assert.Contains("Claude slots are full", Eval(gate, "Ready for Swap")!.Reason);

        var withCodex = new WorkerCapabilities("linux", 16, 8, null, ["docker", "harness:claude", "harness:codex"], DateTimeOffset.UtcNow);
        var capable = SwapGate(store, new OutClaude(), withCodex);
        await capable.RefreshAsync(default);
        Assert.Null(Eval(capable, "Ready for Swap"));
    }

    [Fact]
    public async Task AStateNeedingVram_IsHeldWhileTheLastSampleShowsLessFree()
    {
        var store = Store();
        var reader = Substitute.For<IGpuUsageReader>();
        reader.ReadAsync(Arg.Any<CancellationToken>()).Returns(new GpuSample(1, 20000, 24000)); // about 3.9 GB free
        var publisher = new GpuSignalPublisher(store, reader, new GpuSignalOptions
        {
            HoldFilePath = Path.Combine(Path.GetTempPath(), "aiboard-no-such-hold-" + Guid.NewGuid().ToString("N")),
            SampleInterval = TimeSpan.Zero, CacheFor = TimeSpan.Zero,
        }, "host-a", "w", NullLogger<GpuSignalPublisher>.Instance);
        var gate = Gate(store, publisher);

        await gate.RefreshAsync(default);          // first cycle: nothing has been asked yet
        Assert.Null(Eval(gate, "Ready for Render")); // unknown free memory holds nothing, and marks that the GPU is needed
        await gate.RefreshAsync(default);          // the next cycle samples the GPU
        var hold = Eval(gate, "Ready for Render");

        Assert.Equal(SelectionHoldKind.Resource, hold!.Kind);
        Assert.Contains("needs 12 GB", hold.Reason);
        Assert.Null(Eval(gate, "Ready for Design")); // no vram requirement
    }

    [Fact]
    public async Task TheGpuIsNeverSampled_WhenNoCardNeedsIt()
    {
        var store = Store();
        var reader = Substitute.For<IGpuUsageReader>();
        var publisher = new GpuSignalPublisher(store, reader, new GpuSignalOptions { SampleInterval = TimeSpan.Zero, CacheFor = TimeSpan.Zero },
            "host-a", "w", NullLogger<GpuSignalPublisher>.Instance);
        var gate = Gate(store, publisher);

        await gate.RefreshAsync(default);
        Eval(gate, "Ready for Design");
        await gate.RefreshAsync(default);

        await reader.DidNotReceiveWithAnyArgs().ReadAsync(default);
    }

    [Fact]
    public void QuotaComesBeforeResource_InTheChain()
    {
        var quota = Substitute.For<ISelectionGate>();
        var resource = Substitute.For<ISelectionGate>();
        var state = Config.States["Ready for Design"];
        var card = new BoardCard("1", "t", "b", "x");
        quota.Evaluate(card, state).Returns(new SelectionHold(SelectionHoldKind.Quota, "q"));
        resource.Evaluate(card, state).Returns(new SelectionHold(SelectionHoldKind.Resource, "r"));

        Assert.Equal(SelectionHoldKind.Quota, new SelectionGates([quota, resource]).Evaluate(card, state)!.Kind);
        quota.Evaluate(card, state).Returns((SelectionHold?)null);
        Assert.Equal(SelectionHoldKind.Resource, new SelectionGates([quota, resource]).Evaluate(card, state)!.Kind);
    }

    [Fact]
    public void TheFirstCall_OfEachShape()
    {
        Assert.Equal(["docker-claude-cli"], ResourceSpecs.FirstCall(Config, Config.States["Ready for Design"]).ToArray());
        Assert.Equal(["docker-claude-cli", "docker-claude-qwen"], ResourceSpecs.FirstCall(Config, Config.States["Ready for Race"]).ToArray());
        Assert.Empty(ResourceSpecs.FirstCall(Config, Config.States["Designed"]));
        Assert.Equal(12, ResourceSpecs.VramGb(Config, Config.States["Ready for Render"]));
        Assert.Null(ResourceSpecs.VramGb(Config, Config.States["Ready for Design"]));
    }

    [Fact]
    public void WorkerFirstCall_ForTheParityWorkflow_IsTheApisLines()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        var file = Path.Combine("lambda", "tests", "fixtures", "capability-parity.workflow.json");
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, file))) dir = dir.Parent;
        Assert.NotNull(dir);
        var parity = System.Text.Json.JsonSerializer.Deserialize<WorkflowConfig>(File.ReadAllText(Path.Combine(dir!.FullName, file)),
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase })!;

        var lines = parity.States.Select(s => s.Key + ":" + string.Join(",", ResourceSpecs.FirstCall(parity, s.Value))).ToArray();

        // The API test (ResourceApiTests.ParityExpected) asserts these same lines from the JSON.
        Assert.Equal(
        [
            "Backlog:", "Ready for Design:docker-claude-cli", "Ready for Art:docker-claude-cli", "Ready for Build:docker-claude-cli,docker-codex",
            "Ready for Mixed:docker-claude-cli,docker-claude-qwen", "Ready for Local:docker-claude-qwen", "Ready for Swap:docker-claude-cli", "Ready for Sub:docker-claude-cli",
            "Steps:stub", "Approved:", "Designed:", "Done:",
        ], lines);
    }

    // ── The poller ──────────────────────────────────────────────────────────────────────────────────

    private sealed class Guard : ICardClaimGuard
    {
        public List<string> Dispatched { get; } = [];
        public Task<AgentRunResult> RunAsync(BoardCard card, WorkflowState? state,
            Func<CancellationToken, Task<AgentRunResult>> run, CancellationToken ct)
        {
            lock (Dispatched) Dispatched.Add(card.Id);
            return Task.FromResult(new AgentRunResult(AgentOutcome.COMPLETE, "ok"));
        }
    }

    private sealed class Lines : ILogger<PollingRunner>
    {
        public List<string> All { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel l, EventId e, TState s, Exception? x, Func<TState, Exception?, string> f) { lock (All) All.Add(f(s, x)); }
    }

    private static PollingRunner Runner(FakeResourceStore store, Guard guard, Lines log, IEnumerable<BoardCard> cards, params ISelectionGate[] before)
    {
        var board = Substitute.For<ITaskBoardClient>();
        IReadOnlyList<BoardCard> list = cards.ToList();
        board.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>()).Returns(Task.FromResult(list));
        board.GetCardAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(ci => Task.FromResult(list.First(c => c.Id == ci.Arg<string>())));
        var gates = new SelectionGates([.. before, Gate(store)]);
        return new PollingRunner(board, null!, null!, null!, Config,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            log, claimGuard: guard, gates: gates);
    }

    [Fact]
    public async Task Polling_AFullClaudeCap_SkipsTheCardWithoutAClaim_ACodexCardRunsInTheSameCycle_AndTheClaudeCardGoesWhenASlotFrees()
    {
        var store = Store();
        await Fill(store, Claude, 2);
        var guard = new Guard();
        var log = new Lines();
        var runner = Runner(store, guard, log, [
            new BoardCard("1", "Claude card", "b", "Ready for Design"),
            new BoardCard("2", "Codex card", "b", "Ready for Review")]);
        using var cts = new CancellationTokenSource(3000);
        var run = runner.RunAsync(BoardId, "C:/fake", TimeSpan.FromMilliseconds(20), cts.Token);

        await Task.Delay(800);
        List<string> early;
        lock (guard.Dispatched) early = [.. guard.Dispatched];
        Assert.DoesNotContain("1", early); // never handed to the claim guard, so never claimed
        Assert.Contains("2", early);       // another login runs at once

        store.DropAllLeases();
        await Task.Delay(1500);
        cts.Cancel();
        await run;

        Assert.Contains("1", guard.Dispatched);
        lock (log.All)
        {
            Assert.Single(log.All, l => l.Contains("Card 1 is held (Resource)") && l.Contains("Claude slots are full"));
            Assert.Contains(log.All, l => l.Contains("Card 1 is no longer held"));
        }
    }

    private sealed class BusyGuard : ICardClaimGuard
    {
        public List<string> Dispatched { get; } = [];
        public Task<AgentRunResult> RunAsync(BoardCard card, WorkflowState? state,
            Func<CancellationToken, Task<AgentRunResult>> run, CancellationToken ct)
        {
            lock (Dispatched) Dispatched.Add(card.Id);
            if (card.Id == "1") throw new ResourceBusyException("Claude slots are full", "claude");
            return Task.FromResult(new AgentRunResult(AgentOutcome.COMPLETE, "ok"));
        }
    }

    [Fact]
    public async Task Polling_AResourceBusyRun_DefersThatCardOnly_NoBackoff_NoErrorCount()
    {
        var store = Store();
        var guard = new BusyGuard();
        var log = new Lines();
        var board = Substitute.For<ITaskBoardClient>();
        IReadOnlyList<BoardCard> list = [new BoardCard("1", "Busy", "b", "Ready for Design"), new BoardCard("2", "Other", "b", "Ready for Review")];
        board.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>()).Returns(Task.FromResult(list));
        board.GetCardAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(ci => Task.FromResult(list.First(c => c.Id == ci.Arg<string>())));
        var runner = new PollingRunner(board, null!, null!, null!, Config,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            log, claimGuard: guard, gates: new SelectionGates([]));
        using var cts = new CancellationTokenSource(1200);

        await runner.RunAsync(BoardId, "C:/fake", TimeSpan.FromMilliseconds(20), cts.Token);

        lock (guard.Dispatched)
        {
            Assert.Single(guard.Dispatched, id => id == "1"); // deferred for 10 s after the first refusal, so not retried at once
            Assert.Contains("2", guard.Dispatched);           // the other card ran in the same cycle
        }
        lock (log.All)
        {
            Assert.Contains(log.All, l => l.Contains("Card 1 is waiting for a free resource (claude)"));
            Assert.DoesNotContain(log.All, l => l.Contains("environment is unusable") || l.Contains("consecutive errors"));
        }
    }

    [Fact]
    public void DeferralWake_CutsTheIdleWaitToTheEarliestDeferredExpiry_WithAOneSecondFloor()
    {
        var now = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
        var safety = PollingRunner.SafetyPollInterval;

        Assert.Equal(safety, PollingRunner.DeferralWake([], safety, now)); // nothing deferred: unchanged
        Assert.Equal(safety, PollingRunner.DeferralWake([now.AddMinutes(5)], safety, now)); // later than the wait: unchanged
        Assert.Equal(TimeSpan.FromSeconds(10), PollingRunner.DeferralWake([now.AddSeconds(10), now.AddSeconds(40)], safety, now));
        Assert.Equal(TimeSpan.FromSeconds(1), PollingRunner.DeferralWake([now.AddMilliseconds(100)], safety, now)); // floor
        Assert.Equal(TimeSpan.FromSeconds(1), PollingRunner.DeferralWake([now.AddSeconds(-5)], safety, now)); // already due
        Assert.Equal(TimeSpan.FromSeconds(3), PollingRunner.DeferralWake([now.AddSeconds(10)], TimeSpan.FromSeconds(3), now)); // a shorter wait stays
    }

    [Fact]
    public async Task Polling_QuotaOutWins_WhenBothApply()
    {
        var store = Store();
        await Fill(store, Claude, 2);
        var quota = Substitute.For<ISelectionGate>();
        quota.Evaluate(Arg.Any<BoardCard>(), Arg.Any<WorkflowState>()).Returns(ci =>
            ci.Arg<WorkflowState>().Name == "Ready for Design" ? new SelectionHold(SelectionHoldKind.Quota, "Claude quota is out") : null);
        var guard = new Guard();
        var log = new Lines();
        var runner = Runner(store, guard, log, [new BoardCard("1", "c", "b", "Ready for Design")], quota);
        using var cts = new CancellationTokenSource(800);

        await runner.RunAsync(BoardId, "C:/fake", TimeSpan.FromMilliseconds(20), cts.Token);

        Assert.Empty(guard.Dispatched);
        lock (log.All)
        {
            Assert.Contains(log.All, l => l.Contains("is held (Quota)"));
            Assert.DoesNotContain(log.All, l => l.Contains("is held (Resource)"));
        }
    }
}
