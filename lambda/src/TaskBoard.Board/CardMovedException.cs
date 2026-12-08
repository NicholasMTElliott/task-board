namespace TaskBoard.Board;

/// <summary>Thrown by <see cref="CardEffect"/> when the card is not in the column the owner was looking at. The decision's transaction rolls back.</summary>
public sealed class CardMovedException(long cardId, string expected, string actual)
    : InvalidOperationException($"Card #{cardId} moved from {expected} to {actual}.")
{
    public long CardId { get; } = cardId;
    public string Expected { get; } = expected;
    public string Actual { get; } = actual;
}

/// <summary>Thrown by <see cref="CardEffect"/> when the agent has open questions: they are answered in the questions form, not by a plain decision.</summary>
public sealed class OpenQuestionsException(long cardId)
    : InvalidOperationException($"Card #{cardId} has open questions.")
{
    public long CardId { get; } = cardId;
}

/// <summary>Thrown when the plan the owner approved is no longer the card's plan (it was re-proposed after they opened it).</summary>
public sealed class PlanChangedException(long cardId)
    : InvalidOperationException($"The plan on card #{cardId} changed.")
{
    public long CardId { get; } = cardId;
}
