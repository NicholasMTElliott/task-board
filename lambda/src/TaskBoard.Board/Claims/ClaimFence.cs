namespace TaskBoard.Board.Claims;

/// <summary>
/// The claim a run holds on one card. <see cref="Enter"/> sets it for the current async flow; the DB board client
/// and card events then make every write to THAT card conditional on <c>claim_token = Token</c>, so a worker whose
/// lease was taken over cannot move the card, edit it or log events after the takeover (<see cref="ClaimLostException"/>).
/// Writes to other cards (a parent's progress, created children) are not fenced.
/// </summary>
public sealed record ClaimFence(long CardId, string Token)
{
    private static readonly AsyncLocal<ClaimFence?> Slot = new();

    private int _resourceAcquired;

    /// <summary>
    /// True once any call of this run has taken a resource lease (P4-4, H1). Only the run's FIRST acquisition waits a bounded
    /// time; once any call of the run holds a slot, a sibling that has to wait keeps waiting (a timeout there would kill the run).
    /// Shared by every async flow of the run, because the fence object is.
    /// </summary>
    public bool ResourceAcquired => Volatile.Read(ref _resourceAcquired) == 1;

    public void MarkResourceAcquired() => Volatile.Write(ref _resourceAcquired, 1);

    public static ClaimFence? Current => Slot.Value;

    /// <summary>The fence that applies to <paramref name="cardId"/>, if any.</summary>
    public static ClaimFence? For(long cardId) => Slot.Value is { } f && f.CardId == cardId ? f : null;

    public static IDisposable Enter(long cardId, string token)
    {
        var previous = Slot.Value;
        Slot.Value = new ClaimFence(cardId, token);
        return new Scope(previous);
    }

    private sealed class Scope(ClaimFence? previous) : IDisposable
    {
        public void Dispose() => Slot.Value = previous;
    }
}

/// <summary>
/// A fenced write was refused because the card's claim is no longer this worker's. It is a cancellation: runners
/// stop without further transitions or events, and the next pickup carries on.
/// </summary>
public sealed class ClaimLostException(long cardId)
    : OperationCanceledException($"The claim on card #{cardId} is no longer held by this worker.")
{
    public long CardId { get; } = cardId;
}
