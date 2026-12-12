using Npgsql;
using NpgsqlTypes;

namespace TaskBoard.Board.Quota;

/// <summary>The row <see cref="QuotaMarkRule"/> starts from; null when the account has none.</summary>
public sealed record QuotaRow(
    string State, DateTime? OutSinceUtc, DateTime? ResetsAtUtc, DateTime? NextProbeUtc, int ProbeCount,
    DateTime UpdatedAtUtc, string? LimitType, DateTime? TryNowPrevProbeUtc = null);

/// <summary>What a mark writes.</summary>
public sealed record QuotaMark(
    DateTime OutSinceUtc, DateTime? ResetsAtUtc, string? LimitType, DateTime NextProbeUtc, int ProbeCount);

/// <summary>
/// How a rate-limit signal changes an account (P4-3), pure so it can be tested on any clock. All times come from the
/// database. <c>next_probe_utc</c> is never in the past: a known reset gives reset + 60 s; an unknown one gives 30 min,
/// doubling per failed probe to 4 h; a failed probe takes the later of the two. A mark while the account is already out
/// (and not probe-open) moves nothing unless it brings a later reset.
/// </summary>
public static class QuotaMarkRule
{
    public static readonly TimeSpan ProbeDelayAfterReset = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan BackoffBase = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan BackoffCap = TimeSpan.FromHours(4);
    public static readonly TimeSpan CountKeptAfterClear = TimeSpan.FromMinutes(10);

    public static TimeSpan Backoff(int count)
    {
        var d = TimeSpan.FromTicks(BackoffBase.Ticks * (1L << Math.Min(Math.Max(count, 0), 3)));
        return d > BackoffCap ? BackoffCap : d;
    }

    public static QuotaMark Compute(QuotaRow? existing, DateTime now, DateTime? signalReset, string? signalType)
    {
        var reset = signalReset is { } r && r > now ? r : (DateTime?)null;

        if (existing is null || existing.State != "out")
        {
            // A limit that comes straight back after a clear keeps its backoff.
            var count = existing is { State: "ok" } e && e.UpdatedAtUtc > now - CountKeptAfterClear ? e.ProbeCount : 0;
            var next = reset is { } rr ? rr + ProbeDelayAfterReset : now + Backoff(count);
            return new QuotaMark(now, reset, signalType, next, count);
        }

        var type = signalType ?? existing.LimitType;
        var exReset = existing.ResetsAtUtc is { } x && x > now ? x : (DateTime?)null;
        var probeOpen = existing.NextProbeUtc is { } np && np <= now;

        if (probeOpen && existing.TryNowPrevProbeUtc is { } prev && prev > now)
        {
            // A failed "Try now" probe: the owner asked for an extra try, so the schedule they had comes back unchanged (and the
            // count stays). A later reset in the signal still wins.
            if (reset is { } later && (exReset is null || later > exReset) && later + ProbeDelayAfterReset > prev)
                return new QuotaMark(existing.OutSinceUtc ?? now, later, type, later + ProbeDelayAfterReset, existing.ProbeCount);
            return new QuotaMark(existing.OutSinceUtc ?? now, existing.ResetsAtUtc is { } rs && rs > now ? rs : reset, type, prev, existing.ProbeCount);
        }

        if (probeOpen)
        {
            // A failed probe: never earlier than the backoff, never before a known reset.
            var count = existing.ProbeCount + 1;
            var resetAt = reset ?? exReset;
            var backoff = now + Backoff(count);
            var next = resetAt is { } ra && ra + ProbeDelayAfterReset > backoff ? ra + ProbeDelayAfterReset : backoff;
            return new QuotaMark(existing.OutSinceUtc ?? now, resetAt, type, next, count);
        }

        if (reset is { } nr && (exReset is null || nr > exReset))
            return new QuotaMark(existing.OutSinceUtc ?? now, nr, type, nr + ProbeDelayAfterReset, existing.ProbeCount);

        return new QuotaMark(existing.OutSinceUtc ?? now, existing.ResetsAtUtc, type,
            existing.NextProbeUtc ?? now + Backoff(existing.ProbeCount), existing.ProbeCount);
    }
}

