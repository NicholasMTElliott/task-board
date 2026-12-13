using System.Globalization;
using System.Text.RegularExpressions;

namespace TaskBoard.Board.Capabilities;

/// <summary>
/// One thing a card needs from a worker (P4-2): a flag (<c>gpu</c>, <c>harness:codex</c>, <c>os:linux</c>, an owner tag) or a
/// lower bound (<c>ram&gt;=16</c>). <see cref="Min"/> is null for a flag. The canonical text is <see cref="ToString"/>.
/// </summary>
public sealed record Requirement(string Name, int? Min = null)
{
    public override string ToString() => Min is { } m ? $"{Name}>={m.ToString(CultureInfo.InvariantCulture)}" : Name;

    public bool IsNumber => Min is not null;
}

/// <summary>The requirement grammar: parse, validate, and the implicit requirements of a provider.</summary>
public static partial class Requirements
{
    public const int MaxPerList = 16;
    public const int MaxLength = 40;

    /// <summary>The numeric names, with the unit the worker reports them in (GB for memory).</summary>
    public static readonly IReadOnlyList<string> NumberNames = ["ram", "vram", "cpu"];

    private static readonly HashSet<string> Harnesses = new(StringComparer.Ordinal) { "claude", "codex", "qwen" };
    private static readonly HashSet<string> Systems = new(StringComparer.Ordinal) { "windows", "linux", "macos" };

    [GeneratedRegex("^[a-z][a-z0-9_-]{0,31}$")]
    private static partial Regex TagRegex();

    [GeneratedRegex("^(ram|vram|cpu)>=([0-9]{1,5})$")]
    private static partial Regex NumberRegex();

    /// <summary>
    /// Parses one requirement. Null with a plain-words reason when the text is not in the grammar: lower case, at most 40
    /// characters; flags (<c>docker</c>, <c>gpu</c>, <c>harness:claude|codex|qwen</c>, <c>os:windows|linux|macos</c>,
    /// <c>executor:stub</c> or an owner tag); numbers (<c>ram&gt;=16</c>, <c>vram&gt;=12</c>, <c>cpu&gt;=8</c>, above zero).
    /// </summary>
    public static Requirement? TryParse(string? text, out string? problem)
    {
        problem = null;
        if (string.IsNullOrWhiteSpace(text)) { problem = "is empty"; return null; }
        var t = text.Trim();
        if (t.Length > MaxLength) { problem = $"is longer than {MaxLength} characters"; return null; }

        if (t.Contains(">=", StringComparison.Ordinal) || t.Contains('<') || t.Contains('>') || t.Contains('='))
        {
            var m = NumberRegex().Match(t);
            if (!m.Success)
            {
                problem = "is not a number requirement. Use ram>=N, vram>=N or cpu>=N (only >=, whole numbers)";
                return null;
            }
            var n = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            if (n <= 0) { problem = "needs a bound above zero"; return null; }
            return new Requirement(m.Groups[1].Value, n);
        }

        var colon = t.IndexOf(':');
        if (colon >= 0)
        {
            var (ns, value) = (t[..colon], t[(colon + 1)..]);
            var ok = ns switch
            {
                "harness" => Harnesses.Contains(value),
                "os" => Systems.Contains(value),
                "executor" => value == "stub",
                _ => false,
            };
            if (!ok)
            {
                problem = ns is "harness" or "os" or "executor"
                    ? $"has an unknown {ns} value '{value}'"
                    : "uses ':' outside harness:, os: and executor:";
                return null;
            }
            return new Requirement(t);
        }

        if (!TagRegex().IsMatch(t))
        {
            problem = "is not a valid name (a lower-case letter, then up to 31 letters, digits, '_' or '-')";
            return null;
        }
        return new Requirement(t);
    }

    /// <summary>Problems in one list (count, each entry), as plain sentences naming <paramref name="where"/>.</summary>
    public static List<string> Validate(IReadOnlyList<string>? list, string where)
    {
        var errors = new List<string>();
        if (list is null) return errors;
        if (list.Count > MaxPerList) errors.Add($"{where} lists {list.Count} requirements; at most {MaxPerList} are allowed.");
        foreach (var item in list)
        {
            if (TryParse(item, out var problem) is null)
                errors.Add($"{where}: requirement '{Shown(item)}' {problem}.");
        }
        return errors;
    }

    private static string Shown(string? s) => s is null ? "" : s.Length <= 60 ? s : s[..60] + "...";

    /// <summary>
    /// What a provider implies (code, not config): the Docker executors need Docker and their harness; <c>stub</c> needs
    /// nothing. Unknown providers imply nothing.
    /// </summary>
    public static IReadOnlyList<Requirement> Implicit(string? provider) => provider?.Trim().ToLowerInvariant() switch
    {
        "docker-claude-cli" or "claude-cli" => [new("docker"), new("harness:claude")],
        "docker-codex" => [new("docker"), new("harness:codex")],
        "docker-claude-qwen" => [new("docker"), new("harness:qwen")],
        _ => [],
    };

    /// <summary>
    /// The union of what a state needs (A1): the providers' implicit requirements, every parsed <c>requires</c> list, and
    /// <c>docker</c> for a step loop (its check container). Equal requirements collapse, numbers keep the highest bound.
    /// Entries outside the grammar are ignored here (the validator refuses them at load). Sorted, so two callers agree.
    /// </summary>
    public static IReadOnlyList<Requirement> Compose(IEnumerable<string?> providers, IEnumerable<IReadOnlyList<string>?> lists, bool stepLoop)
    {
        var flags = new HashSet<string>(StringComparer.Ordinal);
        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);

        void Add(Requirement r)
        {
            if (r.Min is { } m) numbers[r.Name] = numbers.TryGetValue(r.Name, out var old) ? Math.Max(old, m) : m;
            else flags.Add(r.Name);
        }

        foreach (var p in providers) foreach (var r in Implicit(p)) Add(r);
        foreach (var list in lists)
            foreach (var item in list ?? [])
                if (TryParse(item, out _) is { } parsed) Add(parsed);
        if (stepLoop) Add(new Requirement("docker"));

        return flags.Select(f => new Requirement(f)).Concat(numbers.Select(n => new Requirement(n.Key, n.Value)))
            .OrderBy(r => r.ToString(), StringComparer.Ordinal).ToList();
    }
}
