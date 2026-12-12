namespace TaskBoard.Worker.Clients;

/// <summary>
/// Request object for creating a new card on the board.
/// Used by both ad-hoc creation and structured generation (generationConfig on steps).
/// Config-specified values take precedence over agent-specified front matter values.
/// <c>CardType</c> is the type key (<c>story</c>, lower-cased), not a label.
/// Keys <c>type</c>, <c>priority</c>, <c>estimate</c> in <c>FieldValues</c> (any case) go to their columns; <c>CardType</c> wins over a <c>type</c> key.
/// A label starting <c>type:</c> is refused.
/// </summary>
public sealed record CreateCardRequest(
    string Title,
    string Body,
    string? ParentCardId = null,
    string? CardType = null,
    string? TargetColumn = null,
    IReadOnlyList<string>? Labels = null,
    IReadOnlyDictionary<string, string>? FieldValues = null);

/// <summary>
/// Provider-agnostic interface for task board operations.
/// Implementation: DbTaskBoardClient (tests use NSubstitute).
/// </summary>
public interface ITaskBoardClient
{
    Task<BoardCard> GetCardAsync(string cardId, CancellationToken cancellationToken);
    Task<IReadOnlyList<BoardCard>> GetBoardCardsAsync(string boardId, CancellationToken cancellationToken, IReadOnlyList<string>? excludeStatuses = null);
    Task MoveCardToColumnAsync(string cardId, string columnId, CancellationToken cancellationToken);

    /// <summary>
    /// Conversation only: what people wrote on the card, oldest first. Run output lives in
    /// <c>TaskBoard.Board.Events.ICardEvents</c>; the worker has no comment-writing API.
    /// </summary>
    Task<IReadOnlyList<CardComment>> GetCardCommentsAsync(string cardId, CancellationToken cancellationToken);

    // ── Card creation ─────────────────────────────────────────────────────────
    /// <summary>Creates a new card on the board and returns its ID.</summary>
    Task<string> CreateCardAsync(CreateCardRequest request, CancellationToken cancellationToken);

    // ── Label operations ─────────────────────────────────────────────────────
    Task AddLabelAsync(string cardId, string labelName, CancellationToken cancellationToken);
    Task RemoveLabelAsync(string cardId, string labelName, CancellationToken cancellationToken);

    // ── Assignee operations ──────────────────────────────────────────────────
    Task AssignAsync(string cardId, string username, CancellationToken cancellationToken);
    /// <param name="username">If null, removes all assignees.</param>
    Task UnassignAsync(string cardId, string? username, CancellationToken cancellationToken);

    // ── Custom field operations ──────────────────────────────────────────────
    Task SetFieldAsync(string cardId, string fieldName, string value, CancellationToken cancellationToken);
    Task ClearFieldAsync(string cardId, string fieldName, CancellationToken cancellationToken);

    // ── Identity ─────────────────────────────────────────────────────────────
    /// <summary>
    /// Returns the username of the currently authenticated agent for this board provider.
    /// Used to resolve {{agent}} template variables in transition actions.
    /// Returns the configured override username if one is set; otherwise resolves from the
    /// configured AgentUser.
    /// </summary>
    Task<string> GetCurrentUserAsync(CancellationToken cancellationToken);
}

public sealed record CardComment(
    string Author,
    string Body,
    DateTimeOffset CreatedAt);

public sealed record BoardCard(
    string Id,
    string Title,
    string Body,
    string ColumnId,
    IReadOnlyDictionary<string, string>? Metadata = null,
    IReadOnlyList<string>? Labels = null,
    IReadOnlyList<string>? Assignees = null,
    CardWorking? Working = null,
    DateTimeOffset? ClaimedUntil = null,
    TimeSpan? ClaimRemaining = null,
    string? CardType = null,
    string? Priority = null,
    decimal? Estimate = null,
    // When the card entered its current column; set by a database trigger on moves only (V38).
    DateTimeOffset? ColumnEnteredAt = null,
    // Who created the card (V42): "owner" (a person, through the API) or "agent" (the worker, generated child tasks).
    string CreatedKind = "owner");

/// <summary>A worker is running this card in place: live claim, card still in the column it was claimed in (V35). Display and 409 only.</summary>
public sealed record CardWorking(string By, DateTimeOffset Since, DateTimeOffset Until);
