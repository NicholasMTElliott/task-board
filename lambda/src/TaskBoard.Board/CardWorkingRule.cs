namespace TaskBoard.Board;

/// <summary>
/// SQL for "is a worker running this card right now" (V35). One definition so every reader and every
/// owner-side move agrees. A card is working while its claim lease is live AND it is still in the column
/// the claim was taken in; a card that was moved on, or whose claim was cleared by an owner move, is not.
/// Uses DB time only. Both fragments are never NULL, so they are safe under <c>AND</c>/<c>NOT</c>.
/// </summary>
public static class CardWorkingRule
{
    private const string Inner =
        "(claim_token IS NOT NULL AND claim_expires_utc > NOW() AND column_name = claimed_column)";

    /// <summary>True while a worker runs the card in place. Unqualified column names: use in a single-table statement.</summary>
    public const string Working = Inner + " IS TRUE";

    /// <summary>The negation, for conditional moves: <c>WHERE … AND {NotWorking}</c>.</summary>
    public const string NotWorking = Inner + " IS NOT TRUE";

    /// <summary>True for any live lease, whatever column the card is in (the lock itself).</summary>
    public const string LiveClaim = "(claim_token IS NOT NULL AND claim_expires_utc > NOW()) IS TRUE";
}

/// <summary>Thrown by <see cref="CardEffect"/> when an owner decision would move a card a worker is running. The decision's transaction rolls back.</summary>
public sealed class CardWorkingException(long cardId)
    : InvalidOperationException($"An agent is working on card #{cardId}. Wait for it to finish.")
{
    public long CardId { get; } = cardId;
}

/// <summary>Result of <c>DbTaskBoardClient.MoveUnlessWorkingAsync</c>.</summary>
public enum MoveOutcome { Moved, Working, NotFound }
