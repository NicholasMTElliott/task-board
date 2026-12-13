using Npgsql;
using TaskBoard.Board.Capabilities;
using NpgsqlTypes;

namespace TaskBoard.Board.Claims;

/// <summary>What one worker process tells the registry about itself (display only; the claim lease decides who runs a card).</summary>
public sealed record WorkerInfo(Guid WorkerId, string Project, string DisplayName, string Host, string Os, string Mode, string Version);

/// <summary>A running worker as the API judges placement: where it runs and what it can run.</summary>
public sealed record LiveWorker(string Host, TaskBoard.Board.Capabilities.WorkerCapabilities Caps);

public static class WorkerStates
{
    public const string Running = "running", Stopping = "stopping", Stopped = "stopped";
}

/// <summary>V43 <c>worker</c> rows. Every timestamp is the database clock.</summary>
public class PgWorkers(NpgsqlDataSource db)
{
    /// <summary>Command timeout for registry writes: a slow database must never hold a worker up.</summary>
    public const int CommandTimeoutSeconds = 5;

    /// <summary>
    /// Registers the worker, or (row already there) is its heartbeat: one statement, so a deleted row is simply
    /// registered again. A row marked <c>stopped</c> is not revived. A heartbeat also clears the sweeper's lost mark.
    /// </summary>
    public virtual async Task UpsertAsync(WorkerInfo w, string state, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            INSERT INTO worker (worker_id, project_id, display_name, host, os, mode, version, state)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
            ON CONFLICT (worker_id) DO UPDATE SET last_seen_utc = now(), lost_at_utc = NULL
            WHERE worker.state <> 'stopped'
            """);
        cmd.CommandTimeout = CommandTimeoutSeconds;
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = w.WorkerId });
        cmd.Parameters.AddWithValue(w.Project);
        cmd.Parameters.AddWithValue(w.DisplayName);
        cmd.Parameters.AddWithValue(w.Host);
        cmd.Parameters.AddWithValue(w.Os);
        cmd.Parameters.AddWithValue(w.Mode);
        cmd.Parameters.AddWithValue(w.Version);
        cmd.Parameters.AddWithValue(state);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Which of these cards have a live claim (any lease still running, whoever holds it). Database clock.</summary>
    public virtual async Task<HashSet<long>> LiveClaimedCardsAsync(string project, IReadOnlyCollection<long> cardIds, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            $"SELECT card_id FROM board_card WHERE project_id = $1 AND card_id = ANY($2) AND {CardWorkingRule.LiveClaim}");
        cmd.Parameters.AddWithValue(project);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint, Value = cardIds.ToArray() });
        var live = new HashSet<long>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) live.Add(r.GetInt64(0));
        return live;
    }

    /// <summary>Which of these worker ids have a row in this database.</summary>
    public virtual async Task<HashSet<Guid>> KnownWorkersAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("SELECT worker_id FROM worker WHERE worker_id = ANY($1)");
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = ids.ToArray() });
        var known = new HashSet<Guid>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) known.Add(r.GetGuid(0));
        return known;
    }

    /// <summary>
    /// Stores what this worker can run (P4-2). Writes only when the set differs from the row (so an unchanged re-probe, or a
    /// heartbeat, changes nothing and notifies nothing). Returns whether the row changed. The stored JSON carries no probe
    /// time; <c>capabilities_at_utc</c> is when the set last changed.
    /// </summary>
    public virtual async Task<bool> SetCapabilitiesAsync(Guid workerId, WorkerCapabilities caps, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            UPDATE worker SET capabilities = $2, capabilities_at_utc = now()
            WHERE worker_id = $1 AND state <> 'stopped' AND capabilities IS DISTINCT FROM $2
            """);
        cmd.CommandTimeout = CommandTimeoutSeconds;
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = workerId });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = (caps with { ProbedAt = null }).ToJson() });
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>The capability sets of this project's live workers (state running, seen within <paramref name="lostAfterSeconds"/>).</summary>
    public virtual async Task<IReadOnlyList<WorkerCapabilities>> LiveCapabilitiesAsync(string project, int lostAfterSeconds, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            SELECT capabilities::text FROM worker
            WHERE project_id = $1 AND state = 'running' AND last_seen_utc >= now() - make_interval(secs => $2)
            """);
        cmd.Parameters.AddWithValue(project);
        cmd.Parameters.AddWithValue((double)Math.Max(1, lostAfterSeconds));
        var list = new List<WorkerCapabilities>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(WorkerCapabilities.FromJson(r.GetString(0)));
        return list;
    }

    /// <summary>The running workers of this project with their host and capabilities, in one read (P4-4): a card's first resource lease can only be taken on the host of a worker that can run it.</summary>
    public virtual async Task<IReadOnlyList<LiveWorker>> LiveWorkersAsync(string project, int lostAfterSeconds, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            SELECT host, capabilities::text FROM worker
            WHERE project_id = $1 AND state = 'running' AND last_seen_utc >= now() - make_interval(secs => $2)
            """);
        cmd.Parameters.AddWithValue(project);
        cmd.Parameters.AddWithValue((double)Math.Max(1, lostAfterSeconds));
        var list = new List<LiveWorker>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(new LiveWorker(r.GetString(0), WorkerCapabilities.FromJson(r.GetString(1))));
        return list;
    }


    public virtual async Task SetStateAsync(Guid workerId, string state, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            UPDATE worker SET state = $2, last_seen_utc = now(), lost_at_utc = NULL,
                   stopped_at_utc = CASE WHEN $2 = 'stopped' THEN now() ELSE stopped_at_utc END
            WHERE worker_id = $1 AND state <> 'stopped'
            """);
        cmd.CommandTimeout = CommandTimeoutSeconds;
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = workerId });
        cmd.Parameters.AddWithValue(state);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

/// <summary>A held card lease, as the worker session sees it.</summary>
public interface IClaimHold
{
    /// <summary>True while the lease's confirmed end (minus the safety margin) is still ahead, by the lease's own monotonic clock.</summary>
    bool Healthy { get; }
}

/// <summary>
/// The registry's view of THIS worker process: its id, its state, and a 15 s heartbeat. Display only (W1): nothing
/// here changes who may claim or renew a card, and no failure here can fail a claim or a renewal (B1). While a card
/// is held the lease renewal carries the heartbeat in its own statement; this timer covers idle time, and skips its beat
/// when a held lease is no longer confirmed, so a stuck renewal cannot be hidden by it (W2, M1).
/// </summary>
public sealed class WorkerSession(WorkerInfo info, PgWorkers store, ILogger<WorkerSession> logger, TimeSpan? beatInterval = null,
    Func<CancellationToken, Task<WorkerCapabilities>>? capabilityProbe = null, TimeSpan? probeInterval = null) : IAsyncDisposable
{
    public static readonly TimeSpan DefaultBeat = TimeSpan.FromSeconds(15);

    /// <summary>How often the capability facts are probed again (A5). A changed set writes the row; an equal one writes nothing.</summary>
    public static readonly TimeSpan DefaultProbe = TimeSpan.FromMinutes(5);

    private DateTime _lastProbe = DateTime.MinValue;
    private WorkerCapabilities _capabilities = WorkerCapabilities.Unknown;

    /// <summary>What this worker last reported about itself (unknown until the first probe).</summary>
    public WorkerCapabilities Reported => _capabilities;

    private readonly object _gate = new();
    private readonly List<IClaimHold> _holds = [];
    private CancellationTokenSource? _stop;
    private Task? _loop;
    private volatile string _state = WorkerStates.Running;
    private bool _down;
    private int _stopped;

    public WorkerInfo Info { get; } = info;
    public Guid WorkerId => Info.WorkerId;
    public string State => _state;

    /// <summary>True when no card is held, or every held lease is still confirmed.</summary>
    public bool LeaseHealthy
    {
        get { lock (_gate) return _holds.All(h => h.Healthy); }
    }

    public void Add(IClaimHold h) { lock (_gate) _holds.Add(h); }
    public void Remove(IClaimHold h) { lock (_gate) _holds.Remove(h); }

    /// <summary>Registers the row (failure is logged, never thrown: the next beat registers it) and starts the heartbeat.</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        await BeatAsync(force: true, ct);
        await ProbeAsync(force: true, ct);
        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        var every = beatInterval ?? DefaultBeat;
        _loop = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(every);
            try
            {
                while (await timer.WaitForNextTickAsync(token))
                {
                    await BeatAsync(force: false, token);
                    await ProbeAsync(force: false, token);
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    /// <summary>
    /// Probes what this worker can run and stores it when it differs from the row (never on the heartbeat statement). Due every
    /// <see cref="DefaultProbe"/>; never throws: a failed probe or write keeps the last facts and is tried at the next due time.
    /// </summary>
    public async Task ProbeAsync(bool force, CancellationToken ct)
    {
        if (capabilityProbe is null) return;
        if (!force && DateTime.UtcNow - _lastProbe < (probeInterval ?? DefaultProbe)) return;
        _lastProbe = DateTime.UtcNow;
        try
        {
            var caps = await capabilityProbe(ct);
            _capabilities = caps;
            await store.SetCapabilitiesAsync(WorkerId, caps, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not probe or store this worker's capabilities; it keeps running and tries again later");
        }
    }

    /// <summary>One heartbeat. Skipped (unless <paramref name="force"/>) while a held lease is not confirmed. Never throws.</summary>
    public async Task BeatAsync(bool force, CancellationToken ct)
    {
        if (!force && !LeaseHealthy) return;
        try
        {
            await store.UpsertAsync(Info, _state, ct);
            if (_down) logger.LogInformation("Worker registry is reachable again");
            _down = false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_down) logger.LogWarning(ex, "Could not update the worker registry; the worker keeps running. Further failures are not logged until it recovers");
            _down = true;
        }
    }

    /// <summary>First Ctrl+C: the worker is finishing its card, then stopping.</summary>
    public Task MarkStoppingAsync() => SetStateAsync(WorkerStates.Stopping);

    /// <summary>Normal exit: stop the heartbeat and write <c>stopped</c> (3 s, failure swallowed: the database may be why we stop).</summary>
    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        if (_stop is { } s) await s.CancelAsync();
        if (_loop is { } l) { try { await l; } catch { /* the loop swallows its own errors */ } }
        await SetStateAsync(WorkerStates.Stopped);
    }

    private async Task SetStateAsync(string state)
    {
        _state = state;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await store.SetStateAsync(WorkerId, state, cts.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not write worker state '{State}' to the registry", state);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        if (_stop is { } s) { s.Dispose(); _stop = null; }
    }
}
