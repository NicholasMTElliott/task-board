using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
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

    private const string CardColumns =
        "card_id, title, body, column_name, labels, assignees, fields::text, parent_card_id";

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
                boardId, _options.Project);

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

    public Task UpdateCardBodyAsync(string cardId, string body, CancellationToken cancellationToken) =>
        ExecCardUpdateAsync(cardId, "body = $3", body, cancellationToken);

    public async Task MoveCardToColumnAsync(string cardId, string columnId, CancellationToken cancellationToken)
    {
        await ExecCardUpdateAsync(cardId, "column_name = $3", columnId, cancellationToken);
        logger.LogInformation("Moved card #{CardId} → {Column}", cardId, columnId);
    }

    public async Task UpsertAgentCommentAsync(string cardId, string commentBody, string commentMarker, CancellationToken cancellationToken)
    {
        var id = await RequireCardAsync(cardId, cancellationToken);
        await using var cmd = dataSource.CreateCommand(
            """
            WITH hit AS (
                SELECT comment_id FROM board_comment
                WHERE card_id = $1 AND author_kind = 'agent' AND strpos(body, $3) > 0
                ORDER BY comment_id DESC LIMIT 1)
            UPDATE board_comment SET body = $2, updated_at_utc = NOW()
            WHERE comment_id IN (SELECT comment_id FROM hit)
            """);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(commentBody);
        cmd.Parameters.AddWithValue(commentMarker);
        if (await cmd.ExecuteNonQueryAsync(cancellationToken) == 0)
            await InsertCommentAsync(id, commentBody, cancellationToken);
    }

    public async Task AppendAgentCommentAsync(string cardId, string commentBody, CancellationToken cancellationToken)
    {
        var id = await RequireCardAsync(cardId, cancellationToken);
        await InsertCommentAsync(id, commentBody, cancellationToken);
    }

    public async Task DeleteAgentCommentsByMarkerAsync(string cardId, string markerSubstring, CancellationToken cancellationToken)
    {
        var id = await RequireCardAsync(cardId, cancellationToken);
        await using var cmd = dataSource.CreateCommand(
            "DELETE FROM board_comment WHERE card_id = $1 AND author_kind = 'agent' AND strpos(body, $2) > 0");
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(markerSubstring);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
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
        await EnsureProjectAsync(cancellationToken);

        long? parentId = null;
        if (request.ParentCardId is not null)
            parentId = await RequireCardAsync(request.ParentCardId, cancellationToken);

        // Mirrors GitHubProjectsClient: CardType arrives as the full type label (e.g. "type:task").
        var labels = new List<string>();
        if (!string.IsNullOrEmpty(request.CardType)) labels.Add(request.CardType);
        if (request.Labels is not null) labels.AddRange(request.Labels);

        await using var cmd = dataSource.CreateCommand(
            """
            INSERT INTO board_card (project_id, title, body, column_name, parent_card_id, labels, fields)
            VALUES ($1, $2, $3, $4, $5, $6, $7::jsonb)
            RETURNING card_id
            """);
        cmd.Parameters.AddWithValue(_options.Project);
        cmd.Parameters.AddWithValue(request.Title);
        cmd.Parameters.AddWithValue(request.Body);
        cmd.Parameters.AddWithValue(request.TargetColumn ?? _options.DefaultColumn);
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)parentId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bigint });
        cmd.Parameters.Add(new NpgsqlParameter { Value = labels.Distinct().ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(request.FieldValues ?? new Dictionary<string, string>()));
        var newId = (long)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        logger.LogInformation("Created card #{CardId} '{Title}' in {Column}", newId, request.Title, request.TargetColumn ?? _options.DefaultColumn);
        return newId.ToString();
    }

    public Task AddLabelAsync(string cardId, string labelName, CancellationToken cancellationToken) =>
        ExecCardUpdateAsync(cardId,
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
        var id = ParseId(cardId);
        await using var cmd = dataSource.CreateCommand(
            "UPDATE board_card SET fields = fields || jsonb_build_object($3::text, $4::text), updated_at_utc = NOW() WHERE card_id = $1 AND project_id = $2");
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(_options.Project);
        cmd.Parameters.AddWithValue(fieldName);
        cmd.Parameters.AddWithValue(value);
        if (await cmd.ExecuteNonQueryAsync(cancellationToken) == 0)
            throw NotFound(cardId);
    }

    public Task ClearFieldAsync(string cardId, string fieldName, CancellationToken cancellationToken) =>
        ExecCardUpdateAsync(cardId, "fields = fields - $3", fieldName, cancellationToken);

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
    private async Task ExecCardUpdateAsync(string cardId, string setClause, string? arg, CancellationToken ct)
    {
        var id = ParseId(cardId);
        await using var cmd = dataSource.CreateCommand(
            $"UPDATE board_card SET {setClause}, updated_at_utc = NOW() WHERE card_id = $1 AND project_id = $2");
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(_options.Project);
        if (arg is not null) cmd.Parameters.AddWithValue(arg);
        if (await cmd.ExecuteNonQueryAsync(ct) == 0)
            throw NotFound(cardId);
    }

    private async Task InsertCommentAsync(long cardId, string body, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            "INSERT INTO board_comment (card_id, author, body, author_kind) VALUES ($1, $2, $3, $4)");
        cmd.Parameters.AddWithValue(cardId);
        cmd.Parameters.AddWithValue(_options.AgentUser);
        cmd.Parameters.AddWithValue(body);
        cmd.Parameters.AddWithValue(_options.CommentAuthorKind);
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

        return new BoardCard(id, r.GetString(1), r.GetString(2), r.GetString(3), metadata,
            r.GetFieldValue<string[]>(4), r.GetFieldValue<string[]>(5));
    }
}
