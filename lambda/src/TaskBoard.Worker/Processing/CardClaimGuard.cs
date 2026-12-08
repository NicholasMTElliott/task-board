using TaskBoard.Board.Claims;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Processing;

/// <summary>
/// DB board only. Makes sure one worker runs a card at a time and that a card a dead worker left in a
/// working column ("Designing", "Reviewing Code", "Running Step", "Merging", …) goes back for a retry.
///
/// <see cref="RunAsync"/> claims the card in place (it must still be in the column it was picked from,
/// with no live claim), renews the lease while the runner works, and releases it afterwards. The step
/// loop claims for itself (it moves the card into its running column as part of the claim), so it is
/// passed through. <see cref="RecoverAbandonedAsync"/> moves cards in working columns with an expired or
/// missing lease back to the column whose IN_PROGRESS transition leads there.
/// </summary>
public sealed class CardClaimGuard(PgCardClaims claims, WorkflowConfig workflowConfig, ILogger<CardClaimGuard> logger,
    TimeSpan? leaseOverride = null)
{
    public const string ClaimedElsewhere = "Claimed by another worker.";
    private readonly TimeSpan _lease = leaseOverride ?? PgCardClaims.DefaultLease;

    private static readonly HashSet<string> ClaimedGateTypes = new(StringComparer.OrdinalIgnoreCase)
        { GateTypes.AgentRun, GateTypes.SystemMerge, GateTypes.ChildrenComplete, GateTypes.StepLoop };

    public async Task<AgentRunResult> RunAsync(BoardCard card, WorkflowState? state, Func<Task<AgentRunResult>> run, CancellationToken ct)
    {
        if (state is null || string.Equals(state.GateType, GateTypes.StepLoop, StringComparison.OrdinalIgnoreCase)
            || !long.TryParse(card.Id, out var id))
            return await run();

        var token = Guid.NewGuid().ToString("N");
        if (!await claims.TryClaimInPlaceAsync(id, card.ColumnId, token, _lease, ct))
        {
            logger.LogInformation("Card {CardId} was claimed by another worker or moved; skipping", card.Id);
            return new AgentRunResult(AgentOutcome.COMPLETE, ClaimedElsewhere);
        }
        await using var hold = claims.Hold(id, token, _lease,
            e => logger.LogWarning(e, "Could not renew the claim on card {CardId}", card.Id));
        return await run();
    }

    public async Task RecoverAbandonedAsync(string projectId, CancellationToken ct)
    {
        foreach (var (working, from) in WorkingColumns())
        {
            if (from.Count != 1)
            {
                logger.LogDebug("Not recovering {Column}: several states lead there ({States})", working, string.Join(", ", from));
                continue;
            }
            foreach (var cardId in await claims.RecoverAbandonedAsync(projectId, working, from.Single(), ct))
                logger.LogWarning("Card {CardId} was left in {Working} by a stopped worker; moved back to {Column}",
                    cardId, working, from.Single());
        }
    }

    /// <summary>Working (IN_PROGRESS) column → the trigger columns that lead to it.</summary>
    internal Dictionary<string, HashSet<string>> WorkingColumns()
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (key, state) in workflowConfig.States)
        {
            if (state.GateType is null || !ClaimedGateTypes.Contains(state.GateType)) continue;
            if (!state.Transitions.TryGetValue(TransitionKeys.InProgress, out var t) || t.Column is not { Length: > 0 } working) continue;
            var trigger = workflowConfig.GetEffectiveColumn(key);
            if (trigger == working) continue;
            if (!map.TryGetValue(working, out var set)) map[working] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(trigger);
        }
        return map;
    }
}
