using TaskBoard.Board.Events;

namespace TaskBoard.Api.Board;

/// <summary>
/// Which run-log events are the proof for the decision a card is waiting on.
/// <c>Status</c>: <c>none</c> (the column asks nothing of the owner), <c>structured</c> (plan, step or question decisions carry
/// their own proof), <c>events</c> (<c>EventIds</c> lists them: the headline first, then gate events of the same run) or
/// <c>missing</c> (nothing recorded matches). <c>SectionKey</c> is the producing step's section, when the card has it.
/// </summary>
public sealed record DecisionProofDto(string Status, IReadOnlyList<long> EventIds, string? SectionKey);

/// <summary>
/// Pure resolver. The proof is the result that produced the decision, found from the workflow (which state moves a card into
/// this column on which outcome) and the card's events. It never comes from a cache hit or a notice, and it never comes from
/// a comment (events only).
/// </summary>
public static class DecisionProof
{
    public static DecisionProofDto Resolve(WorkflowColumns wf, string column, bool hasOpenQuestions,
        IReadOnlyList<CardEventRecord> events, IReadOnlySet<string> sectionKeys)
    {
        var gate = wf.Columns.FirstOrDefault(c => string.Equals(c.Name, column, StringComparison.OrdinalIgnoreCase))?.GateType;
        if (gate is not ("manual_gate" or "holding")) return Make("none");

        if (hasOpenQuestions || IsPlanColumn(wf, column) || IsStepReviewColumn(wf, column)) return Make("structured");

        // Producers: states with an outcome that moves a card into this column, and which outcomes do.
        var producers = new List<(WorkflowStateInfo State, HashSet<string> Outcomes)>();
        foreach (var s in wf.States)
        {
            var outcomes = s.Transitions.Where(t => string.Equals(t.Value, column, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (outcomes.Count > 0) producers.Add((s, outcomes));
        }

        // A column reached through a failure: the latest failure entry (A1).
        if (producers.Any(p => p.Outcomes.Contains("ERROR") || p.Outcomes.Contains("MERGE_CONFLICT")))
        {
            var failure = events.Where(IsFailure).OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).LastOrDefault();
            return failure is null ? Make("missing") : Make("events", [failure.Id]);
        }

        // Headline: the producer's primary step, with an outcome that led here.
        var steps = events.Where(e => Is(e.Kind, CardEventKind.Step)).OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).ToList();
        CardEventRecord? headline = null;
        WorkflowStateInfo? from = null;
        foreach (var (state, outcomes) in producers)
        {
            var primary = Primary(state);
            var hit = steps.LastOrDefault(e => StateIs(e.State, state) && primary is not null
                && string.Equals(e.Step, primary.Name, StringComparison.OrdinalIgnoreCase)
                && e.Outcome is not null && outcomes.Contains(e.Outcome));
            if (hit is not null && (headline is null || Later(hit, headline))) { headline = hit; from = state; }
        }
        if (headline is null)
            foreach (var (state, outcomes) in producers)
            {
                var hit = steps.LastOrDefault(e => StateIs(e.State, state) && e.Outcome is not null && outcomes.Contains(e.Outcome));
                if (hit is not null && (headline is null || Later(hit, headline))) { headline = hit; from = state; }
            }

        // A gate that failed too often escalates to the NEEDS_INFO column with no structured questions: its "escalated"
        // gate event is the proof when it is newer than any step result that led here.
        var escalation = events
            .Where(e => Is(e.Kind, CardEventKind.Gate) && e.Outcome is not null && (Is(e.Outcome, "escalated") || Is(e.Outcome, "NEEDS_INFO"))
                && producers.Any(p => p.Outcomes.Contains("NEEDS_INFO") && StateIs(e.State, p.State)))
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).LastOrDefault();
        if (escalation is not null && (headline is null || Later(escalation, headline)))
        {
            var from2 = producers.First(p => p.Outcomes.Contains("NEEDS_INFO") && StateIs(escalation.State, p.State)).State;
            var key2 = Primary(from2) is { } p2 ? p2.Section ?? p2.Name : null;
            return Make("events", [escalation.Id], key2 is not null && sectionKeys.Contains(key2) ? key2 : null);
        }
        if (headline is null || from is null) return Make("missing");

        var ids = new List<long> { headline.Id };
        if (headline.RunId is not null)
            ids.AddRange(events.Where(e => Is(e.Kind, CardEventKind.Gate) && e.RunId == headline.RunId)
                .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).Select(e => e.Id));
        var key = Primary(from) is { } p ? p.Section ?? p.Name : null;
        return Make("events", ids, key is not null && sectionKeys.Contains(key) ? key : null);
    }

    private static DecisionProofDto Make(string status, IReadOnlyList<long>? ids = null, string? key = null) =>
        new(status, ids ?? [], key);

    private static bool Is(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool Later(CardEventRecord a, CardEventRecord b) => a.CreatedAt > b.CreatedAt || (a.CreatedAt == b.CreatedAt && a.Id > b.Id);

    /// <summary>The worker writes the state's <c>name</c>; fall back to its key. Case-insensitive.</summary>
    private static bool StateIs(string? eventState, WorkflowStateInfo s) =>
        eventState is not null && (Is(eventState, s.Name) || Is(eventState, s.Key));

    /// <summary>The first step with an explicit <c>section</c>, else the first step.</summary>
    private static WorkflowStepInfo? Primary(WorkflowStateInfo s) =>
        s.Steps.FirstOrDefault(x => x.Section is not null) ?? s.Steps.FirstOrDefault();

    private static bool IsPlanColumn(WorkflowColumns wf, string column) =>
        wf.States.Any(s => s.Steps.Any(x => x.ProducesContract)
            && s.Transitions.TryGetValue("COMPLETE", out var t) && Is(t, column));

    private static bool IsStepReviewColumn(WorkflowColumns wf, string column) =>
        wf.States.Any(s => s.GateType == "step_loop" && s.Transitions.TryGetValue("NEEDS_INFO", out var t) && Is(t, column));

    /// <summary>
    /// What stopped a card: a step or optional step that ended ERROR, a run event ending "error" or "result", or a step loop "halt".
    /// Cache hits and notices (shutdown, rate limit, dependency, progress) and run notes (warning, git note, merge kickback,
    /// merge receipt) are never a verdict.
    /// </summary>
    private static bool IsFailure(CardEventRecord e) =>
        ((Is(e.Kind, CardEventKind.Step) || Is(e.Kind, CardEventKind.Optional)) && e.Outcome is not null && Is(e.Outcome, "ERROR"))
        || (Is(e.Kind, CardEventKind.Run) && e.Outcome is not null && (Is(e.Outcome, "error") || Is(e.Outcome, "result")))
        || (Is(e.Kind, CardEventKind.StepLoop) && e.Step is not null && Is(e.Step, "halt"));
}
