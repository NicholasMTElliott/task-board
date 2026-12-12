namespace TaskBoard.Worker.Clients;

/// <summary>
/// Shared stderr-signature detection for CLI-backed agent executors.
/// Maps known substrings in stderr output to short, actionable hints that
/// surface in logs and thrown exception messages so the operator sees the
/// likely root cause alongside the raw stderr dump.
/// </summary>
/// <remarks>
/// Purely advisory — the actual exception still carries raw stderr. Matches
/// are case-insensitive substring matches. Order matters: entries are checked
/// in order and the first match wins, so put specific patterns before generic
/// ones. Bare status codes like "429" are deliberately avoided to prevent
/// false positives on unrelated numeric content.
/// </remarks>
public static class CliFailureHintDetector
{
    public sealed record FailureHint(string Category, string Hint);

    /// <summary>
    /// Codex / OpenAI CLI signatures. Covers authentication, model catalog,
    /// CLI-version drift, schema validation, sandbox policy, quota, and network
    /// categories. Used by <see cref="DockerCodexAgentExecutor"/>.
    /// </summary>
    public static readonly IReadOnlyList<(string Pattern, string Category, string Hint)>
        CodexSignatures = new (string, string, string)[]
    {
        ("OPENAI_API_KEY", "Auth",
            "OPENAI_API_KEY is missing or empty. Set the env var or run 'codex login'."),
        ("not authenticated", "Auth",
            "Codex CLI reports it is not authenticated. Run 'codex login' and verify."),
        ("invalid_api_key", "Auth",
            "OPENAI_API_KEY is rejected by the provider. Rotate the key or re-run 'codex login'."),
        ("401 Unauthorized", "Auth",
            "Provider returned HTTP 401. Re-authenticate via 'codex login' or verify OPENAI_API_KEY."),
        ("403 Forbidden", "Auth",
            "Provider returned HTTP 403. The account may lack access to the requested model."),
        ("model_not_found", "Model",
            "The configured model is unknown to the provider. Check Role.Model against the current Codex model catalog."),
        ("unknown model", "Model",
            "Codex reports an unknown model name. Check Role.Model against the current Codex model catalog."),
        ("unrecognized subcommand", "VersionDrift",
            "Codex CLI rejected a subcommand. The installed Codex version may not support 'exec --json --output-schema'. Check 'codex --version' and compare to the tested baseline."),
        ("unknown command", "VersionDrift",
            "Codex CLI rejected a command. Likely a CLI version change; check 'codex --version'."),
        ("error: unexpected argument", "VersionDrift",
            "Codex CLI rejected a flag. Likely a CLI version change; check 'codex --version'."),
        ("schema validation", "Schema",
            "Codex rejected the output schema. If OutcomeSchemaOpenAI was updated, run Codex manually with the schema file to see the specific validation message."),
        ("sandbox policy", "Sandbox",
            "Codex sandbox policy blocked an operation. Review the role's providerParams (sandbox/fullAuto/yolo) against the action attempted."),
        ("insufficient_quota", "Quota",
            "OpenAI account quota exhausted. Add credits or wait for the billing window to roll over."),
        ("Failed to connect", "Network",
            "Codex CLI could not reach the provider. Check network/firewall; a local proxy may be intercepting."),
        ("timed out", "Network",
            "Provider request timed out. Could be transient load or a network issue."),
    };

