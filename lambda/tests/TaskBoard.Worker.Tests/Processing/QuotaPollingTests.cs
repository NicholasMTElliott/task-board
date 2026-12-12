using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TaskBoard.Board.Quota;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>P4-3 slice 2: the poller holds quota-out cards per card, never sleeps the worker, and never hot-loops.</summary>
public class QuotaPollingTests
{
    private const string BoardId = "board-1";

    private static readonly WorkflowConfig Config = new WorkflowConfig(
        States: new Dictionary<string, WorkflowState>
        {
            ["Ready for Design"] = new("Ready for Design", null, "agent_run", null,
                new Dictionary<string, TransitionTarget> { ["COMPLETE"] = TransitionTarget.ForColumn("Designed") },
                PipelineOrder: 1, Steps: [new WorkflowStep("design", "se", TaskPrompt: "Design it.")]),
            ["Designed"] = new("Designed", null, "manual_gate", null, new Dictionary<string, TransitionTarget>()),
        },
        Roles: new Dictionary<string, WorkflowRole> { ["se"] = new("claude-opus-4-6", "x", new List<string>()) }).Normalised();

    /// <summary>Claim guard that records the pickup and throws what the test says for that card.</summary>
    private sealed class ScriptedGuard(Func<string, Exception?> script) : ICardClaimGuard
    {
        public List<string> Dispatched { get; } = [];
        public Task<AgentRunResult> RunAsync(BoardCard card, WorkflowState? state,
            Func<CancellationToken, Task<AgentRunResult>> run, CancellationToken ct)
        {
            lock (Dispatched) Dispatched.Add(card.Id);
            if (script(card.Id) is { } ex) throw ex;
            return Task.FromResult(new AgentRunResult(AgentOutcome.COMPLETE, "ok"));
        }
    }

    private sealed class FakeGate : IQuotaGate
    {
        public HashSet<string> Held { get; } = [];
        public bool ProbeLost { get; set; }
        public int Refreshes;
        public int Released;
        public QuotaSnapshot Snapshot => QuotaSnapshot.Empty;
        public TimeSpan? NextWake => null;
        public Task RefreshAsync(CancellationToken ct) { Interlocked.Increment(ref Refreshes); return Task.CompletedTask; }
        public QuotaVerdict Evaluate(BoardCard card, WorkflowState state) =>
            Held.Contains(card.Id)
                ? new QuotaVerdict(new QuotaHold("claude", QuotaStatus.Out, null, DateTime.UtcNow.AddHours(1), null, DateTime.UtcNow,
                    "wait", false, false, null, null), new HashSet<string>())
                : QuotaVerdict.Free;
        public Task<QuotaProbes> TryTakeProbesAsync(BoardCard card, WorkflowState state, QuotaVerdict verdict, CancellationToken ct) =>
            Task.FromResult(ProbeLost ? new QuotaProbes(false, new Dictionary<string, DateTime>()) : QuotaProbes.None);
        public Task<QuotaRunPlan> PlanRunAsync(BoardCard card, WorkflowState state, string runId, CancellationToken ct) =>
            Task.FromResult(QuotaRunPlan.None);
        public Task ReleaseProbesAsync(QuotaProbes probes, CancellationToken ct) { Interlocked.Increment(ref Released); return Task.CompletedTask; }
    }

    private static async Task<(ScriptedGuard Guard, FakeGate Gate)> RunAsync(
        Func<string, Exception?> script, Action<FakeGate>? gate = null, int ms = 1500, params string[] ids)
    {
        var board = Substitute.For<ITaskBoardClient>();
        IReadOnlyList<BoardCard> cards = ids.Select(i => new BoardCard(i, $"Card {i}", "b", "Ready for Design")).ToList();
        board.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(Task.FromResult(cards));
        board.GetCardAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(new BoardCard(ci.Arg<string>(), "t", "b", "Ready for Design")));
        var guard = new ScriptedGuard(script);
        var fake = new FakeGate();
        gate?.Invoke(fake);
        var runner = new PollingRunner(board, null!, null!, null!, Config,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            NullLogger<PollingRunner>.Instance, claimGuard: guard, quotaGate: fake);
        using var cts = new CancellationTokenSource(ms);
        await runner.RunAsync(BoardId, "C:/fake", TimeSpan.FromMilliseconds(20), cts.Token);
        return (guard, fake);
    }

    private static RateLimitException Limit(bool signal) =>
        new("limit", RateLimitSource.AgentCli, signal: signal ? new RateLimitSignal("claude") : null);

    [Fact]
    public void NoSignalDefer_StartsAtFiveMinutes_DoublesToThirty()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), PollingRunner.NoSignalDefer(1));
        Assert.Equal(TimeSpan.FromMinutes(10), PollingRunner.NoSignalDefer(2));
        Assert.Equal(TimeSpan.FromMinutes(20), PollingRunner.NoSignalDefer(3));
        Assert.Equal(TimeSpan.FromMinutes(30), PollingRunner.NoSignalDefer(4));
        Assert.Equal(TimeSpan.FromMinutes(30), PollingRunner.NoSignalDefer(40));
    }

    [Fact]
    public async Task RateLimitWithoutSignal_DefersThatCard_OtherCardsKeepRunning()
    {
        var (guard, _) = await RunAsync(id => id == "1" ? Limit(signal: false) : null, ids: ["1", "2"]);
        Assert.Equal(1, guard.Dispatched.Count(d => d == "1")); // not picked again inside the defer window
        Assert.Contains("2", guard.Dispatched);
    }

    [Fact]
    public async Task SignalledRateLimit_WhenTheMarkDidNotLand_DefersTheCard_NoHotLoop()
    {
        // The gate says Free (the store write failed or the provider is not in the card's state): without a defer the
        // card would be picked again at once, for ever.
        var (guard, gate) = await RunAsync(id => id == "1" ? Limit(signal: true) : null, ids: ["1"]);
        Assert.Equal(1, guard.Dispatched.Count);
        Assert.True(gate.Refreshes >= 2);
    }

    [Fact]
    public async Task HeldCard_IsNeverDispatched_OthersAre()
    {
        var (guard, _) = await RunAsync(_ => null, g => g.Held.Add("1"), ids: ["1", "2"]);
        Assert.DoesNotContain("1", guard.Dispatched);
        Assert.Contains("2", guard.Dispatched);
    }

    [Fact]
    public async Task RateLimit_AfterWhichTheCardIsHeld_IsNotDispatchedAgain()
    {
        var board = Substitute.For<ITaskBoardClient>();
        IReadOnlyList<BoardCard> cards = [new BoardCard("1", "c", "b", "Ready for Design")];
        board.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>()).Returns(Task.FromResult(cards));
        var gate = new FakeGate();
        var guard = new ScriptedGuard(id => { gate.Held.Add(id); return Limit(signal: true); }); // the decorator "marks out"
        var runner = new PollingRunner(board, null!, null!, null!, Config,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            NullLogger<PollingRunner>.Instance, claimGuard: guard, quotaGate: gate);
        using var cts = new CancellationTokenSource(1200);
        await runner.RunAsync(BoardId, "C:/fake", TimeSpan.FromMilliseconds(20), cts.Token);
        Assert.Single(guard.Dispatched);
    }

    [Fact]
    public async Task LostProbeSlot_SkipsTheCard_AndDoesNotRunIt()
    {
        var (guard, _) = await RunAsync(_ => null, g => g.ProbeLost = true, ids: ["1"]);
        Assert.Empty(guard.Dispatched);
    }
}
