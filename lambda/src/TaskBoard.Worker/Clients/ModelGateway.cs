using System.Buffers.Text;
using System.Text.RegularExpressions;
using TaskBoard.RunTokens;

namespace TaskBoard.Worker.Clients;

/// <summary>
/// Settings under <c>ModelGateway:</c>. <see cref="Url"/> must be <see cref="DefaultUrl"/> in a real run (the startup
/// check refuses anything else); tests build the options directly. <see cref="KeyFile"/> is a test seam only: a config key
/// of that name is a startup error, the real path comes from <c>AIBOARD_MODEL_GW_KEY_FILE</c> or the default.
/// </summary>
public sealed class ModelGatewayOptions
{
    public const string SectionName = "ModelGateway";
    public const string DefaultUrl = "http://model-gw:8080";

    public string Url { get; set; } = DefaultUrl;

    /// <summary>Test seam; see the class remarks.</summary>
    public string? KeyFile { get; set; }
}

/// <summary>
/// The model gateway cannot serve this run: its key file is missing or broken, or the gateway answered with its own
/// error (the owner's token or the gateway itself is the problem). Handled like <see cref="RateLimitException"/>: the
/// card stays in its column and is retried, never Error, never role fallback.
/// </summary>
public sealed class ModelGatewayUnavailableException(string message) : AgentEnvironmentUnavailableException(message);

/// <summary>The run-token signing key file shared with the model gateway (<c>~/.aiboard/model-gw.key</c>).</summary>
internal static class ModelGatewayKey
{
    internal const string PathVariable = "AIBOARD_MODEL_GW_KEY_FILE";

    /// <summary>Test seam, like <see cref="ClaudeTokenFile.DefaultPathOverride"/>: no test reads the owner's key.</summary>
    internal static string? DefaultPathOverride { get; set; }

    internal static string DefaultPath()
    {
        if (DefaultPathOverride is not null) return DefaultPathOverride;
        var fromEnvironment = Environment.GetEnvironmentVariable(PathVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment)) return fromEnvironment;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aiboard", "model-gw.key");
    }

    /// <summary>
    /// Reads and checks the key (read on every run, so a rotated key needs no worker restart) and registers it with
    /// <see cref="SecretRedactor"/>. Throws <see cref="ModelGatewayUnavailableException"/> (path + rule, no content).
    /// </summary>
    internal static byte[] Load(string? path = null)
    {
        path ??= DefaultPath();
        try
        {
            var key = RunTokenKeyFile.Read(path);
            SecretRedactor.Register(Base64Url.EncodeToString(key));
            return key;
        }
        catch (OwnerFileException ex)
        {
            throw new ModelGatewayUnavailableException(
                $"The run-token key file '{path}' cannot be used: {ex.Rule}. " +
                "Fix: pwsh scripts/egress-proxy.ps1 up (creates it when missing). See docs/DockerSandbox.md, \"Model gateway\".");
        }
    }
}

internal static class ModelGatewayStartup
{
    /// <summary>
    /// True when any provider the workflow names (fallbacks, evaluator and merge-resolver roles, and role-less roles,
    /// which default to <c>claude-cli</c>, all included) is a Claude provider.
    /// </summary>
    internal static bool UsesClaude(IEnumerable<string> referencedProviders) =>
        referencedProviders.Any(p => p.Trim().ToLowerInvariant() is "claude-cli" or "docker-claude-cli");

    // A role without a provider is a Claude role: WorkflowRole.Provider defaults to claude-cli.
    internal static bool UsesClaude(Models.WorkflowConfig config) => UsesClaude(config.GetAllReferencedProviders());
}

/// <summary>Issues the per-run token an agent container holds instead of the real Claude token.</summary>
internal static class RunTokenIssuer
{
    /// <summary>The token lives as long as the run can (hard timeout) plus ten minutes.</summary>
    internal static string Issue(byte[] key, string run, string cardId, string project, TimeSpan runLimit, TimeProvider? clock = null)
    {
        _ = long.TryParse(cardId, out var card);
        var expires = (clock ?? TimeProvider.System).GetUtcNow() + runLimit + TimeSpan.FromMinutes(10);
        var issued = RunToken.Issue(key, new RunClaims(RunClaims.ModelAudience, run, card, project, "claude", expires));
        // The tripwire and the output redaction then catch it in files, events and commits.
        SecretRedactor.RegisterRollingWithSegments(issued);
        return issued;
    }
}

