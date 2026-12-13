using TaskBoard.Board.Quota;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Processing;

/// <summary>
/// Builds the <see cref="QuotaStateSpec"/> of a workflow state (P4-3): every role the state can run, with the family it draws
/// on and its fallbacks. Primary providers only decide the hold; a fallback never does.
/// </summary>
public static class QuotaSpecs
{
    /// <param name="canRunFallback">P4-2 (H3): a fallback this worker cannot run is left out, so a card whose only fallback is one of those is held.</param>
    public static QuotaStateSpec For(WorkflowConfig config, WorkflowState state, Func<WorkflowRole, RoleFallback, bool>? canRunFallback = null)
    {
        var roles = new List<QuotaRoleSpec>();

        void AddRole(string roleKey, string use = "main")
        {
            if (!config.Roles.TryGetValue(roleKey, out var role)) return;
            var family = QuotaFamily.Of(role.Provider);
            var usable = (role.Fallbacks ?? []).Where(f => canRunFallback?.Invoke(role, f) ?? true).ToList();
            roles.Add(new QuotaRoleSpec(roleKey, family is null ? [] : [family], role.EffectiveOnQuotaOut,
                usable.Select(f => QuotaFamily.Of(f.Provider)).ToList(), Use: use,
                FallbackProviders: usable.Select(f => (string?)f.Provider).ToList()));
        }

        foreach (var step in state.Steps ?? [])
        {
            var slots = step.GetEffectiveSlots();
            if (slots.Count > 0)
            {
                // Slots and candidates are their own fallback: held only when every family in the chain is out.
                var candidateFamilies = slots.SelectMany(s => s.Candidates).Select(c => QuotaFamily.Of(c.Provider)).ToList();
                var families = candidateFamilies.Where(f => f is not null).Select(f => f!).Distinct(StringComparer.Ordinal).ToList();
                // A candidate on a provider with no quota (a local model) can always run: the chain is never held.
                roles.Add(new QuotaRoleSpec(step.Role, families, QuotaPolicy.Wait, [], Chain: true,
                    QuotaFree: candidateFamilies.Any(f => f is null)));
                foreach (var ev in slots.Select(s => s.Evaluator).Where(e => e is not null))
                    AddRole(ev!.Role, "evaluator");
            }
            else AddRole(step.Role);
        }

        if (state.GateCheck is not null) AddRole(state.GateCheck.Role);
        foreach (var opt in state.OptionalSteps ?? []) AddRole(opt.Role);
        if (string.Equals(state.GateType, GateTypes.SystemMerge, StringComparison.OrdinalIgnoreCase)
            && config.MergeResolution is { } merge)
            AddRole(merge.Role, "merge");

        return new QuotaStateSpec(state.Name, roles);
    }

    /// <summary>
    /// The families a state's roles draw on, for deciding which quota rows to load: primaries (they decide the hold) AND fallbacks
    /// (a fallback whose account is out is not a usable way out, so a swap must never land on it).
    /// </summary>
    public static IReadOnlyList<string> Families(WorkflowConfig config) =>
        config.States.Values.SelectMany(s => For(config, s).Roles)
            .SelectMany(r => r.Families.Concat(r.FallbackFamilies.Where(f => f is not null).Select(f => f!)))
            .Distinct(StringComparer.Ordinal).ToList();
}
