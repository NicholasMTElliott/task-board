using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Clients;

/// <summary>
/// The Claude CLI flags that fix which tools an agent has (P3-2, D18). Shared by the Claude and Claude-on-Qwen builders.
/// <c>--tools</c> is the built-in allowlist; <c>--allowedTools</c> (same list) keeps headless auto-approve;
/// <c>--disallowedTools WebFetch WebSearch</c> is belt and braces; <c>--strict-mcp-config</c> with no <c>--mcp-config</c>
/// means no MCP server from a staged <c>~/.claude</c>, the workspace <c>.mcp.json</c> or a connector.
/// </summary>
internal static class ClaudeToolFlags
{
    public static void Add(List<string> args, AgentExecutionContext context)
    {
        var tools = context.BuiltInTools ?? BuiltInToolPolicy.Default;
        var list = string.Join(",", tools);
        args.AddRange(["--tools", list]);

        var permissionMode = context.ProviderParams?.TryGetValue("permissionMode", out var pm) == true ? pm : null;
        if (!string.Equals(permissionMode, "none", StringComparison.OrdinalIgnoreCase))
        {
            args.AddRange(["--permission-mode", "bypassPermissions"]);
            // An empty list has nothing to approve; "--allowedTools" with an empty value would swallow the next option.
            if (tools.Count > 0) args.AddRange(["--allowedTools", list]);
        }

        // The flag is variadic: always followed by another option, never last before a positional.
        args.AddRange(["--disallowedTools", "WebFetch", "WebSearch", "--strict-mcp-config"]);
    }
}
