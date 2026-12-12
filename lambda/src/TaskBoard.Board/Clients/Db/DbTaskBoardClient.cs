using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Board;
using TaskBoard.Board.Claims;
using NpgsqlTypes;

namespace TaskBoard.Worker.Clients;

/// <summary>
/// <see cref="ITaskBoardClient"/> over the Postgres board tables (V26). Column = <c>board_card.column_name</c>;
/// card id = <c>board_card.card_id</c> as a string. All reads and writes are scoped to the configured project,
/// so a card id from another project behaves as "not found".
/// </summary>
public sealed class DbTaskBoardClient(
    NpgsqlDataSource dataSource,
    IOptions<DbBoardOptions> options,
    ILogger<DbTaskBoardClient> logger) : ITaskBoardClient
{
    private readonly DbBoardOptions _options = options.Value;
    private int _projectEnsured;

    // Indexes 8-10: card_type, priority, estimate (V36). Indexes 11-15 are the claim: working-only (by, since, until), then any live lease (until, seconds left). All by DB time.
    private const string CardColumns =
        "card_id, title, body, column_name, labels, assignees, fields::text, parent_card_id, card_type, priority, estimate, " +
        "CASE WHEN " + CardWorkingRule.Working + " THEN claimed_by END, " +
        "CASE WHEN " + CardWorkingRule.Working + " THEN claimed_at_utc END, " +
        "CASE WHEN " + CardWorkingRule.Working + " THEN claim_expires_utc END, " +
        "CASE WHEN " + CardWorkingRule.LiveClaim + " THEN claim_expires_utc END, " +
        "CASE WHEN " + CardWorkingRule.LiveClaim + " THEN EXTRACT(EPOCH FROM claim_expires_utc - NOW())::float8 END, " +
        // Index 16: when the card entered its column (V38 trigger; moves only).
        "column_entered_utc, " +
        // Index 17: who created the card (V42): owner | agent.
        "created_kind";

    public async Task<BoardCard> GetCardAsync(string cardId, CancellationToken cancellationToken)
    {
        var id = ParseId(cardId);
        await using var cmd = dataSource.CreateCommand(
            $"SELECT {CardColumns} FROM board_card WHERE card_id = $1 AND project_id = $2");
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(_options.Project);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new KeyNotFoundException($"Card #{cardId} not found in project '{_options.Project}'.");
        return ReadCard(reader);
    }

    public async Task<IReadOnlyList<BoardCard>> GetBoardCardsAsync(
        string boardId, CancellationToken cancellationToken, IReadOnlyList<string>? excludeStatuses = null)
    {
        if (!string.IsNullOrEmpty(boardId) && boardId != _options.Project)
            logger.LogWarning("Board id '{BoardId}' differs from DbBoard:Project '{Project}'; using the configured project.",
                LogText.Safe(boardId), _options.Project);

        await using var cmd = dataSource.CreateCommand(
            $"SELECT {CardColumns} FROM board_card WHERE project_id = $1 AND NOT (column_name = ANY($2)) ORDER BY card_id");
        cmd.Parameters.AddWithValue(_options.Project);
        cmd.Parameters.Add(new NpgsqlParameter { Value = (excludeStatuses ?? []).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var cards = new List<BoardCard>();
        while (await reader.ReadAsync(cancellationToken))
            cards.Add(ReadCard(reader));
        return cards;
    }

    public async Task MoveCardToColumnAsync(string cardId, string columnId, CancellationToken cancellationToken)
    {
        await ExecCardUpdateAsync(cardId, "column_name = $3", columnId, cancellationToken);
        logger.LogInformation("Moved card #{CardId} → {Column}", LogText.Safe(cardId), LogText.Safe(columnId));
    }

    /// <summary>
    /// Owner-side move: refused while a worker is running the card. One conditional UPDATE, so it cannot race a
    /// claim. The lock stays (<c>claim_token</c>), the working flag goes (<c>claimed_column = NULL</c>). Not on the
    /// interface; only the API uses it.
    /// </summary>
    public async Task<MoveOutcome> MoveUnlessWorkingAsync(string cardId, string column, CancellationToken ct)
    {
        var id = ParseId(cardId);
        // Lock the row, judge "working" on the locked row, then move: no claim or release can slip in between.
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var probe = new NpgsqlCommand(
            $"SELECT {CardWorkingRule.Working} FROM board_card WHERE card_id = $1 AND project_id = $2 FOR UPDATE", conn, tx))
        {
            probe.Parameters.AddWithValue(id);
            probe.Parameters.AddWithValue(_options.Project);
            switch (await probe.ExecuteScalarAsync(ct))
            {
                case null: return MoveOutcome.NotFound;
                case true: return MoveOutcome.Working;
            }
        }
        await using (var cmd = new NpgsqlCommand(
            "UPDATE board_card SET column_name = $3, claimed_column = NULL, updated_at_utc = NOW() WHERE card_id = $1 AND project_id = $2", conn, tx))
        {
            cmd.Parameters.AddWithValue(id);
            cmd.Parameters.AddWithValue(_options.Project);
            cmd.Parameters.AddWithValue(column);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        logger.LogInformation("Moved card #{CardId} → {Column}", id, LogText.Safe(column));
        return MoveOutcome.Moved;
    }

    /// <summary>
    /// An owner decision with a note: the optional comment (author = <c>DbBoard:AgentUser</c>, the signed-in user for
    /// the API) and the move in one transaction. Refused if the card is no longer in <paramref name="fromColumn"/>
    /// (<see cref="CardMovedException"/>), has open questions (<see cref="OpenQuestionsException"/>), or a worker is
    /// running it (<see cref="CardWorkingException"/>); then nothing is written. Not on the interface; only the API uses it.
    /// </summary>
    public async Task DecideAsync(string cardId, string fromColumn, string toColumn, string? note, CancellationToken ct,
        DateTimeOffset? fromColumnEnteredAt = null)
    {
        var id = ParseId(cardId);
        var effect = new CardEffect(MoveTo: toColumn, Comment: string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            CommentAuthor: _options.AgentUser, ExpectColumn: fromColumn, RefuseOpenQuestions: true, Project: _options.Project,
            ExpectColumnEnteredAt: fromColumnEnteredAt);
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await effect.ApplyAsync(conn, tx, id, ct);
        await tx.CommitAsync(ct);
        logger.LogInformation("Decided card #{CardId}: {From} → {To}", id, LogText.Safe(fromColumn), LogText.Safe(toColumn));
    }

    /// <summary>
    /// Adds a person's comment (author = <c>DbBoard:AgentUser</c>, which for the web API is the signed-in user).
    /// Not on <see cref="ITaskBoardClient"/>: the worker writes run output as card events, never comments.
    /// </summary>
    public async Task AddCommentAsync(string cardId, string body, CancellationToken cancellationToken)
    {
        var id = await RequireCardAsync(cardId, cancellationToken);
        await InsertCommentAsync(id, body, cancellationToken);
    }

    public async Task<IReadOnlyList<CardComment>> GetCardCommentsAsync(string cardId, CancellationToken cancellationToken)
    {
        var id = await RequireCardAsync(cardId, cancellationToken);
        await using var cmd = dataSource.CreateCommand(
            "SELECT author, body, created_at_utc FROM board_comment WHERE card_id = $1 ORDER BY comment_id");
        cmd.Parameters.AddWithValue(id);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var comments = new List<CardComment>();
        while (await reader.ReadAsync(cancellationToken))
            comments.Add(new CardComment(reader.GetString(0), reader.GetString(1),
                new DateTimeOffset(reader.GetDateTime(2), TimeSpan.Zero)));
        return comments;
    }

    public async Task<string> CreateCardAsync(CreateCardRequest request, CancellationToken cancellationToken)
    {
        // Validate everything before touching the DB.
        var labels = new List<string>();
        if (request.Labels is not null)
        {
            foreach (var l in request.Labels)
            {
                if (IsTypeLabel(l)) throw TypeLabelRefused();
                labels.Add(l);
            }
        }

        string? cardType = string.IsNullOrWhiteSpace(request.CardType) ? null : CardFields.ParseType(request.CardType);
        string? priority = null;
        decimal? estimate = null;
        var fields = new Dictionary<string, string>();
        foreach (var (name, value) in request.FieldValues ?? new Dictionary<string, string>())
        {
            if (name.Equals(CardFields.Type, StringComparison.OrdinalIgnoreCase))
                cardType ??= CardFields.ParseType(value);
            else if (name.Equals(CardFields.Priority, StringComparison.OrdinalIgnoreCase))
                priority = CardFields.ParsePriority(value);
            else if (name.Equals(CardFields.Estimate, StringComparison.OrdinalIgnoreCase))
                estimate = CardFields.ParseEstimate(value);
            else
                fields[name] = value;
        }

        await EnsureProjectAsync(cancellationToken);

        long? parentId = null;
        if (request.ParentCardId is not null)
            parentId = await RequireCardAsync(request.ParentCardId, cancellationToken);

        await using var cmd = dataSource.CreateCommand(
            """
            INSERT INTO board_card (project_id, title, body, column_name, parent_card_id, labels, fields, card_type, priority, estimate, created_kind)
            VALUES ($1, $2, $3, $4, $5, $6, $7::jsonb, $8, $9, $10, $11)
            RETURNING card_id
            """);
        cmd.Parameters.AddWithValue(_options.Project);
        cmd.Parameters.AddWithValue(request.Title);
        cmd.Parameters.AddWithValue(request.Body);
        cmd.Parameters.AddWithValue(request.TargetColumn ?? _options.DefaultColumn);
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)parentId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bigint });
        cmd.Parameters.Add(new NpgsqlParameter { Value = labels.Distinct().ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(fields));
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)cardType ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)priority ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)estimate ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Numeric });
        cmd.Parameters.AddWithValue(_options.CreatedKind);
        var newId = (long)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        logger.LogInformation("Created card #{CardId} '{Title}' in {Column}", newId, LogText.Safe(request.Title), LogText.Safe(request.TargetColumn ?? _options.DefaultColumn));
        return newId.ToString();
    }

    internal static bool IsTypeLabel(string? label) =>
        label is not null && label.StartsWith("type:", StringComparison.OrdinalIgnoreCase);

    internal static ArgumentException TypeLabelRefused() => new("Card type is a field now: set 'type'.");

    public Task AddLabelAsync(string cardId, string labelName, CancellationToken cancellationToken) =>
        IsTypeLabel(labelName) ? throw TypeLabelRefused() : ExecCardUpdateAsync(cardId,
            "labels = CASE WHEN $3 = ANY(labels) THEN labels ELSE array_append(labels, $3) END", labelName, cancellationToken);

    public Task RemoveLabelAsync(string cardId, string labelName, CancellationToken cancellationToken) =>
        ExecCardUpdateAsync(cardId, "labels = array_remove(labels, $3)", labelName, cancellationToken);

    public Task AssignAsync(string cardId, string username, CancellationToken cancellationToken) =>
        ExecCardUpdateAsync(cardId,
            "assignees = CASE WHEN $3 = ANY(assignees) THEN assignees ELSE array_append(assignees, $3) END", username, cancellationToken);

    public Task UnassignAsync(string cardId, string? username, CancellationToken cancellationToken) =>
        username is null
            ? ExecCardUpdateAsync(cardId, "assignees = '{}'", null, cancellationToken)
            : ExecCardUpdateAsync(cardId, "assignees = array_remove(assignees, $3)", username, cancellationToken);

    public async Task SetFieldAsync(string cardId, string fieldName, string value, CancellationToken cancellationToken)
    {
        if (CardFields.IsTyped(fieldName))
        {
            if (fieldName.Equals(CardFields.Type, StringComparison.OrdinalIgnoreCase))
                await ExecCardUpdateAsync(cardId, "card_type = $3", CardFields.ParseType(value), cancellationToken);
            else if (fieldName.Equals(CardFields.Priority, StringComparison.OrdinalIgnoreCase))
                await ExecCardUpdateAsync(cardId, "priority = $3", CardFields.ParsePriority(value), cancellationToken);
            else
                await ExecCardUpdateAsync(cardId, "estimate = $3", CardFields.ParseEstimate(value), cancellationToken);
            return;
        }

        var id = ParseId(cardId);
        var fence = ClaimFence.For(id);
        await using var cmd = dataSource.CreateCommand(
            "UPDATE board_card SET fields = fields || jsonb_build_object($3::text, $4::text), updated_at_utc = NOW() WHERE card_id = $1 AND project_id = $2" +
            (fence is null ? "" : " AND claim_token = $5"));
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(_options.Project);
        cmd.Parameters.AddWithValue(fieldName);
        cmd.Parameters.AddWithValue(value);
        if (fence is not null) cmd.Parameters.AddWithValue(fence.Token);
        if (await cmd.ExecuteNonQueryAsync(cancellationToken) == 0)
            throw await NotFoundOrClaimLostAsync(id, cardId, fence, cancellationToken);
    }

    public Task ClearFieldAsync(string cardId, string fieldName, CancellationToken cancellationToken)
    {
        if (fieldName.Equals(CardFields.Type, StringComparison.OrdinalIgnoreCase))
            return ExecCardUpdateAsync(cardId, "card_type = NULL", null, cancellationToken);
        if (fieldName.Equals(CardFields.Priority, StringComparison.OrdinalIgnoreCase))
            return ExecCardUpdateAsync(cardId, "priority = NULL", null, cancellationToken);
        if (fieldName.Equals(CardFields.Estimate, StringComparison.OrdinalIgnoreCase))
            return ExecCardUpdateAsync(cardId, "estimate = NULL", null, cancellationToken);
        return ExecCardUpdateAsync(cardId, "fields = fields - $3", fieldName, cancellationToken);
    }

    public Task<string> GetCurrentUserAsync(CancellationToken cancellationToken) =>
        Task.FromResult(_options.AgentUser);

    // ── helpers ──────────────────────────────────────────────────────────────

    internal static long ParseId(string cardId) =>
        long.TryParse(cardId.TrimStart('#'), out var id)
            ? id
            : throw new ArgumentException($"Card id '{cardId}' is not a number.", nameof(cardId));

    private KeyNotFoundException NotFound(string cardId) =>
        new($"Card #{cardId} not found in project '{_options.Project}'.");

    private async Task<long> RequireCardAsync(string cardId, CancellationToken ct)
    {
        var id = ParseId(cardId);
        await using var cmd = dataSource.CreateCommand(
            "SELECT 1 FROM board_card WHERE card_id = $1 AND project_id = $2");
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(_options.Project);
        if (await cmd.ExecuteScalarAsync(ct) is null)
            throw NotFound(cardId);
        return id;
    }

    /// <summary>UPDATE board_card SET {setClause} for one card; <c>$3</c> is <paramref name="arg"/> when non-null.</summary>
    private async Task ExecCardUpdateAsync(string cardId, string setClause, object? arg, CancellationToken ct)
    {
        var id = ParseId(cardId);
        var fence = ClaimFence.For(id);
        var tokenParam = arg is null ? "$3" : "$4";
        await using var cmd = dataSource.CreateCommand(
            $"UPDATE board_card SET {setClause}, updated_at_utc = NOW() WHERE card_id = $1 AND project_id = $2" +
            (fence is null ? "" : $" AND claim_token = {tokenParam}"));
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(_options.Project);
        if (arg is not null) cmd.Parameters.AddWithValue(arg);
        if (fence is not null) cmd.Parameters.AddWithValue(fence.Token);
        if (await cmd.ExecuteNonQueryAsync(ct) == 0)
            throw await NotFoundOrClaimLostAsync(id, cardId, fence, ct);
    }

    /// <summary>A 0-row write: the card is missing, or (fenced) the claim is no longer this worker's.</summary>
    private async Task<Exception> NotFoundOrClaimLostAsync(long id, string cardId, ClaimFence? fence, CancellationToken ct)
    {
        if (fence is not null)
        {
            await using var chk = dataSource.CreateCommand("SELECT 1 FROM board_card WHERE card_id = $1 AND project_id = $2");
            chk.Parameters.AddWithValue(id);
            chk.Parameters.AddWithValue(_options.Project);
            if (await chk.ExecuteScalarAsync(ct) is not null) return new ClaimLostException(id);
        }
        return NotFound(cardId);
    }

    private async Task InsertCommentAsync(long cardId, string body, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            "INSERT INTO board_comment (card_id, author, body) VALUES ($1, $2, $3)");
        cmd.Parameters.AddWithValue(cardId);
        cmd.Parameters.AddWithValue(_options.AgentUser);
        cmd.Parameters.AddWithValue(body);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task EnsureProjectAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _projectEnsured) == 1) return;
        await using var cmd = dataSource.CreateCommand(
            "INSERT INTO board_project (project_id, name) VALUES ($1, $2) ON CONFLICT (project_id) DO NOTHING");
        cmd.Parameters.AddWithValue(_options.Project);
        cmd.Parameters.AddWithValue(_options.ProjectName ?? _options.Project);
        await cmd.ExecuteNonQueryAsync(ct);
        Volatile.Write(ref _projectEnsured, 1);
    }

    private static BoardCard ReadCard(NpgsqlDataReader r)
    {
        var id = r.GetInt64(0).ToString();
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["issueNumber"] = id };
        var fields = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(r.GetString(6)) ?? [];
        foreach (var (k, v) in fields)
            metadata[k] = v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText();
        if (!r.IsDBNull(7)) metadata["parentCardId"] = r.GetInt64(7).ToString();

        // Typed columns win over any same-named key in fields.
        var cardType = r.IsDBNull(8) ? null : r.GetString(8);
        var priority = r.IsDBNull(9) ? null : r.GetString(9);
        decimal? estimate = r.IsDBNull(10) ? null : r.GetDecimal(10);
        if (cardType is not null) metadata[CardFields.Type] = cardType;
        if (priority is not null) metadata[CardFields.Priority] = priority;
        if (estimate is { } e) metadata[CardFields.Estimate] = CardFields.FormatEstimate(e);

        CardWorking? working = r.IsDBNull(11) ? null
            : new CardWorking(r.GetString(11), r.GetFieldValue<DateTimeOffset>(12), r.GetFieldValue<DateTimeOffset>(13));
        DateTimeOffset? claimedUntil = r.IsDBNull(14) ? null : r.GetFieldValue<DateTimeOffset>(14);
        TimeSpan? remaining = r.IsDBNull(15) ? null : TimeSpan.FromSeconds(r.GetDouble(15));

        return new BoardCard(id, r.GetString(1), r.GetString(2), r.GetString(3), metadata,
            r.GetFieldValue<string[]>(4), r.GetFieldValue<string[]>(5), working, claimedUntil, remaining,
            cardType, priority, estimate, r.GetFieldValue<DateTimeOffset>(16), r.GetString(17));
    }
}
