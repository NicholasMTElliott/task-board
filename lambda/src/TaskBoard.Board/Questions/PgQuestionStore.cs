using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using NpgsqlTypes;

namespace TaskBoard.Board.Questions;

public sealed record QuestionOptionView(
    string Label,
    string? Description = null,
    IReadOnlyList<string>? Pros = null,
    IReadOnlyList<string>? Cons = null,
    string? Ramifications = null,
    bool Recommended = false,
    // Orchestrator-authored only: choosing this option moves the card here instead of back to the agent.
    string? MoveTo = null);

public sealed record QuestionEvidenceView(string Sha256, string ContentType, string Kind, string Caption, long Bytes);

public sealed record NewQuestion(
    string Question, string? Header, string? Context, bool MultiSelect,
    IReadOnlyList<QuestionOptionView> Options, IReadOnlyList<QuestionEvidenceView> Evidence);

public sealed record QuestionAnswer(IReadOnlyList<int> Selected, string? Text);

public sealed record QuestionView(
    long Id, Guid BatchId, int Seq, string AskedIn, string? ReturnColumn, long? AttemptId,
    string? Header, string Question, string? Context, bool MultiSelect,
    IReadOnlyList<QuestionOptionView> Options, IReadOnlyList<QuestionEvidenceView> Evidence,
    string Status, QuestionAnswer? Answer, string? AnsweredBy, DateTimeOffset? AnsweredAt, DateTimeOffset CreatedAt);

/// <summary>Short form for board lists: the first open question and how many are open.</summary>
public sealed record OpenQuestionSummary(string? Header, string Question, int Count);

