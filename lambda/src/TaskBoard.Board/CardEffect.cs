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
/// <param name="ExpectColumnEnteredAt">
/// When the card entered <paramref name="ExpectColumn"/> as the owner saw it (<c>board_card.column_entered_utc</c>). A card
/// that left and came back has a newer value, so a decision made on the old proof is refused. Null = column-only check.
/// </param>
public sealed record CardEffect(string? MoveTo = null, string? Comment = null, string? CommentAuthor = null,
    string? ExpectColumn = null, bool RefuseOpenQuestions = false, string? Project = null,
    DateTimeOffset? ExpectColumnEnteredAt = null)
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
                $"SELECT column_name, {CardWorkingRule.Working}, column_entered_utc FROM board_card WHERE card_id = $1 AND ($2::text IS NULL OR project_id = $2) FOR UPDATE", conn, tx))
            {
                probe.Parameters.AddWithValue(cardId);
                probe.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, (object?)Project ?? DBNull.Value);
                await using var r = await probe.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) throw new KeyNotFoundException($"Card #{cardId} not found.");
                var column = r.GetString(0);
                var working = r.GetBoolean(1);
                var entered = r.GetFieldValue<DateTimeOffset>(2);
                await r.CloseAsync();
                if (ExpectColumn is not null && !string.Equals(column, ExpectColumn, StringComparison.Ordinal))
                    throw new CardMovedException(cardId, ExpectColumn, column);
                // Same column, but entered again since the owner looked: the proof on screen is not the proof now.
                if (ExpectColumn is not null && ExpectColumnEnteredAt is { } seen && seen != entered)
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
