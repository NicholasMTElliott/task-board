namespace TaskBoard.Board.Events;

/// <summary>Drops writes, lists nothing. Default for optional constructor parameters.</summary>
public sealed class NullCardEvents : ICardEvents
{
    public static readonly NullCardEvents Instance = new();

    public Task AddAsync(CardEvent e, CancellationToken ct) => Task.CompletedTask;

    public Task<IReadOnlyList<CardEventRecord>> ListAsync(string cardId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CardEventRecord>>([]);
}
