namespace TaskBoard.Worker.Models;

/// <summary>
/// MCP tools a role gets from the tool gateway (P3-3, JSON <c>tools</c>): <c>allow</c> names them, <c>perRun</c> caps
/// <c>web_search</c> and <c>web_fetch</c> calls in one run. Not the built-in tools (<c>builtInTools</c>).
/// </summary>
public sealed record RoleTools(List<string>? Allow = null, Dictionary<string, int>? PerRun = null)
{
    public const string Echo = "echo";
    public const string WebSearch = "web_search";
    public const string WebFetch = "web_fetch";

    public static readonly IReadOnlyList<string> Known = [Echo, WebSearch, WebFetch];

    public const int DefaultSearches = 10;
    public const int DefaultFetches = 15;
    public const int MaxPerRun = 50;

    /// <summary>The MCP server name in <c>--mcp-config</c>; tool names reach the CLI as <c>mcp__aiboard__{tool}</c>.</summary>
    public const string ServerName = "aiboard";

    public bool Any => Allow is { Count: > 0 };

    public int SearchBudget => PerRun?.GetValueOrDefault(WebSearch) is > 0 and var n ? n : DefaultSearches;
    public int FetchBudget => PerRun?.GetValueOrDefault(WebFetch) is > 0 and var n ? n : DefaultFetches;

    /// <summary>True when the role can reach the web (not just <c>echo</c>).</summary>
    public bool ReachesWeb => Allow?.Any(t => t is WebSearch or WebFetch) == true;

    /// <summary>The names the Claude CLI knows these tools by.</summary>
    public IEnumerable<string> McpToolNames => (Allow ?? []).Select(t => $"mcp__{ServerName}__{t}");

    /// <summary>Errors in the settings themselves (empty = fine). Where the role may be used is the validator's job.</summary>
    public static IEnumerable<string> Validate(string roleId, RoleTools? tools)
    {
        if (tools is null) yield break;
        if (tools.Allow is null or { Count: 0 })
        {
            yield return $"Role '{roleId}' tools needs a non-empty allow list (names: {string.Join(", ", Known)}), or remove tools.";
            yield break;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in tools.Allow)
        {
            if (!Known.Contains(tool, StringComparer.Ordinal))
                yield return $"Role '{roleId}' tools.allow names unknown tool '{tool}'. Allowed: {string.Join(", ", Known)}.";
            else if (!seen.Add(tool))
                yield return $"Role '{roleId}' tools.allow lists '{tool}' more than once.";
        }
        foreach (var (name, count) in tools.PerRun ?? [])
        {
            if (name is not (WebSearch or WebFetch))
                yield return $"Role '{roleId}' tools.perRun names '{name}'; only {WebSearch} and {WebFetch} have a count.";
            else if (count < 1 || count > MaxPerRun)
                yield return $"Role '{roleId}' tools.perRun.{name} is {count}; it must be 1 to {MaxPerRun}.";
        }
    }
}
