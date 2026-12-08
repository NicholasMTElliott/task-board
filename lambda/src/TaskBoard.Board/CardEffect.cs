using Npgsql;

namespace TaskBoard.Board;

/// <summary>
/// What an owner decision does to the card, applied in the same transaction as the decision so a
/// double click, a second tab, or a dropped connection can never leave half of it done.
/// </summary>
public sealed record CardEffect(string? MoveTo = null, string? Comment = null, string? CommentAuthor = null)
{
    internal async Task ApplyAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long cardId, CancellationToken ct)
    {
        if (Comment is not null)
        {
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO board_comment (card_id, author, body) VALUES ($1, $2, $3)", conn, tx);
            cmd.Parameters.AddWithValue(cardId);
            cmd.Parameters.AddWithValue(CommentAuthor ?? "unknown");
            cmd.Parameters.AddWithValue(Comment);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        if (MoveTo is not null)
        {
            // Lock the row first and judge "working" on the locked row, so a claim or release cannot slip between
            // the check and the move. Refusal throws: the whole decision's transaction rolls back.
            await using (var probe = new NpgsqlCommand($"SELECT {CardWorkingRule.Working} FROM board_card WHERE card_id = $1 FOR UPDATE", conn, tx))
            {
                probe.Parameters.AddWithValue(cardId);
                if (await probe.ExecuteScalarAsync(ct) is true) throw new CardWorkingException(cardId);
            }
            // The lock stays (claim_token), the working flag goes (claimed_column = NULL), so a stale holder never shows as working.
            await using var cmd = new NpgsqlCommand(
                "UPDATE board_card SET column_name = $2, claimed_column = NULL, updated_at_utc = NOW() WHERE card_id = $1", conn, tx);
            cmd.Parameters.AddWithValue(cardId);
            cmd.Parameters.AddWithValue(MoveTo);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }
}
