using Npgsql;

namespace TaskBoard.Board;

/// <summary>
/// What an owner decision does to the card, applied in the same transaction as the decision so a
/// double click, a second tab, or a dropped connection can never leave half of it done.
/// </summary>
/// <param name="MoveTo">Column to move the card to.</param>
/// <param name="Comment">A person's comment written with the decision.</param>
/// <param name="CommentAuthor">Author of <paramref name="Comment"/>.</param>
/// <param name="ExpectColumn">The column the owner saw. If the card is elsewhere now, the decision is refused with <see cref="CardMovedException"/>.</param>
/// <param name="RefuseOpenQuestions">Refuse with <see cref="OpenQuestionsException"/> while the agent has open questions (they have their own form).</param>
/// <param name="Project">When set, the card must belong to this project (else <see cref="KeyNotFoundException"/>).</param>
public sealed record CardEffect(string? MoveTo = null, string? Comment = null, string? CommentAuthor = null,
    string? ExpectColumn = null, bool RefuseOpenQuestions = false, string? Project = null)
{
    /// <summary>
    /// One transaction, in this order: lock the row; refuse if the card moved; refuse on open questions;
    /// refuse if a worker is running it; write the comment; move. Any refusal throws and the caller's
    /// transaction rolls back, so nothing is written.
    /// </summary>
    internal async Task ApplyAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long cardId, CancellationToken ct)
    {
        if (MoveTo is not null || ExpectColumn is not null)
        {
            // Lock the row first and judge "moved" and "working" on the locked row, so a claim, a release or a
            // move cannot slip between the check and the change.
            await using (var probe = new NpgsqlCommand(
                $"SELECT column_name, {CardWorkingRule.Working} FROM board_card WHERE card_id = $1 AND ($2::text IS NULL OR project_id = $2) FOR UPDATE", conn, tx))
            {
                probe.Parameters.AddWithValue(cardId);
                probe.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, (object?)Project ?? DBNull.Value);
                await using var r = await probe.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) throw new KeyNotFoundException($"Card #{cardId} not found.");
                var column = r.GetString(0);
                var working = r.GetBoolean(1);
                await r.CloseAsync();
                if (ExpectColumn is not null && !string.Equals(column, ExpectColumn, StringComparison.Ordinal))
                    throw new CardMovedException(cardId, ExpectColumn, column);
                if (RefuseOpenQuestions && await HasOpenQuestionsAsync(conn, tx, cardId, ct))
                    throw new OpenQuestionsException(cardId);
                if (working && MoveTo is not null) throw new CardWorkingException(cardId);
            }
        }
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
            // The lock stays (claim_token), the working flag goes (claimed_column = NULL), so a stale holder never shows as working.
            await using var cmd = new NpgsqlCommand(
                "UPDATE board_card SET column_name = $2, claimed_column = NULL, updated_at_utc = NOW() WHERE card_id = $1", conn, tx);
            cmd.Parameters.AddWithValue(cardId);
            cmd.Parameters.AddWithValue(MoveTo);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task<bool> HasOpenQuestionsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long cardId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM card_question WHERE card_id = $1 AND status = 'open')", conn, tx);
        cmd.Parameters.AddWithValue(cardId);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }
}
