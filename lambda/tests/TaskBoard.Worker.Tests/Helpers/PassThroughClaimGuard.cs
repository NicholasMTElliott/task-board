using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;

namespace TaskBoard.Worker.Tests.Helpers;

/// <summary>Claim guard for tests that have no database: runs the card without claiming it.</summary>
internal sealed class PassThroughClaimGuard : ICardClaimGuard
{
    /// <summary>Ids of the cards the polling runner handed over for a run, in order.</summary>
    public List<string> Dispatched { get; } = [];

    public Task<AgentRunResult> RunAsync(BoardCard card, WorkflowState? state,
        Func<CancellationToken, Task<AgentRunResult>> run, CancellationToken ct)
    {
        lock (Dispatched) Dispatched.Add(card.Id);
        return run(ct);
    }
}
