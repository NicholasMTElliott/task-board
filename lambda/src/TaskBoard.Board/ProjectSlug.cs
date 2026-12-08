using System.Text.RegularExpressions;

namespace TaskBoard.Board;

/// <summary>Valid project ids (<c>board_project.project_id</c>): lowercase letters, digits and dashes, 1-63 chars, no leading dash.</summary>
public static partial class ProjectSlug
{
    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,62}\z")]
    private static partial Regex Pattern();

    public static bool IsValid(string? id) => id is not null && Pattern().IsMatch(id);
}
