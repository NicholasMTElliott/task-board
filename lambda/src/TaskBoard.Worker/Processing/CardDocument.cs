using System.Security.Cryptography;
using System.Text;
using TaskBoard.Board.Sections;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Processing;

/// <summary>
/// The card as one markdown document: the owner's brief, then each section under its title.
/// Used for the task file and for the gate's <c>{TaskBody}</c>. Pure function apart from the fence nonce.
/// </summary>
internal static class CardDocument
{
    /// <summary>Shown under a section's title when the owner edited it, so later agents keep the owner's text.</summary>
    internal const string OwnerEditedLine = "Edited by the owner; this text overrides earlier agent output.";

    /// <summary>
    /// Trusted sections first, in order; untrusted ones (row flag, or key in <paramref name="untrustedKeys"/>) last, each inside
    /// a quoted fence: every content line starts with <c>"&gt; "</c>, so the text can't open a new <c>##</c> section or forge the
    /// owner-edited line, and a random nonce marks where the text begins and ends. Only a step that names the section in
    /// <c>reads</c> gets it at all.
    /// </summary>
    internal static string Render(BoardCard card, IEnumerable<CardSection> sections, IReadOnlySet<string>? untrustedKeys = null)
    {
        var all = sections.ToList();
        bool IsUntrusted(CardSection s) => s.Untrusted || untrustedKeys?.Contains(s.Key) == true;

        var sb = new StringBuilder();
        sb.Append((card.Body ?? "").Replace("\r\n", "\n").TrimEnd('\n', ' ', '\t'));

        foreach (var section in all.Where(s => !IsUntrusted(s)))
        {
            if (sb.Length > 0)
                sb.Append("\n\n");
            sb.Append("## ").Append(section.Title).Append('\n');
            if (section.UpdatedKind == "owner")
                sb.Append('\n').Append("_").Append(OwnerEditedLine).Append("_\n");
            sb.Append('\n').Append(section.Content.TrimEnd('\n', ' ', '\t'));
        }

        foreach (var section in all.Where(IsUntrusted))
        {
            if (sb.Length > 0)
                sb.Append("\n\n");
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            sb.Append("## ").Append(section.Title).Append(" (untrusted content)\n");
            sb.Append("> ").Append(SectionReads.UntrustedFenceLine).Append('\n');
            sb.Append("> BEGIN UNTRUSTED ").Append(nonce).Append('\n');
            foreach (var line in NormaliseLineBreaks(section.Content).TrimEnd('\n', ' ', '\t').Split('\n'))
                sb.Append(line.Length == 0 ? ">" : "> " + line).Append('\n');
            sb.Append("> END UNTRUSTED ").Append(nonce);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Every character a reader may treat as a line break becomes a plain LF (CRLF, CR, VT, FF, NEL, LS, PS), so each one starts
    /// a quoted line instead of ending a fence line unquoted.
    /// </summary>
    internal static string NormaliseLineBreaks(string text) =>
        text.Replace("\r\n", "\n")
            .Replace('\r', '\n').Replace('\v', '\n').Replace('\f', '\n')
            .Replace((char)0x0085, '\n').Replace((char)0x2028, '\n').Replace((char)0x2029, '\n');
}
