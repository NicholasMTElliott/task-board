using TaskBoard.Board.Quota;

namespace TaskBoard.Board.Capabilities;

/// <summary>
/// One role a state uses, as the requirement union sees it. <see cref="Provider"/> null = it adds no provider requirements (a slot
/// step's own role: its candidates carry the providers). <see cref="Swappable"/>: a main role that quota may move to a fallback.
/// </summary>
public sealed record CapabilityRole(string Name, string? Provider, IReadOnlyList<string>? Requires, bool Swappable = false);

/// <summary>
/// What a state needs from a worker, kept in parts so the quota substitution can change one role's provider (P4-2, A1, H3). The
/// worker builds it from the workflow model and the API from the JSON; a parity test keeps the two equal.
/// </summary>
public sealed record CapabilityStateSpec(
    IReadOnlyList<CapabilityRole> Roles,
    IReadOnlyList<string?> ExtraProviders,
    IReadOnlyList<string>? StateRequires,
    bool StepLoop)
{
    /// <summary>The union. <paramref name="providerSwaps"/>: role name to the fallback provider it runs on this pickup.</summary>
    public IReadOnlyList<Requirement> Compose(IReadOnlyDictionary<string, string?>? providerSwaps = null)
    {
        var providers = new List<string?>(ExtraProviders);
        foreach (var r in Roles)
            providers.Add(r.Swappable && providerSwaps is not null && providerSwaps.TryGetValue(r.Name, out var swapped) ? swapped : r.Provider);
        return Requirements.Compose(providers, Roles.Select(r => r.Requires).Append(StateRequires), StepLoop);
    }
}

/// <summary>
/// The requirement set a particular worker must meet, given what quota says (P4-2, H3): when quota moves a role to its fallback,
/// that role needs the fallback's provider instead of its own, and a fallback this worker cannot run is not a way out. Pure, shared
/// by the worker's gate and the API, so a worker that can only run the fallback (Codex but not Claude) is judged against the fallback.
/// </summary>
public static class EffectiveNeeds
{
    /// <summary>Whether <paramref name="caps"/> can run a fallback: its provider's implicit requirements plus the role's own. Unknown = able.</summary>
    public static bool CanRunFallback(WorkerCapabilities caps, string? provider, IReadOnlyList<string> roleRequires) =>
        caps.IsUnknown || CapabilityMatch.Missing(Requirements.Compose([provider], [roleRequires], stepLoop: false), caps).Count == 0;

    /// <summary>
    /// The needs of <paramref name="need"/> for this worker and the quota spec built for it (fallbacks it cannot run left out).
    /// <paramref name="quotaFor"/> null (no quota data) = the plain primary needs.
    /// </summary>
    public static (IReadOnlyList<Requirement> Needs, QuotaStateSpec? Quota) For(
        CapabilityStateSpec need, WorkerCapabilities caps,
        Func<Func<string?, IReadOnlyList<string>, bool>, QuotaStateSpec>? quotaFor,
        QuotaSnapshot? snapshot, QuotaDecisionView? decision, DateTime columnEnteredUtc)
    {
        if (quotaFor is null) return (need.Compose(), null);
        var spec = quotaFor((provider, requires) => CanRunFallback(caps, provider, requires));
        if (snapshot is null || snapshot.IsEmpty) return (need.Compose(), spec);
        var swaps = QuotaGate.Swaps(spec, snapshot, decision, columnEnteredUtc);
        return (need.Compose(swaps.ToDictionary(s => s.Key, s => s.Value.FallbackProvider, StringComparer.Ordinal)), spec);
    }
}
