using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using TaskBoard.Board.Claims;

namespace TaskBoard.Board.Steps;

/// <summary>
/// Step / attempt / evidence persistence (V28). Callers must have checked that the card belongs to
/// their project (e.g. via <c>DbTaskBoardClient.GetCardAsync</c>) before using a card id here;
/// attempt-id entry points return <see cref="AttemptOwner"/> so callers can check the project.
/// </summary>
public sealed class PgStepStore(NpgsqlDataSource db)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // ── reads ─────────────────────────────────────────────────────────────

    /// <param name="project">When set, the card must belong to this project in the same statement (else no steps).</param>
    public async Task<IReadOnlyList<StepView>> GetStepsAsync(long cardId, bool includeStale, CancellationToken ct, string? project = null)
    {
        var steps = new List<(long Id, int Seq, string Label, string Title, string Criteria, string? Check, string Proof,
            bool NeedsOwner, string Kind, string Status, bool Stale, int? Round)>();
        await using (var cmd = db.CreateCommand(
            """
            SELECT step_id, seq, label, title, done_criteria::text, check_command, proof, needs_owner, kind, status, stale, rework_round
            FROM task_step WHERE card_id = $1 AND ($2 OR NOT stale)
              AND ($3::text IS NULL OR EXISTS (SELECT 1 FROM board_card c WHERE c.card_id = task_step.card_id AND c.project_id = $3))
            ORDER BY seq
            """))
        {
            cmd.Parameters.AddWithValue(cardId);
            cmd.Parameters.AddWithValue(includeStale);
            cmd.Parameters.Add(Text(project));
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                steps.Add((r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetString(5), r.GetString(6), r.GetBoolean(7), r.GetString(8), r.GetString(9), r.GetBoolean(10),
                    r.IsDBNull(11) ? null : r.GetInt32(11)));
        }
        if (steps.Count == 0) return [];

        var ids = steps.Select(s => s.Id).ToArray();
        var evidence = new Dictionary<long, List<EvidenceView>>();
        await using (var cmd = db.CreateCommand(
            """
            SELECT e.attempt_id, e.evidence_id, e.seq, e.kind, e.caption, e.criterion_index, e.artifact_sha256, e.content_type, e.bytes
            FROM step_evidence e JOIN step_attempt a ON a.attempt_id = e.attempt_id
            JOIN task_step s ON s.step_id = a.step_id JOIN board_card c ON c.card_id = s.card_id
            WHERE a.step_id = ANY($1) AND ($2::text IS NULL OR c.project_id = $2) ORDER BY e.attempt_id, e.seq
            """))
        {
            cmd.Parameters.Add(new NpgsqlParameter { Value = ids, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint });
            cmd.Parameters.Add(Text(project));
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (!evidence.TryGetValue(r.GetInt64(0), out var list)) evidence[r.GetInt64(0)] = list = [];
                list.Add(new EvidenceView(r.GetInt64(1), r.GetInt32(2), r.GetString(3), r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetInt32(5), r.GetString(6), r.GetString(7), r.GetInt64(8)));
            }
        }

        var attempts = new Dictionary<long, List<AttemptView>>();
        await using (var cmd = db.CreateCommand(
            """
            SELECT a.step_id, a.attempt_id, a.n, a.status, a.owner_note, a.base_sha, a.commit_sha, a.verdict, a.detail, a.callouts::text,
                   a.check_status, a.check_exit_code, a.check_output, a.files_changed, a.lines_added, a.lines_removed,
                   a.decided_by, a.decided_at_utc, a.reject_note, a.auto_accepted, a.started_at_utc, a.finished_at_utc
            FROM step_attempt a JOIN task_step s ON s.step_id = a.step_id JOIN board_card c ON c.card_id = s.card_id
            WHERE a.step_id = ANY($1) AND ($2::text IS NULL OR c.project_id = $2) ORDER BY a.step_id, a.n
            """))
        {
            cmd.Parameters.Add(new NpgsqlParameter { Value = ids, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint });
            cmd.Parameters.Add(Text(project));
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var stepId = r.GetInt64(0);
                var attemptId = r.GetInt64(1);
                if (!attempts.TryGetValue(stepId, out var list)) attempts[stepId] = list = [];
                var checkOutput = Str(r, 12);
                // Same bytes the worker hashes when it stores the check output as a log (StepLoopRunner).
                var outputSha = string.IsNullOrEmpty(checkOutput)
                    ? null
                    : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(checkOutput))).ToLowerInvariant();
                var marked = (evidence.GetValueOrDefault(attemptId) ?? []).Select(e => e with
                {
                    Source = e.Kind == "diff" ? "server" : "agent",
                    DuplicatesCheckOutput = e.Kind == "log" && outputSha is not null
                        && string.Equals(e.Sha256, outputSha, StringComparison.OrdinalIgnoreCase),
                }).ToList();
                list.Add(new AttemptView(
                    attemptId, r.GetInt32(2), r.GetString(3), Str(r, 4), Str(r, 5), Str(r, 6), Str(r, 7), Str(r, 8),
                    JsonSerializer.Deserialize<List<Callout>>(r.GetString(9), Json) ?? [],
                    Str(r, 10), Int(r, 11), Str(r, 12), Int(r, 13), Int(r, 14), Int(r, 15),
                    Str(r, 16), Time(r, 17), Str(r, 18), r.GetBoolean(19), Time(r, 20)!.Value, Time(r, 21),
                    marked));
            }
        }

        return steps.Select(s => new StepView(s.Id, s.Seq, s.Label, s.Title,
            JsonSerializer.Deserialize<List<string>>(s.Criteria) ?? [], s.Check, s.Proof, s.NeedsOwner, s.Kind, s.Status, s.Stale,
            attempts.GetValueOrDefault(s.Id) ?? [], s.Round)).ToList();
    }

    /// <summary>Step progress for every card in a project that has steps (one query, for board lists).</summary>
    public async Task<IReadOnlyDictionary<long, StepProgress>> GetProgressAsync(string projectId, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            SELECT s.card_id,
                   COUNT(*) FILTER (WHERE s.status = 'accepted')::int AS done,
                   COUNT(*)::int AS total,
                   (array_agg(s.label  ORDER BY s.seq) FILTER (WHERE s.status <> 'accepted'))[1],
                   (array_agg(s.title  ORDER BY s.seq) FILTER (WHERE s.status <> 'accepted'))[1],
                   (array_agg(s.status ORDER BY s.seq) FILTER (WHERE s.status <> 'accepted'))[1],
                   (SELECT MAX(a.n)::int FROM step_attempt a
                    WHERE a.step_id = (array_agg(s.step_id ORDER BY s.seq) FILTER (WHERE s.status <> 'accepted'))[1])
            FROM task_step s JOIN board_card c ON c.card_id = s.card_id
            WHERE c.project_id = $1 AND NOT s.stale
            GROUP BY s.card_id
            """);
        cmd.Parameters.AddWithValue(projectId);
        var result = new Dictionary<long, StepProgress>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            result[r.GetInt64(0)] = new StepProgress(r.GetInt32(1), r.GetInt32(2),
                r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5),
                r.IsDBNull(6) ? null : r.GetInt32(6));
        return result;
    }

    public async Task<AttemptOwner?> GetAttemptOwnerAsync(long attemptId, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            SELECT a.attempt_id, s.step_id, c.card_id, c.project_id, a.status, s.label, s.title
            FROM step_attempt a JOIN task_step s ON s.step_id = a.step_id JOIN board_card c ON c.card_id = s.card_id
            WHERE a.attempt_id = $1
            """);
        cmd.Parameters.AddWithValue(attemptId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)
            ? new AttemptOwner(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6))
            : null;
    }

    /// <summary>Content type of an artifact if some evidence row in <paramref name="projectId"/> references it.</summary>
    public async Task<string?> GetArtifactContentTypeAsync(string projectId, string sha256, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            SELECT e.content_type FROM step_evidence e
            JOIN step_attempt a ON a.attempt_id = e.attempt_id JOIN task_step s ON s.step_id = a.step_id
            JOIN board_card c ON c.card_id = s.card_id
            WHERE e.artifact_sha256 = $1 AND c.project_id = $2 LIMIT 1
            """);
        cmd.Parameters.AddWithValue(sha256);
        cmd.Parameters.AddWithValue(projectId);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    public async Task<string> GetApprovalModeAsync(long cardId, CancellationToken ct, string? project = null)
    {
        await using var cmd = db.CreateCommand("SELECT approval_mode FROM board_card WHERE card_id = $1 AND ($2::text IS NULL OR project_id = $2)");
        cmd.Parameters.AddWithValue(cardId);
        cmd.Parameters.Add(Text(project));
        return await cmd.ExecuteScalarAsync(ct) as string ?? ApprovalModes.Checkpoints;
    }

    public async Task<string?> GetContractStatusAsync(long cardId, CancellationToken ct, string? project = null)
    {
        await using var cmd = db.CreateCommand("SELECT contract_status FROM board_card WHERE card_id = $1 AND ($2::text IS NULL OR project_id = $2)");
        cmd.Parameters.AddWithValue(cardId);
        cmd.Parameters.Add(Text(project));
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    // ── contract & steps ─────────────────────────────────────────────────

    /// <summary>Replaces the card's not-yet-started planned steps with a new contract; status → proposed.</summary>
    public async Task ProposeContractAsync(long cardId, IReadOnlyList<StepSpec> steps, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        // Lock the card before touching its steps: approval locks the card first too, so a proposal cannot hold
        // step rows (and a share lock on the card) while an approval waits on it.
        await Claims.CardLock.LockAsync(conn, tx, cardId, ct);
        await Exec(conn, tx, ct, "DELETE FROM task_step WHERE card_id = $1 AND kind = 'planned' AND NOT EXISTS (SELECT 1 FROM step_attempt a WHERE a.step_id = task_step.step_id)", cardId);
        var start = await NextSeqAsync(conn, tx, cardId, ct);
        var planned = await CountAsync(conn, tx, cardId, "planned", ct);
        for (var i = 0; i < steps.Count; i++)
            await InsertStepAsync(conn, tx, cardId, start + i, (planned + i + 1).ToString(), "planned", steps[i], ct);
        await Exec(conn, tx, ct, "UPDATE board_card SET contract_status = 'proposed' WHERE card_id = $1", cardId);
        await tx.CommitAsync(ct);
    }

    public async Task SetContractStatusAsync(long cardId, string status, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("UPDATE board_card SET contract_status = $2 WHERE card_id = $1");
        cmd.Parameters.AddWithValue(cardId);
        cmd.Parameters.AddWithValue(status);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task SetApprovalModeAsync(long cardId, string mode, CancellationToken ct)
    {
        if (!ApprovalModes.IsValid(mode)) throw new ArgumentException($"Unknown approval mode '{mode}'.", nameof(mode));
        await using var cmd = db.CreateCommand("UPDATE board_card SET approval_mode = $2 WHERE card_id = $1");
        cmd.Parameters.AddWithValue(cardId);
        cmd.Parameters.AddWithValue(mode);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// REWORK: appends one code-review round of fix steps (F-n, F-n+1, …) after all existing steps,
    /// tagged with the round number. Returns the round and the new labels.
    /// </summary>
    public async Task<(int Round, IReadOnlyList<string> Labels)> AppendFixRoundAsync(long cardId, IReadOnlyList<StepSpec> fixes, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        // Card first (a re-proposal and approvals do the same); otherwise reserving the next (card_id, seq) takes a
        // share lock on the card that an overlapping re-proposal can be waiting behind. A worker without a live claim writes nothing.
        await Claims.CardLock.LockAsync(conn, tx, cardId, ct);
        int round;
        await using (var cmd = new NpgsqlCommand("SELECT COALESCE(MAX(rework_round), 0) + 1 FROM task_step WHERE card_id = $1", conn, tx))
        {
            cmd.Parameters.AddWithValue(cardId);
            round = (int)(await cmd.ExecuteScalarAsync(ct))!;
        }
        var next = await CountAsync(conn, tx, cardId, "fix", ct);
        var seq = await NextSeqAsync(conn, tx, cardId, ct);
        var labels = new List<string>();
        foreach (var fix in fixes)
        {
            var label = $"F-{++next}";
            await InsertStepAsync(conn, tx, cardId, seq++, label, "fix", fix, ct, round);
            labels.Add(label);
        }
        await tx.CommitAsync(ct);
        return (round, labels);
    }

    /// <summary>How many code-review rounds have added fix steps (0 = none).</summary>
    public async Task<int> GetReworkRoundAsync(long cardId, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("SELECT COALESCE(MAX(rework_round), 0) FROM task_step WHERE card_id = $1 AND NOT stale");
        cmd.Parameters.AddWithValue(cardId);
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    /// <summary>First step (by seq) that isn't accepted, or null when every live step is accepted.</summary>
    public async Task<StepView?> GetCurrentStepAsync(long cardId, CancellationToken ct) =>
        (await GetStepsAsync(cardId, includeStale: false, ct)).FirstOrDefault(s => s.Status != StepStatus.Accepted);

    /// <summary>
    /// Merge guard input: the verified step chain (see <see cref="StepChain"/>). Expected tip = the last link;
    /// a step with no commit leaves its first-attempt base as the link.
    /// </summary>
    public async Task<MergeExpectation> GetMergeExpectationAsync(long cardId, CancellationToken ct, string? project = null) =>
        StepChain.Evaluate(await GetStepsAsync(cardId, includeStale: true, ct, project));

    // ── attempt lifecycle (worker) ───────────────────────────────────────

    /// <summary>Starts attempt n+1 of a queued step. Carries the last rejection note as the owner's change request.</summary>
    public async Task<long> StartAttemptAsync(long stepId, string? baseSha, CancellationToken ct)
    {
        await using var scope = await Claims.FencedScope.OpenAsync(db, ct);
        if (scope.Fence is not null)
        {
            // The step must be this card's live, queued step.
            await using var chk = scope.Command("SELECT card_id, status, stale FROM task_step WHERE step_id = $1");
            chk.Parameters.AddWithValue(stepId);
            await using var r = await chk.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) throw new InvalidOperationException($"Step {stepId} does not exist; nothing was written.");
            scope.RequireCard(r.GetInt64(0), $"Step {stepId}");
            if (r.GetString(1) != StepStatus.Queued || r.GetBoolean(2))
                throw new InvalidOperationException($"Step {stepId} is not queued; no attempt was started.");
        }
        await using var cmd = scope.Command(
            """
            WITH prev AS (SELECT COALESCE(MAX(n), 0) AS n,
                                 (SELECT reject_note FROM step_attempt WHERE step_id = $1 ORDER BY n DESC LIMIT 1) AS note
                          FROM step_attempt WHERE step_id = $1)
            INSERT INTO step_attempt (step_id, n, status, owner_note, base_sha)
            SELECT $1, prev.n + 1, 'running', prev.note, $2 FROM prev
            RETURNING attempt_id
            """);
        cmd.Parameters.AddWithValue(stepId);
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)baseSha ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        var id = (long)(await cmd.ExecuteScalarAsync(ct))!;
        await Exec(scope.Conn, scope.Tx, ct, "UPDATE task_step SET status = 'running' WHERE step_id = $1", stepId);
        await scope.CommitAsync(ct);
        return id;
    }

    /// <summary>
    /// Under a claim fence: the attempt must belong to the fenced card and, when <paramref name="current"/>, be that
    /// card's current attempt of a live step, still running or verifying. Refusal throws; without a fence nothing is checked.
    /// </summary>
    private static async Task RequireAttemptAsync(Claims.FencedScope scope, long attemptId, bool current, CancellationToken ct)
    {
        if (scope.Fence is null) return;
        await using var cmd = scope.Command(
            """
            SELECT s.card_id, a.status IN ('running', 'verifying'),
                   a.n = (SELECT MAX(x.n) FROM step_attempt x WHERE x.step_id = a.step_id), s.stale
            FROM step_attempt a JOIN task_step s ON s.step_id = a.step_id WHERE a.attempt_id = $1
            """);
        cmd.Parameters.AddWithValue(attemptId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new InvalidOperationException($"Attempt {attemptId} does not exist; nothing was written.");
        scope.RequireCard(r.GetInt64(0), $"Attempt {attemptId}");
        if (current && (!r.GetBoolean(1) || !r.GetBoolean(2) || r.GetBoolean(3)))
            throw new InvalidOperationException($"Attempt {attemptId} is not the card's current running attempt; nothing was written.");
    }

    private static async Task RequireOneAsync(NpgsqlCommand cmd, long attemptId, string what, CancellationToken ct)
    {
        if (await cmd.ExecuteNonQueryAsync(ct) == 0)
            throw new InvalidOperationException($"Attempt {attemptId} is no longer running; {what} was not saved.");
    }

    /// <summary>
    /// Saves the attempt's commit before it is pushed, so a worker that dies after the push still knows
    /// the remote tip is its own. Only a running or verifying attempt can be written; anything else throws.
    /// </summary>
    public async Task RecordAttemptCommitAsync(long attemptId, string commitSha, string attemptRef, CancellationToken ct)
    {
        await using var scope = await Claims.FencedScope.OpenAsync(db, ct);
        await RequireAttemptAsync(scope, attemptId, current: true, ct);
        await using var cmd = scope.Command(
            "UPDATE step_attempt SET commit_sha = $2, attempt_ref = $3 WHERE attempt_id = $1 AND status IN ('running', 'verifying')");
        cmd.Parameters.AddWithValue(attemptId);
        cmd.Parameters.AddWithValue(commitSha);
        cmd.Parameters.AddWithValue(attemptRef);
        await RequireOneAsync(cmd, attemptId, "its commit", ct);
        await scope.CommitAsync(ct);
    }

    public async Task RecordAttemptResultAsync(long attemptId, string? commitSha, string? attemptRef, string verdict, string? detail,
        IReadOnlyList<Callout> callouts, int? filesChanged, int? added, int? removed, CancellationToken ct)
    {
        await using var scope = await Claims.FencedScope.OpenAsync(db, ct);
        await RequireAttemptAsync(scope, attemptId, current: true, ct);
        await using var cmd = scope.Command(
            """
            UPDATE step_attempt SET status = 'verifying', commit_sha = $2, attempt_ref = $3, verdict = $4, detail = $5,
                callouts = $6::jsonb, files_changed = $7, lines_added = $8, lines_removed = $9
            WHERE attempt_id = $1 AND status IN ('running', 'verifying')
            """);
        cmd.Parameters.AddWithValue(attemptId);
        cmd.Parameters.Add(Text(commitSha));
        cmd.Parameters.Add(Text(attemptRef));
        cmd.Parameters.AddWithValue(verdict);
        cmd.Parameters.Add(Text(detail));
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(callouts, Json));
        cmd.Parameters.Add(Int(filesChanged));
        cmd.Parameters.Add(Int(added));
        cmd.Parameters.Add(Int(removed));
        await RequireOneAsync(cmd, attemptId, "its result", ct);
        await SetStepStatusForAttemptAsync(scope, attemptId, StepStatus.Verifying, ct);
        await scope.CommitAsync(ct);
    }

    public async Task RecordCheckAsync(long attemptId, string checkStatus, int? exitCode, string? output, CancellationToken ct)
    {
        await using var scope = await Claims.FencedScope.OpenAsync(db, ct);
        await RequireAttemptAsync(scope, attemptId, current: true, ct);
        await using var cmd = scope.Command(
            "UPDATE step_attempt SET check_status = $2, check_exit_code = $3, check_output = $4, checked_at_utc = NOW() WHERE attempt_id = $1 AND status IN ('running', 'verifying')");
        cmd.Parameters.AddWithValue(attemptId);
        cmd.Parameters.AddWithValue(checkStatus);
        cmd.Parameters.Add(Int(exitCode));
        cmd.Parameters.Add(Text(output));
        await RequireOneAsync(cmd, attemptId, "its check", ct);
        await scope.CommitAsync(ct);
    }

    public async Task AddEvidenceAsync(long attemptId, string kind, string caption, int? criterionIndex,
        string sha256, string contentType, long bytes, CancellationToken ct)
    {
        await using var scope = await Claims.FencedScope.OpenAsync(db, ct);
        await RequireAttemptAsync(scope, attemptId, current: true, ct);
        await using var cmd = scope.Command(
            """
            INSERT INTO step_evidence (attempt_id, seq, kind, caption, criterion_index, artifact_sha256, content_type, bytes)
            SELECT $1, COALESCE(MAX(seq), 0) + 1, $2, $3, $4, $5, $6, $7 FROM step_evidence WHERE attempt_id = $1
            HAVING EXISTS (SELECT 1 FROM step_attempt WHERE attempt_id = $1 AND status IN ('running', 'verifying'))
            """);
        cmd.Parameters.AddWithValue(attemptId);
        cmd.Parameters.AddWithValue(kind);
        cmd.Parameters.AddWithValue(caption);
        cmd.Parameters.Add(Int(criterionIndex));
        cmd.Parameters.AddWithValue(sha256);
        cmd.Parameters.AddWithValue(contentType);
        cmd.Parameters.AddWithValue(bytes);
        await RequireOneAsync(cmd, attemptId, "its evidence", ct);
        await scope.CommitAsync(ct);
    }

    public async Task PresentAsync(long attemptId, CancellationToken ct)
    {
        await using var scope = await Claims.FencedScope.OpenAsync(db, ct);
        await RequireAttemptAsync(scope, attemptId, current: true, ct);
        await using (var cmd = scope.Command(
            "UPDATE step_attempt SET status = 'presented', finished_at_utc = NOW() WHERE attempt_id = $1 AND status IN ('running', 'verifying')"))
        {
            cmd.Parameters.AddWithValue(attemptId);
            await RequireOneAsync(cmd, attemptId, "its presentation", ct);
        }
        await SetStepStatusForAttemptAsync(scope, attemptId, StepStatus.Presented, ct);
        await scope.CommitAsync(ct);
    }

    /// <summary>Fails an unfinished (running/verifying) attempt; a decided or presented attempt is left alone.</summary>
    public async Task FailAttemptAsync(long attemptId, string reason, CancellationToken ct)
    {
        await using var scope = await Claims.FencedScope.OpenAsync(db, ct);
        await RequireAttemptAsync(scope, attemptId, current: false, ct);
        if (await CloseUnfinishedAsync(scope, attemptId, reason, ct))
            await SetStepStatusForAttemptAsync(scope, attemptId, StepStatus.Failed, ct);
        await scope.CommitAsync(ct);
    }

    /// <summary>
    /// Fail-only write for a secret leak, deliberately outside the claim fence. It can only stop work, never advance it:
    /// it touches a running or verifying attempt and nothing else. A worker whose claim was taken over mid-leak still
    /// closes the attempt, so the successor finds it failed and hands the card to the owner instead of requeueing it
    /// and running the agent again. If the successor already closed the attempt, no row matches and nothing changes.
    /// </summary>
    public async Task FailAttemptAfterLeakAsync(long attemptId, string reason, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            WITH f AS (
                UPDATE step_attempt SET status = 'failed', verdict = COALESCE(verdict, $2), finished_at_utc = NOW()
                WHERE attempt_id = $1 AND status IN ('running', 'verifying') RETURNING step_id)
            UPDATE task_step SET status = 'failed' WHERE step_id IN (SELECT step_id FROM f)
            """);
        cmd.Parameters.AddWithValue(attemptId);
        cmd.Parameters.AddWithValue(reason);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Fails an attempt for a reason that is not the work's fault (rate limit, worker stopped mid-run)
    /// and queues the step again so the next pickup starts a fresh attempt without owner input.
    /// </summary>
    public async Task RequeueAsync(long attemptId, string reason, CancellationToken ct)
    {
        await using var scope = await Claims.FencedScope.OpenAsync(db, ct);
        await RequireAttemptAsync(scope, attemptId, current: false, ct);
        if (await CloseUnfinishedAsync(scope, attemptId, reason, ct))
            await SetStepStatusForAttemptAsync(scope, attemptId, StepStatus.Queued, ct);
        await scope.CommitAsync(ct);
    }

    private static async Task<bool> CloseUnfinishedAsync(Claims.FencedScope scope, long attemptId, string reason, CancellationToken ct)
    {
        await using var cmd = scope.Command(
            """
            UPDATE step_attempt SET status = 'failed', verdict = COALESCE(verdict, $2), finished_at_utc = NOW()
            WHERE attempt_id = $1 AND status IN ('running', 'verifying')
            """);
        cmd.Parameters.AddWithValue(attemptId);
        cmd.Parameters.AddWithValue(reason);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    // ── owner decisions (API) ────────────────────────────────────────────

    /// <summary>
    /// Accepts a presented attempt and applies <paramref name="then"/> in the same transaction.
    /// Returns false (and changes nothing) if it was not presented (stale click, double submit).
    /// </summary>
    public async Task<bool> AcceptAsync(long attemptId, string decidedBy, bool auto, CancellationToken ct, CardEffect? then = null)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var cardId = await DecideAttemptAsync(conn, tx, attemptId,
            "status = 'accepted', decided_by = $2, decided_at_utc = NOW(), auto_accepted = $3", "'presented'",
            StepStatus.Accepted, ct, decidedBy, auto);
        if (cardId is null) return false;
        if (then is not null) await then.ApplyAsync(conn, tx, cardId.Value, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// CYCLE: rejects a presented (or failed) attempt with a note; the step is queued for a new attempt.
    /// <paramref name="then"/> is applied in the same transaction. False if the attempt was already decided.
    /// </summary>
    public async Task<bool> RejectAsync(long attemptId, string decidedBy, string note, CancellationToken ct, CardEffect? then = null)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        if (!await RejectInTxAsync(conn, tx, attemptId, decidedBy, note, ct, then)) return false;
        await tx.CommitAsync(ct);
        return true;
    }

    internal static async Task<bool> RejectInTxAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long attemptId, string decidedBy,
        string note, CancellationToken ct, CardEffect? then = null)
    {
        var cardId = await DecideAttemptAsync(conn, tx, attemptId,
            "status = 'rejected', decided_by = $2, decided_at_utc = NOW(), reject_note = $3", "'presented', 'failed'",
            StepStatus.Queued, ct, decidedBy, note);
        if (cardId is null) return false;
        if (then is not null) await then.ApplyAsync(conn, tx, cardId.Value, ct);
        return true;
    }

    /// <summary>Conditional attempt update + step status. Returns the card id, or null if the attempt was not in an allowed status.</summary>
    private static async Task<long?> DecideAttemptAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long attemptId, string set,
        string fromStatuses, string stepStatus, CancellationToken ct, params object[] args)
    {
        // Card row first: the order every other decision path (contract, answers, proposals) takes, so none can wait on another in a circle.
        // Under a fence the fenced card is locked first and the claim judged on it; only then is the attempt's card
        // resolved, so a foreign attempt id never makes the worker lock an unrelated card.
        if (ClaimFence.Current is { } fence)
        {
            await Claims.CardLock.LockAsync(conn, tx, fence.CardId, ct);
            await using var owner = new NpgsqlCommand(
                "SELECT s.card_id FROM step_attempt a JOIN task_step s ON s.step_id = a.step_id WHERE a.attempt_id = $1", conn, tx);
            owner.Parameters.AddWithValue(attemptId);
            if (await owner.ExecuteScalarAsync(ct) is not long attemptCard) return null;
            if (attemptCard != fence.CardId)
                throw new InvalidOperationException($"Attempt {attemptId} does not belong to card #{fence.CardId}; nothing was written.");
        }
        long lockedCard;
        await using (var lockCard = new NpgsqlCommand(
            """
            SELECT card_id FROM board_card WHERE card_id = (SELECT s.card_id FROM step_attempt a JOIN task_step s ON s.step_id = a.step_id WHERE a.attempt_id = $1)
            FOR UPDATE
            """, conn, tx))
        {
            lockCard.Parameters.AddWithValue(attemptId);
            if (await lockCard.ExecuteScalarAsync(ct) is not long locked) return null;
            lockedCard = locked;
        }
        long stepId;
        await using (var cmd = new NpgsqlCommand(
            $"UPDATE step_attempt SET {set} WHERE attempt_id = $1 AND status IN ({fromStatuses}) RETURNING step_id", conn, tx))
        {
            cmd.Parameters.AddWithValue(attemptId);
            foreach (var a in args) cmd.Parameters.AddWithValue(a);
            if (await cmd.ExecuteScalarAsync(ct) is not long id) return null;
            stepId = id;
        }
        await using var step = new NpgsqlCommand("UPDATE task_step SET status = $2 WHERE step_id = $1 RETURNING card_id", conn, tx);
        step.Parameters.AddWithValue(stepId);
        step.Parameters.AddWithValue(stepStatus);
        return (long)(await step.ExecuteScalarAsync(ct))!;
    }

    /// <summary>
    /// Approves or rejects a proposed contract, applying <paramref name="then"/> in the same transaction.
    /// False (nothing changed) if there is no proposed contract — e.g. another tab decided first.
    /// </summary>
    /// <param name="expectedStepIds">
    /// The steps the owner was shown. When given, they must equal the card's non-stale steps, else
    /// <see cref="PlanChangedException"/> (a re-proposal replaced the plan after the owner opened it). The check runs
    /// after the conditional update, in the same transaction, so a refusal rolls the decision back.
    /// </param>
    public async Task<bool> DecideContractAsync(long cardId, bool approve, CardEffect then, CancellationToken ct,
        IReadOnlyCollection<long>? expectedStepIds = null, string? project = null)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        // Lock the card first (a re-proposal does the same), then decide on the locked row. The project is part of the statement.
        await using (var cmd = new NpgsqlCommand(
            "SELECT 1 FROM board_card WHERE card_id = $1 AND ($2::text IS NULL OR project_id = $2) FOR UPDATE", conn, tx))
        {
            cmd.Parameters.AddWithValue(cardId);
            cmd.Parameters.Add(Text(project));
            if (await cmd.ExecuteScalarAsync(ct) is null) return false;
        }
        await using (var cmd = new NpgsqlCommand(
            "UPDATE board_card SET contract_status = $2 WHERE card_id = $1 AND ($3::text IS NULL OR project_id = $3) AND contract_status = 'proposed'", conn, tx))
        {
            cmd.Parameters.AddWithValue(cardId);
            cmd.Parameters.AddWithValue(approve ? "approved" : "rejected");
            cmd.Parameters.Add(Text(project));
            if (await cmd.ExecuteNonQueryAsync(ct) == 0) return false;
        }
        if (expectedStepIds is not null)
        {
            var current = new HashSet<long>();
            await using (var cmd = new NpgsqlCommand("SELECT step_id FROM task_step WHERE card_id = $1 AND NOT stale", conn, tx))
            {
                cmd.Parameters.AddWithValue(cardId);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) current.Add(r.GetInt64(0));
            }
            if (!current.SetEquals(expectedStepIds)) throw new PlanChangedException(cardId);
        }
        await then.ApplyAsync(conn, tx, cardId, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    // ── helpers ──────────────────────────────────────────────────────────

    private static async Task SetStepStatusForAttemptAsync(Claims.FencedScope scope, long attemptId, string status, CancellationToken ct)
    {
        await using var cmd = scope.Command(
            "UPDATE task_step SET status = $2 WHERE step_id = (SELECT step_id FROM step_attempt WHERE attempt_id = $1)");
        cmd.Parameters.AddWithValue(attemptId);
        cmd.Parameters.AddWithValue(status);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task InsertStepAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long cardId, int seq, string label,
        string kind, StepSpec s, CancellationToken ct, int? reworkRound = null)
    {
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO task_step (card_id, seq, label, title, done_criteria, check_command, proof, needs_owner, kind, rework_round)
            VALUES ($1, $2, $3, $4, $5::jsonb, $6, $7, $8, $9, $10)
            """, conn, tx);
        cmd.Parameters.AddWithValue(cardId);
        cmd.Parameters.AddWithValue(seq);
        cmd.Parameters.AddWithValue(label);
        cmd.Parameters.AddWithValue(s.Title);
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(s.DoneCriteria));
        cmd.Parameters.Add(Text(s.CheckCommand));
        cmd.Parameters.AddWithValue(s.Proof);
        cmd.Parameters.AddWithValue(s.NeedsOwner);
        cmd.Parameters.AddWithValue(kind);
        cmd.Parameters.Add(Int(reworkRound));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<int> NextSeqAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long cardId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT COALESCE(MAX(seq), 0) + 1 FROM task_step WHERE card_id = $1", conn, tx);
        cmd.Parameters.AddWithValue(cardId);
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static async Task<int> CountAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long cardId, string kind, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT COUNT(*)::int FROM task_step WHERE card_id = $1 AND kind = $2", conn, tx);
        cmd.Parameters.AddWithValue(cardId);
        cmd.Parameters.AddWithValue(kind);
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static async Task Exec(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct, string sql, long id)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue(id);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static NpgsqlParameter Text(string? v) => new() { Value = (object?)v ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text };
    private static NpgsqlParameter Int(int? v) => new() { Value = (object?)v ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Integer };
    private static string? Str(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    private static int? Int(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt32(i);
    private static DateTimeOffset? Time(NpgsqlDataReader r, int i) =>
        r.IsDBNull(i) ? null : new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(i), DateTimeKind.Utc));
}
