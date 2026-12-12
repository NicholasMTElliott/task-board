using Npgsql;
using NpgsqlTypes;

namespace TaskBoard.Board.Quota;

/// <summary>
/// Owner decisions about cards waiting on quota (V44 <c>card_quota_decision</c>). The worker reads them to decide whether a
/// card runs on its fallback this pickup and consumes a substitute decision under its claim; the API writes them. Writing a
/// decision never touches a claim.
/// </summary>
public class PgQuotaDecisions(NpgsqlDataSource db)
{
    /// <summary>The latest unconsumed decision per card of the project. A later "wait" replaces an earlier "substitute".</summary>
    public virtual async Task<IReadOnlyDictionary<string, QuotaDecisionView>> LoadLatestAsync(
        string project, IReadOnlyCollection<string>? cardIds, CancellationToken ct)
    {
        var result = new Dictionary<string, QuotaDecisionView>(StringComparer.Ordinal);
        await using var cmd = db.CreateCommand(
            """
            SELECT DISTINCT ON (card_id) card_id, decision_id, choice, episode_utc, state_name, column_entered_utc, provider
            FROM card_quota_decision
            WHERE project_id = $1 AND consumed_at_utc IS NULL AND ($2::bigint[] IS NULL OR card_id = ANY($2::bigint[]))
            ORDER BY card_id, decision_id DESC
            """);
        cmd.Parameters.AddWithValue(project);
        var ids = cardIds?.Select(long.Parse).ToArray();
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)ids ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint });
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            result[r.GetInt64(0).ToString()] = new QuotaDecisionView(
                r.GetInt64(1), r.GetString(2), U(r.GetDateTime(3)), r.GetString(4), U(r.GetDateTime(5)), r.GetString(6));
        }
        return result;
    }

    /// <summary>
    /// Marks a decision used, only while the caller still holds the card's claim: the statement joins the claim token and
    /// the lease, so a worker that lost the card consumes nothing. False = nothing consumed.
    /// </summary>
    public virtual async Task<bool> ConsumeAsync(long decisionId, long cardId, string claimToken, string runId, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            UPDATE card_quota_decision d SET consumed_at_utc = now(), consumed_run_id = $4
            WHERE d.decision_id = $1 AND d.card_id = $2 AND d.consumed_at_utc IS NULL
              AND EXISTS (SELECT 1 FROM board_card c WHERE c.card_id = $2 AND c.claim_token = $3 AND c.claim_expires_utc > now())
            """);
        cmd.Parameters.AddWithValue(decisionId);
        cmd.Parameters.AddWithValue(cardId);
        cmd.Parameters.AddWithValue(claimToken);
        cmd.Parameters.AddWithValue(runId);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public virtual async Task<long> AddAsync(string project, long cardId, string stateName, DateTime columnEnteredUtc,
        string family, DateTime episodeUtc, string choice, string by, NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO card_quota_decision (project_id, card_id, state_name, column_entered_utc, provider, episode_utc, choice, decided_by)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8) RETURNING decision_id
            """, conn, tx);
        cmd.Parameters.AddWithValue(project);
        cmd.Parameters.AddWithValue(cardId);
        cmd.Parameters.AddWithValue(stateName);
        cmd.Parameters.Add(new NpgsqlParameter { Value = columnEnteredUtc, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        cmd.Parameters.AddWithValue(family);
        cmd.Parameters.Add(new NpgsqlParameter { Value = episodeUtc, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        cmd.Parameters.AddWithValue(choice);
        cmd.Parameters.AddWithValue(by);
        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static DateTime U(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);
}
