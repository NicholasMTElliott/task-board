using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using TaskBoard.Board.Capabilities;
using TaskBoard.Board.Claims;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests.Capabilities;

/// <summary>
/// P4-2 slices 2 and 5: capabilities on the worker row (V45), the trigger clause, the mixed-version rule, and two worker sessions
/// with different capabilities sharing one card. Real Postgres (the scratch DB); returns early when it is down.
/// </summary>
public class CapabilityRegistryTests : IAsyncLifetime
{
    private NpgsqlDataSource? _ds;
    private readonly string _project = "cap-" + Guid.NewGuid().ToString("N")[..10];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_ds is null) return;
        await using (var cmd = _ds.CreateCommand("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1"))
        {
            cmd.Parameters.AddWithValue(_project);
            await cmd.ExecuteNonQueryAsync();
        }
        await _ds.DisposeAsync();
    }

    private async Task<DbTaskBoardClient?> TryCreateAsync()
    {
        try
        {
            _ds = NpgsqlDataSource.Create(TestDatabase.ConnectionString);
            await using var cmd = _ds.CreateCommand("SELECT capabilities FROM worker LIMIT 1");
            await cmd.ExecuteScalarAsync();
        }
        catch (Exception e)
        {
            TestDb.FailIfRequired(e);
            return null;
        }
        return new DbTaskBoardClient(_ds, Options.Create(new DbBoardOptions { Project = _project }), NullLogger<DbTaskBoardClient>.Instance);
    }

    private WorkerSession NewSession(Func<CancellationToken, Task<WorkerCapabilities>>? probe, TimeSpan? probeEvery = null) =>
        new(new WorkerInfo(Guid.NewGuid(), _project, "Test on HOST", "HOST", "TestOS", "polling", "1.0"),
            new PgWorkers(_ds!), NullLogger<WorkerSession>.Instance, TimeSpan.FromHours(1), probe, probeEvery);

    private async Task<object?> ScalarAsync(string sql, params object[] args)
    {
        await using var cmd = _ds!.CreateCommand(sql);
        foreach (var a in args)
        {
            if (a is Guid g) cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = g });
            else cmd.Parameters.AddWithValue(a);
        }
        var v = await cmd.ExecuteScalarAsync();
        return v is DBNull ? null : v;
    }

    private async Task<WorkerCapabilities> StoredAsync(Guid id) =>
        WorkerCapabilities.FromJson((string)(await ScalarAsync("SELECT capabilities::text FROM worker WHERE worker_id = $1", id))!);

    private async Task<DateTime?> StoredAtAsync(Guid id) =>
        (DateTime?)await ScalarAsync("SELECT capabilities_at_utc FROM worker WHERE worker_id = $1", id);

    private static WorkerCapabilities Caps(int ram = 32, params string[] flags) =>
        new("linux", ram, 8, null, flags, DateTimeOffset.UtcNow);

    /// <summary>Counts <c>{project} 0 W</c> notifications on the UI channel.</summary>
    private sealed class WorkerNotifications : IAsyncDisposable
    {
        private readonly NpgsqlConnection _conn;
        private int _count;
        public int Count => Volatile.Read(ref _count);

        private WorkerNotifications(NpgsqlConnection conn) => _conn = conn;

        public static async Task<WorkerNotifications> StartAsync(string project)
        {
            var conn = new NpgsqlConnection(TestDatabase.ConnectionString);
            await conn.OpenAsync();
            var n = new WorkerNotifications(conn);
            conn.Notification += (_, e) =>
            {
                if (e.Payload == $"{project} 0 W") Interlocked.Increment(ref n._count);
            };
            await using (var cmd = new NpgsqlCommand("LISTEN aiboard_ui", conn)) await cmd.ExecuteNonQueryAsync();
            _ = Task.Run(async () => { try { while (true) await conn.WaitAsync(); } catch { /* disposed */ } });
            // Whatever the setup of the test sent while the listener was starting is not what is counted.
            await Task.Delay(500);
            Interlocked.Exchange(ref n._count, 0);
            return n;
        }

        public async Task SettleAsync() => await Task.Delay(400);

        public ValueTask DisposeAsync() { try { _conn.Dispose(); } catch { /* the pump is still waiting */ } return ValueTask.CompletedTask; }
    }

    // ── slice 2 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Registration_StoresTheSet_AndTheRowCarriesTheProbeTime()
    {
        if (await TryCreateAsync() is not { } board) return;
        await board.CreateCardAsync(new CreateCardRequest("c", "", TargetColumn: "Backlog"), default); // creates the project row
        var s = NewSession(_ => Task.FromResult(Caps(32, "docker", "godot")));
        await s.StartAsync();
        var stored = await StoredAsync(s.WorkerId);
        Assert.False(stored.IsUnknown);
        Assert.Equal(["docker", "godot"], stored.FlagList);
        Assert.Equal(32, stored.RamGb);
        Assert.NotNull(await StoredAtAsync(s.WorkerId));
        Assert.Equal(["docker", "godot"], s.Reported.FlagList);
        await s.StopAsync();
    }

    [Fact]
    public async Task AnUnchangedReprobe_WritesNothing_AChangedSet_WritesOnce_AndFiresWOnce()
    {
        if (await TryCreateAsync() is not { } board) return;
        await board.CreateCardAsync(new CreateCardRequest("c", "", TargetColumn: "Backlog"), default);
        var current = Caps(32, "docker");
        var s = NewSession(_ => Task.FromResult(current with { ProbedAt = DateTimeOffset.UtcNow }), TimeSpan.Zero);
        await s.StartAsync();
        var firstAt = await StoredAtAsync(s.WorkerId);
        await using var listener = await WorkerNotifications.StartAsync(_project);

        await s.ProbeAsync(force: false, default); // same facts, new probe time
        await listener.SettleAsync();
        Assert.Equal(firstAt, await StoredAtAsync(s.WorkerId));
        Assert.Equal(0, listener.Count);

        current = Caps(32, "docker", "gpu");
        await s.ProbeAsync(force: false, default);
        await listener.SettleAsync();
        Assert.Equal(["docker", "gpu"], (await StoredAsync(s.WorkerId)).FlagList);
        Assert.NotEqual(firstAt, await StoredAtAsync(s.WorkerId));
        Assert.Equal(1, listener.Count);

        await s.ProbeAsync(force: false, default); // and then equal again
        await listener.SettleAsync();
        Assert.Equal(1, listener.Count);
        await s.StopAsync();
    }

    [Fact]
    public async Task TheHeartbeat_NeverWritesTheSet_AndStaysSilent()
    {
        if (await TryCreateAsync() is not { } board) return;
        await board.CreateCardAsync(new CreateCardRequest("c", "", TargetColumn: "Backlog"), default);
        var s = NewSession(_ => Task.FromResult(Caps(32, "docker")));
        await s.StartAsync();
        var at = await StoredAtAsync(s.WorkerId);
        await using var listener = await WorkerNotifications.StartAsync(_project);
        for (var i = 0; i < 3; i++) await s.BeatAsync(force: true, default);
        await listener.SettleAsync();
        Assert.Equal(at, await StoredAtAsync(s.WorkerId));
        Assert.Equal(0, listener.Count);
        await s.StopAsync();
    }

    [Fact]
    public async Task AWorkerWithoutAProbe_LeavesTheRowUnknown_AndOldRowsReadAsUnknown()
    {
        if (await TryCreateAsync() is not { } board) return;
        await board.CreateCardAsync(new CreateCardRequest("c", "", TargetColumn: "Backlog"), default);
        var s = NewSession(probe: null);
        await s.StartAsync();
        Assert.Equal("{}", await ScalarAsync("SELECT capabilities::text FROM worker WHERE worker_id = $1", s.WorkerId));
        Assert.True((await StoredAsync(s.WorkerId)).IsUnknown);
        Assert.True(s.Reported.IsUnknown);
        var live = await new PgWorkers(_ds!).LiveCapabilitiesAsync(_project, 45, default);
        Assert.Contains(live, c => c.IsUnknown); // an old worker is "could run anything", never a reason to wait
        await s.StopAsync();
    }

    [Fact]
    public async Task ADeletedRow_GetsItsSetBackAtTheNextDueProbe()
    {
        if (await TryCreateAsync() is not { } board) return;
        await board.CreateCardAsync(new CreateCardRequest("c", "", TargetColumn: "Backlog"), default);
        var s = NewSession(_ => Task.FromResult(Caps(32, "docker")), TimeSpan.Zero);
        await s.StartAsync();
        await ScalarAsync("DELETE FROM worker WHERE worker_id = $1", s.WorkerId);
        await s.BeatAsync(force: false, default);          // registers again with an unknown set
        Assert.True((await StoredAsync(s.WorkerId)).IsUnknown);
        await s.ProbeAsync(force: false, default);          // the due probe compares with the ROW, not with its own memory
        Assert.Equal(["docker"], (await StoredAsync(s.WorkerId)).FlagList);
        await s.StopAsync();
    }

    [Fact]
    public async Task AProbeThatThrows_IsSwallowed_AndTheOldSetStays()
    {
        if (await TryCreateAsync() is not { } board) return;
        await board.CreateCardAsync(new CreateCardRequest("c", "", TargetColumn: "Backlog"), default);
        var calls = 0;
        var s = NewSession(_ => ++calls == 1 ? Task.FromResult(Caps(32, "docker")) : throw new InvalidOperationException("probe broke"), TimeSpan.Zero);
        await s.StartAsync();
        await s.ProbeAsync(force: false, default);
        Assert.Equal(["docker"], (await StoredAsync(s.WorkerId)).FlagList);
        await s.StopAsync();
    }

    [Fact]
    public async Task LiveCapabilities_CountsOnlyRunningWorkersSeenRecently()
    {
        if (await TryCreateAsync() is not { } board) return;
        await board.CreateCardAsync(new CreateCardRequest("c", "", TargetColumn: "Backlog"), default);
        var running = NewSession(_ => Task.FromResult(Caps(32, "a")));
        var stopping = NewSession(_ => Task.FromResult(Caps(32, "b")));
        var silent = NewSession(_ => Task.FromResult(Caps(32, "c")));
        var stopped = NewSession(_ => Task.FromResult(Caps(32, "d")));
        foreach (var s in new[] { running, stopping, silent, stopped }) await s.StartAsync();
        await stopping.MarkStoppingAsync();
        await stopped.StopAsync();
        await ScalarAsync("UPDATE worker SET last_seen_utc = now() - interval '10 minutes' WHERE worker_id = $1", silent.WorkerId);

        var live = await new PgWorkers(_ds!).LiveCapabilitiesAsync(_project, 45, default);
        Assert.Equal([["a"]], live.Select(c => c.FlagList.ToList()).ToList());
        await running.StopAsync();
        await stopping.StopAsync();
        await silent.StopAsync();
    }

    // ── slice 5: two workers, one card ───────────────────────────────────────

    private static readonly WorkflowConfig ArtConfig = new WorkflowConfig(
        States: new Dictionary<string, WorkflowState>
        {
            ["Ready for Art"] = new("Ready for Art", null, "agent_run", null,
                new Dictionary<string, TransitionTarget> { ["COMPLETE"] = TransitionTarget.ForColumn("Designed") },
                PipelineOrder: 1, Steps: [new WorkflowStep("art", "gpu", TaskPrompt: "x")]),
            ["Designed"] = new("Designed", null, "manual_gate", null, new Dictionary<string, TransitionTarget>()),
        },
        Roles: new Dictionary<string, WorkflowRole> { ["gpu"] = new("m", "x", new List<string>(), Provider: "stub", Requires: ["gpu"]) }).Normalised();

    /// <summary>Claims the card for real (with this worker's registry id) and records the pickup; no agent runs.</summary>
    private sealed class ClaimingGuard(PgCardClaims claims) : ICardClaimGuard
    {
        public List<string> Dispatched { get; } = [];

        public async Task<AgentRunResult> RunAsync(BoardCard card, WorkflowState? state,
            Func<CancellationToken, Task<AgentRunResult>> run, CancellationToken ct)
        {
            lock (Dispatched) Dispatched.Add(card.Id);
            await claims.TryClaimAsync(long.Parse(card.Id), card.ColumnId, Guid.NewGuid().ToString("N"), "w", TimeSpan.FromMinutes(2), ct);
            return new AgentRunResult(AgentOutcome.COMPLETE, "ok");
        }
    }

    private async Task<ClaimingGuard> PollAsync(DbTaskBoardClient board, WorkerSession session, int ms = 1500)
    {
        var guard = new ClaimingGuard(new PgCardClaims(_ds!, session));
        var gates = new SelectionGates([new CapabilityGate(ArtConfig, new SessionCapabilities(session))]);
        var runner = new PollingRunner(board, null!, null!, null!, ArtConfig,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            NullLogger<PollingRunner>.Instance, claimGuard: guard, gates: gates);
        using var cts = new CancellationTokenSource(ms);
        await runner.RunAsync(_project, "C:/fake", TimeSpan.FromMilliseconds(20), cts.Token);
        return guard;
    }

    [Fact]
    public async Task TwoWorkers_TheOneWithoutAGpuSkipsTheCard_TheOtherClaimsIt()
    {
        if (await TryCreateAsync() is not { } board) return;
        var card = await board.CreateCardAsync(new CreateCardRequest("Needs a GPU", "", TargetColumn: "Ready for Art"), default);
        var plain = NewSession(_ => Task.FromResult(Caps(16, "docker")));
        var gpu = NewSession(_ => Task.FromResult(new WorkerCapabilities("linux", 64, 16, new GpuInfo("RTX", 24), ["docker", "gpu"], DateTimeOffset.UtcNow)));
        await plain.StartAsync();
        await gpu.StartAsync();

        var first = await PollAsync(board, plain);
        Assert.Empty(first.Dispatched);
        Assert.Null(await ScalarAsync("SELECT claim_token FROM board_card WHERE card_id = $1", long.Parse(card))); // no claim row was written

        var second = await PollAsync(board, gpu);
        Assert.Equal([card], second.Dispatched);
        Assert.Equal(gpu.WorkerId, (Guid)(await ScalarAsync("SELECT claimed_worker_id FROM board_card WHERE card_id = $1", long.Parse(card)))!);
        await plain.StopAsync();
        await gpu.StopAsync();
    }
}
