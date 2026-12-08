using System.Text;
using TaskBoard.Board.Sections;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Processing;

/// <summary>
/// The card as one markdown document: the owner's brief, then each section under its title.
/// Used for the task file and for the gate's <c>{TaskBody}</c>. Pure function.
/// </summary>
internal static class CardDocument
{
    /// <summary>Shown under a section's title when the owner edited it, so later agents keep the owner's text.</summary>
    internal const string OwnerEditedLine = "Edited by the owner; this text overrides earlier agent output.";

    internal static string Render(BoardCard card, IEnumerable<CardSection> sections)
    {
        var sb = new StringBuilder();
        sb.Append((card.Body ?? "").Replace("\r\n", "\n").TrimEnd('\n', ' ', '\t'));

        foreach (var section in sections)
        {
            if (sb.Length > 0)
                sb.Append("\n\n");
            sb.Append("## ").Append(section.Title).Append('\n');
            if (section.UpdatedKind == "owner")
                sb.Append('\n').Append("_").Append(OwnerEditedLine).Append("_\n");
            sb.Append('\n').Append(section.Content.TrimEnd('\n', ' ', '\t'));
        }

        return sb.ToString();
    }
}
