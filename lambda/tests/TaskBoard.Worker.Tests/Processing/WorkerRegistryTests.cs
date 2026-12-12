using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using TaskBoard.Board.Claims;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// P4-1a slice 1: the worker registry (V43). The registry is display only: no registry state may make a claim or a renewal
/// fail (B1), the heartbeat rides on the renewal statement (W2), and a machine that slept is noticed without the database (H3).
/// Real Postgres; returns early when the DB is down (a failure under AIBOARD_TEST_REQUIRE_DB=1).
/// </summary>
public class WorkerRegistryTests : IAsyncLifetime
{
    private NpgsqlDataSource? _ds;
    private readonly string _project = "test-" + Guid.NewGuid().ToString("N")[..10];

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
            await using var cmd = _ds.CreateCommand("SELECT claimed_worker_id FROM board_card LIMIT 1");
            await cmd.ExecuteScalarAsync();
        }
        catch (Exception e)
        {
            TestDb.FailIfRequired(e);
            return null;
        }
        return new DbTaskBoardClient(_ds, Options.Create(new DbBoardOptions { Project = _project }), NullLogger<DbTaskBoardClient>.Instance);
    }

    private WorkerSession NewSession(string name = "Test on HOST", string? project = null) =>
        new(new WorkerInfo(Guid.NewGuid(), project ?? _project, name, "HOST", "TestOS", "polling", "1.0"),
            new PgWorkers(_ds!), NullLogger<WorkerSession>.Instance, TimeSpan.FromHours(1));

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

    private Task<object?> SecondsSinceSeen(Guid id) =>
        ScalarAsync("SELECT extract(epoch FROM now() - last_seen_utc)::float8 FROM worker WHERE worker_id = $1", id);

    private Task AgeWorker(Guid id) =>
        ScalarAsync("UPDATE worker SET last_seen_utc = now() - interval '10 minutes' WHERE worker_id = $1", id);

    private Task<object?> ClaimedWorker(string cardId) =>
        ScalarAsync("SELECT claimed_worker_id FROM board_card WHERE card_id = $1", long.Parse(cardId));

    private async Task<string> NewCardAsync(DbTaskBoardClient board) =>
        await board.CreateCardAsync(new CreateCardRequest("Registry", "", TargetColumn: "Ready for Design"), CancellationToken.None);

    // ── registration, heartbeat, states ──────────────────────────────────

    [Fact]
    public async Task Registers_Beats_OnTheDatabaseClock_AndStops()
    {
        if (await TryCreateAsync() is not { } board) return;
        await NewCardAsync(board); // creates the project row
        var s = NewSession();
        await s.StartAsync();
        Assert.Equal("running", await ScalarAsync("SELECT state FROM worker WHERE worker_id = $1", s.WorkerId));

        await AgeWorker(s.WorkerId);
        Assert.True((double)(await SecondsSinceSeen(s.WorkerId))! > 500);
        await s.BeatAsync(force: false, CancellationToken.None);
        Assert.True((double)(await SecondsSinceSeen(s.WorkerId))! < 10, "the beat writes now() on the database clock");

        await s.MarkStoppingAsync();
        Assert.Equal("stopping", await ScalarAsync("SELECT state FROM worker WHERE worker_id = $1", s.WorkerId));
        await s.StopAsync();
        Assert.Equal("stopped", await ScalarAsync("SELECT state FROM worker WHERE worker_id = $1", s.WorkerId));
        Assert.NotNull(await ScalarAsync("SELECT stopped_at_utc FROM worker WHERE worker_id = $1", s.WorkerId));

        await AgeWorker(s.WorkerId);
        await s.BeatAsync(force: true, CancellationToken.None); // a stopped row is never revived
        Assert.Equal("stopped", await ScalarAsync("SELECT state FROM worker WHERE worker_id = $1", s.WorkerId));
        Assert.True((double)(await SecondsSinceSeen(s.WorkerId))! > 500);
    }

    [Fact]
    public async Task ADeletedRow_IsRegisteredAgainByTheNextBeat()
    {
        if (await TryCreateAsync() is not { } board) return;
        await NewCardAsync(board);
        var s = NewSession();
        await s.StartAsync();
        await ScalarAsync("DELETE FROM worker WHERE worker_id = $1", s.WorkerId);
        await s.BeatAsync(force: false, CancellationToken.None);
        Assert.Equal("running", await ScalarAsync("SELECT state FROM worker WHERE worker_id = $1", s.WorkerId));
    }

    [Fact]
    public async Task ABeatThatFails_IsSwallowed()
    {
        var s = new WorkerSession(new WorkerInfo(Guid.NewGuid(), "p", "n", "h", "o", "polling", "1"),
            new ThrowingWorkers(), NullLogger<WorkerSession>.Instance, TimeSpan.FromHours(1));
        await s.StartAsync();
        await s.BeatAsync(force: false, CancellationToken.None);
        await s.StopAsync(); // nothing throws
    }

    private sealed class ThrowingWorkers() : PgWorkers(null!)
    {
        public override Task UpsertAsync(WorkerInfo w, string state, CancellationToken ct) => throw new NpgsqlException("down");
        public override Task SetStateAsync(Guid workerId, string state, CancellationToken ct) => throw new NpgsqlException("down");
    }

    private sealed class CountingWorkers() : PgWorkers(null!)
    {
        public int Upserts;
        public override Task UpsertAsync(WorkerInfo w, string state, CancellationToken ct) { Interlocked.Increment(ref Upserts); return Task.CompletedTask; }
        public override Task SetStateAsync(Guid workerId, string state, CancellationToken ct) => Task.CompletedTask;
    }

    // ── the heartbeat rides on the renewal (W2) ──────────────────────────

    [Fact]
    public async Task Renewal_BumpsTheWorkerRow_InTheSameStatement_AndAFailedRenewalBumpsNothing()
    {
        if (await TryCreateAsync() is not { } board) return;
        var cardId = await NewCardAsync(board);
        var id = long.Parse(cardId);
        var s = NewSession();
        await s.StartAsync();
        var claims = new PgCardClaims(_ds!, s);
        Assert.True((await claims.TryClaimAsync(id, "Ready for Design", "tok", "Test on HOST", TimeSpan.FromMinutes(2), CancellationToken.None)).Won);
        Assert.Equal(s.WorkerId, await ClaimedWorker(cardId));

        await AgeWorker(s.WorkerId);
        Assert.False(await claims.RenewAsync(id, "wrong-token", TimeSpan.FromMinutes(2), CancellationToken.None));
        Assert.True((double)(await SecondsSinceSeen(s.WorkerId))! > 500, "a failed renewal bumps nothing");

        Assert.True(await claims.RenewAsync(id, "tok", TimeSpan.FromMinutes(2), CancellationToken.None));
        Assert.True((double)(await SecondsSinceSeen(s.WorkerId))! < 10, "a good renewal bumps the worker row");
    }

    [Fact]
    public async Task TheTimerSkipsItsBeat_WhileAHeldLeaseIsNotConfirmed()
    {
        var workers = new CountingWorkers();
        var s = new WorkerSession(new WorkerInfo(Guid.NewGuid(), "p", "n", "h", "o", "polling", "1"), workers, NullLogger<WorkerSession>.Instance, TimeSpan.FromHours(1));
        var lost = new TaskCompletionSource<Exception?>();
        await using var hold = new StuckClaims(s, ct => Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => true, CancellationToken.None))
            .Hold(1, "t", TimeSpan.FromMilliseconds(800), e => lost.TrySetResult(e));
        Assert.True(s.LeaseHealthy);
        await s.BeatAsync(force: false, CancellationToken.None);
        Assert.Equal(1, workers.Upserts);

        await lost.Task.WaitAsync(TimeSpan.FromSeconds(5)); // the stuck renewal fenced the run
        await Task.Delay(100); // the timer fires at the cutoff itself
        Assert.False(hold.Healthy);
        Assert.False(s.LeaseHealthy);
        await s.BeatAsync(force: false, CancellationToken.None);
        Assert.Equal(1, workers.Upserts); // no beat that would hide the stuck renewal
        await s.BeatAsync(force: true, CancellationToken.None);
        Assert.Equal(2, workers.Upserts);
    }

    private sealed class StuckClaims(WorkerSession session, Func<CancellationToken, Task<bool>> renew) : PgCardClaims(null!, session)
    {
        public override Task<bool> RenewAsync(long cardId, string token, TimeSpan lease, CancellationToken ct) => renew(ct);
    }

    // ── B1: no registry state can make a claim or a renewal fail ─────────

    [Fact]
    public async Task ADeletedWorkerRow_MidHold_DoesNotFailRenewals_OrCancelTheRun_AndTheNextClaimWins()
    {
        if (await TryCreateAsync() is not { } board) return;
        var cardId = await NewCardAsync(board);
        var id = long.Parse(cardId);
        var s = NewSession();
        await s.StartAsync();
        var claims = new PgCardClaims(_ds!, s);
        var lease = TimeSpan.FromSeconds(3);
        Assert.True((await claims.TryClaimAsync(id, "Ready for Design", "tok", "Test on HOST", lease, CancellationToken.None)).Won);
        var lost = new List<Exception?>();
        await using (claims.Hold(id, "tok", lease, e => lost.Add(e)))
        {
            await ScalarAsync("DELETE FROM worker WHERE worker_id = $1", s.WorkerId);
            Assert.Null(await ClaimedWorker(cardId)); // ON DELETE SET NULL; the claim itself is untouched
            Assert.Equal("tok", await ScalarAsync("SELECT claim_token FROM board_card WHERE card_id = $1", id));
            await Task.Delay(TimeSpan.FromSeconds(4.5)); // longer than the lease: only renewals keep it alive
            Assert.Empty(lost);
            Assert.True(await claims.RenewAsync(id, "tok", lease, CancellationToken.None));
        }
        // released by the hold; a new claim wins while the worker row is still gone
        var again = await claims.TryClaimAsync(id, "Ready for Design", "tok2", "Test on HOST", lease, CancellationToken.None);
        Assert.True(again.Won);
        Assert.Null(await ClaimedWorker(cardId));
    }

    [Fact]
    public async Task ALockOnTheWorkerRow_DoesNotBlockOrFailARenewal()
    {
        if (await TryCreateAsync() is not { } board) return;
        var cardId = await NewCardAsync(board);
        var id = long.Parse(cardId);
        var s = NewSession();
        await s.StartAsync();
        var claims = new PgCardClaims(_ds!, s);
        Assert.True((await claims.TryClaimAsync(id, "Ready for Design", "tok", "Test on HOST", TimeSpan.FromMinutes(2), CancellationToken.None)).Won);
        await AgeWorker(s.WorkerId);

        await using var other = await _ds!.OpenConnectionAsync();
        await using var tx = await other.BeginTransactionAsync();
        await using (var lockCmd = new NpgsqlCommand("SELECT 1 FROM worker WHERE worker_id = $1 FOR UPDATE", other, tx))
        {
            lockCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = s.WorkerId });
            await lockCmd.ExecuteScalarAsync();
        }
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.True(await claims.RenewAsync(id, "tok", TimeSpan.FromMinutes(2), cts.Token), "the renewal must not wait for the worker row");
        await tx.RollbackAsync();
        Assert.True((double)(await SecondsSinceSeen(s.WorkerId))! > 500, "the locked row was skipped, not bumped");
    }

    // ── claimed_worker_id ────────────────────────────────────────────────

    [Fact]
    public async Task ClaimedWorkerId_IsSet_Cleared_AndReplacedOnTakeover()
    {
        if (await TryCreateAsync() is not { } board) return;
        var cardId = await NewCardAsync(board);
        var id = long.Parse(cardId);
        var a = NewSession("A on HOST");
        var b = NewSession("B on HOST");
        await a.StartAsync();
        await b.StartAsync();
        var ca = new PgCardClaims(_ds!, a);
        var cb = new PgCardClaims(_ds!, b);

        Assert.True((await ca.TryClaimAsync(id, "Ready for Design", "ta", "A on HOST", TimeSpan.FromMinutes(2), CancellationToken.None)).Won);
        Assert.Equal(a.WorkerId, await ClaimedWorker(cardId));
        await ca.ReleaseAsync(id, "ta", CancellationToken.None);
        Assert.Null(await ClaimedWorker(cardId));

        Assert.True((await ca.TryClaimAsync(id, "Ready for Design", "ta2", "A on HOST", TimeSpan.FromMinutes(2), CancellationToken.None)).Won);
        Assert.False((await cb.TryClaimAsync(id, "Ready for Design", "tb", "B on HOST", TimeSpan.FromMinutes(2), CancellationToken.None)).Won);
        Assert.Equal(a.WorkerId, await ClaimedWorker(cardId)); // a live claim is not taken
        await ScalarAsync("UPDATE board_card SET claim_expires_utc = now() - interval '1 second' WHERE card_id = $1", id);
        var take = await cb.TryClaimAsync(id, "Ready for Design", "tb", "B on HOST", TimeSpan.FromMinutes(2), CancellationToken.None);
        Assert.True(take.Won);
        Assert.Equal("A on HOST", take.TookOverFrom);
        Assert.Equal(b.WorkerId, await ClaimedWorker(cardId));
    }

    [Fact]
    public async Task AnOldWorkersClaimStatement_LeavesClaimedWorkerIdNull_NotThePreviousHoldersId()
    {
        if (await TryCreateAsync() is not { } board) return;
        var cardId = await NewCardAsync(board);
        var id = long.Parse(cardId);
        var a = NewSession("A on HOST");
        await a.StartAsync();
        var ca = new PgCardClaims(_ds!, a);
        Assert.True((await ca.TryClaimAsync(id, "Ready for Design", "ta", "A on HOST", TimeSpan.FromMinutes(2), CancellationToken.None)).Won);
        await ScalarAsync("UPDATE board_card SET claim_expires_utc = now() - interval '1 second' WHERE card_id = $1", id);

        // The statement text a worker built before V43 ran (no claimed_worker_id in it).
        await ScalarAsync(
            """
            UPDATE board_card c SET claim_token = $3, claim_expires_utc = now() + $4, claimed_by = $5,
                   claimed_at_utc = now(), claimed_column = $2
            FROM (SELECT card_id, claim_token AS old_token, claimed_by AS old_by FROM board_card WHERE card_id = $1 FOR UPDATE) o
            WHERE c.card_id = o.card_id AND c.column_name = $2
              AND (c.claim_token IS NULL OR c.claim_expires_utc IS NULL OR c.claim_expires_utc < now())
            RETURNING o.old_token
            """, id, "Ready for Design", "old-worker-token", TimeSpan.FromMinutes(2), "Old on HOST");
        Assert.Equal("old-worker-token", await ScalarAsync("SELECT claim_token FROM board_card WHERE card_id = $1", id));
        Assert.Null(await ClaimedWorker(cardId));
    }

    [Fact]
    public async Task AClaim_UnderALockOnTheWorkerRow_Wins_WithANullWorkerId_AndDoesNotWait()
    {
        if (await TryCreateAsync() is not { } board) return;
        var cardId = await NewCardAsync(board);
        var id = long.Parse(cardId);
        var s = NewSession();
        await s.StartAsync();
        var claims = new PgCardClaims(_ds!, s);

        await using var other = await _ds!.OpenConnectionAsync();
        await using var tx = await other.BeginTransactionAsync();
        await using (var lockCmd = new NpgsqlCommand("SELECT 1 FROM worker WHERE worker_id = $1 FOR UPDATE", other, tx))
        {
            lockCmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = s.WorkerId });
            await lockCmd.ExecuteScalarAsync(); // e.g. the sweeper's DELETE in progress
        }
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var claim = await claims.TryClaimAsync(id, "Ready for Design", "tok", "Test on HOST", TimeSpan.FromMinutes(2), cts.Token);
        Assert.True(claim.Won, "the claim must not wait for, or fail on, a locked worker row");
        Assert.Null(await ClaimedWorker(cardId));
        await tx.RollbackAsync();
    }

    [Fact]
    public async Task AClaim_AfterTheWorkerRowWasDeleted_Wins_WithANullWorkerId()
    {
        if (await TryCreateAsync() is not { } board) return;
        var cardId = await NewCardAsync(board);
        var s = NewSession();
        await s.StartAsync();
        await ScalarAsync("DELETE FROM worker WHERE worker_id = $1", s.WorkerId); // committed
        var claim = await new PgCardClaims(_ds!, s).TryClaimAsync(long.Parse(cardId), "Ready for Design", "tok", "Test on HOST", TimeSpan.FromMinutes(2), CancellationToken.None);
        Assert.True(claim.Won);
        Assert.Null(await ClaimedWorker(cardId));
    }

    [Fact]
    public async Task AWorkerThatTakesOverItsOwnExpiredClaim_StillShowsAsTheCardsWorker()
    {
        if (await TryCreateAsync() is not { } board) return;
        var cardId = await NewCardAsync(board);
        var id = long.Parse(cardId);
        var s = NewSession();
        await s.StartAsync();
        var claims = new PgCardClaims(_ds!, s);
        Assert.True((await claims.TryClaimAsync(id, "Ready for Design", "t1", "Test on HOST", TimeSpan.FromMinutes(2), CancellationToken.None)).Won);
        await ScalarAsync("UPDATE board_card SET claim_expires_utc = now() - interval '1 second' WHERE card_id = $1", id);
        // Same worker again: the token changes, the worker id does not, so the V43 guard trigger clears it; the claim puts it back.
        var again = await claims.TryClaimAsync(id, "Ready for Design", "t2", "Test on HOST", TimeSpan.FromMinutes(2), CancellationToken.None);
        Assert.True(again.Won);
        Assert.Equal("Test on HOST", again.TookOverFrom);
        Assert.Equal(s.WorkerId, await ClaimedWorker(cardId));
    }

    [Fact]
    public async Task OnlyTheFirstShutdownRequest_RaisesTheEvent_AndTheSessionShowsStopping()
    {
        if (await TryCreateAsync() is not { } board) return;
        await NewCardAsync(board);
        var s = NewSession();
        await s.StartAsync();
        using var coordinator = new TaskBoard.Worker.Processing.ShutdownCoordinator();
        var raised = 0;
        coordinator.ShutdownRequested += () => { Interlocked.Increment(ref raised); _ = s.MarkStoppingAsync(); };
        Assert.True(coordinator.RequestShutdown());
        Assert.False(coordinator.RequestShutdown()); // the second Ctrl+C is the hard stop, not another event
        Assert.Equal(1, raised);
        await Task.Delay(300);
        Assert.Equal("stopping", await ScalarAsync("SELECT state FROM worker WHERE worker_id = $1", s.WorkerId));
        await s.DisposeAsync(); // the exit path of Program.cs
        Assert.Equal("stopped", await ScalarAsync("SELECT state FROM worker WHERE worker_id = $1", s.WorkerId));
    }

    // ── H3: a machine that slept ─────────────────────────────────────────

    private sealed class FakeClockClaims(JumpTimeProvider time, Func<Task<bool>> renew) : PgCardClaims(null!, null, time)
    {
        public int Renewals;
        public override Task<bool> RenewAsync(long cardId, string token, TimeSpan lease, CancellationToken ct) { Interlocked.Increment(ref Renewals); return renew(); }
    }

    private static async Task Pump(JumpTimeProvider t, int seconds)
    {
        for (var i = 0; i < seconds; i++)
        {
            t.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(40); // let the lease loop run
        }
    }

    [Fact]
    public async Task WithoutAJump_NoRenewalIsDueBeforeAThirdOfTheLease()
    {
        var t = new JumpTimeProvider();
        var claims = new FakeClockClaims(t, () => Task.FromResult(true));
        await using var hold = claims.Hold(1, "t", TimeSpan.FromSeconds(120), _ => { });
        await Pump(t, 10);
        Assert.Equal(0, claims.Renewals);
        Assert.True(hold.Healthy);
    }

    [Fact]
    public async Task AWallClockJump_ChargesTheLeaseClock_AndRenewsAtOnce()
    {
        var t = new JumpTimeProvider();
        var claims = new FakeClockClaims(t, () => Task.FromResult(true));
        var lost = new List<Exception?>();
        await using var hold = claims.Hold(1, "t", TimeSpan.FromSeconds(120), e => lost.Add(e));
        await Pump(t, 3);
        t.Jump(TimeSpan.FromSeconds(30)); // the machine slept for 30 s
        await Pump(t, 2); // within two ticks of waking
        Assert.Equal(1, claims.Renewals);
        Assert.Empty(lost);
        Assert.True(hold.Healthy); // the renewal confirmed a fresh lease
    }

    [Fact]
    public async Task AJumpPastTheLease_WithAFailedRenewal_LosesTheClaim()
    {
        var t = new JumpTimeProvider();
        var claims = new FakeClockClaims(t, () => Task.FromResult(false)); // the database says the lease ran out
        var lost = new TaskCompletionSource<Exception?>();
        await using var hold = claims.Hold(1, "t", TimeSpan.FromSeconds(120), e => lost.TrySetResult(e));
        await Pump(t, 3);
        t.Jump(TimeSpan.FromSeconds(200));
        await Pump(t, 2);
        Assert.Null(await lost.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, claims.Renewals);
    }

    [Fact]
    public async Task AJumpPastTheLease_WithTheDatabaseLeaseAlive_KeepsTheClaim()
    {
        var t = new JumpTimeProvider();
        var claims = new FakeClockClaims(t, () => Task.FromResult(true)); // the renewal decides, and the lease is alive
        var lost = new List<Exception?>();
        await using var hold = claims.Hold(1, "t", TimeSpan.FromSeconds(120), e => lost.Add(e));
        await Pump(t, 3);
        t.Jump(TimeSpan.FromSeconds(200));
        await Pump(t, 2);
        Assert.Equal(1, claims.Renewals);
        Assert.Empty(lost);
    }

    [Fact]
    public async Task AJump_WithAThrowingRenewal_IsNotACancellation_UntilTheUnchargedCutoff()
    {
        // L3: a 105 s step of the wall clock with the database unreachable. The charge marks the lease unconfirmed (Healthy false, so
        // the heartbeat goes quiet) but never cancels the run by itself: a stepped wall clock must not kill a healthy run.
        var t = new JumpTimeProvider();
        var claims = new FakeClockClaims(t, () => throw new InvalidOperationException("db down"));
        var lost = new List<Exception?>();
        await using var hold = claims.Hold(1, "t", TimeSpan.FromSeconds(120), e => { lock (lost) lost.Add(e); });
        await Pump(t, 3);
        t.Jump(TimeSpan.FromSeconds(105));
        await Pump(t, 5);
        lock (lost)
        {
            Assert.NotEmpty(lost);
            Assert.All(lost, e => Assert.NotNull(e)); // transient failures only: no "claim lost"
        }
        Assert.False(hold.Healthy);
        Assert.True(claims.Renewals >= 3, "while the sleep is suspected it keeps asking, once a second"); // not once per third of the lease

        // The monotonic clock then reaches the uncharged cutoff (lease minus margin) with no answer: now the claim is given up.
        await Pump(t, 105);
        lock (lost) Assert.Contains(lost, e => e is null);
    }
}
