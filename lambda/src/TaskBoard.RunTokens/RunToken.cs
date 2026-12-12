using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TaskBoard.RunTokens;

/// <summary>What a run token says. <see cref="Aud"/> names the one service that accepts it.</summary>
public sealed record RunClaims(string Aud, string Run, long Card, string Project, string Provider, DateTimeOffset Exp)
{
    public const string ModelAudience = "model";
    public const string ToolsAudience = "tools";
}

/// <summary>Result of <see cref="RunToken.Verify"/>: claims when <see cref="Ok"/>, else a short reason code.</summary>
public readonly record struct RunTokenVerdict(RunClaims? Claims, string Reason)
{
    public bool Ok => Claims is not null;
    public static RunTokenVerdict Fail(string reason) => new(null, reason);
}

/// <summary>
/// A signed, expiring per-run token: <c>aiboard1.{payload}.{mac}</c>. The payload is base64url JSON
/// <c>{v, aud, run, card, project, provider, exp}</c>; the mac is base64url HMAC-SHA256 over <c>"aiboard1." + payload</c>.
/// Each service checks <c>aud</c>, so a model-gateway token is useless at the tool gateway and the reverse.
/// </summary>
public static class RunToken
{
    public const string Prefix = "aiboard1";
    public const int KeyBytes = 32;

    // Reason codes (also used in gateway logs). Never a token.
    public const string Malformed = "malformed";
    public const string BadSignature = "bad-signature";
    public const string Expired = "expired";
    public const string WrongAudience = "wrong-audience";
    public const string BadClaims = "bad-claims";

    public static string Issue(byte[] key, RunClaims claims)
    {
        RequireKey(key);
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("v", 1);
            w.WriteString("aud", claims.Aud);
            w.WriteString("run", claims.Run);
            w.WriteNumber("card", claims.Card);
            w.WriteString("project", claims.Project);
            w.WriteString("provider", claims.Provider);
            w.WriteNumber("exp", claims.Exp.ToUnixTimeSeconds());
            w.WriteEndObject();
        }
        var payload = Base64Url.EncodeToString(buffer.WrittenSpan);
        return $"{Prefix}.{payload}.{Sign(key, payload)}";
    }

    public static RunTokenVerdict Verify(byte[] key, string? token, string expectedAudience, DateTimeOffset now)
    {
        RequireKey(key);
        if (string.IsNullOrEmpty(token) || token.Length > 4096) return RunTokenVerdict.Fail(Malformed);
        var parts = token.Split('.');
        if (parts.Length != 3 || parts[0] != Prefix || parts[1].Length == 0 || parts[2].Length == 0)
            return RunTokenVerdict.Fail(Malformed);

        byte[] mac;
        try { mac = Base64Url.DecodeFromChars(parts[2]); }
        catch (FormatException) { return RunTokenVerdict.Fail(Malformed); }

        var expected = HMACSHA256.HashData(key, Encoding.ASCII.GetBytes($"{Prefix}.{parts[1]}"));
        if (!CryptographicOperations.FixedTimeEquals(mac, expected)) return RunTokenVerdict.Fail(BadSignature);

        RunClaims claims;
        try
        {
            using var doc = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetProperty("v").GetInt32() != 1)
                return RunTokenVerdict.Fail(BadClaims);
            // A token for another service (a tool token at the model gateway) is named for what it is, not as a malformed one.
            if (!string.Equals(root.GetProperty("aud").GetString(), expectedAudience, StringComparison.Ordinal))
                return RunTokenVerdict.Fail(WrongAudience);
            claims = new RunClaims(
                root.GetProperty("aud").GetString() ?? "",
                root.GetProperty("run").GetString() ?? "",
                root.GetProperty("card").GetInt64(),
                root.GetProperty("project").GetString() ?? "",
                root.GetProperty("provider").GetString() ?? "",
                DateTimeOffset.FromUnixTimeSeconds(root.GetProperty("exp").GetInt64()));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException
            or InvalidOperationException or ArgumentOutOfRangeException)
        {
            return RunTokenVerdict.Fail(BadClaims);
        }

        if (!string.Equals(claims.Aud, expectedAudience, StringComparison.Ordinal)) return RunTokenVerdict.Fail(WrongAudience);
        if (claims.Exp <= now) return RunTokenVerdict.Fail(Expired);
        return new RunTokenVerdict(claims, "ok");
    }

    private static string Sign(byte[] key, string payload) =>
        Base64Url.EncodeToString(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes($"{Prefix}.{payload}")));

    private static void RequireKey(byte[] key)
    {
        if (key is null || key.Length != KeyBytes) throw new ArgumentException($"The signing key must be {KeyBytes} bytes.", nameof(key));
    }
}
