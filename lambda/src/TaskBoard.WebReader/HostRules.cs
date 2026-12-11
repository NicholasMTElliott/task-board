using TaskBoard.RunTokens;

namespace TaskBoard.WebReader;

/// <summary>Which URLs the reader will even try. Input must already be canonical (<see cref="UrlCanonical"/>).</summary>
public static class HostRules
{
    private static readonly string[] BlockedSuffixes = [".localhost", ".local", ".internal", ".home.arpa"];

    /// <summary>Null when the URL may be fetched; otherwise a short reason (an error value for the caller).</summary>
    public static string? Refuse(string url, out Uri uri)
    {
        uri = null!;
        if (UrlCanonical.Canonical(url) is not { } canonical || !string.Equals(canonical, url, StringComparison.Ordinal))
            return "url is not canonical";
        if (!Uri.TryCreate(canonical, UriKind.Absolute, out var parsed)) return "url is not valid";
        uri = parsed;
        if (uri.Query.Length > 513) return "query is too long";
        return RefuseHost(uri.IdnHost);
    }

    public static string? RefuseHost(string host)
    {
        host = host.ToLowerInvariant();
        if (host is "localhost" or "host.docker.internal") return "blocked host";
        foreach (var s in BlockedSuffixes)
            if (host.EndsWith(s, StringComparison.Ordinal)) return "blocked host";
        var labels = host.Split('.');
        if (labels.Length < 2) return "host needs at least two labels";
        var tld = labels[^1];
        // Alphabetic TLD (an IDN TLD arrives as xn--...; it still ends in letters and digits after the prefix).
        if (tld.StartsWith("xn--", StringComparison.Ordinal) ? tld.Length < 6 : !tld.All(c => c is >= 'a' and <= 'z') || tld.Length < 2)
            return "host has no valid top-level domain";
        return null;
    }
}
