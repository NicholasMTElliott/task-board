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
    public const string StepSpecPath = ".aiboard/step.json";
    public const string StepResultPath = ".aiboard/step-result.json";
    public const string EvidenceDir = ".aiboard/evidence";
    public const string ManifestPath = ".aiboard/evidence/manifest.json";

    public const int MaxSteps = 30;
    public const int MaxEvidenceItems = 20;
    public const long MaxEvidenceBytes = 50L * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    // ── contract ─────────────────────────────────────────────────────────

    private sealed record ContractDoc(List<ContractStep>? Steps);
    private sealed record ContractStep(string? Title, List<string>? DoneCriteria, string? Check, string? Proof, bool? NeedsOwner);

    /// <summary>Reads <c>.aiboard/contract.json</c>. Returns the steps, or an error the agent/owner can act on.</summary>
    public static (IReadOnlyList<StepSpec>? Steps, string? Error) ReadContract(string worktreePath)
    {
        var path = Path.Combine(worktreePath, ContractPath);
        if (!File.Exists(path)) return (null, $"The agent did not write {ContractPath}.");

        ContractDoc? doc;
        try { doc = JsonSerializer.Deserialize<ContractDoc>(File.ReadAllText(path), Json); }
        catch (JsonException ex) { return (null, $"{ContractPath} is not valid JSON: {ex.Message}"); }

        var steps = doc?.Steps;
        if (steps is not { Count: > 0 }) return (null, $"{ContractPath} has no steps.");
        if (steps.Count > MaxSteps) return (null, $"{ContractPath} has {steps.Count} steps; the limit is {MaxSteps}. Split the task.");

        var result = new List<StepSpec>();
        for (var i = 0; i < steps.Count; i++)
        {
            var s = steps[i];
            var n = i + 1;
            var title = s.Title?.Trim() ?? "";
            if (title.Length == 0) return (null, $"Step {n} has no title.");
            if (title.Length > 200) return (null, $"Step {n} title is over 200 characters.");
            var criteria = (s.DoneCriteria ?? []).Select(c => c?.Trim() ?? "").ToList();
            if (criteria.Count == 0) return (null, $"Step {n} has no done criteria.");
            if (criteria.Any(c => c.Length == 0)) return (null, $"Step {n} has an empty done criterion.");
            var check = string.IsNullOrWhiteSpace(s.Check) ? null : s.Check.Trim();
            result.Add(new StepSpec(title, criteria, check, s.Proof?.Trim() ?? "", s.NeedsOwner ?? false));
        }
        return (result, null);
    }

    // ── step result ──────────────────────────────────────────────────────

    private sealed record ResultDoc(string? Verdict, List<CalloutDoc>? Callouts);
    private sealed record CalloutDoc(string? Level, string? Text);

    private static readonly HashSet<string> CalloutLevels = ["BLOCKER", "CAUTION", "NOTE"];

    /// <summary>Reads the agent's verdict and callouts. Missing or malformed file → (null, []).</summary>
    public static (string? Verdict, IReadOnlyList<Callout> Callouts) ReadStepResult(string worktreePath)
    {
        var path = Path.Combine(worktreePath, StepResultPath);
        if (!File.Exists(path)) return (null, []);
        try
        {
            var doc = JsonSerializer.Deserialize<ResultDoc>(File.ReadAllText(path), Json);
            var callouts = (doc?.Callouts ?? [])
                .Where(c => !string.IsNullOrWhiteSpace(c.Text))
                .Select(c => new Callout(
                    CalloutLevels.Contains(c.Level?.Trim().ToUpperInvariant() ?? "") ? c.Level!.Trim().ToUpperInvariant() : "NOTE",
                    Clip(c.Text!.Trim(), 1000)))
                .Take(20)
                .ToList();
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
        var path = Path.Combine(worktreePath, ManifestPath);
        if (!File.Exists(path)) return ([], []);

        ManifestDoc? doc;
        try { doc = JsonSerializer.Deserialize<ManifestDoc>(File.ReadAllText(path), Json); }
        catch (JsonException ex) { return ([], [$"Evidence manifest is not valid JSON: {ex.Message}"]); }

        var items = new List<EvidenceItem>();
        var problems = new List<string>();
        foreach (var it in doc?.Items ?? [])
        {
            if (items.Count >= MaxEvidenceItems) { problems.Add($"More than {MaxEvidenceItems} evidence items; the rest were ignored."); break; }
            var rel = it.File?.Trim() ?? "";
            if (rel.Length == 0 || Path.IsPathRooted(rel) || rel.Split('/', '\\').Contains(".."))
            {
                problems.Add($"Evidence path '{rel}' was rejected (must be a relative path inside {EvidenceDir}).");
                continue;
            }
            var full = Path.GetFullPath(Path.Combine(dir, rel));
            if (!full.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"Evidence path '{rel}' points outside {EvidenceDir}.");
                continue;
            }
            var info = new FileInfo(full);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                problems.Add($"Evidence file '{rel}' is missing.");
                continue;
            }
            if (info.Length > MaxEvidenceBytes)
            {
                problems.Add($"Evidence file '{rel}' is over {MaxEvidenceBytes / (1024 * 1024)} MB.");
                continue;
            }
            if (!Extensions.TryGetValue(info.Extension, out var t))
            {
                problems.Add($"Evidence file '{rel}' has an unsupported type ({info.Extension}). Use png, jpg, webp, gif, mp4, webm, md, txt or log.");
                continue;
            }
            int? criterion = it.Criterion is { } c && c >= 0 && c < criteriaCount ? c : null;
            var caption = string.IsNullOrWhiteSpace(it.Caption) ? Path.GetFileName(rel) : Clip(it.Caption.Trim(), 300);
            items.Add(new EvidenceItem(full, t.Kind, caption, criterion, t.Type));
        }
        return (items, problems);
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
