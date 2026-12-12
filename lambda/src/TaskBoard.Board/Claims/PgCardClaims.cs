using Npgsql;
using NpgsqlTypes;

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
///
/// The worker registry (V43) is display only: <c>claimed_worker_id</c> and the heartbeat ride along, but the claim and
/// renewal conditions never look at the <c>worker</c> table, so no registry state can make either fail.
/// </summary>
public class PgCardClaims(NpgsqlDataSource db, WorkerSession? worker = null, TimeProvider? time = null)
{
    public static readonly TimeSpan DefaultLease = TimeSpan.FromMinutes(2);

    /// <summary>How long before the confirmed lease end a holder stops trusting its claim (capped at a quarter of the lease).</summary>
    public static readonly TimeSpan SafetyMargin = TimeSpan.FromSeconds(15);

    /// <summary>
    /// A wall clock that runs ahead of the monotonic clock by more than this means the machine was suspended (a Linux
    /// monotonic clock does not count suspended time): the lease clock is charged for the gap and renewed at once.
    /// </summary>
    public static readonly TimeSpan JumpThreshold = TimeSpan.FromSeconds(5);

    /// <summary>The in-process check for that gap runs this often, so a renewal is attempted within about 2 s of waking.</summary>
    public static readonly TimeSpan JumpTick = TimeSpan.FromSeconds(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The registry's session for this process (null in tests and tools that do not register).</summary>
    public WorkerSession? Worker => worker;

    /// <summary>
    /// Claims the card where it is (it must still be in <paramref name="column"/>). Won is false if it moved or
    /// someone holds a live claim. <see cref="ClaimResult.TookOverFrom"/> is set when an expired claim was replaced.
    /// <c>claimed_worker_id</c> is this process's worker id when its registry row exists, else NULL (B1).
    /// </summary>
    public async Task<ClaimResult> TryClaimAsync(long cardId, string column, string token, string claimedBy, TimeSpan lease, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            UPDATE board_card c SET claim_token = $3, claim_expires_utc = now() + $4, claimed_by = $5,
                   claimed_at_utc = now(), claimed_column = $2,
                   claimed_worker_id = (SELECT worker_id FROM worker WHERE worker_id = $6 FOR KEY SHARE SKIP LOCKED)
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
        cmd.Parameters.Add(WorkerParam(worker?.WorkerId));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return new ClaimResult(false, null);
        var at = DateTime.SpecifyKind(r.GetDateTime(2), DateTimeKind.Utc);
        if (r.IsDBNull(0)) return new ClaimResult(true, null, at);
        var previous = r.IsDBNull(1) ? "unknown" : r.GetString(1);
        await r.CloseAsync();
        // A worker that takes over its OWN expired claim changes the token but not claimed_worker_id, so the V43 guard trigger
        // clears the id. Put it back (best effort: display only, never fails the claim).
        if (worker is not null) await RestoreWorkerIdAsync(cardId, token, worker.WorkerId);
        return new ClaimResult(true, previous, at);
    }

    private async Task RestoreWorkerIdAsync(long cardId, string token, Guid workerId)
    {
        try
        {
            await using var fix = db.CreateCommand(
                """
                UPDATE board_card SET claimed_worker_id = (SELECT worker_id FROM worker WHERE worker_id = $3 FOR KEY SHARE SKIP LOCKED)
                WHERE card_id = $1 AND claim_token = $2 AND claimed_worker_id IS NULL
                """);
            fix.CommandTimeout = PgWorkers.CommandTimeoutSeconds;
            fix.Parameters.AddWithValue(cardId);
            fix.Parameters.AddWithValue(token);
            fix.Parameters.Add(WorkerParam(workerId));
            await fix.ExecuteNonQueryAsync();
        }
        catch (Exception) { /* display only */ }
    }

    private static NpgsqlParameter WorkerParam(Guid? id) =>
        new() { NpgsqlDbType = NpgsqlDbType.Uuid, Value = id is { } g ? g : DBNull.Value };

    /// <summary>
    /// Extends the lease. False if the claim is no longer ours, or its lease already ran out (an expired lease is never revived).
    /// The same statement bumps this worker's registry heartbeat (W2) when its row exists and is not locked
    /// (<c>FOR NO KEY UPDATE SKIP LOCKED</c>); the result is the card update's alone (B1).
    /// </summary>
    public virtual async Task<bool> RenewAsync(long cardId, string token, TimeSpan lease, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            WITH r AS (
                UPDATE board_card SET claim_expires_utc = NOW() + $3
                WHERE card_id = $1 AND claim_token = $2 AND claim_expires_utc > NOW() RETURNING 1),
            w AS (
                UPDATE worker SET last_seen_utc = now(), lost_at_utc = NULL
                WHERE worker_id IN (SELECT worker_id FROM worker WHERE worker_id = $4 AND state <> 'stopped' FOR NO KEY UPDATE SKIP LOCKED)
                  AND EXISTS (SELECT 1 FROM r))
            SELECT count(*) FROM r
            """);
        cmd.Parameters.AddWithValue(cardId);
        cmd.Parameters.AddWithValue(token);
        cmd.Parameters.AddWithValue(lease);
        cmd.Parameters.Add(WorkerParam(worker?.WorkerId));
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)) == 1;
    }

    public async Task ReleaseAsync(long cardId, string token, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            UPDATE board_card SET claim_token = NULL, claim_expires_utc = NULL,
                   claimed_by = NULL, claimed_at_utc = NULL, claimed_column = NULL, claimed_worker_id = NULL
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
        new(this, cardId, token, lease, onLost, _time);

    public sealed class ClaimLease : IAsyncDisposable, IClaimHold
    {
        private readonly PgCardClaims _claims;
        private readonly long _cardId;
        private readonly string _token;
        private readonly TimeProvider _time;
        private readonly long _startStamp;
        private readonly TimeSpan _margin;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private long _confirmedUntilTicks; // since _startStamp; written by the loop only

        private TimeSpan Elapsed => _time.GetElapsedTime(_startStamp);
        private TimeSpan ConfirmedUntil
        {
            get => TimeSpan.FromTicks(Volatile.Read(ref _confirmedUntilTicks));
            set => Volatile.Write(ref _confirmedUntilTicks, value.Ticks);
        }

        private long _chargeTicks;       // wall-clock gap since the last confirmed renewal (a suspected sleep); written by the loop only

        /// <summary>
        /// True while the last confirmed lease end, minus the margin and minus any suspected sleep since, is still ahead (the self-fence
        /// clock the heartbeat reads). A suspected sleep makes it false until a renewal confirms the lease, so a woken machine does not
        /// report itself alive; it does NOT cancel the run on its own (see the loop: only a failed or stuck renewal does).
        /// </summary>
        public bool Healthy => Elapsed < ConfirmedUntil - TimeSpan.FromTicks(Volatile.Read(ref _chargeTicks)) - _margin;

        internal ClaimLease(PgCardClaims claims, long cardId, string token, TimeSpan lease, Action<Exception?>? onLost, TimeProvider time)
        {
            (_claims, _cardId, _token, _time) = (claims, cardId, token, time);
            _startStamp = time.GetTimestamp();
            _margin = TimeSpan.FromTicks(Math.Min(SafetyMargin.Ticks, lease.Ticks / 4));
            ConfirmedUntil = lease; // the DB confirmed the lease at (about) time 0
            claims.Worker?.Add(this);
            _loop = Task.Run(async () =>
            {
                var every = lease / 3;
                var nextRenew = every;                       // elapsed time at which the next renewal is due
                var wallBase = time.GetUtcNow();             // wall and monotonic readings at the last confirmed renewal (H3)
                var monoBase = Elapsed;
                var charged = TimeSpan.Zero;                 // gap already taken off the lease clock since that renewal
                var force = false;
                while (!_stop.IsCancellationRequested)
                {
                    var el = Elapsed;
                    var cutoff = ConfirmedUntil - _margin;
                    var wait = TimeSpan.FromTicks(Math.Min(JumpTick.Ticks, Math.Max(0, Math.Min((nextRenew - el).Ticks, (cutoff - el).Ticks))));
                    try { await Task.Delay(wait, _time, _stop.Token); }
                    catch (OperationCanceledException) { return; }

                    el = Elapsed;
                    var jump = (time.GetUtcNow() - wallBase) - (el - monoBase);
                    if (jump > JumpThreshold && jump > charged)
                    {
                        // The machine slept (or the wall clock was stepped): the DB lease kept running while the monotonic clock may not
                        // have. Mark the lease unconfirmed (Healthy goes false) and renew at once. The charge never cancels the run
                        // by itself: a wall clock that was merely stepped must not kill a healthy run when the database is briefly
                        // unreachable. A renewal that says the claim is gone, or that cannot be confirmed in time, does.
                        charged = jump;
                        Volatile.Write(ref _chargeTicks, charged.Ticks);
                        force = true;
                    }
                    cutoff = ConfirmedUntil - _margin; // the uncharged cutoff decides when the claim is given up without an answer
                    var left = cutoff - el;
                    if (!force && left <= TimeSpan.Zero) { onLost?.Invoke(null); return; }
                    if (!force && el < nextRenew) continue;

                    // After a jump the renewal itself decides: the DB lease may well be alive. Give it a few seconds even if the cutoff passed.
                    if (force && left < JumpThreshold) left = JumpThreshold;
                    force = false;
                    var started = el;
                    nextRenew = el + every;
                    var renew = Task.Run(() => claims.RenewAsync(cardId, token, lease, _stop.Token)); // a synchronous throw becomes a faulted task
                    Task first;
                    try { first = await Task.WhenAny(renew, Task.Delay(left, _time, _stop.Token)); }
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
                        ConfirmedUntil = started + lease;
                        nextRenew = started + every;
                        wallBase = time.GetUtcNow();
                        monoBase = Elapsed;
                        charged = TimeSpan.Zero;
                        Volatile.Write(ref _chargeTicks, 0);
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception e)
                    {
                        onLost?.Invoke(e); // transient DB error: keep trying until the (uncharged) cutoff
                        if (charged > TimeSpan.Zero) nextRenew = el + JumpTick; // a suspected sleep: ask again soon, the answer matters
                    }
                }
            });
        }

        private static void Observe(Task t) =>
            _ = t.ContinueWith(x => _ = x.Exception, TaskContinuationOptions.OnlyOnFaulted);

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _loop;
            _claims.Worker?.Remove(this);
            _stop.Dispose();
            try { await _claims.ReleaseAsync(_cardId, _token, CancellationToken.None); }
            catch (Exception) { /* the lease expires on its own */ }
        }
    }
}
