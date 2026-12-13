using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Board;

namespace TaskBoard.Api.Board;

/// <summary>Config section <c>Workers</c> (P4-1a). The registry is display only: nothing here changes who runs a card.</summary>
public sealed class WorkersOptions
{
    public const string SectionName = "Workers";
    /// <summary>A running or stopping worker that has not reported for this long reads as lost (three missed 15 s beats).</summary>
    public int LostAfterSeconds { get; set; } = 45;
    /// <summary>How often the API marks lost workers (so the change notifies) and deletes old rows.</summary>
    public int SweepSeconds { get; set; } = 30;
    /// <summary>Stopped and lost rows older than this many hours are deleted.</summary>
    public int KeepHours { get; set; } = 24;
}

public sealed record WorkerCardDto(string Id, string Title, string Column, DateTimeOffset WorkingSince, double SecondsLeft);

/// <param name="Status">running | stopping | stopped | lost. lost = running or stopping with no report for <c>lostAfterSeconds</c> (derived in SQL on the database clock).</param>
/// <param name="Card">The card this worker holds right now (the working rule), or null.</param>
public sealed record WorkerDto(string Id, string Name, string Host, string Os, string Mode, string Version, string State, string Status,
    DateTimeOffset StartedAt, double SecondsSinceSeen, WorkerCardDto? Card, WorkerCanDto? Can = null);

/// <summary>What a worker can run (P4-2). <c>Known</c> false = an older worker that has not reported it. Tag and GPU names are owner/host data: plain text.</summary>
public sealed record WorkerCanDto(bool Known, string? Os, int RamGb, int Cpu, string? GpuName, int VramGb, IReadOnlyList<string> Flags, DateTimeOffset? At);

/// <summary>One shared resource (P4-4) as the Workers screen shows it: a global one once, a per-host one once per machine. <c>Id</c> is its canonical lease key (unique). Names and titles are data: plain text.</summary>
public sealed record ResourceHolderRowDto(string? Worker, string? CardId, string? CardTitle);
public sealed record ResourceExternalDto(string Reason, string? Detail);
public sealed record ResourceRowDto(string Id, string Name, string Scope, string? Host, int Capacity, int Held,
    IReadOnlyList<ResourceHolderRowDto> Holders, ResourceExternalDto? External);

public sealed record WorkersDto(int LostAfterSeconds, IReadOnlyList<WorkerDto> Workers, IReadOnlyList<ResourceRowDto>? Resources = null);

/// <summary><c>GET /api/projects/{project}/workers</c>: this project's worker registry rows. Names and titles are data: plain text only.</summary>
public static class WorkersApi
{
    public const int MaxRows = 100;

    public static void Map(IEndpointRouteBuilder api) => api.MapGet("/projects/{project}/workers", GetAsync);

