using System.Text.Json;
using TaskBoard.Board.Steps;

namespace TaskBoard.Worker.Processing.Steps;

/// <summary>
/// Files agents write under <c>.aiboard/</c> during Phase 2 work, and their validation.
/// Agent output is untrusted: every path is checked to stay inside the evidence folder,
/// sizes and counts are capped, and anything malformed is rejected with a reason.
/// </summary>
public static class StepFiles
{
    public const string ContractPath = ".aiboard/contract.json";
    public const string FixesPath = ".aiboard/fixes.json";
    public const string StepSpecPath = ".aiboard/step.json";
    public const string StepResultPath = ".aiboard/step-result.json";
    public const string EvidenceDir = ".aiboard/evidence";
    public const string ManifestPath = ".aiboard/evidence/manifest.json";

    public const int MaxSteps = 30;
    public const int MaxFixesPerRound = 10;
    public const int MaxEvidenceItems = 20;
    public const long MaxEvidenceBytes = 50L * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    // ── contract ─────────────────────────────────────────────────────────

    private sealed record StepsDoc(List<ContractStep>? Steps, List<ContractStep>? Fixes);
    private sealed record ContractStep(string? Title, List<string>? DoneCriteria, string? Check, string? Proof, bool? NeedsOwner);

    /// <summary>Reads <c>.aiboard/contract.json</c>. Returns the steps, or an error the agent/owner can act on.</summary>
    public static (IReadOnlyList<StepSpec>? Steps, string? Error) ReadContract(string worktreePath)
    {
        var (doc, error) = ReadDoc(worktreePath, ContractPath);
        if (doc is null) return (null, error);
        if (doc.Steps is not { Count: > 0 }) return (null, $"{ContractPath} has no steps.");
        if (doc.Steps.Count > MaxSteps) return (null, $"{ContractPath} has {doc.Steps.Count} steps; the limit is {MaxSteps}. Split the task.");
        return ToSpecs(doc.Steps, "Step");
    }

    /// <summary>
    /// Reads <c>.aiboard/fixes.json</c> from a code review. An empty list means the review passed;
    /// a missing file is an error (the reviewer must say "no problems" explicitly).
    /// </summary>
    public static (IReadOnlyList<StepSpec>? Fixes, string? Error) ReadFixes(string worktreePath)
    {
        var (doc, error) = ReadDoc(worktreePath, FixesPath);
        if (doc is null) return (null, error);
        if (doc.Fixes is null) return (null, $"{FixesPath} needs a \"fixes\" list (empty when the review found nothing).");
        if (doc.Fixes.Count > MaxFixesPerRound)
            return (null, $"{FixesPath} has {doc.Fixes.Count} fixes; the limit is {MaxFixesPerRound} per review. Keep only the problems that matter.");
        return ToSpecs(doc.Fixes, "Fix");
    }

    private static (StepsDoc? Doc, string? Error) ReadDoc(string worktreePath, string rel)
    {
        var (text, error) = ReadAgentFile(worktreePath, rel);
        if (text is null) return (null, error ?? $"The agent did not write {rel}.");
        try { return (JsonSerializer.Deserialize<StepsDoc>(text, Json), null); }
        catch (JsonException ex) { return (null, $"{rel} is not valid JSON: {ex.Message}"); }
    }

    public const long MaxAgentFileBytes = 1024 * 1024;

    /// <summary>
    /// Reads a small agent-written file. Returns (null, null) when it is missing, and (null, reason)
    /// when any part of its path is a link or it is over <see cref="MaxAgentFileBytes"/>.
    /// </summary>
    internal static (string? Text, string? Error) ReadAgentFile(string worktreePath, string rel)
    {
        var path = Path.Combine(worktreePath, rel);
        if (WorktreeLinks.HasLinkBelow(worktreePath, path)) return (null, $"{rel} was rejected: links are not allowed under .aiboard/.");
        var info = new FileInfo(path);
        if (!info.Exists) return (null, null);
        if (info.Length > MaxAgentFileBytes) return (null, $"{rel} is over {MaxAgentFileBytes / 1024} KB.");
        var text = File.ReadAllText(path);
        var location = rel.Replace('\\', '/');
        SecretTripwire.ThrowIfDecodedLeak(text, location); // a UTF-16 file can hide the token from a byte scan
        SecretTripwire.ThrowIfJsonDecodedLeak(text, location); // so can a JSON escape: check the decoded values before any use
        return (text, null);
    }

