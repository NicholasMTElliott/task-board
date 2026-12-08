using TaskBoard.Board.Claims;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Processing;

/// <summary>Claims a card for the duration of a run. Every run of a card goes through one.</summary>
public interface ICardClaimGuard
{
    Task<AgentRunResult> RunAsync(BoardCard card, WorkflowState? state,
        Func<CancellationToken, Task<AgentRunResult>> run, CancellationToken ct);
}

/// <summary>
/// DB board only. Makes sure one worker runs a card at a time, for every gate type that runs work
/// (agent_run, system_merge, children_complete, step_loop).
///
/// <see cref="RunAsync"/> claims the card where it is (it must still be in the column it was picked from,
/// with no live claim). The card is not moved: the live claim is the "working" flag. The lease is renewed
/// while the runner works and released afterwards. There is no recovery pass: a dead worker's lease runs
/// out and the next pickup claims the card again. That takeover also stops the old worker's containers
/// (<see cref="IContainerReaper"/>) so the retry does not share the worktree with a running agent.
///
/// If the lease is lost while the run is going (another worker took the card), the token handed to the run
/// is cancelled. The cancelled run skips its transitions, and the result reads as "claimed elsewhere".
/// </summary>
public sealed class CardClaimGuard(PgCardClaims claims, AgentIdentity identity, ILogger<CardClaimGuard> logger,
    IContainerReaper? reaper = null, TimeSpan? leaseOverride = null) : ICardClaimGuard
{
    public const string ClaimedElsewhere = "Claimed by another worker.";
    private readonly TimeSpan _lease = leaseOverride ?? PgCardClaims.DefaultLease;

    public async Task<AgentRunResult> RunAsync(BoardCard card, WorkflowState? state,
        Func<CancellationToken, Task<AgentRunResult>> run, CancellationToken ct)
    {
        if (state is null || !long.TryParse(card.Id, out var id))
            throw new InvalidOperationException(
                $"Card {card.Id} cannot be claimed (no workflow state, or not a DB-board card). A card must never run unclaimed.");

        var token = Guid.NewGuid().ToString("N");
        var claim = await claims.TryClaimAsync(id, card.ColumnId, token, identity.DisplayName, _lease, ct);
        if (!claim.Won)
        {
            logger.LogInformation("Card {CardId} was claimed by another worker or moved; skipping", card.Id);
            return new AgentRunResult(AgentOutcome.COMPLETE, ClaimedElsewhere);
        }

        using var lost = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Hold starts before the reaper runs, so the lease keeps renewing while containers are removed.
        await using var hold = claims.Hold(id, token, _lease, e =>
        {
            if (e is null)
            {
                logger.LogWarning("Card {CardId}: the claim was lost; cancelling this run", card.Id);
                try { lost.Cancel(); } catch (ObjectDisposedException) { }
            }
            else logger.LogWarning(e, "Could not renew the claim on card {CardId}", card.Id);
        });

        // Every write this run makes to the card is conditional on still holding this token (ClaimFence).
        using var fence = ClaimFence.Enter(id, token);
        try
        {
            if (claim.TookOverFrom is { } previous)
            {
                logger.LogWarning("Card {CardId}: took over from {Previous}, whose lease ran out", card.Id, previous);
                if (reaper is not null)
                    await reaper.StopCardContainersAsync(card.Id, claim.ClaimedAtUtc ?? DateTime.UtcNow, lost.Token);
            }
            return await run(lost.Token);
        }
        catch (ClaimLostException)
        {
            logger.LogWarning("Card {CardId}: a write was refused because another worker holds the claim; stopping", card.Id);
            try { lost.Cancel(); } catch (ObjectDisposedException) { }
            return new AgentRunResult(AgentOutcome.COMPLETE, ClaimedElsewhere);
        }
        catch (OperationCanceledException) when (lost.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Card {CardId}: run stopped because another worker took the card", card.Id);
            return new AgentRunResult(AgentOutcome.COMPLETE, ClaimedElsewhere);
        }
    }
}
