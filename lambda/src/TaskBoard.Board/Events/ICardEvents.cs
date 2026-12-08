namespace TaskBoard.Board.Events;

/// <summary>The worker's run log for a card. People's comments are not here; see <c>ITaskBoardClient.GetCardCommentsAsync</c>.</summary>
public interface ICardEvents
{
    /// <summary>Appends the event, or replaces the earlier one when <see cref="CardEvent.ReplaceKey"/> is set. Throws <see cref="KeyNotFoundException"/> for a card outside the project.</summary>
    Task AddAsync(CardEvent e, CancellationToken ct);

    /// <summary>All events for the card ordered by created_at_utc, event_id. Throws <see cref="KeyNotFoundException"/> for a card outside the project.</summary>
    Task<IReadOnlyList<CardEventRecord>> ListAsync(string cardId, CancellationToken ct);
}