/// <summary>
/// Structured owner questions (V30 <c>card_question</c>). The worker asks a batch per agent run;
/// the owner answers the whole batch at once through the API.
/// </summary>
public sealed class PgQuestionStore(NpgsqlDataSource db)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Stores a new batch and withdraws any earlier open questions on the card. Returns the batch id.</summary>
    public async Task<Guid> AskAsync(long cardId, string askedIn, string? returnColumn, long? attemptId,
        IReadOnlyList<NewQuestion> questions, CancellationToken ct)
    {
        if (questions.Count == 0) throw new ArgumentException("At least one question is required.", nameof(questions));
        var batch = Guid.NewGuid();
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        // Lock the card first (the order owner decisions use): a decision that already checked "no open questions"
        // and moved the card commits before this insert, and a worker that lost its claim in the meantime
        // (lease over, or the owner moved the card) writes nothing.
        await LockCardForAskAsync(conn, tx, cardId, ct);
        await using (var cmd = new NpgsqlCommand("UPDATE card_question SET status = 'withdrawn' WHERE card_id = $1 AND status = 'open'", conn, tx))
        {
            cmd.Parameters.AddWithValue(cardId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        for (var i = 0; i < questions.Count; i++)
        {
            var q = questions[i];
            await using var cmd = new NpgsqlCommand(
                """
                INSERT INTO card_question (card_id, batch_id, seq, asked_in, return_column, attempt_id,
                    header, question, context, multi_select, options, evidence)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11::jsonb, $12::jsonb)
                """, conn, tx);
            cmd.Parameters.AddWithValue(cardId);
            cmd.Parameters.AddWithValue(batch);
            cmd.Parameters.AddWithValue(i + 1);
            cmd.Parameters.AddWithValue(askedIn);
            cmd.Parameters.Add(Text(returnColumn));
            cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)attemptId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bigint });
            cmd.Parameters.Add(Text(q.Header));
            cmd.Parameters.AddWithValue(q.Question);
            cmd.Parameters.Add(Text(q.Context));
            cmd.Parameters.AddWithValue(q.MultiSelect);
            cmd.Parameters.AddWithValue(JsonSerializer.Serialize(q.Options, Json));
            cmd.Parameters.AddWithValue(JsonSerializer.Serialize(q.Evidence, Json));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return batch;
    }

    /// <summary>
    /// Locks the card row. Under a <see cref="Claims.ClaimFence"/> for this card the worker must still hold its claim:
    /// same token, and the working flag still set (an owner move clears it while the lock stays).
    /// </summary>
    private static async Task LockCardForAskAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long cardId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT claim_token, claimed_column FROM board_card WHERE card_id = $1 FOR UPDATE", conn, tx);
        cmd.Parameters.AddWithValue(cardId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new KeyNotFoundException($"Card #{cardId} not found.");
        if (Claims.ClaimFence.For(cardId) is { } fence
            && (r.IsDBNull(0) || r.GetString(0) != fence.Token || r.IsDBNull(1)))
            throw new Claims.ClaimLostException(cardId);
    }

    /// <summary>Open questions on a card, in the order asked.</summary>
    /// <param name="project">When set, the card must belong to this project in the same statement (else nothing is returned).</param>
    public async Task<IReadOnlyList<QuestionView>> GetOpenAsync(long cardId, CancellationToken ct, string? project = null) =>
        await QueryAsync("open", "seq", cardId, project, ct);

    /// <summary>Answered questions on a card, newest batch first (for history).</summary>
    public async Task<IReadOnlyList<QuestionView>> GetAnsweredAsync(long cardId, CancellationToken ct, string? project = null) =>
        await QueryAsync("answered", "answered_at_utc DESC, seq", cardId, project, ct);

    /// <summary>First open question per card in a project, for board lists.</summary>
    public async Task<IReadOnlyDictionary<long, OpenQuestionSummary>> GetOpenSummariesAsync(string projectId, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            SELECT q.card_id,
                   (array_agg(q.header ORDER BY q.seq))[1],
                   (array_agg(q.question ORDER BY q.seq))[1],
                   COUNT(*)::int
            FROM card_question q JOIN board_card c ON c.card_id = q.card_id
            WHERE c.project_id = $1 AND q.status = 'open'
            GROUP BY q.card_id
            """);
        cmd.Parameters.AddWithValue(projectId);
        var result = new Dictionary<long, OpenQuestionSummary>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            result[r.GetInt64(0)] = new OpenQuestionSummary(r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.GetInt32(3));
        return result;
    }

    /// <summary>
    /// Records answers for every open question on the card, atomically. Returns false when the set of
    /// open questions changed since the owner loaded them (answered elsewhere, or a newer batch).
    /// </summary>
    /// <summary>
    /// Answers every open question at once, then — in the same transaction — rejects the step attempt
    /// that asked (if any, so the answers become its change request) and applies <paramref name="then"/>.
    /// False (nothing changed) if the open set differs from <paramref name="answers"/> or the attempt was
    /// already decided.
    /// </summary>
    public async Task<bool> AnswerAllAsync(long cardId, IReadOnlyDictionary<long, QuestionAnswer> answers, string answeredBy,
        CancellationToken ct, CardEffect? then = null, long? rejectAttemptId = null, string? rejectNote = null)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        // Card first, like AskAsync and owner decisions, so the three can never wait on each other in a circle.
        await using (var lockCard = new NpgsqlCommand(
            "SELECT 1 FROM board_card WHERE card_id = $1 AND ($2::text IS NULL OR project_id = $2) FOR UPDATE", conn, tx))
        {
            lockCard.Parameters.AddWithValue(cardId);
            lockCard.Parameters.Add(Text(then?.Project));
            if (await lockCard.ExecuteScalarAsync(ct) is null) throw new KeyNotFoundException($"Card #{cardId} not found.");
        }
        var open = new HashSet<long>();
        await using (var cmd = new NpgsqlCommand("SELECT question_id FROM card_question WHERE card_id = $1 AND status = 'open' FOR UPDATE", conn, tx))
        {
            cmd.Parameters.AddWithValue(cardId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) open.Add(r.GetInt64(0));
        }
        if (open.Count == 0 || !open.SetEquals(answers.Keys)) return false;
        foreach (var (id, answer) in answers)
        {
            await using var cmd = new NpgsqlCommand(
                "UPDATE card_question SET status = 'answered', answer = $2::jsonb, answered_by = $3, answered_at_utc = NOW() WHERE question_id = $1",
                conn, tx);
            cmd.Parameters.AddWithValue(id);
            cmd.Parameters.AddWithValue(JsonSerializer.Serialize(answer, Json));
            cmd.Parameters.AddWithValue(answeredBy);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        if (rejectAttemptId is { } attempt
            && !await Steps.PgStepStore.RejectInTxAsync(conn, tx, attempt, answeredBy, rejectNote ?? "", ct))
            return false;
        if (then is not null) await then.ApplyAsync(conn, tx, cardId, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>Content type of an evidence file attached to a question in this project, or null.</summary>
    public async Task<string?> GetEvidenceContentTypeAsync(string projectId, string sha256, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(
            """
            SELECT e->>'contentType'
            FROM card_question q JOIN board_card c ON c.card_id = q.card_id,
                 jsonb_array_elements(q.evidence) e
            WHERE c.project_id = $1 AND q.evidence @> jsonb_build_array(jsonb_build_object('sha256', $2::text))
              AND e->>'sha256' = $2
            LIMIT 1
            """);
        cmd.Parameters.AddWithValue(projectId);
        cmd.Parameters.AddWithValue(sha256);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    private async Task<IReadOnlyList<QuestionView>> QueryAsync(string status, string order, long cardId, string? project, CancellationToken ct)
    {
        // $2 = project: scoped in this statement, not by an earlier check that a reassignment could outlive.
        await using var cmd = db.CreateCommand(
            $"""
            SELECT question_id, batch_id, seq, asked_in, return_column, attempt_id, header, question, context, multi_select,
                   options::text, evidence::text, status, answer::text, answered_by, answered_at_utc, created_at_utc
            FROM card_question
            WHERE card_id = $1 AND status = '{status}'
              AND ($2::text IS NULL OR EXISTS (SELECT 1 FROM board_card c WHERE c.card_id = card_question.card_id AND c.project_id = $2))
            ORDER BY {order}
            """);
        cmd.Parameters.AddWithValue(cardId);
        cmd.Parameters.Add(Text(project));
        var list = new List<QuestionView>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new QuestionView(
                r.GetInt64(0), r.GetGuid(1), r.GetInt32(2), r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetInt64(5),
                r.IsDBNull(6) ? null : r.GetString(6), r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8), r.GetBoolean(9),
                JsonSerializer.Deserialize<List<QuestionOptionView>>(r.GetString(10), Json) ?? [],
                JsonSerializer.Deserialize<List<QuestionEvidenceView>>(r.GetString(11), Json) ?? [],
                r.GetString(12),
                r.IsDBNull(13) ? null : JsonSerializer.Deserialize<QuestionAnswer>(r.GetString(13), Json),
                r.IsDBNull(14) ? null : r.GetString(14),
                r.IsDBNull(15) ? null : r.GetFieldValue<DateTimeOffset>(15),
                r.GetFieldValue<DateTimeOffset>(16)));
        }
        return list;
    }

    private static NpgsqlParameter Text(string? v) => new() { Value = (object?)v ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text };
}
