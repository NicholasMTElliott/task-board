using Npgsql;

namespace TaskBoard.Board.Claims;

/// <summary>
/// Locks a card row for a write that spans several tables, in the order every owner decision uses (card first).
/// Under a <see cref="ClaimFence"/> for the card the worker must still hold a live claim, judged on the locked row:
/// same token, lease not over, and the working flag still set on the card's current column (an owner move clears it).
/// </summary>
internal static class CardLock
{
    public static async Task LockAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long cardId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT claim_token, claimed_column IS NOT NULL AND claimed_column = column_name,
                   claim_expires_utc IS NOT NULL AND claim_expires_utc > clock_timestamp()
            FROM board_card WHERE card_id = $1 FOR UPDATE
            """, conn, tx);
        cmd.Parameters.AddWithValue(cardId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new KeyNotFoundException($"Card #{cardId} not found.");
        if (ClaimFence.For(cardId) is { } fence
            && (r.IsDBNull(0) || r.GetString(0) != fence.Token || !r.GetBoolean(1) || !r.GetBoolean(2)))
            throw new ClaimLostException(cardId);
    }
}
