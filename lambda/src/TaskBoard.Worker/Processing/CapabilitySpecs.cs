using TaskBoard.Board.Capabilities;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Processing;

/// <summary>
/// What a card in a workflow state needs from a worker (P4-2, A1): the union of the implicit requirements of the providers it
/// can run, <c>requires</c> on every role the state uses, and <c>requires</c> on the state. Fallback roles are not included.
/// Candidates, slots, evaluators, the gate check and optional steps all count (deliberately stricter than quota's chain rule:
/// a worker that can't run one candidate would produce a different result than the others). The merge resolver is excluded.
/// The API builds the same list from the JSON (<c>WorkflowColumns</c>); a parity test keeps them equal.
/// </summary>
public static class CapabilitySpecs
{
    public static IReadOnlyList<Requirement> For(WorkflowConfig config, WorkflowState state)
    {
        var providers = new List<string?>();
        var lists = new List<IReadOnlyList<string>?>();

        void Role(string? key, bool withProvider)
        {
            if (key is null || !config.Roles.TryGetValue(key, out var role)) return;
            if (withProvider) providers.Add(role.Provider);
            lists.Add(role.Requires);
        }

        foreach (var step in state.Steps ?? [])
        {
            var slots = step.GetEffectiveSlots();
            if (slots.Count > 0)
            {
                Role(step.Role, withProvider: false);
                foreach (var slot in slots)
                {
                    foreach (var c in slot.Candidates) providers.Add(c.Provider);
                    if (slot.Evaluator is { } ev) Role(ev.Role, withProvider: true);
                }
            }
            else Role(step.Role, withProvider: true);
        }
        if (state.GateCheck is not null) Role(state.GateCheck.Role, withProvider: true);
        foreach (var opt in state.OptionalSteps ?? []) Role(opt.Role, withProvider: true);

        lists.Add(state.Requires);
        return Requirements.Compose(providers, lists, stepLoop: string.Equals(state.GateType, GateTypes.StepLoop, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The requirements of one role alone (its provider and its <c>requires</c>), for judging a fallback.</summary>
    public static IReadOnlyList<Requirement> ForRole(WorkflowRole role) =>
        Requirements.Compose([role.Provider], [role.Requires], stepLoop: false);
}
