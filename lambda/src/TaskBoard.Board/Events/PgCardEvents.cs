using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using TaskBoard.Board.Claims;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Board.Events;

/// <summary><see cref="ICardEvents"/> over <c>card_event</c> (V34), scoped to <c>DbBoard:Project</c>. Author = <c>DbBoard:AgentUser</c>.</summary>
public sealed class PgCardEvents(NpgsqlDataSource dataSource, IOptions<DbBoardOptions> options) : ICardEvents
{
    private readonly DbBoardOptions _options = options.Value;

    public async Task AddAsync(CardEvent e, CancellationToken ct)
    {
        var id = ParseId(e.CardId);
        await using var cmd = dataSource.CreateCommand(
            """
            INSERT INTO card_event (card_id, kind, state_name, step_name, run_id, outcome, attempt, author, body, data, replace_key, untrusted, created_at_utc)
            SELECT card_id, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $14, clock_timestamp()
            FROM board_card WHERE card_id = $1 AND project_id = $2 AND ($13::text IS NULL OR claim_token = $13)
            ON CONFLICT (card_id, replace_key) WHERE replace_key IS NOT NULL DO UPDATE SET
                kind = EXCLUDED.kind, state_name = EXCLUDED.state_name, step_name = EXCLUDED.step_name,
                run_id = EXCLUDED.run_id, outcome = EXCLUDED.outcome, attempt = EXCLUDED.attempt,
                author = EXCLUDED.author, body = EXCLUDED.body, data = EXCLUDED.data,
                untrusted = card_event.untrusted OR EXCLUDED.untrusted,
                created_at_utc = clock_timestamp()
            -- a final event is never replaced by a non-final one (stale progress must not undo completion)
            WHERE card_event.data ->> 'final' IS DISTINCT FROM 'true' OR EXCLUDED.data ->> 'final' = 'true'
            """);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(_options.Project);
        cmd.Parameters.AddWithValue(e.Kind);
        cmd.Parameters.AddWithValue((object?)e.State ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)e.Step ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)e.RunId ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)e.Outcome ?? DBNull.Value);
        cmd.Parameters.Add(new NpgsqlParameter { Value = e.Attempt is int a ? a : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Integer });
        cmd.Parameters.AddWithValue(_options.AgentUser);
        cmd.Parameters.AddWithValue(e.Body);
        cmd.Parameters.Add(new NpgsqlParameter
        {
            Value = JsonSerializer.Serialize(e.Data ?? new Dictionary<string, string>()),
            NpgsqlDbType = NpgsqlDbType.Jsonb,
        });
        cmd.Parameters.AddWithValue((object?)e.ReplaceKey ?? DBNull.Value);
        // A run holding a claim on this card writes only while the claim is still its own (same statement).
        var fence = ClaimFence.For(id);
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)fence?.Token ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        // A tool event lists URLs and queries an agent chose from outside content: always untrusted, whoever writes it.
        cmd.Parameters.Add(new NpgsqlParameter { Value = e.Untrusted || e.Kind == CardEventKind.Tool, NpgsqlDbType = NpgsqlDbType.Boolean });
        if (await cmd.ExecuteNonQueryAsync(ct) == 0)
        {
            // 0 rows: the card is not in this project, the claim is no longer ours, or a final event kept its slot (not an error).
            await using var chk = dataSource.CreateCommand(
                "SELECT ($3::text IS NULL OR claim_token = $3) FROM board_card WHERE card_id = $1 AND project_id = $2");
            chk.Parameters.AddWithValue(id);
            chk.Parameters.AddWithValue(_options.Project);
            chk.Parameters.Add(new NpgsqlParameter { Value = (object?)fence?.Token ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
            switch (await chk.ExecuteScalarAsync(ct))
            {
                case null: throw new KeyNotFoundException($"Card #{e.CardId} not found in project '{_options.Project}'.");
                case false: throw new ClaimLostException(id);
            }
        }
    }

    public async Task<IReadOnlyList<CardEventRecord>> ListAsync(string cardId, CancellationToken ct)
    {
        var id = ParseId(cardId);
        await using var cmd = dataSource.CreateCommand(
            """
            SELECT e.event_id, e.kind, e.state_name, e.step_name, e.run_id, e.outcome, e.attempt, e.author,
                   e.body, e.data::text, e.created_at_utc, e.replace_key, e.untrusted
            FROM card_event e JOIN board_card c ON c.card_id = e.card_id
            WHERE e.card_id = $1 AND c.project_id = $2
            ORDER BY e.created_at_utc, e.event_id
            """);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(_options.Project);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var list = new List<CardEventRecord>();
        while (await reader.ReadAsync(ct))
        {
            var data = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(9)) ?? [];
            list.Add(new CardEventRecord(
                reader.GetInt64(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetInt32(6),
                reader.GetString(7), reader.GetString(8), data,
                new DateTimeOffset(reader.GetDateTime(10), TimeSpan.Zero),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.GetBoolean(12)));
        }
        if (list.Count == 0)
        {
            // Distinguish "no events" from "card not in this project".
            await using var chk = dataSource.CreateCommand("SELECT 1 FROM board_card WHERE card_id = $1 AND project_id = $2");
            chk.Parameters.AddWithValue(id);
            chk.Parameters.AddWithValue(_options.Project);
            if (await chk.ExecuteScalarAsync(ct) is null)
                throw new KeyNotFoundException($"Card #{cardId} not found in project '{_options.Project}'.");
        }
        return list;
    }

    private static long ParseId(string cardId) =>
        long.TryParse(cardId.TrimStart('#'), out var id)
            ? id
            : throw new KeyNotFoundException($"Card id '{cardId}' is not a number.");
}
