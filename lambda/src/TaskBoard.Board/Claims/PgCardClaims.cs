using Npgsql;

namespace TaskBoard.Board.Claims;

/// <summary>
/// Lease-based worker claims on DB-board cards (V31). Claiming moves the card into its in-progress
/// column and records a token in one conditional UPDATE, so exactly one worker wins. The holder renews
/// the lease while working (<see cref="Hold"/>); cards left in an in-progress column with an expired
/// or missing lease are moved back by <see cref="RecoverAbandonedAsync"/>.
/// </summary>
public sealed class PgCardClaims(NpgsqlDataSource db)
{
    public static readonly TimeSpan DefaultLease = TimeSpan.FromMinutes(10);

    /// <summary>Moves the card <paramref name="from"/> → <paramref name="to"/> and claims it. False if it moved or someone holds a live claim.</summary>
    public async Task<bool> TryClaimAsync(long cardId, string from, string to, string token, TimeSpan lease, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            UPDATE board_card
            SET column_name = $3, claim_token = $4, claim_expires_utc = NOW() + $5, updated_at_utc = NOW()
            WHERE card_id = $1 AND column_name = $2
              AND (claim_token IS NULL OR claim_expires_utc IS NULL OR claim_expires_utc < NOW())
            """);
        cmd.Parameters.AddWithValue(cardId);
        cmd.Parameters.AddWithValue(from);
        cmd.Parameters.AddWithValue(to);
        cmd.Parameters.AddWithValue(token);
        cmd.Parameters.AddWithValue(lease);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>
    /// Claims the card where it is (it must still be in <paramref name="column"/>), for runners that move
    /// the card themselves. False if it moved or someone holds a live claim.
    /// </summary>
    public async Task<bool> TryClaimInPlaceAsync(long cardId, string column, string token, TimeSpan lease, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            UPDATE board_card SET claim_token = $3, claim_expires_utc = NOW() + $4
            WHERE card_id = $1 AND column_name = $2
              AND (claim_token IS NULL OR claim_expires_utc IS NULL OR claim_expires_utc < NOW())
            """);
        cmd.Parameters.AddWithValue(cardId);
        cmd.Parameters.AddWithValue(column);
        cmd.Parameters.AddWithValue(token);
        cmd.Parameters.AddWithValue(lease);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>Extends the lease. False if the claim is no longer ours.</summary>
    public async Task<bool> RenewAsync(long cardId, string token, TimeSpan lease, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            "UPDATE board_card SET claim_expires_utc = NOW() + $3 WHERE card_id = $1 AND claim_token = $2");
        cmd.Parameters.AddWithValue(cardId);
        cmd.Parameters.AddWithValue(token);
        cmd.Parameters.AddWithValue(lease);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task ReleaseAsync(long cardId, string token, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            "UPDATE board_card SET claim_token = NULL, claim_expires_utc = NULL WHERE card_id = $1 AND claim_token = $2");
        cmd.Parameters.AddWithValue(cardId);
        cmd.Parameters.AddWithValue(token);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Moves cards of <paramref name="projectId"/> sitting in <paramref name="inProgress"/> without a live
    /// claim back to <paramref name="backTo"/>. Returns their ids.
    /// </summary>
    public async Task<IReadOnlyList<long>> RecoverAbandonedAsync(string projectId, string inProgress, string backTo, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            UPDATE board_card
            SET column_name = $3, claim_token = NULL, claim_expires_utc = NULL, updated_at_utc = NOW()
            WHERE project_id = $1 AND column_name = $2
              AND (claim_token IS NULL OR claim_expires_utc IS NULL OR claim_expires_utc < NOW())
            RETURNING card_id
            """);
        cmd.Parameters.AddWithValue(projectId);
        cmd.Parameters.AddWithValue(inProgress);
        cmd.Parameters.AddWithValue(backTo);
        var ids = new List<long>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) ids.Add(r.GetInt64(0));
        return ids;
    }

    /// <summary>Renews the lease in the background until disposed, then releases the claim.</summary>
    public ClaimLease Hold(long cardId, string token, TimeSpan lease, Action<Exception?>? onLost = null) =>
        new(this, cardId, token, lease, onLost);

    public sealed class ClaimLease : IAsyncDisposable
    {
        private readonly PgCardClaims _claims;
        private readonly long _cardId;
        private readonly string _token;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        internal ClaimLease(PgCardClaims claims, long cardId, string token, TimeSpan lease, Action<Exception?>? onLost)
        {
            (_claims, _cardId, _token) = (claims, cardId, token);
            _loop = Task.Run(async () =>
            {
                var every = lease / 3;
                while (!_stop.IsCancellationRequested)
                {
                    try { await Task.Delay(every, _stop.Token); }
                    catch (OperationCanceledException) { return; }
                    try
                    {
                        if (!await claims.RenewAsync(cardId, token, lease, _stop.Token)) { onLost?.Invoke(null); return; }
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception e) { onLost?.Invoke(e); } // transient DB error: keep trying until the lease runs out
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _loop;
            _stop.Dispose();
            try { await _claims.ReleaseAsync(_cardId, _token, CancellationToken.None); }
            catch (Exception) { /* the lease expires on its own */ }
        }
    }
}
