using Npgsql;
using NpgsqlTypes;
using TaskBoard.Board.Claims;

namespace TaskBoard.Board.Resources;

/// <summary>
/// <see cref="IResourceStore"/> on Postgres (V46). Lock order: the card row (claims, decisions) comes first elsewhere; here the
/// only lock an acquire takes is <c>resource</c> rows in name order (<c>FOR UPDATE</c>), plus plain reads. Renewals and releases
/// touch lease rows only, so they never wait on that lock. No lock is held while an executor runs.
/// </summary>
public sealed class PgResourceStore(NpgsqlDataSource db) : IResourceStore
{
    public async Task<IReadOnlyList<ResourceUpsertResult>> UpsertAsync(
        IReadOnlyList<ResourceDef> defs, string updatedBy, CancellationToken ct)
    {
        var results = new List<ResourceUpsertResult>(defs.Count);
        foreach (var def in defs.OrderBy(d => d.Name, StringComparer.Ordinal))
            results.Add(await UpsertOneAsync(def, updatedBy, ct));
        return results;
    }

    private async Task<ResourceUpsertResult> UpsertOneAsync(ResourceDef def, string updatedBy, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using var conn = await db.OpenConnectionAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            int? previous = null;
            string? previousWriter = null;
            await using (var get = new NpgsqlCommand("SELECT capacity, updated_by FROM resource WHERE name = $1 FOR UPDATE", conn, tx))
            {
                get.Parameters.AddWithValue(def.Name);
                await using var r = await get.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct))
                {
                    previous = r.GetInt32(0);
                    previousWriter = r.IsDBNull(1) ? null : r.GetString(1);
                }
            }

            if (previous is null)
            {
                await using var ins = new NpgsqlCommand(
                    """
                    INSERT INTO resource (name, kind, scope, capacity, providers, updated_by)
                    VALUES ($1, $2, $3, $4, $5, $6) ON CONFLICT (name) DO NOTHING
                    """, conn, tx);
                Fill(ins, def, updatedBy);
                if (await ins.ExecuteNonQueryAsync(ct) == 0 && attempt < 3) continue; // another worker created it between our read and write
                await tx.CommitAsync(ct);
                return new ResourceUpsertResult(def.Name, null, null, false);
            }

            var changed = def.CapacityIsExplicit && previous.Value != def.Capacity;
            if (def.CapacityIsExplicit)
            {
                await using var upd = new NpgsqlCommand(
                    """
                    UPDATE resource SET kind = $2, scope = $3, capacity = $4, providers = $5, updated_by = $6, updated_at_utc = now()
                    WHERE name = $1
                    """, conn, tx);
                Fill(upd, def, updatedBy);
                await upd.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
            return new ResourceUpsertResult(def.Name, previous, previousWriter, changed);
        }
    }

    private static void Fill(NpgsqlCommand cmd, ResourceDef def, string updatedBy)
    {
        cmd.Parameters.AddWithValue(def.Name);
        cmd.Parameters.AddWithValue(def.Kind);
        cmd.Parameters.AddWithValue(def.Scope);
        cmd.Parameters.AddWithValue(def.Capacity);
        cmd.Parameters.AddWithValue(def.Providers.ToArray());
        cmd.Parameters.AddWithValue(updatedBy);
    }

    public async Task<AcquireResult> TryAcquireAsync(
        IReadOnlyList<string> names, LeaseOwner owner, TimeSpan ttl, CancellationToken ct)
    {
        var wanted = names.Distinct(StringComparer.Ordinal).ToList();
        if (wanted.Count == 0) return AcquireResult.Taken([]);

        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // 1. The one lock: resource rows in name order. It serialises acquirers per resource and fixes a lock order.
        var rows = new Dictionary<string, (string Scope, int Capacity)>(StringComparer.Ordinal);
        await using (var lk = new NpgsqlCommand(
            "SELECT name, scope, capacity FROM resource WHERE name = ANY($1) ORDER BY name FOR UPDATE", conn, tx))
        {
            lk.Parameters.AddWithValue(wanted.ToArray());
            await using var r = await lk.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) rows[r.GetString(0)] = (r.GetString(1), r.GetInt32(2));
        }
        var missing = wanted.Where(n => !rows.ContainsKey(n)).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"Resource(s) {string.Join(", ", missing)} are not registered in this database. A worker registers its resources at startup.");

        // 2. The card's live claim (a plain read, no row lock): a stale worker cannot take or keep a slot.
        await using (var claim = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM board_card WHERE card_id = $1 AND claim_token = $2 AND claim_expires_utc > clock_timestamp())", conn, tx))
        {
            claim.Parameters.AddWithValue(owner.CardId);
            claim.Parameters.AddWithValue(owner.ClaimToken);
            if (!(bool)(await claim.ExecuteScalarAsync(ct))!) throw new ClaimLostException(owner.CardId);
        }

        // 3. Count each resource under its key; the first blocker in name order wins.
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in wanted.OrderBy(n => n, StringComparer.Ordinal))
        {
            var (scope, capacity) = rows[name];
            var key = ResourceKeys.For(name, scope, owner.Host);
            keys[name] = key;

            await using var ext = new NpgsqlCommand(
                "SELECT reason, detail FROM resource_external WHERE resource_key = $1 AND until_utc > clock_timestamp()", conn, tx);
            ext.Parameters.AddWithValue(key);
            await using (var er = await ext.ExecuteReaderAsync(ct))
            {
                if (await er.ReadAsync(ct))
                {
                    var reason = er.GetString(0);
                    var detail = er.IsDBNull(1) ? null : er.GetString(1);
                    await er.CloseAsync();
                    var heldNow = await CountAsync(conn, tx, key, ct);
                    await tx.RollbackAsync(ct);
                    return AcquireResult.Full(new ResourceBlock(name, heldNow, capacity, true, reason, detail));
                }
            }

            var held = await CountAsync(conn, tx, key, ct);
            if (held >= capacity)
            {
                await tx.RollbackAsync(ct);
                return AcquireResult.Full(new ResourceBlock(name, held, capacity, false, null, null));
            }
        }

        // 4. All free: one lease per resource.
        var holder = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)); // this acquisition's credential
        var leases = new List<LeaseHandle>(wanted.Count);
        foreach (var name in wanted)
        {
            var id = Guid.NewGuid();
            await using var ins = new NpgsqlCommand(
                """
                INSERT INTO resource_lease (lease_id, resource_key, resource_name, project_id, card_id, claim_token, holder, worker_id, host, expires_at_utc)
                VALUES ($1, $2, $3, $4, $5, $6, $10, $7, $8, clock_timestamp() + $9)
                """, conn, tx);
            ins.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = id });
            ins.Parameters.AddWithValue(keys[name]);
            ins.Parameters.AddWithValue(name);
            ins.Parameters.AddWithValue(owner.ProjectId);
            ins.Parameters.AddWithValue(owner.CardId);
            ins.Parameters.AddWithValue(owner.ClaimToken);
            ins.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = owner.WorkerId is { } w ? w : DBNull.Value });
            ins.Parameters.AddWithValue(owner.Host);
            ins.Parameters.AddWithValue(ttl);
            ins.Parameters.AddWithValue(holder);
            await ins.ExecuteNonQueryAsync(ct);
            leases.Add(new LeaseHandle(id, holder));
        }
        await tx.CommitAsync(ct);
        return AcquireResult.Taken(leases);
    }

    private static async Task<int> CountAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string key, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT count(*) FROM resource_lease WHERE resource_key = $1 AND expires_at_utc > clock_timestamp()", conn, tx);
        cmd.Parameters.AddWithValue(key);
        return (int)(long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    public async Task<IReadOnlyList<Guid>> RenewAsync(IReadOnlyList<LeaseHandle> leases, TimeSpan ttl, CancellationToken ct)
    {
        if (leases.Count == 0) return [];
        // The holder must match, the lease must still be live, and the card must still hold the claim the lease was taken under
        // (a plain read of board_card: no row lock, so renewing never waits behind a decision and never takes the card's lock).
        await using var cmd = db.CreateCommand(
            """
            UPDATE resource_lease l SET expires_at_utc = clock_timestamp() + $3
            FROM unnest($1::uuid[], $2::text[]) AS h(lease_id, holder)
            WHERE l.lease_id = h.lease_id AND l.holder = h.holder AND l.expires_at_utc > clock_timestamp()
              AND EXISTS (SELECT 1 FROM board_card c WHERE c.card_id = l.card_id AND c.claim_token = l.claim_token
                          AND c.claim_expires_utc > clock_timestamp())
            RETURNING l.lease_id
            """);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = leases.Select(l => l.Id).ToArray() });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = leases.Select(l => l.Holder).ToArray() });
        cmd.Parameters.AddWithValue(ttl);
        var renewed = new List<Guid>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) renewed.Add(r.GetGuid(0));
        return renewed;
    }

    public async Task ReleaseAsync(IReadOnlyList<LeaseHandle> leases, CancellationToken ct)
    {
        if (leases.Count == 0) return;
        // Needs only the holder: freeing a slot must still work after the card's claim has run out.
        await using var cmd = db.CreateCommand(
            """
            DELETE FROM resource_lease l USING unnest($1::uuid[], $2::text[]) AS h(lease_id, holder)
            WHERE l.lease_id = h.lease_id AND l.holder = h.holder
            """);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = leases.Select(l => l.Id).ToArray() });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = leases.Select(l => l.Holder).ToArray() });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<ResourceUsage>> PeekAsync(IReadOnlyList<string> names, string host, CancellationToken ct)
    {
        if (names.Count == 0) return [];
        await using var cmd = db.CreateCommand(
            """
            SELECT r.name, r.kind, r.scope, r.capacity,
                   (SELECT count(*) FROM resource_lease l
                     WHERE l.resource_key = CASE WHEN r.scope = 'host' THEN 'h|' || octet_length(r.name) || '|' || r.name || '|' || $2 ELSE 'g|' || r.name END
                       AND l.expires_at_utc > clock_timestamp()) AS held,
                   e.reason, e.detail
            FROM resource r
            LEFT JOIN resource_external e
              ON e.resource_key = CASE WHEN r.scope = 'host' THEN 'h|' || octet_length(r.name) || '|' || r.name || '|' || $2 ELSE 'g|' || r.name END
             AND e.until_utc > clock_timestamp()
            WHERE r.name = ANY($1)
            ORDER BY r.name
            """);
        cmd.Parameters.AddWithValue(names.Distinct(StringComparer.Ordinal).ToArray());
        cmd.Parameters.AddWithValue(host);
        var list = new List<ResourceUsage>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new ResourceUsage(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3), (int)r.GetInt64(4),
                !r.IsDBNull(5), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6)));
        return list;
    }

    public async Task<int> CleanupAsync(CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            WITH l AS (DELETE FROM resource_lease WHERE expires_at_utc < now() - interval '1 hour' RETURNING 1),
                 e AS (DELETE FROM resource_external WHERE until_utc < now() - interval '1 hour' RETURNING 1)
            SELECT (SELECT count(*) FROM l) + (SELECT count(*) FROM e)
            """);
        return (int)(long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    public async Task SetExternalAsync(string resourceKey, TimeSpan duration, string reason, string? detail, string updatedBy, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            INSERT INTO resource_external (resource_key, until_utc, reason, detail, updated_by, updated_at_utc)
            VALUES ($1, clock_timestamp() + $2, $3, $4, $5, now())
            ON CONFLICT (resource_key) DO UPDATE
               SET until_utc = EXCLUDED.until_utc, reason = EXCLUDED.reason, detail = EXCLUDED.detail,
                   updated_by = EXCLUDED.updated_by, updated_at_utc = now()
            """);
        cmd.Parameters.AddWithValue(resourceKey);
        cmd.Parameters.AddWithValue(duration);
        cmd.Parameters.AddWithValue(reason);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)detail ?? DBNull.Value });
        cmd.Parameters.AddWithValue(updatedBy);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task ClearExternalAsync(string resourceKey, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("DELETE FROM resource_external WHERE resource_key = $1");
        cmd.Parameters.AddWithValue(resourceKey);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