/// <summary>
/// The quota state (V44 <c>harness_quota</c>): one row per (provider family, account). Not project-scoped. It never reads or
/// writes a claim column and is never consulted by claim fencing: quota only decides which cards a worker picks and what the
/// board shows.
/// </summary>
public class PgHarnessQuota(NpgsqlDataSource db)
{
    /// <summary>The out accounts for <paramref name="accounts"/>, judged by the database clock.</summary>
    public virtual async Task<QuotaSnapshot> LoadAsync(IEnumerable<string> families, QuotaAccounts accounts, CancellationToken ct)
    {
        var wanted = families.Distinct(StringComparer.Ordinal).ToDictionary(f => f, accounts.For, StringComparer.Ordinal);
        if (wanted.Count == 0) return QuotaSnapshot.Empty;

        await using var cmd = db.CreateCommand(
            """
            SELECT provider, account_key, out_since_utc, resets_at_utc, limit_type, next_probe_utc,
                   (next_probe_utc IS NOT NULL AND next_probe_utc <= now()) AS probe_open,
                   (probe_until_utc IS NOT NULL AND probe_until_utc > now()) AS slot_taken,
                   extract(epoch FROM (next_probe_utc - now()))::float8 AS next_in
            FROM harness_quota WHERE state = 'out'
            """);
        var result = new Dictionary<string, QuotaFamilyState>(StringComparer.Ordinal);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var family = r.GetString(0);
            var account = r.GetString(1);
            if (!wanted.TryGetValue(family, out var label) || label != account) continue;
            var probeOpen = r.GetBoolean(6);
            var taken = r.GetBoolean(7);
            var status = !probeOpen ? QuotaStatus.Out : taken ? QuotaStatus.ProbeTaken : QuotaStatus.ProbeFree;
            result[family] = new QuotaFamilyState(family, account, status,
                Utc(r, 2), Utc(r, 3), r.IsDBNull(4) ? null : r.GetString(4), Utc(r, 5),
                r.IsDBNull(8) ? null : r.GetDouble(8));
        }
        return result.Count == 0 ? QuotaSnapshot.Empty : new QuotaSnapshot(result);
    }

    /// <summary>Records that the account is out. Idempotent per episode; see <see cref="QuotaMarkRule"/>.</summary>
    public virtual async Task MarkOutAsync(string family, string account, DateTime? resetsAtUtc, string? limitType,
        string? message, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var lk = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 44))", conn, tx))
        {
            lk.Parameters.AddWithValue(family + "|" + account);
            await lk.ExecuteNonQueryAsync(ct);
        }

        QuotaRow? existing = null;
        DateTime now;
        await using (var get = new NpgsqlCommand(
            """
            SELECT now(), q.state, q.out_since_utc, q.resets_at_utc, q.next_probe_utc, q.probe_count, q.updated_at_utc, q.limit_type,
                   q.try_now_prev_probe_utc
            FROM (SELECT 1) one
            LEFT JOIN harness_quota q ON q.provider = $1 AND q.account_key = $2
            """, conn, tx))
        {
            get.Parameters.AddWithValue(family);
            get.Parameters.AddWithValue(account);
            await using var r = await get.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            now = DateTime.SpecifyKind(r.GetDateTime(0), DateTimeKind.Utc);
            if (!r.IsDBNull(1))
                existing = new QuotaRow(r.GetString(1), Utc(r, 2), Utc(r, 3), Utc(r, 4), r.GetInt32(5), Utc(r, 6)!.Value,
                    r.IsDBNull(7) ? null : r.GetString(7), Utc(r, 8));
        }

        var mark = QuotaMarkRule.Compute(existing, now, resetsAtUtc, limitType);
        await using (var up = new NpgsqlCommand(
            """
            INSERT INTO harness_quota AS q (provider, account_key, state, out_since_utc, resets_at_utc, limit_type,
                   next_probe_utc, probe_until_utc, probe_count, last_message, updated_at_utc)
            VALUES ($1, $2, 'out', $3, $4, $5, $6, NULL, $7, $8, now())
            ON CONFLICT (provider, account_key) DO UPDATE SET
                state = 'out', out_since_utc = EXCLUDED.out_since_utc, resets_at_utc = EXCLUDED.resets_at_utc,
                limit_type = EXCLUDED.limit_type, next_probe_utc = EXCLUDED.next_probe_utc, probe_until_utc = NULL,
                try_now_prev_probe_utc = NULL, probe_count = EXCLUDED.probe_count, last_message = EXCLUDED.last_message, updated_at_utc = now()
            """, conn, tx))
        {
            up.Parameters.AddWithValue(family);
            up.Parameters.AddWithValue(account);
            up.Parameters.Add(new NpgsqlParameter { Value = mark.OutSinceUtc, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            up.Parameters.Add(new NpgsqlParameter { Value = (object?)mark.ResetsAtUtc ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            up.Parameters.Add(new NpgsqlParameter { Value = (object?)mark.LimitType ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
            up.Parameters.Add(new NpgsqlParameter { Value = mark.NextProbeUtc, NpgsqlDbType = NpgsqlDbType.TimestampTz });
            up.Parameters.AddWithValue(mark.ProbeCount);
            up.Parameters.Add(new NpgsqlParameter
            {
                Value = (object?)(message is null ? null : message.Length <= 300 ? message : message[..300]) ?? DBNull.Value,
                NpgsqlDbType = NpgsqlDbType.Text,
            });
            await up.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// Clears the account after a run came back. With an episode: only that episode. Without one: only when the account is
    /// probe-open, so a late result from a call that began before the account went out cannot clear it early.
    /// </summary>
    public virtual async Task<bool> ClearAsync(string family, string account, DateTime? episodeUtc, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            UPDATE harness_quota SET state = 'ok', out_since_utc = NULL, resets_at_utc = NULL, limit_type = NULL,
                   next_probe_utc = NULL, probe_until_utc = NULL, try_now_prev_probe_utc = NULL, updated_at_utc = now()
            WHERE provider = $1 AND account_key = $2 AND state = 'out'
              AND (($3::timestamptz IS NOT NULL AND out_since_utc = $3::timestamptz)
                   OR ($3::timestamptz IS NULL AND next_probe_utc IS NOT NULL AND next_probe_utc <= now()))
            """);
        cmd.Parameters.AddWithValue(family);
        cmd.Parameters.AddWithValue(account);
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)episodeUtc ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>
    /// Takes the probe slot when the account is probe-open and nobody holds it; returns the episode (<c>out_since_utc</c>), or
    /// null when there is nothing to take. The lease is short at selection; the run extends it.
    /// </summary>
    public virtual async Task<DateTime?> TryTakeProbeAsync(string family, string account, TimeSpan lease, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            UPDATE harness_quota SET probe_until_utc = now() + $3
            WHERE provider = $1 AND account_key = $2 AND state = 'out'
              AND next_probe_utc IS NOT NULL AND next_probe_utc <= now()
              AND (probe_until_utc IS NULL OR probe_until_utc < now())
            RETURNING out_since_utc
            """);
        cmd.Parameters.AddWithValue(family);
        cmd.Parameters.AddWithValue(account);
        cmd.Parameters.AddWithValue(lease);
        var o = await cmd.ExecuteScalarAsync(ct);
        return o is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null;
    }

    public virtual async Task ExtendProbeAsync(string family, string account, DateTime episodeUtc, TimeSpan lease, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            // Only a slot this run still holds: an expired lease (another run may have taken it since) is never revived.
            "UPDATE harness_quota SET probe_until_utc = now() + $3 WHERE provider = $1 AND account_key = $2 AND state = 'out' AND out_since_utc = $4 AND probe_until_utc IS NOT NULL AND probe_until_utc > now()");
        cmd.Parameters.AddWithValue(family);
        cmd.Parameters.AddWithValue(account);
        cmd.Parameters.AddWithValue(lease);
        cmd.Parameters.Add(new NpgsqlParameter { Value = episodeUtc, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public virtual async Task ReleaseProbeAsync(string family, string account, DateTime episodeUtc, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            "UPDATE harness_quota SET probe_until_utc = NULL WHERE provider = $1 AND account_key = $2 AND state = 'out' AND out_since_utc = $3 AND probe_until_utc IS NOT NULL");
        cmd.Parameters.AddWithValue(family);
        cmd.Parameters.AddWithValue(account);
        cmd.Parameters.Add(new NpgsqlParameter { Value = episodeUtc, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// "Try now": lets one probe go at once. It does not raise the probe count and is account-wide (one login serves every
    /// project; the board has one owner, D19). False when the account is not out or is already probe-open.
    /// </summary>
    public virtual async Task<bool> TryNowAsync(string family, string account, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            // The earlier schedule is kept: a failed Try-now probe puts it back (QuotaMarkRule), so an extra try costs nothing.
            "UPDATE harness_quota SET try_now_prev_probe_utc = next_probe_utc, next_probe_utc = now() WHERE provider = $1 AND account_key = $2 AND state = 'out' AND (next_probe_utc IS NULL OR next_probe_utc > now())");
        cmd.Parameters.AddWithValue(family);
        cmd.Parameters.AddWithValue(account);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    private static DateTime? Utc(NpgsqlDataReader r, int i) =>
        r.IsDBNull(i) ? null : DateTime.SpecifyKind(r.GetDateTime(i), DateTimeKind.Utc);
}
