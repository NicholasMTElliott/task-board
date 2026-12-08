using TaskBoard.Board.Sections;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Processing;

/// <summary>
/// Which card sections a main step sees and which of them the rerun cache hashes. Pure.
/// <list type="bullet">
///   <item>Explicit <c>reads</c>: visible = <c>reads</c> plus the step's own section.</item>
///   <item>No <c>reads</c> (default, conservative): visible = every section on the card except those written by
///         later main steps of this state and by this state's optional steps. Re-running a state therefore hashes
///         the same set as the first run.</item>
///   <item>Hashed = visible minus the step's own section. Declared keys with no row hash as <c>absent</c>.</item>
/// </list>
/// </summary>
internal sealed record SectionView(string? OwnKey, IReadOnlySet<string>? Declared, IReadOnlySet<string> Excluded)
{
    /// <summary>
    /// What the rerun cache hashes for a section: its content hash plus the owner flag the task file renders
    /// (owner-authored text carries explicit precedence, so A, then owner B, then owner A is not the original A).
    /// The plain content hash stays the edit-conflict token.
    /// </summary>
    internal static string HashToken(CardSection s) =>
        s.UpdatedKind == "owner" ? s.ContentHash + "+owner" : s.ContentHash;

    /// <summary>The sections the step's task file shows, in card order.</summary>
    internal IReadOnlyList<CardSection> Visible(IEnumerable<CardSection> all) =>
        all.Where(s => Declared is not null ? Declared.Contains(s.Key) : !Excluded.Contains(s.Key)).ToList();

    /// <summary>(key, content hash or null when absent) for every section the step depends on. Own section excluded.</summary>
    internal IReadOnlyList<(string Key, string? Hash)> Hashed(IEnumerable<CardSection> all)
    {
        var byKey = all.ToDictionary(s => s.Key, StringComparer.Ordinal);
        if (Declared is not null)
        {
            return Declared
                .Where(k => k != OwnKey)
                .OrderBy(k => k, StringComparer.Ordinal)
                .Select(k => (k, byKey.TryGetValue(k, out var s) ? HashToken(s) : null))
                .ToList();
        }

        return byKey.Values
            .Where(s => s.Key != OwnKey && !Excluded.Contains(s.Key))
            .OrderBy(s => s.Key, StringComparer.Ordinal)
            .Select(s => (s.Key, (string?)HashToken(s)))
            .ToList();
    }
}

internal static class SectionReads
{
    internal static SectionView Resolve(WorkflowState state, int stepIndex)
    {
        var steps = state.Steps ?? [];
        var step = steps[stepIndex];
        var own = step.SectionKey;

        if (step.Reads is { } reads)
        {
            var declared = new HashSet<string>(reads, StringComparer.Ordinal);
            if (own is not null)
                declared.Add(own);
            return new SectionView(own, declared, new HashSet<string>());
        }

        return new SectionView(own, null, ExcludedForState(state, stepIndex + 1));
    }

    /// <summary>Keys written by main steps from <paramref name="firstExcludedStep"/> on, and by every optional step of the state.</summary>
    private static HashSet<string> ExcludedForState(WorkflowState state, int firstExcludedStep)
    {
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        var steps = state.Steps ?? [];
        for (var i = firstExcludedStep; i < steps.Count; i++)
        {
            if (steps[i].SectionKey is { } k)
                excluded.Add(k);
        }
        foreach (var o in state.OptionalSteps ?? [])
            excluded.Add(OptionalKey(o));
        return excluded;
    }

    /// <summary>Gate view: everything except this state's optional-step sections (a re-run gate sees the same text).</summary>
    internal static SectionView GateView(WorkflowState state) =>
        new(null, null, ExcludedForState(state, int.MaxValue));

    /// <summary>Full view: every section (optional steps, and the first write of the task file).</summary>
    internal static SectionView FullView { get; } = new(null, null, new HashSet<string>());

    internal static string OptionalKey(OptionalStepDefinition o) => $"optional:{o.Name}";
}
