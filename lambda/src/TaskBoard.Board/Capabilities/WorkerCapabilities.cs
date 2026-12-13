using System.Text.Json;
using System.Text.Json.Serialization;

namespace TaskBoard.Board.Capabilities;

/// <summary>The GPU a worker reports: name and VRAM in whole GB.</summary>
public sealed record GpuInfo(string Name, int VramGb);

/// <summary>
/// What one worker can run (P4-2), stored as JSON on its <c>worker</c> row. Advice for placement, not security (A4).
/// <see cref="Os"/> null = unknown (an old worker wrote <c>{}</c>): it never produces a capability wait.
/// </summary>
public sealed record WorkerCapabilities(
    string? Os = null,
    int RamGb = 0,
    int Cpu = 0,
    GpuInfo? Gpu = null,
    IReadOnlyList<string>? Flags = null,
    DateTimeOffset? ProbedAt = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static readonly WorkerCapabilities Unknown = new();

    /// <summary>True for an old worker's <c>{}</c>: nothing is known, so nothing is held against it.</summary>
    [JsonIgnore]
    public bool IsUnknown => Os is null;

    [JsonIgnore]
    public IReadOnlyList<string> FlagList => Flags ?? [];

    public string ToJson() => JsonSerializer.Serialize(this with { Flags = FlagList.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList() }, Json);

    /// <summary>Reads the stored JSON; blank, <c>{}</c> or anything unreadable is <see cref="Unknown"/>.</summary>
    public static WorkerCapabilities FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Unknown;
        try { return JsonSerializer.Deserialize<WorkerCapabilities>(json, Json) ?? Unknown; }
        catch (JsonException) { return Unknown; }
    }

    /// <summary>Same facts, ignoring when they were probed (the heartbeat writes nothing; only a change does).</summary>
    public bool SameFacts(WorkerCapabilities other) =>
        (this with { ProbedAt = null }).ToJson() == (other with { ProbedAt = null }).ToJson();
}

/// <summary>The one matcher the worker's selection and the API share (parity is a test).</summary>
public static class CapabilityMatch
{
    /// <summary>The requirements <paramref name="caps"/> does not meet. Empty = can run. Flags compare exactly.</summary>
    public static IReadOnlyList<Requirement> Missing(IEnumerable<Requirement> required, WorkerCapabilities caps)
    {
        var missing = new List<Requirement>();
        foreach (var r in required)
        {
            if (!Meets(r, caps)) missing.Add(r);
        }
        return missing;
    }

    public static bool Meets(Requirement r, WorkerCapabilities caps)
    {
        if (r.Min is { } min)
        {
            var have = r.Name switch
            {
                "ram" => caps.RamGb,
                "vram" => caps.Gpu?.VramGb ?? 0,
                "cpu" => caps.Cpu,
                _ => 0,
            };
            return have >= min;
        }
        if (r.Name.StartsWith("os:", StringComparison.Ordinal))
            return string.Equals(r.Name[3..], caps.Os, StringComparison.Ordinal);
        return caps.FlagList.Contains(r.Name, StringComparer.Ordinal);
    }

    /// <summary>
    /// What a card waits for across the live workers: null when nothing is held (no live worker, or any live worker can run it
    /// or is unknown). Otherwise the smallest missing set of any live worker; ties break by fewest items, then lexicographic
    /// on the sorted list, so two reads agree (M2).
    /// </summary>
    public static IReadOnlyList<Requirement>? WaitFor(IReadOnlyList<Requirement> required, IReadOnlyCollection<WorkerCapabilities> liveWorkers) =>
        WaitFor(_ => required, liveWorkers);

    /// <summary>As above, with what each worker needs worked out per worker (quota may move a role to a fallback that only some can run).</summary>
    public static IReadOnlyList<Requirement>? WaitFor(Func<WorkerCapabilities, IReadOnlyList<Requirement>> requiredFor, IReadOnlyCollection<WorkerCapabilities> liveWorkers)
    {
        if (liveWorkers.Count == 0) return null;
        IReadOnlyList<Requirement>? best = null;
        string bestKey = "";
        foreach (var w in liveWorkers)
        {
            if (w.IsUnknown) return null;
            var required = requiredFor(w);
            if (required.Count == 0) return null;
            var missing = Missing(required, w);
            if (missing.Count == 0) return null;
            var sorted = missing.OrderBy(m => m.ToString(), StringComparer.Ordinal).ToList();
            var key = string.Join("\u0001", sorted.Select(m => m.ToString()));
            if (best is null || sorted.Count < best.Count || (sorted.Count == best.Count && string.CompareOrdinal(key, bestKey) < 0))
                (best, bestKey) = (sorted, key);
        }
        return best;
    }
}
