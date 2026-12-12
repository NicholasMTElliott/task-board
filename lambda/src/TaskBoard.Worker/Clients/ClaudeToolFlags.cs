using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Clients;

/// <summary>
/// The Claude CLI flags that fix which tools an agent has (P3-2, D18). Shared by the Claude and Claude-on-Qwen builders.
/// <c>--tools</c> is the built-in allowlist; <c>--allowedTools</c> (same list) keeps headless auto-approve;
/// <c>--disallowedTools WebFetch WebSearch</c> is belt and braces; <c>--strict-mcp-config</c> with no <c>--mcp-config</c>
/// means no MCP server from a staged <c>~/.claude</c>, the workspace <c>.mcp.json</c> or a connector. A step with web tools
/// (P3-3) adds exactly one MCP config (the tool gateway) and approves exactly its <c>mcp__aiboard__*</c> tools.
/// </summary>
internal static class ClaudeToolFlags
{
    public static void Add(List<string> args, AgentExecutionContext context)
    {
        var tools = context.BuiltInTools ?? BuiltInToolPolicy.Default;
        var list = string.Join(",", tools);
        args.AddRange(["--tools", list]);

        // Only once the executor has prepared the run's credential: no config, no tools.
        var tooling = context.Tools is { Credential: not null } run ? run : null;
        var mcp = tooling is null ? [] : tooling.Allow.Select(t => $"mcp__{RoleTools.ServerName}__{t}").ToList();

        var permissionMode = context.ProviderParams?.TryGetValue("permissionMode", out var pm) == true ? pm : null;
        if (!string.Equals(permissionMode, "none", StringComparison.OrdinalIgnoreCase))
        {
            args.AddRange(["--permission-mode", "bypassPermissions"]);
            // An empty list has nothing to approve; "--allowedTools" with an empty value would swallow the next option.
            var approved = string.Join(",", tools.Concat(mcp));
            if (approved.Length > 0) args.AddRange(["--allowedTools", approved]);
        }

        // The flags are variadic: always followed by another option, never last before a positional.
        args.AddRange(["--disallowedTools", "WebFetch", "WebSearch"]);
        if (tooling is not null) args.AddRange(["--mcp-config", tooling.Credential!.McpConfigJson]);
        args.Add("--strict-mcp-config");
    }
}
