namespace TaskBoard.Board.Sections;

/// <summary>Agent-written card sections (V36). Owner edits go through <see cref="PgCardSections.WriteOwnerAsync"/> (API only).</summary>
public interface ICardSections
{
    /// <summary>The card's sections ordered by first-write position. Throws <see cref="KeyNotFoundException"/> for a card outside the project.</summary>
    Task<IReadOnlyList<CardSection>> ListAsync(string cardId, CancellationToken ct);

    /// <summary>Sections for several cards, keyed by card id as given. Cards without sections (or outside the project) map to an empty list.</summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<CardSection>>> ListForCardsAsync(IReadOnlyCollection<string> cardIds, CancellationToken ct);

    /// <summary>
    /// Upsert by key: a new key gets <c>position = max + 1</c>; an existing key keeps its position. Content is canonicalized,
    /// <c>\0</c> removed, and cut to <see cref="SectionText.MaxLength"/> with a trailing <c>…(truncated)</c> line.
    /// Returns null (no write) when the content is blank. Under a <c>ClaimFence</c> for this card the write is conditional
    /// on the claim (<see cref="TaskBoard.Board.Claims.ClaimLostException"/> when lost). <paramref name="author"/> = agent display name.
    /// <paramref name="untrusted"/> marks text from an untrusted step; the flag is sticky (stored = old OR new).
    /// </summary>
    Task<CardSection?> WriteAgentAsync(string cardId, string key, string content, string author,
        string? sourceStep, string? runId, CancellationToken ct, bool untrusted = false);
}

public enum OwnerEdit { Saved, Unchanged, NotFound, Stale, Working }

/// <summary><see cref="Section"/> is set for <c>Saved</c> and <c>Unchanged</c>.</summary>
public sealed record OwnerEditResult(OwnerEdit Outcome, CardSection? Section);
