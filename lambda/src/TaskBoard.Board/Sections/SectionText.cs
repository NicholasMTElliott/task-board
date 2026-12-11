using System.Text;
using System.Text.RegularExpressions;

namespace TaskBoard.Board.Sections;

/// <summary>One <c>card_section</c> row (V36): agent or owner text about a card, keyed by the step's <c>section</c>.</summary>
public sealed record CardSection(
    string Key,
    string Title,
    string Content,
    string ContentHash,
    int Position,
    string UpdatedBy,
    string UpdatedKind,
    string? SourceStep,
    DateTimeOffset UpdatedAt,
    // V41: written by an untrusted step (outside content). Sticky: an owner edit keeps it. See docs/WebBoard.md, Untrusted sections.
    bool Untrusted = false);

/// <summary>Pure text rules for sections.</summary>
public static partial class SectionText
{
    /// <summary>Longest section the table accepts.</summary>
    public const int MaxLength = 100_000;

    /// <summary>Section keys: <c>design</c>, or <c>optional:{name}</c> for an optional step.</summary>
    public static readonly Regex KeyPattern = KeyRegex();

    /// <summary>
    /// CRLF to LF, NFC, trailing spaces and tabs stripped per line, exactly one trailing newline.
    /// Idempotent. Same rules as the rerun cache used for hashing.
    /// </summary>
    public static string Canonicalize(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return "\n";

        var s = input.Replace("\r\n", "\n").Replace('\r', '\n');
        s = s.Normalize(NormalizationForm.FormC);
        var lines = s.Split('\n');
        for (var i = 0; i < lines.Length; i++)
            lines[i] = lines[i].TrimEnd(' ', '\t');
        return string.Join('\n', lines).TrimEnd('\n') + "\n";
    }

    /// <summary>"design" becomes "Design"; "review_related_tickets" becomes "Review Related Tickets"; drops <c>optional:</c>.</summary>
    public static string Title(string key)
    {
        var name = key ?? "";
        const string optionalPrefix = "optional:";
        if (name.StartsWith(optionalPrefix, StringComparison.OrdinalIgnoreCase))
            name = name[optionalPrefix.Length..];

        name = Regex.Replace(name, @"[_\-:]+", " ").Trim();
        if (name.Length == 0)
            return "Step";

        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < words.Length; i++)
        {
            var word = words[i];
            words[i] = word.Length == 1
                ? word.ToUpperInvariant()
                : char.ToUpperInvariant(word[0]) + word[1..].ToLowerInvariant();
        }
        return string.Join(' ', words);
    }

    [GeneratedRegex("^(optional:)?[a-z][a-z0-9_-]{0,62}$")]
    private static partial Regex KeyRegex();
}
