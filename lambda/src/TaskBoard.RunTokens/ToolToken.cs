using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TaskBoard.RunTokens;

/// <summary>What a tool-gateway token says. Small on purpose: the owner's seed URLs travel out of band (see <see cref="SeedsSha"/>).</summary>
public sealed record ToolClaims(
    string Run, string Container, long Card, string Project, DateTimeOffset Exp,
    IReadOnlyList<string> Tools, int BudgetWebSearch, int BudgetWebFetch, string SeedsSha)
{
    public const string Audience = RunClaims.ToolsAudience;
}

/// <summary>Result of <see cref="ToolToken.Verify"/>: claims when <see cref="Ok"/>, else a short reason code.</summary>
public readonly record struct ToolTokenVerdict(ToolClaims? Claims, string Reason)
{
    public bool Ok => Claims is not null;
    public static ToolTokenVerdict Fail(string reason) => new(null, reason);
}

/// <summary>
/// The tool gateway's token: <c>aiboard1.{payload}.{mac}</c> like <see cref="RunToken"/>, signed with its own key
/// (<c>tools.key</c>), audience <c>tools</c>. Payload <c>{v, aud, run, container, card, project, exp, tools[],
/// budget{web_search, web_fetch}, seedsSha}</c>. A model-gateway token fails here on the audience and the reverse.
/// </summary>
public static class ToolToken
{
    public const int MaxTools = 8;

    public static string Issue(byte[] key, ToolClaims claims)
    {
        RequireKey(key);
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("v", 1);
            w.WriteString("aud", ToolClaims.Audience);
            w.WriteString("run", claims.Run);
            w.WriteString("container", claims.Container);
            w.WriteNumber("card", claims.Card);
            w.WriteString("project", claims.Project);
            w.WriteNumber("exp", claims.Exp.ToUnixTimeSeconds());
            w.WriteStartArray("tools");
            foreach (var t in claims.Tools) w.WriteStringValue(t);
            w.WriteEndArray();
            w.WriteStartObject("budget");
            w.WriteNumber("web_search", claims.BudgetWebSearch);
            w.WriteNumber("web_fetch", claims.BudgetWebFetch);
            w.WriteEndObject();
            w.WriteString("seedsSha", claims.SeedsSha);
            w.WriteEndObject();
        }
        var payload = Base64Url.EncodeToString(buffer.WrittenSpan);
        var mac = Base64Url.EncodeToString(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes($"{RunToken.Prefix}.{payload}")));
        return $"{RunToken.Prefix}.{payload}.{mac}";
    }

    public static ToolTokenVerdict Verify(byte[] key, string? token, DateTimeOffset now)
    {
        RequireKey(key);
        if (string.IsNullOrEmpty(token) || token.Length > 4096) return ToolTokenVerdict.Fail(RunToken.Malformed);
        var parts = token.Split('.');
        if (parts.Length != 3 || parts[0] != RunToken.Prefix || parts[1].Length == 0 || parts[2].Length == 0)
            return ToolTokenVerdict.Fail(RunToken.Malformed);

        byte[] mac;
        try { mac = Base64Url.DecodeFromChars(parts[2]); }
        catch (FormatException) { return ToolTokenVerdict.Fail(RunToken.Malformed); }
        var expected = HMACSHA256.HashData(key, Encoding.ASCII.GetBytes($"{RunToken.Prefix}.{parts[1]}"));
        if (!CryptographicOperations.FixedTimeEquals(mac, expected)) return ToolTokenVerdict.Fail(RunToken.BadSignature);

        try
        {
            using var doc = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetProperty("v").GetInt32() != 1)
                return ToolTokenVerdict.Fail(RunToken.BadClaims);
            if (!string.Equals(root.GetProperty("aud").GetString(), ToolClaims.Audience, StringComparison.Ordinal))
                return ToolTokenVerdict.Fail(RunToken.WrongAudience);

            var tools = new List<string>();
            foreach (var t in root.GetProperty("tools").EnumerateArray())
            {
                if (tools.Count >= MaxTools) return ToolTokenVerdict.Fail(RunToken.BadClaims);
                tools.Add(t.GetString() ?? throw new FormatException());
            }
            var budget = root.GetProperty("budget");
            var claims = new ToolClaims(
                root.GetProperty("run").GetString() ?? "",
                root.GetProperty("container").GetString() ?? "",
                root.GetProperty("card").GetInt64(),
                root.GetProperty("project").GetString() ?? "",
                DateTimeOffset.FromUnixTimeSeconds(root.GetProperty("exp").GetInt64()),
                tools,
                budget.GetProperty("web_search").GetInt32(),
                budget.GetProperty("web_fetch").GetInt32(),
                root.GetProperty("seedsSha").GetString() ?? "");
            if (claims.Run.Length == 0 || claims.Container.Length == 0) return ToolTokenVerdict.Fail(RunToken.BadClaims);
            if (claims.Exp <= now) return ToolTokenVerdict.Fail(RunToken.Expired);
            return new ToolTokenVerdict(claims, "ok");
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException
            or InvalidOperationException or ArgumentOutOfRangeException)
        {
            return ToolTokenVerdict.Fail(RunToken.BadClaims);
        }
    }

    /// <summary>SHA-256 (lower hex) of the canonical seed URLs joined by newlines. The empty list hashes the empty string.</summary>
    public static string SeedsHash(IEnumerable<string> canonicalSeeds) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', canonicalSeeds))));

    /// <summary>
    /// Canonicalises owner seed URLs: invalid ones dropped, duplicates removed, order kept, at most <see cref="MaxSeeds"/>.
    /// The worker and the gateway both call this, so both compute the same <see cref="SeedsHash"/>.
    /// </summary>
    public static List<string> CanonicalSeeds(IEnumerable<string> raw)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in raw)
        {
            if (result.Count >= MaxSeeds) break;
            if (UrlCanonical.Canonical(r) is { } c && seen.Add(c)) result.Add(c);
        }
        return result;
    }

    public const int MaxSeeds = 20;

    private static void RequireKey(byte[] key)
    {
        if (key is null || key.Length != RunToken.KeyBytes) throw new ArgumentException($"The signing key must be {RunToken.KeyBytes} bytes.", nameof(key));
    }
}