/// <summary>
/// Recognises the gateway's own errors in the Claude CLI's output. Every gateway-made response is Anthropic-shaped with
/// the error type <c>aiboard_gateway</c> (docs/plans/P3-b-model-gateway.md, A3).
/// </summary>
internal static partial class ModelGatewayErrors
{
    internal const string Marker = "aiboard_gateway";

    internal readonly record struct Hit(int Status, string Message)
    {
        /// <summary>401, 429, 502 and 503: the gateway or the owner's setup is not ready. Retry later.</summary>
        internal bool Unavailable => Status is 401 or 429 or 502 or 503;
    }

    [GeneratedRegex("""(?<status>\d{3})\s*\{\s*"type"\s*:\s*"error"\s*,\s*"error"\s*:\s*\{\s*"type"\s*:\s*"aiboard_gateway"\s*,\s*"message"\s*:\s*"(?<message>[^"]*)""")]
    private static partial Regex WithStatus();

    [GeneratedRegex("""\{\s*"type"\s*:\s*"error"\s*,\s*"error"\s*:\s*\{\s*"type"\s*:\s*"aiboard_gateway"\s*,\s*"message"\s*:\s*"(?<message>[^"]*)""")]
    private static partial Regex WithoutStatus();

    /// <summary>
    /// Looks only at the CLI's own error surfaces, never at anything an agent can write: stderr; the stream-json
    /// <c>result</c> event when <c>is_error</c> is true (its <c>result</c> text); and events the CLI marks
    /// <c>is_api_error_message</c> (their message text). <c>assistant</c> text, <c>user</c> events and tool results
    /// are ignored, so an agent that echoes the marker (or this repo's source) is not a gateway error.
    /// </summary>
    internal static Hit? DetectInOutput(string? stdout, string? stderr)
    {
        if (Detect(stderr) is { } fromStderr) return fromStderr;
        if (string.IsNullOrEmpty(stdout) || !stdout.Contains(Marker, StringComparison.Ordinal)) return null;

        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] != '{' || !line.Contains(Marker, StringComparison.Ordinal)) continue;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                var type = root.TryGetProperty("type", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String ? t.GetString() : null;

                string? surface = null;
                if (type == "result" && Flag(root, "is_error") && root.TryGetProperty("result", out var result)
                    && result.ValueKind == System.Text.Json.JsonValueKind.String)
                    surface = result.GetString();
                else if (Flag(root, "is_api_error_message") && type != "user")
                    surface = MessageText(root);

                if (surface is not null && Detect(surface) is { } hit) return hit;
            }
            catch (System.Text.Json.JsonException) { /* not an event line */ }
        }
        return null;
    }

    private static bool Flag(System.Text.Json.JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.True;

    private static string? MessageText(System.Text.Json.JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != System.Text.Json.JsonValueKind.Object
            || !message.TryGetProperty("content", out var content) || content.ValueKind != System.Text.Json.JsonValueKind.Array)
            return null;
        return string.Join("\n", content.EnumerateArray()
            .Where(b => b.ValueKind == System.Text.Json.JsonValueKind.Object && b.TryGetProperty("text", out var tx) && tx.ValueKind == System.Text.Json.JsonValueKind.String)
            .Select(b => b.GetProperty("text").GetString()));
    }

    /// <summary>Null when the text holds no gateway error. Low-level matcher; use <see cref="DetectInOutput"/> on CLI output.</summary>
    internal static Hit? Detect(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains(Marker, StringComparison.Ordinal)) return null;
        // stream-json carries the CLI's message as a JSON string, so quotes arrive escaped.
        var plain = text.Replace("\\\"", "\"");

        var withStatus = WithStatus().Match(plain);
        if (withStatus.Success)
            return new Hit(int.Parse(withStatus.Groups["status"].Value), withStatus.Groups["message"].Value);

        var bare = WithoutStatus().Match(plain);
        if (!bare.Success) return new Hit(502, "the model gateway answered with an error the worker could not read");
        var message = bare.Groups["message"].Value;
        return new Hit(StatusFromMessage(message), message);
    }

    private static int StatusFromMessage(string message) =>
        message.StartsWith("unauthorized", StringComparison.Ordinal) ? 401
        : message.StartsWith("the model gateway has no usable", StringComparison.Ordinal) ? 503
        : message.StartsWith("the upstream request failed", StringComparison.Ordinal) ? 502
        : message.StartsWith("too many requests", StringComparison.Ordinal) ? 429
        : 403;
}
