using System.Text;

namespace TaskBoard.ToolGateway;

/// <summary>
/// Looks for the run's own credentials inside the text an agent hands to a tool (URLs, queries). Checks the presented
/// token and any <c>aiboard1.</c> string, each raw, as lower-case hex and as base64 / base64url at all three byte
/// alignments, against the raw text and its percent-decoded forms. Gateway side only: the worker has its own
/// <c>SecretRedactor</c> pass over what the gateway logged.
/// </summary>
public sealed class SecretScan
{
    private const string Prefix = "aiboard1.";

    private readonly List<(string Needle, bool IgnoreCase)> _needles = [];

    /// <param name="secrets">The strings that must never appear: the presented token and the gateway's own keys.</param>
    public SecretScan(IEnumerable<string> secrets)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var secret in secrets.Append(Prefix).Where(s => s.Length >= 8))
        {
            AddForms(secret, seen);
            // A credential can be split over several queries and so appear in pieces: its dot-separated segments (payload, mac)
            // and overlapping windows of it are needles too. Any stretch of 47 or more characters holds a whole window.
            foreach (var part in secret.Split('.').Where(p => p.Length >= 16)) AddForms(part, seen);
            if (secret.Length >= WindowChars * 2)
                for (var at = 0; at + WindowChars <= secret.Length; at += WindowStride)
                    AddForms(secret.Substring(at, WindowChars), seen);
        }
    }

    private const int WindowChars = 32;
    private const int WindowStride = 16;

    private void AddForms(string s, HashSet<string> seen)
    {
        if (!seen.Add(s)) return;
        var bytes = Encoding.UTF8.GetBytes(s);
        _needles.Add((s, true));
        _needles.Add((Convert.ToHexStringLower(bytes), true));
        foreach (var form in Base64Forms(bytes))
            _needles.Add((form, false));
    }

    /// <summary>True when <paramref name="text"/> (or a percent-decoded form of it) holds a secret.</summary>
    public bool Contains(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var current = text;
        for (var round = 0; round < 4; round++)
        {
            if (Matches(current)) return true;
            var next = DecodePercent(current);
            if (next == current) break;
            current = next;
        }
        return false;
    }

    private bool Matches(string s)
    {
        foreach (var (needle, ignoreCase) in _needles)
        {
            var cmp = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (s.Contains(needle, cmp)) return true;
        }
        return false;
    }

    private static string DecodePercent(string s)
    {
        if (!s.Contains('%')) return s;
        try { return Uri.UnescapeDataString(s.Replace('+', ' ')); }
        catch (UriFormatException) { return s; }
    }

    /// <summary>
    /// The base64 text a substring of <paramref name="bytes"/> can take inside a larger base64 string: encode with 0, 1
    /// and 2 leading filler bytes, then drop the characters the filler (and the unknown following bytes) touch.
    /// </summary>
    internal static IEnumerable<string> Base64Forms(byte[] bytes)
    {
        for (var pad = 0; pad < 3; pad++)
        {
            var padded = new byte[pad + bytes.Length];
            Array.Fill(padded, (byte)'x', 0, pad);
            bytes.CopyTo(padded, pad);
            var std = Convert.ToBase64String(padded).TrimEnd('=');
            var skip = pad == 0 ? 0 : pad == 1 ? 2 : 3; // characters holding bits of the filler bytes
            if (std.Length - skip - 2 < 4) continue;
            var core = std[skip..^2];                    // the last characters depend on the bytes that follow
            yield return core;
            yield return core.Replace('+', '-').Replace('/', '_');
        }
    }
}
