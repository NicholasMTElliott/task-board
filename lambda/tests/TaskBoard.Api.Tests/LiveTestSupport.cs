using System.Threading.Channels;
using Npgsql;

namespace TaskBoard.Api.Tests;

/// <summary>A TimeProvider whose clock and timers move only when <see cref="Advance"/> is called (no extra package).</summary>
public sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() { lock (_gate) return _now; }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var t = new ManualTimer(this, callback, state);
        t.Change(dueTime, period);
        return t;
    }

    public void Advance(TimeSpan by)
    {
        DateTimeOffset target;
        lock (_gate) target = _now + by;
        while (true)
        {
            ManualTimer? next;
            lock (_gate)
            {
                next = _timers.Where(t => t.Due is not null && t.Due <= target).OrderBy(t => t.Due).FirstOrDefault();
                if (next is null) { _now = target; return; }
                if (next.Due > _now) _now = next.Due!.Value;
                next.Due = next.Period > TimeSpan.Zero ? _now + next.Period : null;
            }
            next.Fire();
        }
    }

    private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? Due;
        public TimeSpan Period;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
            {
                owner._timers.Remove(this);
                Period = period == Timeout.InfiniteTimeSpan ? TimeSpan.Zero : period;
                if (dueTime == Timeout.InfiniteTimeSpan) { Due = null; return true; }
                Due = owner._now + dueTime;
                owner._timers.Add(this);
            }
            return true;
        }

        public void Fire() => callback(state);

        public void Dispose() { lock (owner._gate) owner._timers.Remove(this); }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}

/// <summary>A raw LISTEN client filtered to one project's payloads (CI's shared Postgres has other listeners).</summary>
public sealed class NotifyListener : IAsyncDisposable
{
    private readonly NpgsqlConnection _conn;
    private readonly Channel<string> _payloads = Channel.CreateUnbounded<string>();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    private NotifyListener(NpgsqlConnection conn, string project, bool bare)
    {
        _conn = conn;
        conn.Notification += (_, e) =>
        {
            if (bare ? e.Payload == project : e.Payload.StartsWith(project + " ", StringComparison.Ordinal))
                _payloads.Writer.TryWrite(e.Payload);
        };
        _loop = Task.Run(async () =>
        {
            try { while (!_stop.IsCancellationRequested) await conn.WaitAsync(_stop.Token); }
            catch (OperationCanceledException) { }
        });
    }

    public static async Task<NotifyListener> StartAsync(string project, string channel = "aiboard_ui", bool bareProjectPayload = false)
    {
        var conn = new NpgsqlConnection(ApiFactory.ConnectionString);
        await conn.OpenAsync();
        // Subscribe the handler before LISTEN so nothing is missed; the loop starts right after.
        await using (var cmd = new NpgsqlCommand($"LISTEN {channel}", conn)) await cmd.ExecuteNonQueryAsync();
        return new NotifyListener(conn, project, bareProjectPayload);
    }

    public async Task<string?> NextAsync(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try { return await _payloads.Reader.ReadAsync(cts.Token); }
        catch (OperationCanceledException) { return null; }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _loop;
        await _conn.DisposeAsync();
    }
}

/// <summary>A throwaway project with a control card, for tests that write straight to the database.</summary>
public sealed class LiveDb : IAsyncDisposable
{
    private int _barrier;
    private NotifyListener? _ui;

    public required NpgsqlDataSource Db { get; init; }
    public required string Project { get; init; }
    public long Control { get; private set; }

    /// <summary>Null (test skips) when no usable database; throws instead when AIBOARD_TEST_REQUIRE_DB=1.</summary>
    public static async Task<LiveDb?> TryCreateAsync()
    {
        try
        {
            var db = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
            var project = "ux3-" + Guid.NewGuid().ToString("N")[..10];
            var live = new LiveDb { Db = db, Project = project };
            await live.ExecAsync("INSERT INTO board_project (project_id, name) VALUES ($1, $1)", project);
            live.Control = await live.NewCardAsync("Backlog");
            return live;
        }
        catch (Exception e) when (e is NpgsqlException or System.Net.Sockets.SocketException)
        {
            ApiFactory.FailIfDbRequired(e);
            return null;
        }
    }

    public async Task<object?> ScalarAsync(string sql, params object[] args)
    {
        await using var cmd = Db.CreateCommand(sql);
        foreach (var a in args) cmd.Parameters.AddWithValue(a);
        return await cmd.ExecuteScalarAsync();
    }

    public Task ExecAsync(string sql, params object[] args) => ScalarAsync(sql, args);

    public async Task<long> NewCardAsync(string column) =>
        (long)(await ScalarAsync("INSERT INTO board_card (project_id, title, column_name) VALUES ($1, 't', $2) RETURNING card_id", Project, column))!;

    public async Task<NotifyListener> UiAsync() => _ui ??= await NotifyListener.StartAsync(Project);

    /// <summary>
    /// Touches the control card and reads payloads until its own arrives; returns everything before it. Notifications
    /// reach one listener in commit order, so this is a positive control: "nothing" means nothing before the barrier.
    /// The quota notice (<see cref="QuotaNotice"/>) is skipped: harness_quota has no project, so any test in any process
    /// that writes a quota row notifies every project, and no test here acts on quota.
    /// </summary>
    public async Task<List<string>> BarrierAsync()
    {
        var ui = await UiAsync();
        await ExecAsync("UPDATE board_card SET title = 'ctl ' || $2 WHERE card_id = $1", Control, Interlocked.Increment(ref _barrier));
        var seen = new List<string>();
        var control = $"{Project} {Control} L";
        while (true)
        {
            var p = await ui.NextAsync(TimeSpan.FromSeconds(10))
                ?? throw new TimeoutException("The control notification never arrived. Seen: " + string.Join(" | ", seen));
            if (p == control) return seen;
            if (p == QuotaNotice) continue;
            seen.Add(p);
        }
    }

    /// <summary>"{project} 0 Q" (V44): a quota row changed somewhere. Not caused by this project's own writes.</summary>
    public string QuotaNotice => $"{Project} 0 Q";

    /// <summary>The next notification for this project that is not <see cref="QuotaNotice"/>, or null after <paramref name="wait"/>.</summary>
    public async Task<string?> NextAsync(TimeSpan wait)
    {
        var ui = await UiAsync();
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return null;
            var p = await ui.NextAsync(left);
            if (p != QuotaNotice) return p;
        }
    }

    /// <summary>Runs <paramref name="act"/> and returns every payload it caused for this project.</summary>
    public async Task<List<string>> CollectAsync(Func<Task> act)
    {
        await BarrierAsync();
        await act();
        return await BarrierAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_ui is not null) await _ui.DisposeAsync();
        await ExecAsync("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1", Project);
        await Db.DisposeAsync();
    }
}
