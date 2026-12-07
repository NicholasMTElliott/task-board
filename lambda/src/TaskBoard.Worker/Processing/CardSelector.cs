using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Processing;

public sealed record CardSelectionResult(
    BoardCard? Selected,
    IReadOnlyList<SkippedCard> SkippedDueToProviders);

public sealed record SkippedCard(
    BoardCard Card,
    string StateName,
    IReadOnlyList<string> MissingProviders);

public sealed record MultiCardSelectionResult(
    IReadOnlyList<BoardCard> Eligible,
    IReadOnlyList<SkippedCard> SkippedDueToProviders);

public static class CardSelector
{
    public static CardSelectionResult SelectNext(
        IReadOnlyList<BoardCard> cards,
        WorkflowConfig workflowConfig,
        IReadOnlySet<string>? availableProviders = null)
    {
        var (eligible, skippedCards) = FilterAndSort(cards, workflowConfig, availableProviders);

        return eligible.Count == 0
            ? new CardSelectionResult(null, skippedCards)
            : new CardSelectionResult(eligible[0].Card, skippedCards);
    }

    /// <summary>
    /// Returns ALL eligible cards sorted by priority (same logic as <see cref="SelectNext"/>).
    /// Used by <see cref="QueueDrivenRunner"/> to process multiple cards concurrently
    /// and by <see cref="PollingRunner"/> when a <c>DependencyGuard</c> is configured —
    /// the runner walks eligible cards in priority order and picks the first one
    /// whose blockers are all satisfied.
    /// </summary>
    public static MultiCardSelectionResult SelectAll(
        IReadOnlyList<BoardCard> cards,
        WorkflowConfig workflowConfig,
        IReadOnlySet<string>? availableProviders = null)
    {
        var (eligible, skippedCards) = FilterAndSort(cards, workflowConfig, availableProviders);
        return new MultiCardSelectionResult(
            eligible.Select(e => e.Card).ToList(),
            skippedCards);
    }

    private static (List<(BoardCard Card, WorkflowState State, int Position)> Eligible, List<SkippedCard> Skipped)
        FilterAndSort(
            IReadOnlyList<BoardCard> cards,
            WorkflowConfig workflowConfig,
            IReadOnlySet<string>? availableProviders)
    {
        var eligible = new List<(BoardCard Card, WorkflowState State, int Position)>();
        var skippedCards = new List<SkippedCard>();

        for (var i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            var state = workflowConfig.ResolveState(card);
            if (state is null)
                continue;
            if (state.GateType is not (GateTypes.AgentRun or GateTypes.SystemMerge or GateTypes.ChildrenComplete or GateTypes.StepLoop))
                continue;
            // Note: ResolveState already evaluated state.Filters; no separate PassesAll call needed.

            if (availableProviders is not null)
            {
                var required = workflowConfig.GetRequiredProviders(state);
                var missing = required.Except(availableProviders, StringComparer.OrdinalIgnoreCase).ToList();
                if (missing.Count > 0)
                {
                    skippedCards.Add(new SkippedCard(card, state.Name, missing));
                    continue;
                }
            }

            eligible.Add((card, state, i));
        }

        if (eligible.Count > 1)
        {
            var pollingConfig = workflowConfig.Polling;

            eligible.Sort((a, b) =>
            {
                // 1. Pipeline order descending (later stage first)
                var orderCmp = b.State.PipelineOrder.CompareTo(a.State.PipelineOrder);
                if (orderCmp != 0) return orderCmp;

                // 2. Priority rank ascending (lower rank = higher priority)
                var priorityCmp = GetPriorityRank(a.Card, pollingConfig)
                    .CompareTo(GetPriorityRank(b.Card, pollingConfig));
                if (priorityCmp != 0) return priorityCmp;

                // 3. Board position ascending (higher on board first)
                var posCmp = a.Position.CompareTo(b.Position);
                if (posCmp != 0) return posCmp;

                // 4. Issue number ascending (earliest created first)
                var aNum = int.TryParse(a.Card.Id, out var an) ? an : int.MaxValue;
                var bNum = int.TryParse(b.Card.Id, out var bn) ? bn : int.MaxValue;
                return aNum.CompareTo(bNum);
            });
        }

        return (eligible, skippedCards);
    }

    private static int GetPriorityRank(BoardCard card, PollingConfig? pollingConfig)
    {
        if (pollingConfig?.PriorityFieldName is null || pollingConfig.PriorityOrder is null)
            return int.MaxValue;

        var fieldName = pollingConfig.PriorityFieldName.ToLowerInvariant();

        string? value = null;
        if (card.Metadata is not null)
        {
            // gh CLI lowercases field names; do case-insensitive lookup
            foreach (var kvp in card.Metadata)
            {
                if (string.Equals(kvp.Key, fieldName, StringComparison.OrdinalIgnoreCase))
                {
                    value = kvp.Value;
                    break;
                }
            }
        }

        if (value is null)
            return int.MaxValue;

        var index = pollingConfig.PriorityOrder.FindIndex(
            v => string.Equals(v, value, StringComparison.OrdinalIgnoreCase));

        return index < 0 ? int.MaxValue : index;
    }
}
