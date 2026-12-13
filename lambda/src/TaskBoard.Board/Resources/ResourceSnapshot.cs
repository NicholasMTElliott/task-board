using Npgsql;

namespace TaskBoard.Board.Resources;

public sealed record ResourceRowInfo(string Name, string Kind, string Scope, int Capacity);

/// <summary>One live lease. <see cref="CardTitle"/> is set only for a card of the asking project (another project's holders are counted, never named).</summary>
public sealed record LeaseInfo(
    string ResourceName, string ResourceKey, string Host, string ProjectId, long CardId, Guid? WorkerId, string? WorkerName, string? CardTitle);

public sealed record ExternalInfo(string ResourceKey, string Reason, string? Detail);

/// <summary>
/// The resources, their live leases and outside-use marks at one moment (P4-4), read for the web board. Counts are global; what a
/// host-scoped resource shows depends on the host asked about. The same pure rule the worker uses (<see cref="ResourceWait"/>)
/// runs over <see cref="UsageFor"/>.
/// </summary>
public sealed class ResourceSnapshot(
    IReadOnlyList<ResourceRowInfo> rows, IReadOnlyList<LeaseInfo> leases, IReadOnlyList<ExternalInfo> externals)
{
    public static readonly ResourceSnapshot Empty = new([], [], []);

    public IReadOnlyList<ResourceRowInfo> Rows => rows;
    public IReadOnlyList<LeaseInfo> Leases => leases;
    public IReadOnlyList<ExternalInfo> Externals => externals;
    public bool IsEmpty => rows.Count == 0;

    public IReadOnlyDictionary<string, ResourceUsage> UsageFor(string host)
    {
        var map = new Dictionary<string, ResourceUsage>(StringComparer.Ordinal);
        foreach (var r in rows)
        {
            var key = ResourceKeys.For(r.Name, r.Scope, host);
            var ext = externals.FirstOrDefault(e => e.ResourceKey == key);
            map[r.Name] = new ResourceUsage(r.Name, r.Kind, r.Scope, r.Capacity, leases.Count(l => l.ResourceKey == key),
                ext is not null, ext?.Reason, ext?.Detail);
        }
        return map;
    }

    /// <summary>The live holders of one resource on <paramref name="host"/>.</summary>
    public IReadOnlyList<LeaseInfo> Holders(string name, string host)
    {
        var row = rows.FirstOrDefault(r => r.Name == name);
        if (row is null) return [];
        var key = ResourceKeys.For(name, row.Scope, host);
        return leases.Where(l => l.ResourceKey == key).ToList();
    }
}

/// <summary>Reads a <see cref="ResourceSnapshot"/> in one short transaction, on the database clock. API side; the worker never uses it.</summary>
public class PgResourceReader(NpgsqlDataSource db)
{
    public virtual async Task<ResourceSnapshot> LoadAsync(string project, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);

        var rows = new List<ResourceRowInfo>();
        await using (var cmd = new NpgsqlCommand("SELECT name, kind, scope, capacity FROM resource ORDER BY name", conn, tx))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) rows.Add(new ResourceRowInfo(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3)));
        if (rows.Count == 0) return ResourceSnapshot.Empty;

        var leases = new List<LeaseInfo>();
        await using (var cmd = new NpgsqlCommand(
            """
            SELECT l.resource_name, l.resource_key, l.host, l.project_id, l.card_id, l.worker_id, CASE WHEN l.project_id = $1 THEN w.display_name END,
                   CASE WHEN l.project_id = $1 THEN c.title END
            FROM resource_lease l
            LEFT JOIN worker w ON w.worker_id = l.worker_id
            LEFT JOIN board_card c ON c.card_id = l.card_id AND c.project_id = $1
            WHERE l.expires_at_utc > clock_timestamp()
            ORDER BY l.acquired_at_utc
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue(project);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                leases.Add(new LeaseInfo(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4),
                    r.IsDBNull(5) ? null : r.GetGuid(5), r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7)));
        }

        var externals = new List<ExternalInfo>();
        await using (var cmd = new NpgsqlCommand(
            "SELECT resource_key, reason, detail FROM resource_external WHERE until_utc > clock_timestamp()", conn, tx))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) externals.Add(new ExternalInfo(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)));

        return new ResourceSnapshot(rows, leases, externals);
    }
}
