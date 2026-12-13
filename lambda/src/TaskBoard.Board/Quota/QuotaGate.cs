namespace TaskBoard.Board.Quota;

/// <summary>
/// The one hold rule (P4-3), pure: the worker uses it to skip cards and the API to show them, so they cannot disagree.
/// <list type="table">
/// <item>Out: hold (an owner may be asked, see below). ProbeFree: run the PRIMARY (it is the probe), any policy.
/// ProbeTaken: hold, or run the fallback under policy <c>substitute</c>.</item>
/// </list>
/// A state is held when some blocked family has a role that cannot go to a fallback: <c>wait</c> and <c>ask</c> roles, and
/// <c>substitute</c> roles with no usable fallback. A usable fallback is on another family that is not blocked, or on none.
/// <c>CanSubstitute</c> is true only when EVERY role of the state on that family has one; only then is the owner asked
/// (policy <c>ask</c>) or offered "use the alternative". A chain (slots or candidates) is held only when every family of
/// it is blocked, and never substitutes: slots are their own fallback.
/// </summary>
public static class QuotaGate
{
    public static QuotaVerdict Evaluate(
        QuotaStateSpec spec, QuotaSnapshot snapshot, QuotaDecisionView? decision, DateTime columnEnteredUtc)
    {
        if (snapshot.IsEmpty) return QuotaVerdict.Free;

        QuotaHold? hold = null;
        var ownerSubstitute = new HashSet<string>(StringComparer.Ordinal);

        // Chains: held only when every family of a chain is blocked.
        foreach (var chain in spec.Roles.Where(r => r.Chain && r.Families.Count > 0 && !r.QuotaFree))
        {
            if (chain.Families.All(snapshot.Blocked))
            {
                var f = chain.Families[0];
                hold ??= MakeHold(snapshot.ByFamily[f], QuotaPolicy.Wait, needsOwner: false, canSubstitute: false, null, null);
            }
        }

        // The merge resolver is needed only on a conflict: a quota never holds a card for it (the per-card defer covers it).
        var simple = spec.Roles.Where(r => !r.Chain && r.Families.Count == 1 && r.Use != "merge").ToList();
        foreach (var family in simple.Select(r => r.Families[0]).Distinct(StringComparer.Ordinal))
        {
            if (!snapshot.Blocked(family)) continue; // Ok or ProbeFree: the primary runs
            var onFamily = simple.Where(r => r.Families[0] == family).ToList();

            bool Usable(QuotaRoleSpec r) => FirstUsable(r, family, snapshot) is not null || HasQuotaFreeFallback(r, family);
            var canSubstitute = onFamily.All(Usable);
            var mustHold = onFamily.Any(r => !(r.Policy == QuotaPolicy.Substitute && Usable(r)));

            var valid = decision is not null && snapshot.ByFamily.TryGetValue(family, out var st)
                && decision.Provider == family && st.OutSinceUtc is { } since && Same(decision.EpisodeUtc, since)
                && decision.StateName == spec.StateName && Same(decision.ColumnEnteredUtc, columnEnteredUtc);

            if (valid && decision!.Choice == "substitute" && canSubstitute)
            {
                ownerSubstitute.Add(family);
                continue; // not held for this family: the owner chose the alternative
            }
            if (!mustHold) continue; // every role goes to its fallback by policy

            var ask = canSubstitute && onFamily.Any(r => r.Policy == QuotaPolicy.Ask);
            var decided = valid && decision!.Choice == "wait" ? "wait" : null;
            var sub = canSubstitute ? SubstituteName(onFamily[0], family, snapshot) : null;
            hold ??= MakeHold(snapshot.ByFamily[family], ask ? QuotaPolicy.Ask : QuotaPolicy.Wait,
                needsOwner: ask && decided is null, canSubstitute, sub, decided);
        }

        return hold is null && ownerSubstitute.Count == 0 ? QuotaVerdict.Free : new QuotaVerdict(hold, ownerSubstitute);
    }

    /// <summary>
    /// Which main roles run on their fallback this pickup (P4-2: the worker's capability gate and the API use it to work out what a
    /// substituted card needs from a machine). The spec is the one built for THAT worker (fallbacks it cannot run left out). Pure:
    /// nothing is consumed, so an owner's choice is judged, not used up. Evaluators and merge resolvers are never swapped.
    /// </summary>
    public static IReadOnlyDictionary<string, PlannedSwap> Swaps(
        QuotaStateSpec spec, QuotaSnapshot snapshot, QuotaDecisionView? decision, DateTime columnEnteredUtc)
    {
        var swaps = new Dictionary<string, PlannedSwap>(StringComparer.Ordinal);
        if (snapshot.IsEmpty) return swaps;
        var verdict = Evaluate(spec, snapshot, decision, columnEnteredUtc);
        foreach (var role in spec.Roles.Where(r => !r.Chain && r.Families.Count == 1 && r.Use == "main"))
        {
            if (swaps.ContainsKey(role.Name)) continue;
            var family = role.Families[0];
            var reason = verdict.OwnerSubstitute.Contains(family) ? "owner" : SubstitutesByPolicy(role, snapshot) ? "policy" : null;
            if (reason is null) continue;
            var index = role.FallbackFamilies.ToList().FindIndex(f => f != family && (f is null || !snapshot.Blocked(f)));
            if (index < 0) continue;
            swaps[role.Name] = new PlannedSwap(role.Name, role.FallbackProviders is { } p && index < p.Count ? p[index] : null, reason);
        }
        return swaps;
    }

    /// <summary>True when <paramref name="role"/> runs on its fallback this pickup because its family is blocked and it says <c>substitute</c>. An evaluator or merge resolver is never swapped by a plan.</summary>
    public static bool SubstitutesByPolicy(QuotaRoleSpec role, QuotaSnapshot snapshot) =>
        !role.Chain && role.Use == "main" && role.Families.Count == 1 && role.Policy == QuotaPolicy.Substitute
        && snapshot.Blocked(role.Families[0])
        && (FirstUsable(role, role.Families[0], snapshot) is not null || HasQuotaFreeFallback(role, role.Families[0]));

    private static bool HasQuotaFreeFallback(QuotaRoleSpec r, string family) =>
        r.FallbackFamilies.Any(f => f is null);

    /// <summary>First fallback family that is not the primary's and is not blocked, or null.</summary>
    private static string? FirstUsable(QuotaRoleSpec r, string family, QuotaSnapshot snapshot) =>
        r.FallbackFamilies.FirstOrDefault(f => f is not null && f != family && !snapshot.Blocked(f));

    private static string? SubstituteName(QuotaRoleSpec r, string family, QuotaSnapshot snapshot) =>
        FirstUsable(r, family, snapshot) ?? (HasQuotaFreeFallback(r, family) ? "local" : null);

    private static QuotaHold MakeHold(QuotaFamilyState s, string policy, bool needsOwner, bool canSubstitute,
        string? substituteFamily, string? decided) =>
        new(s.Family, s.Status, s.ResetsAtUtc, s.NextProbeUtc, s.LimitType, s.OutSinceUtc, policy, needsOwner,
            canSubstitute, substituteFamily, decided);

    // Postgres timestamptz keeps microseconds; compare to the microsecond.
    private static bool Same(DateTime a, DateTime b) => Math.Abs((a - b).Ticks) < 10;
}
