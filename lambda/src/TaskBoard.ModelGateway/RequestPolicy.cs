using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace TaskBoard.ModelGateway;

/// <summary>Why a request was refused: HTTP status, a stable verdict word for the log, and a client-visible message.</summary>
public sealed record Refusal(int Status, string Verdict, string Message);

/// <summary>
/// What may pass to Anthropic. Everything is an allowlist and fails closed: a field, block type, beta or header the CLI
/// starts sending tomorrow is refused (naming it) until the spike is re-run and the list is extended. All checks run
/// before any upstream connection. See docs/plans/P3-b-model-gateway.md, A2.
/// </summary>
public static class RequestPolicy
{
    public static readonly IReadOnlySet<string> TopLevelKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "model", "messages", "system", "max_tokens", "metadata", "stream", "thinking", "tools", "tool_choice",
        "temperature", "top_p", "top_k", "stop_sequences", "context_management", "output_config",
    };

    // Seen on Claude CLI 2.1.126 and 2.1.336 (spikes/p3-b/results.md).
    public static readonly IReadOnlySet<string> BetaValues = new HashSet<string>(StringComparer.Ordinal)
    {
        "claude-code-20250219", "oauth-2025-04-20", "interleaved-thinking-2025-05-14", "context-management-2025-06-27",
        "prompt-caching-scope-2026-01-05", "effort-2025-11-24", "thinking-token-count-2026-05-13",
        "thinking-display-updates-2026-08-18", "extended-cache-ttl-2025-04-11",
    };

    private static readonly HashSet<string> ToolKeys = new(StringComparer.Ordinal) { "name", "description", "input_schema", "cache_control", "type" };
    private static readonly HashSet<string> MessageKeys = new(StringComparer.Ordinal) { "role", "content" };
    private static readonly HashSet<string> ContextEditKeys = new(StringComparer.Ordinal) { "type", "keep" };
    private static readonly HashSet<string> ContextKeys = new(StringComparer.Ordinal) { "edits" };
    private static readonly HashSet<string> OutputConfigKeys = new(StringComparer.Ordinal) { "effort" };
    private static readonly HashSet<string> MetadataKeys = new(StringComparer.Ordinal) { "user_id" };
    private static readonly HashSet<string> BlockTypes = new(StringComparer.Ordinal)
    {
        "text", "thinking", "redacted_thinking", "tool_use", "tool_result", "image", "document",
    };

    private const string AllowedClearEdit = "clear_thinking_20251015";
    public const int MaxJsonDepth = 64;

    private static Refusal Forbidden(string message) => new(StatusCodes.Status403Forbidden, "refused-body", message);

    /// <summary>Method, content type, encoding, query, protocol and beta header. Run before the body is read.</summary>
    public static Refusal? CheckHeaders(HttpRequest request)
    {
        if (!string.Equals(request.Protocol, "HTTP/1.1", StringComparison.Ordinal))
            return Forbidden("only HTTP/1.1 is accepted");

        var query = request.QueryString.Value ?? "";
        if (query.Length != 0 && query != "?beta=true")
            return Forbidden("the query string must be empty or exactly beta=true");

        if (request.Headers.ContainsKey(HeaderNames.ContentEncoding))
            return new Refusal(StatusCodes.Status415UnsupportedMediaType, "refused-body", "Content-Encoding is not accepted");

        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type)
            || !string.Equals(type.MediaType.Value, "application/json", StringComparison.OrdinalIgnoreCase)
            || (type.Charset.HasValue && !string.Equals(type.Charset.Value, "utf-8", StringComparison.OrdinalIgnoreCase)))
            return new Refusal(StatusCodes.Status415UnsupportedMediaType, "refused-body", "Content-Type must be application/json (utf-8)");

        foreach (var header in request.Headers["anthropic-beta"])
        {
            foreach (var raw in (header ?? "").Split(','))
            {
                var value = raw.Trim();
                if (value.Length == 0) continue;
                if (!BetaValues.Contains(value))
                    return Forbidden($"anthropic-beta value '{GatewayLog.Clean(value)}' is not allowed");
            }
        }
        return null;
    }

    /// <summary>Parses and checks the body. <paramref name="model"/> is the model name for the log (cleaned), when seen.</summary>
    public static Refusal? CheckBody(ReadOnlyMemory<byte> body, out string? model)
    {
        string? seen = null;
        try
        {
            var refusal = CheckBodyCore(body, out seen);
            model = seen;
            return refusal;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException)
        {
            // A name or string that is not valid text (a lone surrogate escape such as "\ud800", bad UTF-8) makes the
            // JSON reader throw when it is read. That is a bad body, not a gateway failure.
            model = null;
            return new Refusal(StatusCodes.Status400BadRequest, "refused-body", "the body holds a string that is not valid text");
        }
    }

    private static Refusal? CheckBodyCore(ReadOnlyMemory<byte> body, out string? model)
    {
        model = null;
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body, new JsonDocumentOptions
            {
                MaxDepth = MaxJsonDepth,
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowDuplicateProperties = true, // checked below so the refusal can say 403 and why
            });
        }
        catch (JsonException)
        {
            return new Refusal(StatusCodes.Status400BadRequest, "refused-body", "the body is not a single valid JSON object (or is nested deeper than 64 levels)");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Forbidden("the body must be a JSON object");
            if (FindDuplicate(root) is { } dup) return Forbidden($"duplicate property '{GatewayLog.Clean(dup)}'");

            foreach (var p in root.EnumerateObject())
            {
                if (!TopLevelKeys.Contains(p.Name))
                    return Forbidden($"top-level field '{GatewayLog.Clean(p.Name)}' is not allowed");
            }

            if (root.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String)
                model = GatewayLog.Clean(m.GetString());

            if (root.TryGetProperty("output_config", out var oc) && ObjectKeysOutside(oc, OutputConfigKeys, "output_config") is { } ocr)
                return ocr;
            if (root.TryGetProperty("metadata", out var md) && ObjectKeysOutside(md, MetadataKeys, "metadata") is { } mdr)
                return mdr;
            if (root.TryGetProperty("context_management", out var cm) && CheckContextManagement(cm) is { } cmr)
                return cmr;
            if (root.TryGetProperty("tools", out var tools) && CheckTools(tools) is { } tr)
                return tr;
            if (root.TryGetProperty("system", out var system) && CheckContent(system, "system") is { } sr)
                return sr;
            if (root.TryGetProperty("messages", out var messages) && CheckMessages(messages) is { } mr)
                return mr;
            return null;
        }
    }

    private static Refusal? ObjectKeysOutside(JsonElement element, HashSet<string> allowed, string where)
    {
        if (element.ValueKind != JsonValueKind.Object) return Forbidden($"{where} must be an object");
        foreach (var p in element.EnumerateObject())
            if (!allowed.Contains(p.Name)) return Forbidden($"{where} field '{GatewayLog.Clean(p.Name)}' is not allowed");
        return null;
    }

    private static Refusal? CheckContextManagement(JsonElement cm)
    {
        if (ObjectKeysOutside(cm, ContextKeys, "context_management") is { } r) return r;
        if (!cm.TryGetProperty("edits", out var edits)) return null;
        if (edits.ValueKind != JsonValueKind.Array) return Forbidden("context_management.edits must be an array");
        foreach (var edit in edits.EnumerateArray())
        {
            if (ObjectKeysOutside(edit, ContextEditKeys, "context_management edit") is { } er) return er;
            if (!edit.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String || t.GetString() != AllowedClearEdit)
                return Forbidden($"context_management edit type must be {AllowedClearEdit}");
        }
        return null;
    }

    private static Refusal? CheckTools(JsonElement tools)
    {
        if (tools.ValueKind != JsonValueKind.Array) return Forbidden("tools must be an array");
        foreach (var tool in tools.EnumerateArray())
        {
            if (ObjectKeysOutside(tool, ToolKeys, "tool") is { } r) return r;
            if (tool.TryGetProperty("type", out var type)
                && !(type.ValueKind == JsonValueKind.String && type.GetString() == "custom"))
            {
                var shown = type.ValueKind == JsonValueKind.String ? GatewayLog.Clean(type.GetString()) : type.ValueKind.ToString();
                return Forbidden($"tool type '{shown}' is not allowed; only custom tools pass");
            }
        }
        return null;
    }

    private static Refusal? CheckMessages(JsonElement messages)
    {
        if (messages.ValueKind != JsonValueKind.Array) return Forbidden("messages must be an array");
        foreach (var message in messages.EnumerateArray())
        {
            if (ObjectKeysOutside(message, MessageKeys, "message") is { } r) return r;
            if (message.TryGetProperty("content", out var content) && CheckContent(content, "message content") is { } cr) return cr;
        }
        return null;
    }

    /// <summary>A string, or an array of content blocks (recursing into tool_result content).</summary>
    private static Refusal? CheckContent(JsonElement content, string where)
    {
        if (content.ValueKind == JsonValueKind.String) return null;
        if (content.ValueKind != JsonValueKind.Array) return Forbidden($"{where} must be a string or an array of blocks");
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) return Forbidden($"a block in {where} is not an object");
            if (!block.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
                return Forbidden($"a block in {where} has no type");
            var type = typeElement.GetString()!;
            if (!BlockTypes.Contains(type)) return Forbidden($"content block type '{GatewayLog.Clean(type)}' is not allowed");

            switch (type)
            {
                case "image":
                    if (SourceType(block) != "base64") return Forbidden("image blocks must use a base64 source");
                    break;
                case "document":
                    var st = SourceType(block);
                    if (st != "base64" && st != "text") return Forbidden("document blocks must use a base64 or text source");
                    break;
                case "tool_result":
                    if (block.TryGetProperty("content", out var inner) && CheckContent(inner, "tool_result content") is { } ir) return ir;
                    break;
            }
        }
        return null;
    }

    private static string? SourceType(JsonElement block) =>
        block.TryGetProperty("source", out var s) && s.ValueKind == JsonValueKind.Object
        && s.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;

    /// <summary>Name of the first property that appears twice in one object, at any depth.</summary>
    internal static string? FindDuplicate(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var p in element.EnumerateObject())
                {
                    if (!seen.Add(p.Name)) return p.Name;
                    if (FindDuplicate(p.Value) is { } inner) return inner;
                }
                return null;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    if (FindDuplicate(item) is { } inner) return inner;
                return null;
            default:
                return null;
        }
    }
}
