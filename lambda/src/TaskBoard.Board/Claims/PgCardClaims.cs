using System.Diagnostics;
using Npgsql;

namespace TaskBoard.Board.Claims;

/// <summary>
/// Outcome of <see cref="PgCardClaims.TryClaimAsync"/>. <see cref="TookOverFrom"/> is the previous holder's name when
/// an expired claim was replaced; <see cref="ClaimedAtUtc"/> is the DB time of this claim (UTC).
/// </summary>
public sealed record ClaimResult(bool Won, string? TookOverFrom, DateTime? ClaimedAtUtc = null);

/// <summary>
/// Lease-based worker claims on DB-board cards (V31, V35). A claim does not move the card: the card stays in
/// its stage column and the live claim (token + lease + <c>claimed_column</c>) is the "working" flag, see
/// <see cref="CardWorkingRule"/>. The holder renews the lease while working (<see cref="Hold"/>). A dead
/// worker's lease simply runs out and the next pickup claims the card again; nothing is moved.
/// </summary>
public class PgCardClaims(NpgsqlDataSource db)
{
    public static readonly TimeSpan DefaultLease = TimeSpan.FromMinutes(2);

    /// <summary>How long before the confirmed lease end a holder stops trusting its claim (capped at a quarter of the lease).</summary>
    public static readonly TimeSpan SafetyMargin = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Claims the card where it is (it must still be in <paramref name="column"/>). Won is false if it moved or
    /// someone holds a live claim. <see cref="ClaimResult.TookOverFrom"/> is set when an expired claim was replaced.
    /// </summary>
    public async Task<ClaimResult> TryClaimAsync(long cardId, string column, string token, string claimedBy, TimeSpan lease, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            UPDATE board_card c SET claim_token = $3, claim_expires_utc = now() + $4, claimed_by = $5,
                   claimed_at_utc = now(), claimed_column = $2
            FROM (SELECT card_id, claim_token AS old_token, claimed_by AS old_by FROM board_card WHERE card_id = $1 FOR UPDATE) o
            WHERE c.card_id = o.card_id AND c.column_name = $2
              AND (c.claim_token IS NULL OR c.claim_expires_utc IS NULL OR c.claim_expires_utc < now())
            RETURNING o.old_token, o.old_by, c.claimed_at_utc
            """);
        cmd.Parameters.AddWithValue(cardId);
        cmd.Parameters.AddWithValue(column);
        cmd.Parameters.AddWithValue(token);
        cmd.Parameters.AddWithValue(lease);
        cmd.Parameters.AddWithValue(claimedBy);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return new ClaimResult(false, null);
        var at = DateTime.SpecifyKind(r.GetDateTime(2), DateTimeKind.Utc);
        if (r.IsDBNull(0)) return new ClaimResult(true, null, at);
        return new ClaimResult(true, r.IsDBNull(1) ? "unknown" : r.GetString(1), at);
    }

    /// <summary>Extends the lease. False if the claim is no longer ours, or its lease already ran out (an expired lease is never revived).</summary>
    public virtual async Task<bool> RenewAsync(long cardId, string token, TimeSpan lease, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            "UPDATE board_card SET claim_expires_utc = NOW() + $3 WHERE card_id = $1 AND claim_token = $2 AND claim_expires_utc > NOW()");
        cmd.Parameters.AddWithValue(cardId);
        cmd.Parameters.AddWithValue(token);
        cmd.Parameters.AddWithValue(lease);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task ReleaseAsync(long cardId, string token, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            UPDATE board_card SET claim_token = NULL, claim_expires_utc = NULL,
                   claimed_by = NULL, claimed_at_utc = NULL, claimed_column = NULL
            WHERE card_id = $1 AND claim_token = $2
            """);
        cmd.Parameters.AddWithValue(cardId);
        cmd.Parameters.AddWithValue(token);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Renews the lease in the background until disposed, then releases the claim. <paramref name="onLost"/> gets
    /// <c>null</c> when the claim is gone, or when no renewal was confirmed before the last confirmed lease end
    /// minus <see cref="SafetyMargin"/> (a stuck or failing renewal counts: another worker may take over at expiry).
    /// It gets an exception for a transient renewal failure while the lease is still trusted.
    /// </summary>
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
                var margin = TimeSpan.FromTicks(Math.Min(SafetyMargin.Ticks, lease.Ticks / 4));
                var every = lease / 3;
                var clock = Stopwatch.StartNew();   // monotonic; the DB confirmed the lease at (about) time 0
                var confirmedUntil = lease;         // clock reading at which the last confirmed lease ends
                while (!_stop.IsCancellationRequested)
                {
                    var cutoff = confirmedUntil - margin;
                    var wait = TimeSpan.FromTicks(Math.Min(every.Ticks, Math.Max(0, (cutoff - clock.Elapsed).Ticks)));
                    try { await Task.Delay(wait, _stop.Token); }
                    catch (OperationCanceledException) { return; }
                    var left = cutoff - clock.Elapsed;
                    if (left <= TimeSpan.Zero) { onLost?.Invoke(null); return; }

                    var started = clock.Elapsed;
                    var renew = Task.Run(() => claims.RenewAsync(cardId, token, lease, _stop.Token)); // a synchronous throw becomes a faulted task
                    Task first;
                    try { first = await Task.WhenAny(renew, Task.Delay(left, _stop.Token)); }
                    catch (OperationCanceledException) { Observe(renew); return; }
                    if (first != renew)
                    {
                        Observe(renew);
                        onLost?.Invoke(null); // stuck renewal: the lease may run out under us
                        return;
                    }
                    try
                    {
                        if (!await renew) { onLost?.Invoke(null); return; }
                        confirmedUntil = started + lease;
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception e) { onLost?.Invoke(e); } // transient DB error: keep trying until the cutoff
                }
            });
        }

        private static void Observe(Task t) =>
            _ = t.ContinueWith(x => _ = x.Exception, TaskContinuationOptions.OnlyOnFaulted);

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
