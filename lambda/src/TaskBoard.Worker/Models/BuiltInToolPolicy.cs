namespace TaskBoard.Worker.Models;

/// <summary>
/// The built-in tools an agent may use (P3-2, D18). A role without <c>builtInTools</c> gets <see cref="Default"/>.
/// Never <c>*</c>; web, fetch and other hosted tools are refused by the workflow validator.
/// Names are Claude CLI's, case-sensitive. Only names both the pinned and current CLIs keep are listed
/// (newer CLIs silently drop LS, MultiEdit and TodoWrite).
/// <c>Skill</c> loads skill instructions from the repo's <c>.claude/skills/</c> and the CLI's bundled skills: text the
/// agent could already read, with no tools beyond this list and no MCP servers (<c>--strict-mcp-config</c>). Both pinned
/// CLIs (2.1.126, 2.1.336) keep it and list repo skills in the init line.
/// </summary>
public static class BuiltInToolPolicy
{
    public static readonly IReadOnlyList<string> Allowed =
        ["Bash", "Read", "Write", "Edit", "Glob", "Grep", "NotebookEdit", "Skill"];

    public static readonly IReadOnlyList<string> Default =
        ["Bash", "Read", "Write", "Edit", "Glob", "Grep", "Skill"];

    /// <summary>Tools that reach a hosted service. Named in the validator message.</summary>
    public static readonly IReadOnlySet<string> Hosted = new HashSet<string>(StringComparer.Ordinal)
    {
        "WebFetch", "WebSearch", "Task", "Agent", "RemoteTrigger", "Artifact", "Monitor", "Workflow",
        "CronCreate", "CronDelete", "CronList",
    };

    /// <summary>Validator errors for one role's list (empty = fine).</summary>
    public static IEnumerable<string> Validate(string roleId, IReadOnlyList<string>? tools)
    {
        if (tools is null) yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            if (Hosted.Contains(tool))
                yield return $"Role '{roleId}' builtInTools names '{tool}', which reaches a hosted service; not allowed (D18).";
            else if (!Allowed.Contains(tool, StringComparer.Ordinal))
                yield return $"Role '{roleId}' builtInTools names unknown tool '{tool}'. Allowed: {string.Join(", ", Allowed)}.";
            else if (!seen.Add(tool))
                yield return $"Role '{roleId}' builtInTools lists '{tool}' more than once.";
        }
    }
}
