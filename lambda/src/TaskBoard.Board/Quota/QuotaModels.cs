namespace TaskBoard.Board.Quota;

/// <summary>
/// Where an account stands, judged by the database clock (P4-3).
/// <c>Out</c>: before the next probe. <c>ProbeFree</c>: the probe time has passed and nobody holds the probe slot, so a run
/// of the PRIMARY provider may go (it is the probe). <c>ProbeTaken</c>: another run holds the slot, treated like Out.
/// </summary>
public enum QuotaStatus { Ok, Out, ProbeFree, ProbeTaken }

/// <summary>One account's state. Times are UTC; <see cref="NextProbeInSeconds"/> is from the database clock.</summary>
public sealed record QuotaFamilyState(
    string Family,
    string Account,
    QuotaStatus Status,
    DateTime? OutSinceUtc,
    DateTime? ResetsAtUtc,
    string? LimitType,
    DateTime? NextProbeUtc,
    double? NextProbeInSeconds);

/// <summary>The out accounts of the families a workflow uses, read once per poll cycle or API request.</summary>
public sealed class QuotaSnapshot(IReadOnlyDictionary<string, QuotaFamilyState> byFamily)
{
    public static readonly QuotaSnapshot Empty = new(new Dictionary<string, QuotaFamilyState>());

    public IReadOnlyDictionary<string, QuotaFamilyState> ByFamily { get; } = byFamily;

    public QuotaStatus Status(string family) => ByFamily.TryGetValue(family, out var s) ? s.Status : QuotaStatus.Ok;

    /// <summary>A family nothing can run on right now: Out or ProbeTaken.</summary>
    public bool Blocked(string family) => Status(family) is QuotaStatus.Out or QuotaStatus.ProbeTaken;

    public bool IsEmpty => ByFamily.Count == 0;
}

/// <summary>Policy values of a role's <c>onQuotaOut</c>.</summary>
public static class QuotaPolicy
{
    public const string Wait = "wait";
    public const string Ask = "ask";
    public const string Substitute = "substitute";

    public static bool IsValid(string? value) => value is Wait or Ask or Substitute;
}

/// <summary>
/// One role as the hold rule sees it. <see cref="Families"/>: the quota families the role runs on (empty when it has
/// none); a role with more than one family is a slot or candidate chain. <see cref="FallbackFamilies"/>: one entry per
/// fallback, null when that provider has no quota (a local model, always usable).
/// </summary>
public sealed record QuotaRoleSpec(
    string Name,
    IReadOnlyList<string> Families,
    string Policy,
    IReadOnlyList<string?> FallbackFamilies,
    bool Chain = false);

/// <summary>What a state needs: its main steps, gate check, optional steps, evaluator and merge roles.</summary>
public sealed record QuotaStateSpec(string StateName, IReadOnlyList<QuotaRoleSpec> Roles);

/// <summary>An owner decision as stored, to be checked against the quota episode, the state and the column visit.</summary>
public sealed record QuotaDecisionView(
    long DecisionId, string Choice, DateTime EpisodeUtc, string StateName, DateTime ColumnEnteredUtc, string Provider);

/// <summary>Why a card waits for quota, and what the owner can do about it. Shared by the worker and the API.</summary>
public sealed record QuotaHold(
    string Family,
    QuotaStatus Status,
    DateTime? ResetsAtUtc,
    DateTime? NextProbeUtc,
    string? LimitType,
    DateTime? OutSinceUtc,
    string Policy,
    bool NeedsOwner,
    bool CanSubstitute,
    string? SubstituteFamily,
    string? Decided);

/// <summary>
/// What the quota says about running a state now: <see cref="Hold"/> (null = the state may run) and the families whose
/// roles run on their fallback this pickup because the owner chose "substitute".
/// </summary>
public sealed record QuotaVerdict(QuotaHold? Hold, IReadOnlySet<string> OwnerSubstitute)
{
    public static readonly QuotaVerdict Free = new(null, new HashSet<string>());
}
