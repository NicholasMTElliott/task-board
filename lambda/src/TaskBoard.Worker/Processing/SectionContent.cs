using System.Text;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Processing;

/// <summary>
/// Turns an agent's <see cref="SectionUpdate"/> into the text of its card section.
/// Pure function. LF only, no markers, no automatic heading: the section's title is shown by whoever renders it.
/// </summary>
internal static class SectionContent
{
    /// <summary>
    /// The section text for <paramref name="update"/>, or null when it writes nothing: strategy <c>leave</c>,
    /// or a <c>replace</c> / <c>append_with_revision_notes</c> without content.
    /// Open questions and resolved decisions become <c>### Open Questions</c> and <c>### Resolved Decisions</c> bullet lists.
    /// </summary>
    internal static string? Build(SectionUpdate? update)
    {
        if (update is null || update.Strategy == SectionUpdateStrategy.Leave)
            return null;
        if (string.IsNullOrWhiteSpace(update.Content))
            return null;

        var sb = new StringBuilder();
        sb.Append(update.Content.Replace("\r\n", "\n").TrimEnd('\n', ' ', '\t'));
        sb.Append('\n');
        AppendList(sb, "Open Questions", update.OpenQuestions);
        AppendList(sb, "Resolved Decisions", update.ResolvedDecisions);
        return sb.ToString();
    }

    private static void AppendList(StringBuilder sb, string heading, IReadOnlyList<string>? items)
    {
        if (items is not { Count: > 0 })
            return;
        var lines = items.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()).ToList();
        if (lines.Count == 0)
            return;

        sb.Append("\n### ").Append(heading).Append('\n');
        foreach (var line in lines)
            sb.Append("- ").Append(line).Append('\n');
    }
}
