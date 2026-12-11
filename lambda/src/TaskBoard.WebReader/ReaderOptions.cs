namespace TaskBoard.WebReader;

/// <summary>Settings under <c>WebReader:</c>. Defaults match docker-compose.yml.</summary>
public sealed class ReaderOptions
{
    /// <summary>The static header key file (43 base64url characters), shared with the tool gateway.</summary>
    public string KeyFile { get; set; } = "/run/secrets/web_reader_key";

    /// <summary>Where SearXNG answers (the tools network).</summary>
    public string SearxngUrl { get; set; } = "http://searxng:8080";

    /// <summary>
    /// The subnet of the tools network. The reader listens on its own address inside this subnet only (and on loopback
    /// for /healthz). Required in Production; Development without it listens on every address.
    /// </summary>
    public string ListenSubnet { get; set; } = "";

    public int Port { get; set; } = 8080;

    /// <summary>Test only: CIDRs the address filter lets through. Refused outside Development.</summary>
    public string[] TestAllowCidrs { get; set; } = [];

    public int MaxConcurrent { get; set; } = 8;

    public int MaxBodyBytes { get; set; } = 5 * 1024 * 1024;

    public int ConnectSeconds { get; set; } = 10;
    public int FetchSeconds { get; set; } = 30;
    public int TotalSeconds { get; set; } = 45;
    public int MaxRedirects { get; set; } = 5;
    public int RobotsMaxBytes { get; set; } = 500 * 1024;
    public int HtmlCpuMilliseconds { get; set; } = 2000;
    public int HtmlMaxDepth { get; set; } = 256;

    public void Validate(string environmentName)
    {
        var dev = string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase);
        if (TestAllowCidrs.Length > 0 && !dev)
            throw new InvalidOperationException("WebReader:TestAllowCidrs is only allowed in Development.");
        foreach (var c in TestAllowCidrs)
            if (!Cidr.TryParse(c, out _)) throw new InvalidOperationException($"WebReader:TestAllowCidrs has an invalid entry '{c}'.");
        if (!dev && string.IsNullOrWhiteSpace(ListenSubnet))
            throw new InvalidOperationException("WebReader:ListenSubnet is required outside Development.");
        if (!string.IsNullOrWhiteSpace(ListenSubnet) && !Cidr.TryParse(ListenSubnet, out _))
            throw new InvalidOperationException("WebReader:ListenSubnet is not a valid CIDR.");
        if (!Uri.TryCreate(SearxngUrl, UriKind.Absolute, out var s) || s.Scheme != Uri.UriSchemeHttp)
            throw new InvalidOperationException("WebReader:SearxngUrl must be an absolute http URL.");
        if (MaxConcurrent < 1 || MaxBodyBytes < 1024 || ConnectSeconds < 1 || FetchSeconds < 1 || TotalSeconds < 1 || MaxRedirects < 0)
            throw new InvalidOperationException("WebReader: a numeric limit is out of range.");
    }
}
