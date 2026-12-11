using TaskBoard.Board.Events;

namespace TaskBoard.Worker.Tests.Helpers;

/// <summary>
/// In-memory <see cref="ICardEvents"/> for tests. Keeps events per card in write order, with the same
/// replace semantics as <c>PgCardEvents</c>: an event with a <c>ReplaceKey</c> replaces the earlier
/// one with the same key on the same card and moves to the bottom.
/// </summary>
public sealed class FakeCardEvents : ICardEvents
{
    private readonly List<CardEventRecord> _records = [];
    private long _nextId = 1;

    /// <summary>Every event as written, including ones later replaced.</summary>
    public List<CardEvent> Added { get; } = [];

    /// <summary>Current events (after replacement), oldest first.</summary>
    public IReadOnlyList<CardEventRecord> All => _records;

    public Task AddAsync(CardEvent e, CancellationToken ct)
    {
        lock (_records)
        {
            Added.Add(e);
            if (e.ReplaceKey is not null)
            {
                var existing = _records.FirstOrDefault(r => r.ReplaceKey == e.ReplaceKey && CardOf(r) == e.CardId);
                var existingFinal = existing is not null && existing.Data.GetValueOrDefault(CardEventData.FinalKey) == CardEventData.True;
                var newFinal = e.Data?.GetValueOrDefault(CardEventData.FinalKey) == CardEventData.True;
                if (existingFinal && !newFinal) return Task.CompletedTask; // mirrors PgCardEvents
            }
            if (e.ReplaceKey is not null)
                _records.RemoveAll(r => r.ReplaceKey == e.ReplaceKey && CardOf(r) == e.CardId);
            var id = _nextId++;
            var data = e.Data ?? new Dictionary<string, string>();
            _records.Add(new CardEventRecord(id, e.Kind, e.State, e.Step, e.RunId, e.Outcome, e.Attempt,
                "aiboard-agent", e.Body, new Dictionary<string, string>(data),
                DateTimeOffset.UnixEpoch.AddSeconds(id), e.ReplaceKey, e.Untrusted));
            _cards[id] = e.CardId;
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<CardEventRecord>> ListAsync(string cardId, CancellationToken ct)
    {
        lock (_records)
            return Task.FromResult<IReadOnlyList<CardEventRecord>>(
                _records.Where(r => CardOf(r) == cardId).ToList());
    }

    /// <summary>Seeds an event as if the worker had written it earlier.</summary>
    public FakeCardEvents With(CardEvent e)
    {
        AddAsync(e, CancellationToken.None).GetAwaiter().GetResult();
        return this;
    }

    public IEnumerable<CardEvent> OfKind(string kind) => Added.Where(e => e.Kind == kind);

    private readonly Dictionary<long, string> _cards = [];
    private string CardOf(CardEventRecord r) => _cards[r.Id];
}