    private static (IReadOnlyList<StepSpec>? Steps, string? Error) ToSpecs(List<ContractStep> steps, string noun)
    {
        var result = new List<StepSpec>();
        for (var i = 0; i < steps.Count; i++)
        {
            var s = steps[i];
            var n = i + 1;
            var title = s.Title?.Trim() ?? "";
            if (title.Length == 0) return (null, $"{noun} {n} has no title.");
            if (title.Length > 200) return (null, $"{noun} {n} title is over 200 characters.");
            var criteria = (s.DoneCriteria ?? []).Select(c => c?.Trim() ?? "").ToList();
            if (criteria.Count == 0) return (null, $"{noun} {n} has no done criteria.");
            if (criteria.Any(c => c.Length == 0)) return (null, $"{noun} {n} has an empty done criterion.");
            var check = string.IsNullOrWhiteSpace(s.Check) ? null : s.Check.Trim();
            result.Add(new StepSpec(title, criteria, check, s.Proof?.Trim() ?? "", s.NeedsOwner ?? false));
        }
        return (result, null);
    }

    // ── step result ──────────────────────────────────────────────────────

    private sealed record ResultDoc(string? Verdict, List<CalloutDoc>? Callouts);
    private sealed record CalloutDoc(string? Level, string? Text);

    private static readonly HashSet<string> CalloutLevels = ["BLOCKER", "CAUTION", "NOTE"];
    public const int MaxCallouts = 20;

    private static int SeverityRank(string level) => level switch { "BLOCKER" => 0, "CAUTION" => 1, _ => 2 };

    /// <summary>Reads the agent's verdict and callouts. Missing or malformed file → (null, []).</summary>
    public static (string? Verdict, IReadOnlyList<Callout> Callouts) ReadStepResult(string worktreePath)
    {
        var (text, error) = ReadAgentFile(worktreePath, StepResultPath);
        if (error is not null) return (null, [new Callout("BLOCKER", error)]); // can't trust the result: owner decides
        if (text is null) return (null, []);
        try
        {
            var doc = JsonSerializer.Deserialize<ResultDoc>(text, Json);
            var all = (doc?.Callouts ?? [])
                .Where(c => !string.IsNullOrWhiteSpace(c.Text))
                .Select(c => new Callout(
                    CalloutLevels.Contains(c.Level?.Trim().ToUpperInvariant() ?? "") ? c.Level!.Trim().ToUpperInvariant() : "NOTE",
                    Clip(c.Text!.Trim(), 1000)))
                .ToList();
            // Cap after ordering by severity, so a BLOCKER is never dropped (it decides auto-accept).
            var callouts = all.OrderBy(c => SeverityRank(c.Level)).Take(MaxCallouts).ToList();
            if (all.Count > MaxCallouts)
                callouts[^1] = callouts[^1] with { Text = callouts[^1].Text + $" (+{all.Count - MaxCallouts} more not shown)" };
            var verdict = string.IsNullOrWhiteSpace(doc?.Verdict) ? null : Clip(doc.Verdict.Trim(), 500);
            return (verdict, callouts);
        }
        catch (JsonException)
        {
            return (null, []);
        }
    }

    // ── evidence manifest ────────────────────────────────────────────────

    public sealed record EvidenceItem(string FullPath, string Kind, string Caption, int? CriterionIndex, string ContentType);

    private sealed record ManifestDoc(List<ManifestItem>? Items);
    private sealed record ManifestItem(string? File, string? Kind, string? Caption, int? Criterion);

