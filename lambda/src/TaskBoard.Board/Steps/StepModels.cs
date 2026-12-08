namespace TaskBoard.Board.Steps;

/// <summary>A step as proposed in a contract (or appended as a rework fix).</summary>
public sealed record StepSpec(
    string Title,
    IReadOnlyList<string> DoneCriteria,
    string? CheckCommand,
    string Proof,
    bool NeedsOwner);

public sealed record Callout(string Level, string Text);

public sealed record EvidenceView(
    long Id, int Seq, string Kind, string Caption, int? CriterionIndex,
    string Sha256, string ContentType, long Bytes);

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

/// <summary>Plan position for board lists: done of total, and the first step not yet accepted.</summary>
public sealed record StepProgress(int Done, int Total, string? CurrentLabel, string? CurrentTitle, string? CurrentStatus);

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