    /// <summary>
    /// Claude-CLI-targeting-Qwen signatures. Backend is a local llama.cpp
    /// server on the llm-net network; the client is Claude CLI talking the
    /// Anthropic Messages wire format. References to environment variables and
    /// config paths are Anthropic-style (<c>ANTHROPIC_BASE_URL</c>,
    /// <c>~/.claude/settings.json</c>).
    /// </summary>
    public static readonly IReadOnlyList<(string Pattern, string Category, string Hint)>
        ClaudeQwenSignatures = new (string, string, string)[]
    {
        ("network aiboard-slot-", "Network",
            "A Docker slot network 'aiboard-slot-NN' does not exist. Start the egress proxy, which creates the slot networks: `pwsh scripts/egress-proxy.ps1 up`."),
        ("could not resolve host", "Network",
            "Sandbox could not resolve the llama-server hostname. The egress proxy resolves it on llm-net: check `pwsh scripts/egress-proxy.ps1 status` (the proxy must be attached to llm-net: `docker network connect llm-net aiboard-egress-proxy`) and that the local-llm stack is up."),
        ("403 forbidden", "Network",
            "The egress proxy denied the request. For local models only the hosts in docker/egress-proxy/local-models.txt on port 8080 are allowed (docs/DockerSandbox.md, Network and limits)."),
        ("connection refused", "Network",
            "llama-server refused the connection. Check `docker ps` for the llama-server container and that it is listening on the configured port."),
        ("no route to host", "Network",
            "No route to llama-server. Likely the egress proxy is down or not attached to llm-net (`pwsh scripts/egress-proxy.ps1 status`), or llama-server is not running."),
        ("model_not_found", "Model",
            "llama-server proxy reports an unknown model. Verify ANTHROPIC_MODEL matches an alias exposed by local-llm (e.g. qwen3.6-35b-a3b or qwen3.6-35b-a3b-think)."),
        ("model not found", "Model",
            "llama-server proxy does not have the requested model loaded. Verify the role's Model field matches a registered alias."),
        ("context length", "Model",
            "Prompt exceeded llama-server's configured --ctx-size. Either trim the prompt or increase --ctx-size in local-llm."),
        ("invalid_api_key", "Auth",
            "Proxy rejected the auth token. llama.cpp accepts any non-empty token — check that ANTHROPIC_AUTH_TOKEN is reaching the container (look for 'local' in the logged docker-run env)."),
        ("not authenticated", "Auth",
            "Claude CLI reports it is not authenticated. The dummy ANTHROPIC_AUTH_TOKEN env var may not be reaching the container."),
        ("ANTHROPIC_API_KEY", "Auth",
            "Claude CLI is asking for ANTHROPIC_API_KEY. The Qwen-target sandbox sets ANTHROPIC_AUTH_TOKEN instead — check the env vars in the docker-run command."),
        ("401 Unauthorized", "Auth",
            "Proxy returned HTTP 401. llama.cpp shouldn't reject any token — look upstream of the sandbox for an interfering proxy."),
        ("502", "Network",
            "llama-server proxy returned 502 (upstream unreachable). The proxy is up but llama-backend isn't responding — check `docker compose -f ../local-llm/docker-compose.yml ps` and the llama-backend container's logs."),
        ("404", "Path",
            "llama-server returned 404. A 404 means the proxy AND backend are running (otherwise you'd see ENOTFOUND or 502) — the CLI hit a real path mismatch. The Claude CLI→proxy URL config (`ANTHROPIC_BASE_URL` bare host:port; CLI appends `/v1/messages`) is correct per local-llm's wire contract, so this is most likely the CLI probing an endpoint llama.cpp's Anthropic-Messages compatibility doesn't expose (older builds may not have full `/v1/messages` parity). To find the offending path: `docker logs llm-proxy 2>&1 | grep -E '\"HTTP/1\\.1\" 4'`."),
        ("schema validation", "Schema",
            "Server rejected the structured-output schema. The proxy may be filtering the tool/response_format payload — check llama-server logs for a parse error."),
        ("hasCompletedOnboarding", "Config",
            "Claude CLI is hitting the onboarding flow. The mounted ~/.claude/settings.json must contain hasCompletedOnboarding=true."),
        ("timed out", "Network",
            "Request to llama-server timed out. Either the model is cold-loading a large context (normal on first request) or llama-server is stuck."),
    };

    /// <summary>
    /// Returns the first signature in <paramref name="signatures"/> whose pattern appears
    /// (case-insensitive substring) in <paramref name="stderr"/>, or null if none match.
    /// </summary>
    public static FailureHint? Detect(
        string stderr,
        IReadOnlyList<(string Pattern, string Category, string Hint)> signatures)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return null;

        foreach (var (pattern, category, hint) in signatures)
        {
            if (stderr.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                return new FailureHint(category, hint);
        }

        return null;
    }
}
