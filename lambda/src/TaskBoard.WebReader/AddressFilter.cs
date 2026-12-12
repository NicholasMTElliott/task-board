using System.Net;
using System.Net.Sockets;

namespace TaskBoard.WebReader;

/// <summary>An IPv4 or IPv6 network in CIDR form.</summary>
public readonly record struct Cidr(IPAddress Network, int Prefix)
{
    public static bool TryParse(string? text, out Cidr cidr)
    {
        cidr = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var slash = text.IndexOf('/');
        if (slash <= 0 || !IPAddress.TryParse(text[..slash], out var ip)) return false;
        if (!int.TryParse(text[(slash + 1)..], out var prefix)) return false;
        var max = ip.AddressFamily == AddressFamily.InterNetwork ? 32 : ip.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : -1;
        if (max < 0 || prefix < 0 || prefix > max) return false;
        cidr = new Cidr(ip, prefix);
        return true;
    }

    public static Cidr Parse(string text) => TryParse(text, out var c) ? c : throw new FormatException($"Not a CIDR: {text}");

    public bool Contains(IPAddress address)
    {
        if (address.AddressFamily != Network.AddressFamily) return false;
        var a = address.GetAddressBytes();
        var n = Network.GetAddressBytes();
        var bits = Prefix;
        for (var i = 0; i < a.Length && bits > 0; i++, bits -= 8)
        {
            var mask = bits >= 8 ? 0xFF : (0xFF << (8 - bits)) & 0xFF;
            if ((a[i] & mask) != (n[i] & mask)) return false;
        }
        return true;
    }
}

/// <summary>
/// Which resolved addresses the reader may connect to. A pure function: IPv4 answers are blocked inside the special-use
/// ranges and the reader's own interface subnets; IPv6 answers are blocked everywhere outside global unicast 2000::/3
/// minus the transition and documentation ranges. A host with any blocked answer is refused as a whole.
/// </summary>
public sealed class AddressFilter(IEnumerable<Cidr>? extraBlocked = null, IEnumerable<Cidr>? allowed = null)
{
    private static readonly Cidr[] BlockedV4 =
    [
        Cidr.Parse("0.0.0.0/8"), Cidr.Parse("10.0.0.0/8"), Cidr.Parse("100.64.0.0/10"), Cidr.Parse("127.0.0.0/8"),
        Cidr.Parse("169.254.0.0/16"), Cidr.Parse("172.16.0.0/12"), Cidr.Parse("192.0.0.0/24"), Cidr.Parse("192.0.2.0/24"),
        Cidr.Parse("192.88.99.0/24"), Cidr.Parse("192.168.0.0/16"), Cidr.Parse("198.18.0.0/15"), Cidr.Parse("198.51.100.0/24"),
        Cidr.Parse("203.0.113.0/24"), Cidr.Parse("224.0.0.0/4"), Cidr.Parse("240.0.0.0/4"), Cidr.Parse("255.255.255.255/32"),
    ];

    private static readonly Cidr GlobalV6 = Cidr.Parse("2000::/3");

    private static readonly Cidr[] BlockedInsideGlobalV6 =
    [
        Cidr.Parse("2001::/23"), Cidr.Parse("2001:db8::/32"), Cidr.Parse("2002::/16"), Cidr.Parse("3fff::/20"),
        Cidr.Parse("64:ff9b::/96"), Cidr.Parse("64:ff9b:1::/48"),
    ];

    private readonly Cidr[] _extra = (extraBlocked ?? []).ToArray();
    private readonly Cidr[] _allowed = (allowed ?? []).ToArray();

    public bool IsBlocked(IPAddress address)
    {
        // Test seam (Development only, see ReaderOptions): an explicit allow wins.
        foreach (var a in _allowed) if (a.Contains(address)) return false;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            foreach (var b in BlockedV4) if (b.Contains(address)) return true;
            foreach (var b in _extra) if (b.Contains(address)) return true;
            return false;
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // IPv4-mapped and everything else outside 2000::/3 (::, ::1, fc00::/7, fe80::/10, ff00::/8 ...) is refused.
            if (!GlobalV6.Contains(address)) return true;
            foreach (var b in BlockedInsideGlobalV6) if (b.Contains(address)) return true;
            foreach (var b in _extra) if (b.Contains(address)) return true;
            return false;
        }
        return true;
    }

    /// <summary>
    /// Checks one host's answers. Any blocked answer refuses the host. Only an IPv4 answer may be connected to.
    /// Returns the addresses to try (in answer order) or an error value.
    /// </summary>
    public (IReadOnlyList<IPAddress> Targets, string? Error) Check(IReadOnlyCollection<IPAddress> answers)
    {
        if (answers.Count == 0) return ([], "host does not resolve");
        foreach (var a in answers)
            if (IsBlocked(a)) return ([], "blocked address");
        var v4 = answers.Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToList();
        return v4.Count == 0 ? ([], "no IPv4 address") : (v4, null);
    }
}