    private static async Task<IResult> GetAsync(string project, NpgsqlDataSource db, IOptions<WorkersOptions> options,
        TaskBoard.Board.Resources.PgResourceReader resources, TaskBoard.Board.Quota.QuotaAccounts accounts, CancellationToken ct)
    {
        if (!ProjectSlug.IsValid(project)) return Results.NotFound();
        await using (var exists = db.CreateCommand("SELECT 1 FROM board_project WHERE project_id = $1"))
        {
            exists.Parameters.AddWithValue(project);
            if (await exists.ExecuteScalarAsync(ct) is null) return Results.NotFound();
        }

        var lostAfter = Math.Max(1, options.Value.LostAfterSeconds);
        // status and secondsSinceSeen come from the database clock; the card is the working rule joined by claimed_worker_id.
        await using var cmd = db.CreateCommand(
            $"""
            SELECT w.worker_id, w.display_name, w.host, w.os, w.mode, w.version, w.state, s.status,
                   extract(epoch FROM now() - w.last_seen_utc)::float8, w.started_at_utc,
                   c.card_id, c.title, c.column_name, c.claimed_at_utc, extract(epoch FROM c.claim_expires_utc - now())::float8,
                   w.capabilities::text, w.capabilities_at_utc
            FROM worker w
            CROSS JOIN LATERAL (SELECT CASE WHEN w.state IN ('running', 'stopping') AND w.last_seen_utc < now() - make_interval(secs => $2)
                                            THEN 'lost' ELSE w.state END AS status) s
            LEFT JOIN LATERAL (
                SELECT card_id, title, column_name, claimed_at_utc, claim_expires_utc FROM board_card
                WHERE claimed_worker_id = w.worker_id AND project_id = w.project_id AND {CardWorkingRule.Working}
                ORDER BY claimed_at_utc DESC LIMIT 1) c ON true
            WHERE w.project_id = $1
            ORDER BY CASE s.status WHEN 'running' THEN 0 WHEN 'stopping' THEN 0 WHEN 'lost' THEN 1 ELSE 2 END, w.started_at_utc DESC
            LIMIT {MaxRows}
            """);
        cmd.Parameters.AddWithValue(project);
        cmd.Parameters.AddWithValue((double)lostAfter);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<WorkerDto>();
        while (await r.ReadAsync(ct))
        {
            WorkerCardDto? card = r.IsDBNull(10) ? null
                : new WorkerCardDto(r.GetInt64(10).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    BoardApi.Plain(r.GetString(11), keepLines: false), r.GetString(12),
                    new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(13), DateTimeKind.Utc)), Math.Max(0, r.GetDouble(14)));
            list.Add(new WorkerDto(r.GetGuid(0).ToString(), Cut(r.GetString(1), 100), Cut(r.GetString(2), 100), Cut(r.GetString(3), 100),
                r.GetString(4), Cut(r.GetString(5), 64), r.GetString(6), r.GetString(7), r.GetFieldValue<DateTimeOffset>(9),
                Math.Max(0, r.GetDouble(8)), card, Can(r.GetString(15), r.IsDBNull(16) ? null : r.GetFieldValue<DateTimeOffset>(16))));
        }
        return Results.Ok(new WorkersDto(lostAfter, list, await ResourceRowsAsync(resources, accounts, project, list, ct)));
    }

    /// <summary>The shared resources: one row per global resource, one per machine for a per-host one (machines of running workers and machines that hold a lease or an outside-use mark).</summary>
    internal static async Task<IReadOnlyList<ResourceRowDto>> ResourceRowsAsync(
        TaskBoard.Board.Resources.PgResourceReader reader, TaskBoard.Board.Quota.QuotaAccounts accounts, string project, IReadOnlyList<WorkerDto> workers, CancellationToken ct)
    {
        var snapshot = await reader.LoadAsync(project, ct);
        return RowsFrom(snapshot, accounts, workers.Where(w => w.Status is "running" or "stopping").Select(w => w.Host).Distinct(StringComparer.Ordinal).ToList());
    }

    internal static IReadOnlyList<ResourceRowDto> RowsFrom(TaskBoard.Board.Resources.ResourceSnapshot snapshot, TaskBoard.Board.Quota.QuotaAccounts accounts, IReadOnlyList<string> workerHosts)
    {
        var rows = new List<ResourceRowDto>();
        foreach (var r in snapshot.Rows)
        {
            var hosts = new List<string?>();
            if (r.Scope == TaskBoard.Board.Resources.ResourceKeys.ScopeGlobal) hosts.Add(null);
            else
            {
                var seen = new SortedSet<string>(workerHosts, StringComparer.Ordinal);
                foreach (var l in snapshot.Leases.Where(l => l.ResourceName == r.Name)) seen.Add(l.Host);
                foreach (var e in snapshot.Externals) if (TaskBoard.Board.Resources.ResourceKeys.TryParseHost(e.ResourceKey) is { } parsed && parsed.Name == r.Name) seen.Add(parsed.Host);
                hosts.AddRange(seen);
            }
            foreach (var host in hosts)
            {
                var key = TaskBoard.Board.Resources.ResourceKeys.For(r.Name, r.Scope, host ?? "");
                var holders = snapshot.Leases.Where(l => l.ResourceKey == key).Take(20)
                    .Select(l => new ResourceHolderRowDto(l.WorkerName is null ? null : Cut(l.WorkerName, 100),
                        l.CardTitle is null ? null : l.CardId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        l.CardTitle is null ? null : Cut(l.CardTitle, 200))).ToList();
                var ext = snapshot.Externals.FirstOrDefault(e => e.ResourceKey == key);
                rows.Add(new ResourceRowDto(key, Cut(TaskBoard.Board.Resources.ResourceMapping.Title(r.Name, accounts), 100), r.Scope, host is null ? null : Cut(host, 100),
                    r.Capacity, snapshot.Leases.Count(l => l.ResourceKey == key), holders,
                    ext is null ? null : new ResourceExternalDto(Cut(ext.Reason, 40), ext.Detail is null ? null : Cut(ext.Detail, 100))));
            }
        }
        return rows;
    }

    private static WorkerCanDto Can(string json, DateTimeOffset? at)
    {
        var c = TaskBoard.Board.Capabilities.WorkerCapabilities.FromJson(json);
        if (c.IsUnknown) return new WorkerCanDto(false, null, 0, 0, null, 0, [], at);
        return new WorkerCanDto(true, Cut(c.Os ?? "", 20), Math.Max(0, c.RamGb), Math.Max(0, c.Cpu),
            c.Gpu is { } g ? Cut(g.Name, 100) : null, c.Gpu?.VramGb ?? 0,
            c.FlagList.Take(40).Select(f => Cut(f, 40)).ToList(), at);
    }

    private static string Cut(string s, int max)
    {
        var plain = BoardApi.Plain(s, keepLines: false);
        return plain.Length <= max ? plain : plain[..max];
    }
}

/// <summary>
/// Marks workers that stopped reporting (so the change notifies the Workers screen) and deletes old rows.
/// The screen derives "lost" from <c>last_seen_utc</c> itself; this only turns the transition into a row change.
/// Idempotent, so several API instances may run it.
/// </summary>
public sealed class WorkerSweeper(NpgsqlDataSource db, IOptions<WorkersOptions> options, ILogger<WorkerSweeper> logger) : BackgroundService
{
    public static async Task<(int Marked, int Deleted)> SweepAsync(NpgsqlDataSource db, WorkersOptions o, CancellationToken ct)
    {
        await using var mark = db.CreateCommand(
            "UPDATE worker SET lost_at_utc = now() WHERE state IN ('running', 'stopping') AND lost_at_utc IS NULL " +
            "AND last_seen_utc < now() - make_interval(secs => $1)");
        mark.Parameters.AddWithValue((double)Math.Max(1, o.LostAfterSeconds));
        var marked = await mark.ExecuteNonQueryAsync(ct);
        await using var del = db.CreateCommand(
            "DELETE FROM worker WHERE (state = 'stopped' OR lost_at_utc IS NOT NULL) AND last_seen_utc < now() - make_interval(hours => $1)");
        del.Parameters.AddWithValue(Math.Max(1, o.KeepHours));
        return (marked, await del.ExecuteNonQueryAsync(ct));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, o.SweepSeconds)));
        try
        {
            do
            {
                try { await SweepAsync(db, o, stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Worker registry sweep failed; trying again at the next tick");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { }
    }
}