    private static readonly Dictionary<string, (string Kind, string Type)> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = ("image", "image/png"),
        [".jpg"] = ("image", "image/jpeg"),
        [".jpeg"] = ("image", "image/jpeg"),
        [".webp"] = ("image", "image/webp"),
        [".gif"] = ("image", "image/gif"),
        [".mp4"] = ("video", "video/mp4"),
        [".webm"] = ("video", "video/webm"),
        [".md"] = ("markdown", "text/markdown"),
        [".txt"] = ("log", "text/plain"),
        [".log"] = ("log", "text/plain"),
    };

    /// <summary>
    /// Reads <c>.aiboard/evidence/manifest.json</c>. Valid items are returned; each rejected item
    /// produces a problem line (shown to the owner as a callout) instead of failing the attempt.
    /// </summary>
    public static (IReadOnlyList<EvidenceItem> Items, IReadOnlyList<string> Problems) ReadManifest(string worktreePath, int criteriaCount)
    {
        var dir = Path.GetFullPath(Path.Combine(worktreePath, EvidenceDir));
        var (text, error) = ReadAgentFile(worktreePath, ManifestPath);
        if (error is not null) return ([], [error]);
        if (text is null) return ([], []);

        ManifestDoc? doc;
        try { doc = JsonSerializer.Deserialize<ManifestDoc>(text, Json); }
        catch (JsonException ex) { return ([], [$"Evidence manifest is not valid JSON: {ex.Message}"]); }

        var items = new List<EvidenceItem>();
        var problems = new List<string>();
        foreach (var it in doc?.Items ?? [])
        {
            if (items.Count >= MaxEvidenceItems) { problems.Add($"More than {MaxEvidenceItems} evidence items; the rest were ignored."); break; }
            var rel = it.File?.Trim() ?? "";
            int? criterion = it.Criterion is { } c && c >= 0 && c < criteriaCount ? c : null;
            var (item, problem) = ResolveEvidence(worktreePath, rel, it.Caption, criterion);
            if (item is null) problems.Add(problem!);
            else items.Add(item);
        }
        return (items, problems);
    }

    /// <summary>
    /// Validates one agent-named evidence file: relative, inside <c>.aiboard/evidence/</c>, not a link,
    /// at most <see cref="MaxEvidenceBytes"/>, and an allowed type. Returns the item or a problem line.
    /// </summary>
    public static (EvidenceItem? Item, string? Problem) ResolveEvidence(string worktreePath, string rel, string? caption, int? criterion = null)
    {
        var dir = Path.GetFullPath(Path.Combine(worktreePath, EvidenceDir));
        rel = rel.Trim();
        if (rel.StartsWith(EvidenceDir + "/", StringComparison.Ordinal)) rel = rel[(EvidenceDir.Length + 1)..]; // tolerate full paths
        if (rel.Length == 0 || Path.IsPathRooted(rel) || rel.Split('/', '\\').Contains(".."))
            return (null, $"Evidence path '{rel}' was rejected (must be a relative path inside {EvidenceDir}).");
        var full = Path.GetFullPath(Path.Combine(dir, rel));
        if (!full.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return (null, $"Evidence path '{rel}' points outside {EvidenceDir}.");
        if (WorktreeLinks.HasLinkBelow(worktreePath, full))
            return (null, $"Evidence file '{rel}' was rejected: links are not allowed under .aiboard/.");
        var info = new FileInfo(full);
        if (!info.Exists)
            return (null, $"Evidence file '{rel}' is missing.");
        if (info.Length > MaxEvidenceBytes)
            return (null, $"Evidence file '{rel}' is over {MaxEvidenceBytes / (1024 * 1024)} MB.");
        if (!Extensions.TryGetValue(info.Extension, out var t))
            return (null, $"Evidence file '{rel}' has an unsupported type ({info.Extension}). Use png, jpg, webp, gif, mp4, webm, md, txt or log.");
        var text = string.IsNullOrWhiteSpace(caption) ? Path.GetFileName(rel) : Clip(caption.Trim(), 300);
        return (new EvidenceItem(full, t.Kind, text, criterion, t.Type), null);
    }

    internal static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
