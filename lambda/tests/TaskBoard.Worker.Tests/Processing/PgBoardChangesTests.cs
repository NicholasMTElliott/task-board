using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TaskBoard.Board.Clients.Db;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>The worker wakes within moments of a card move in its project (V32 trigger). Real Postgres.</summary>
public class PgBoardChangesTests : IAsyncLifetime
{
    private NpgsqlDataSource? _ds;
    private readonly string _project = "test-" + Guid.NewGuid().ToString("N")[..10];
    private readonly string _other = "test-" + Guid.NewGuid().ToString("N")[..10];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_ds is null) return;
        foreach (var p in new[] { _project, _other })
        {
            await using var cmd = _ds.CreateCommand("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1");
            cmd.Parameters.AddWithValue(p);
            await cmd.ExecuteNonQueryAsync();
        }
        await _ds.DisposeAsync();
    }

    /// <summary>False when the database is unreachable (test returns early). Fails if it is up but V32 is missing.</summary>
    private async Task<bool> DbUpAsync()
    {
        var ds = NpgsqlDataSource.Create(TaskBoard.Worker.Tests.Helpers.TestDatabase.ConnectionString);
        bool hasTrigger;
        try
        {
            await using var cmd = ds.CreateCommand("SELECT 1 FROM pg_trigger WHERE tgname = 'board_card_changed'");
            hasTrigger = await cmd.ExecuteScalarAsync() is not null;
        }
        catch (Exception e)
        {
            await ds.DisposeAsync();
            global::TaskBoard.Worker.Tests.Helpers.TestDb.FailIfRequired(e);
            return false;
        }
        _ds = ds;
        Assert.True(hasTrigger, "Database is reachable but the V32 trigger board_card_changed is missing; run migrations.");
        return true;
    }

    private async Task ExecAsync(string sql, long card)
    {
        await using var cmd = _ds!.CreateCommand(sql);
        cmd.Parameters.AddWithValue(card);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<long> CardAsync(string project)
    {
        await using (var p = _ds!.CreateCommand("INSERT INTO board_project (project_id, name) VALUES ($1, $1) ON CONFLICT DO NOTHING"))
        {
            p.Parameters.AddWithValue(project);
            await p.ExecuteNonQueryAsync();
        }
        await using var cmd = _ds.CreateCommand(
            "INSERT INTO board_card (project_id, title, column_name) VALUES ($1, 'c', 'Backlog') RETURNING card_id");
        cmd.Parameters.AddWithValue(project);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task MoveAsync(long card, string column)
    {
        await using var cmd = _ds!.CreateCommand("UPDATE board_card SET column_name = $2 WHERE card_id = $1");
        cmd.Parameters.AddWithValue(card);
        cmd.Parameters.AddWithValue(column);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// "No wake" checks. The V44 quota trigger wakes every project's workers when any harness_quota row changes, and the
    /// quota tests (this assembly and the API tests, which run in parallel) write those rows. That trigger also sends
    /// "{project} 0 Q" on aiboard_ui in the same transaction, so a wake that comes with one is not the card change under test.
    /// </summary>
    private async Task AssertNoWakeAsync(PgBoardChanges changes, QuotaNoise noise, TimeSpan wait)
    {
        if (!await changes.WaitAsync(wait, CancellationToken.None)) return;
        var sw = Stopwatch.StartNew();
        while (!noise.Seen && sw.Elapsed < TimeSpan.FromSeconds(1)) await Task.Delay(20);
        Assert.True(noise.Seen, "woke with no quota change to explain it");
    }

    /// <summary>Listens on aiboard_ui and records whether the quota notice for one project arrived.</summary>
    private sealed class QuotaNoise : IAsyncDisposable
    {
        private readonly NpgsqlConnection _conn;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private volatile bool _seen;

        private QuotaNoise(NpgsqlConnection conn, string project)
        {
            _conn = conn;
            var notice = project + " 0 Q";
            _conn.Notification += (_, e) => { if (e.Payload == notice) _seen = true; };
            _loop = Task.Run(async () =>
            {
                try { while (!_stop.IsCancellationRequested) await _conn.WaitAsync(_stop.Token); }
                catch (OperationCanceledException) { }
            });
        }

        public bool Seen => _seen;

        public static async Task<QuotaNoise> StartAsync(NpgsqlDataSource ds, string project)
        {
            var conn = await ds.OpenConnectionAsync();
            await using (var cmd = new NpgsqlCommand("LISTEN aiboard_ui", conn)) await cmd.ExecuteNonQueryAsync();
            return new QuotaNoise(conn, project);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try { await _loop; } catch (Exception) { /* the connection closes next */ }
            await _conn.DisposeAsync();
            _stop.Dispose();
        }
    }

    private static async Task ListeningAsync(PgBoardChanges changes)
    {
        var sw = Stopwatch.StartNew();
        while (!changes.Listening && sw.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
        Assert.True(changes.Listening);
        await changes.WaitAsync(TimeSpan.FromMilliseconds(200), CancellationToken.None); // drain the connect signal
    }

    [Fact]
    public async Task CardMoveInTheProject_WakesTheWaiter_Promptly()
    {
        if (!await DbUpAsync()) return;
        var card = await CardAsync(_project);
        await using var changes = new PgBoardChanges(_ds!, NullLogger<PgBoardChanges>.Instance);
        changes.Start(_project);
        await ListeningAsync(changes);

        var sw = Stopwatch.StartNew();
        var wait = changes.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        await MoveAsync(card, "Ready for Design");
        Assert.True(await wait);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"woke after {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task OtherProjectsAndNoChange_DoNotWakeIt()
    {
        if (!await DbUpAsync()) return;
        var foreign = await CardAsync(_other);
        await using var changes = new PgBoardChanges(_ds!, NullLogger<PgBoardChanges>.Instance);
        changes.Start(_project);
        await ListeningAsync(changes);
        await using var noise = await QuotaNoise.StartAsync(_ds!, _project);

        await MoveAsync(foreign, "Ready for Design");
        await AssertNoWakeAsync(changes, noise, TimeSpan.FromMilliseconds(500));
    }

    [Fact]
    public async Task ChangeWhileBusy_IsNotLost()
    {
        if (!await DbUpAsync()) return;
        var card = await CardAsync(_project);
        await using var changes = new PgBoardChanges(_ds!, NullLogger<PgBoardChanges>.Instance);
        changes.Start(_project);
        await ListeningAsync(changes);

        await MoveAsync(card, "Ready for Design"); // nobody waiting: the worker is busy
        await MoveAsync(card, "Designed");
        await Task.Delay(300);
        Assert.True(await changes.WaitAsync(TimeSpan.Zero, CancellationToken.None)); // remembered
        await using var noise = await QuotaNoise.StartAsync(_ds!, _project);
        await AssertNoWakeAsync(changes, noise, TimeSpan.FromMilliseconds(200)); // one signal, not a backlog
    }

    [Fact]
    public async Task ClaimRelease_WakesTheWaiter()
    {
        if (!await DbUpAsync()) return;
        var card = await CardAsync(_project);
        await ExecAsync("UPDATE board_card SET claim_token = 't', claim_expires_utc = NOW() + interval '1 minute' WHERE card_id = $1", card);
        await using var changes = new PgBoardChanges(_ds!, NullLogger<PgBoardChanges>.Instance);
        changes.Start(_project);
        await ListeningAsync(changes);

        await ExecAsync("UPDATE board_card SET claim_token = NULL, claim_expires_utc = NULL WHERE card_id = $1", card);
        Assert.True(await changes.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
    }

    [Fact]
    public async Task ClaimWithNewColumns_StillWakesOnce()
    {
        if (!await DbUpAsync()) return;
        var card = await CardAsync(_project);
        await using var changes = new PgBoardChanges(_ds!, NullLogger<PgBoardChanges>.Instance);
        changes.Start(_project);
        await ListeningAsync(changes);

        // The claim UPDATE sets the V35 columns too; it is still one notification.
        await ExecAsync("UPDATE board_card SET claim_token = 't', claim_expires_utc = NOW() + interval '2 minutes', claimed_by = 'Test on HOST', claimed_at_utc = NOW(), claimed_column = column_name WHERE card_id = $1", card);
        Assert.True(await changes.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        await using var noise = await QuotaNoise.StartAsync(_ds!, _project);
        await AssertNoWakeAsync(changes, noise, TimeSpan.FromMilliseconds(500));
    }

    [Fact]
    public async Task LeaseRenewal_DoesNotWakeIt()
    {
        if (!await DbUpAsync()) return;
        var card = await CardAsync(_project);
        await ExecAsync("UPDATE board_card SET claim_token = 't', claim_expires_utc = NOW() + interval '1 minute' WHERE card_id = $1", card);
        await using var changes = new PgBoardChanges(_ds!, NullLogger<PgBoardChanges>.Instance);
        changes.Start(_project);
        await ListeningAsync(changes);
        await using var noise = await QuotaNoise.StartAsync(_ds!, _project);

        await ExecAsync("UPDATE board_card SET claim_expires_utc = NOW() + interval '2 minutes' WHERE card_id = $1", card);
        await AssertNoWakeAsync(changes, noise, TimeSpan.FromMilliseconds(500));
    }

    [Fact]
    public async Task RolledBackMove_DoesNotWakeIt()
    {
        if (!await DbUpAsync()) return;
        var card = await CardAsync(_project);
        await using var changes = new PgBoardChanges(_ds!, NullLogger<PgBoardChanges>.Instance);
        changes.Start(_project);
        await ListeningAsync(changes);
        await using var noise = await QuotaNoise.StartAsync(_ds!, _project);

        await using (var conn = await _ds!.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await using var cmd = new NpgsqlCommand("UPDATE board_card SET column_name = 'Ready for Design' WHERE card_id = $1", conn, tx);
            cmd.Parameters.AddWithValue(card);
            await cmd.ExecuteNonQueryAsync();
            await tx.RollbackAsync();
        }
        await AssertNoWakeAsync(changes, noise, TimeSpan.FromMilliseconds(500));
    }
}
