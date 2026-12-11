using System.Security.Cryptography;
using System.Text;
using TaskBoard.Board.Sections;

namespace TaskBoard.Worker.Tests.Helpers;

/// <summary>
/// In-memory <see cref="ICardSections"/> with the same rules as <c>PgCardSections</c>: blank content writes
/// nothing, content is canonicalized, the hash is SHA-256 of the stored UTF-8 text, an upsert keeps the
/// section's position. Not project-scoped (tests use one project).
/// </summary>
public sealed class InMemoryCardSections : ICardSections
{
    private readonly Dictionary<string, List<CardSection>> _byCard = [];

    /// <summary>Every agent write, in order.</summary>
    public List<(string CardId, string Key, string Content, string Author, string? SourceStep, string? RunId)> Writes { get; } = [];

    /// <summary>When set, <see cref="WriteAgentAsync"/> throws it (a failed write must not stop a run).</summary>
    public Exception? FailWith { get; set; }

    public static string HashOf(string storedContent) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(storedContent))).ToLowerInvariant();

    public CardSection Make(string key, string content, int position = 0, string kind = "agent", string by = "seed", string? step = null, bool untrusted = false)
    {
        var stored = SectionText.Canonicalize(content);
        return new CardSection(key, SectionText.Title(key), stored, HashOf(stored), position, by, kind, step, DateTimeOffset.UnixEpoch, untrusted);
    }

    /// <summary>Puts a section on a card as if written earlier (agent) or by the owner (kind <c>owner</c>).</summary>
    public CardSection Seed(string cardId, string key, string content, string kind = "agent", string by = "seed", string? step = null, bool untrusted = false)
    {
        var list = ListOf(cardId);
        var index = list.FindIndex(s => s.Key == key);
        var section = Make(key, content, index >= 0 ? list[index].Position : list.Count == 0 ? 0 : list.Max(s => s.Position) + 1, kind, by, step, untrusted);
        if (index >= 0) list[index] = section; else list.Add(section);
        return section;
    }

    /// <summary>What the API's owner edit does: replaces the content, marks the section as owner-written. The untrusted flag stays.</summary>
    public CardSection OwnerEdit(string cardId, string key, string content) =>
        Seed(cardId, key, content, kind: "owner", by: "owner@example.com", untrusted: Get(cardId, key)?.Untrusted == true);

    public void Delete(string cardId, string key) => ListOf(cardId).RemoveAll(s => s.Key == key);

    public CardSection? Get(string cardId, string key) => ListOf(cardId).FirstOrDefault(s => s.Key == key);

    public Task<IReadOnlyList<CardSection>> ListAsync(string cardId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CardSection>>(ListOf(cardId).OrderBy(s => s.Position).ThenBy(s => s.Key, StringComparer.Ordinal).ToList());

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<CardSection>>> ListForCardsAsync(
        IReadOnlyCollection<string> cardIds, CancellationToken ct)
    {
        var result = new Dictionary<string, IReadOnlyList<CardSection>>();
        foreach (var id in cardIds) result[id] = await ListAsync(id, ct);
        return result;
    }

    public Task<CardSection?> WriteAgentAsync(
        string cardId, string key, string content, string author, string? sourceStep, string? runId, CancellationToken ct,
        bool untrusted = false)
    {
        if (FailWith is not null) throw FailWith;
        if (!SectionText.KeyPattern.IsMatch(key)) throw new ArgumentException($"Section key '{key}' is not valid.");
        if (string.IsNullOrWhiteSpace(content)) return Task.FromResult<CardSection?>(null);

        Writes.Add((cardId, key, content, author, sourceStep, runId));
        var wasUntrusted = Get(cardId, key)?.Untrusted == true;
        return Task.FromResult<CardSection?>(Seed(cardId, key, content, "agent", author, sourceStep, untrusted: untrusted || wasUntrusted));
    }

    private List<CardSection> ListOf(string cardId)
    {
        if (!_byCard.TryGetValue(cardId, out var list)) _byCard[cardId] = list = [];
        return list;
    }
}
