using Npgsql;

namespace TaskBoard.Board;

/// <summary>
/// What an owner decision does to the card, applied in the same transaction as the decision so a
/// double click, a second tab, or a dropped connection can never leave half of it done.
/// </summary>
public sealed record CardEffect(string? MoveTo = null, string? Comment = null, string? CommentAuthor = null, string CommentKind = "human")
{
    internal async Task ApplyAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long cardId, CancellationToken ct)
    {
        if (Comment is not null)
        {
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO board_comment (card_id, author, body, author_kind) VALUES ($1, $2, $3, $4)", conn, tx);
            cmd.Parameters.AddWithValue(cardId);
            cmd.Parameters.AddWithValue(CommentAuthor ?? "unknown");
            cmd.Parameters.AddWithValue(Comment);
            cmd.Parameters.AddWithValue(CommentKind);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        if (MoveTo is not null)
        {
            await using var cmd = new NpgsqlCommand(
                "UPDATE board_card SET column_name = $2, updated_at_utc = NOW() WHERE card_id = $1", conn, tx);
            cmd.Parameters.AddWithValue(cardId);
            cmd.Parameters.AddWithValue(MoveTo);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }
}
