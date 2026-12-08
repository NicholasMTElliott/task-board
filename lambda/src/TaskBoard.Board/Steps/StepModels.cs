namespace TaskBoard.Board.Steps;

/// <summary>A step as proposed in a contract (or appended as a rework fix).</summary>
public sealed record StepSpec(
    string Title,
    IReadOnlyList<string> DoneCriteria,
    string? CheckCommand,
    string Proof,
    bool NeedsOwner);

public sealed record Callout(string Level, string Text);

/// <summary>
/// <see cref="Source"/> is "server" only for a diff (the worker computes it; an agent cannot produce that kind) and
/// "agent" for everything else. <see cref="DuplicatesCheckOutput"/>: a log whose bytes equal the attempt's recorded server
/// check output (shown once, from the database column), never a claim that the log itself is trustworthy.
/// </summary>
public sealed record EvidenceView(
    long Id, int Seq, string Kind, string Caption, int? CriterionIndex,
    string Sha256, string ContentType, long Bytes,
    string Source = "agent", bool DuplicatesCheckOutput = false);

public sealed record AttemptView(
    long Id, int N, string Status, string? OwnerNote,
    string? BaseSha, string? CommitSha,
    string? Verdict, string? Detail, IReadOnlyList<Callout> Callouts,
    string? CheckStatus, int? CheckExitCode, string? CheckOutput,
    int? FilesChanged, int? LinesAdded, int? LinesRemoved,
    string? DecidedBy, DateTimeOffset? DecidedAt, string? RejectNote, bool AutoAccepted,
    DateTimeOffset StartedAt, DateTimeOffset? FinishedAt,
    IReadOnlyList<EvidenceView> Evidence);

public sealed record StepView(
    long Id, int Seq, string Label, string Title,
    IReadOnlyList<string> DoneCriteria, string? CheckCommand, string Proof,
    bool NeedsOwner, string Kind, string Status, bool Stale,
    IReadOnlyList<AttemptView> Attempts,
    int? ReworkRound = null);

/// <summary>
/// The verified step chain of a card (D14). <see cref="HasStepRows"/>: any step row exists (stale ones too);
/// <see cref="HasLiveSteps"/>: a non-stale one exists. <see cref="UnacceptedLabel"/>: first live step not accepted.
/// <see cref="Problem"/>: a plain message when the accepted steps do not form a chain (each step starts from the previous
/// accepted commit, or its base when it committed nothing). <see cref="FirstBase"/>: the first step's first-attempt base,
/// which must be on the default branch. <see cref="ExpectedSha"/>: the last link of a valid chain.
/// <see cref="OwnedShas"/>: every attempt commit plus the bases that sit on the chain; nothing else counts as the worker's.
/// </summary>
public sealed record MergeExpectation(bool HasStepRows, bool HasLiveSteps, string? UnacceptedLabel, string? Problem,
    string? FirstLabel, string? FirstBase, string? ExpectedSha, IReadOnlySet<string> OwnedShas,
    IReadOnlyList<ChainLink>? Links = null)
{
    public IReadOnlyList<ChainLink> AcceptedLinks => Links ?? [];
}

/// <summary>An accepted step's recorded base and commit (commit is null when the step changed nothing). Git must agree: the commit's first parent is the base.</summary>
public sealed record ChainLink(string Label, string Base, string? Commit);

public static class StepChain
{
    /// <summary>The commit a step leaves behind: its accepted attempt's commit, else the base it started from.</summary>
    public static string? TipAfter(StepView step) =>
        step.Attempts.Where(a => a.Status == StepStatus.Accepted && a.CommitSha is not null)
            .OrderByDescending(a => a.N).Select(a => a.CommitSha).FirstOrDefault()
        ?? step.Attempts.OrderBy(a => a.N).FirstOrDefault()?.BaseSha;

    /// <summary>Evaluates all steps of a card (stale ones included, in seq order).</summary>
    public static MergeExpectation Evaluate(IReadOnlyList<StepView> all)
    {
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in all.SelectMany(s => s.Attempts))
            if (a.CommitSha is not null) owned.Add(a.CommitSha);

        var live = all.Where(s => !s.Stale).OrderBy(s => s.Seq).ToList();
        if (live.Count == 0) return new MergeExpectation(all.Count > 0, false, null, null, null, null, null, owned);

        string? firstBase = null, previousTip = null, problem = null, unaccepted = null;
        var links = new List<ChainLink>();
        for (var i = 0; i < live.Count && problem is null; i++)
        {
            var step = live[i];
            var stepBase = step.Attempts.OrderBy(a => a.N).FirstOrDefault()?.BaseSha;
            if (i == 0) firstBase = stepBase;
            if (stepBase is not null && (i == 0 || string.Equals(stepBase, previousTip, StringComparison.OrdinalIgnoreCase)))
                owned.Add(stepBase);
            if (step.Status != StepStatus.Accepted) { unaccepted = step.Label; break; }

            if (stepBase is null)
                problem = $"Step {step.Label} has no recorded starting commit.";
            else if (i > 0 && !string.Equals(stepBase, previousTip, StringComparison.OrdinalIgnoreCase))
                problem = $"Step {step.Label} did not start from the commit the previous step left (it started from {Short(stepBase)}, expected {Short(previousTip)}).";
            // The attempt that was accepted must itself have started from that commit (CYCLE keeps them equal).
            var accepted = step.Attempts.Where(a => a.Status == StepStatus.Accepted).OrderByDescending(a => a.N).FirstOrDefault();
            var acceptedBase = accepted?.BaseSha;
            if (problem is null && accepted is not null
                && !string.Equals(acceptedBase, stepBase, StringComparison.OrdinalIgnoreCase))
                problem = $"Step {step.Label}: the accepted attempt started from {Short(acceptedBase)}, not from {Short(stepBase)}.";
            if (problem is null && accepted is not null && stepBase is not null)
                links.Add(new ChainLink(step.Label, stepBase, accepted.CommitSha));
            previousTip = TipAfter(step);
            if (problem is null && previousTip is null) problem = $"Step {step.Label} has no accepted commit and no base commit.";
        }
        return new MergeExpectation(true, true, unaccepted, problem, live[0].Label, firstBase,
            problem is null && unaccepted is null ? previousTip : null, owned, links);
    }

    private static string Short(string? sha) => sha is null ? "(none)" : sha[..Math.Min(12, sha.Length)];
}

/// <summary>Plan position for board lists: done of total, and the first step not yet accepted.</summary>
public sealed record StepProgress(int Done, int Total, string? CurrentLabel, string? CurrentTitle, string? CurrentStatus,
    int? CurrentAttempt = null);

/// <summary>Where an attempt lives, for authorisation checks (attempt → card → project).</summary>
public sealed record AttemptOwner(long AttemptId, long StepId, long CardId, string ProjectId, string AttemptStatus,
    string StepLabel = "", string StepTitle = "");

public static class StepStatus
{
    public const string Queued = "queued", Running = "running", Verifying = "verifying",
        Presented = "presented", Accepted = "accepted", Failed = "failed", Rejected = "rejected";
}

public static class ApprovalModes
{
    public const string Checkpoints = "checkpoints", EveryStep = "every_step";
    public static bool IsValid(string? m) => m is Checkpoints or EveryStep;
}
