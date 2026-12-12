using System.Text;

namespace TaskBoard.RunTokens;

/// <summary>
/// The one URL normal form shared by the tool gateway, the web reader and the worker. Lowercase scheme and punycode host,
/// default port and fragment dropped, path and query as <see cref="Uri"/> normalises them. Anything that is not a plain
/// http(s) URL to a DNS name is rejected (null), so the gateway and the reader compare identical strings.
/// </summary>
public static class UrlCanonical
{
    public const int MaxLength = 2048;

    /// <summary>The canonical form, or null when the input cannot be one. Idempotent: Canonical(Canonical(x)) == Canonical(x).</summary>
    public static string? Canonical(string? input)
    {
        if (string.IsNullOrEmpty(input) || input.Length > MaxLength) return null;
        foreach (var c in input)
        {
            // Whitespace, control characters and backslashes make parsers disagree about where the host ends.
            if (c <= ' ' || c == '\\' || c == '\u007f' || char.IsControl(c)) return null;
        }
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        if (uri.UserInfo.Length != 0) return null;
        if (uri.HostNameType != UriHostNameType.Dns) return null;
        // Only each scheme's own port: http on 80, https on 443. http://host:443 (plain text to the TLS port) and https://host:80 are refused.
        if (uri.Port != (uri.Scheme == Uri.UriSchemeHttps ? 443 : 80)) return null;

        var host = uri.IdnHost.ToLowerInvariant();
        if (host.Length == 0 || host.EndsWith('.') || host.Contains("..", StringComparison.Ordinal)) return null;

        var sb = new StringBuilder(input.Length + 8);
        sb.Append(uri.Scheme).Append("://").Append(host);
        if (!uri.IsDefaultPort) sb.Append(':').Append(uri.Port);
        sb.Append(uri.PathAndQuery);
        var result = sb.ToString();
        return result.Length > MaxLength ? null : result;
    }

    /// <summary>True when <paramref name="input"/> is already canonical.</summary>
    public static bool IsCanonical(string? input) => input is not null && string.Equals(Canonical(input), input, StringComparison.Ordinal);
}
