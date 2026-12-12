using System.Text.RegularExpressions;
using TaskBoard.RunTokens;

namespace TaskBoard.Worker.Clients;

/// <summary>
/// The URLs a run may fetch without having found them first: those written in the card's brief (the part people write).
/// Only the brief is read, never a section, a comment or an event, so text from an agent can't add to the list.
/// </summary>
public static partial class ToolSeeds
{
    [GeneratedRegex(@"https?://[^\s<>""'`\]\)\}]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();

    /// <summary>Canonical URLs in order of appearance, duplicates and anything <see cref="UrlCanonical"/> rejects dropped, at most 20.</summary>
    public static IReadOnlyList<string> FromBrief(string? brief)
    {
        if (string.IsNullOrEmpty(brief)) return [];
        var found = UrlPattern().Matches(brief).Select(m => m.Value.TrimEnd('.', ',', ';', ':', '!', '?', '*', '_'));
        return ToolToken.CanonicalSeeds(found);
    }
}
