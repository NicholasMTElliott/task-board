namespace TaskBoard.ToolGateway;

/// <summary>Settings under <c>ToolGateway:</c>. Defaults match docker-compose.yml (secrets under /run/secrets).</summary>
public sealed class GatewayOptions
{
    /// <summary>The key that signs tool tokens (<c>tools.key</c>). The model gateway key is never mounted here.</summary>
    public string KeyFile { get; set; } = "/run/secrets/tools_key";

    /// <summary>The header key the web reader requires (<c>web-reader.key</c>).</summary>
    public string ReaderKeyFile { get; set; } = "/run/secrets/web_reader_key";

    public string ReaderUrl { get; set; } = "http://web-reader:8080";

    public string LogDir { get; set; } = "/var/log/aiboard-tools";

    /// <summary>Hard cap on tool calls per run, allowed and denied together.</summary>
    public int MaxCallsPerRun { get; set; } = 60;

    public int MaxBodyBytes { get; set; } = 64 * 1024;

    public int ReaderTimeoutSeconds { get; set; } = 90;

    public int MaxSearchQueryChars { get; set; } = 200;
    public int DefaultMaxChars { get; set; } = 20000;
    public int MaxMaxChars { get; set; } = 40000;
    public int PruneAfterHours { get; set; } = 48;

    public void Validate()
    {
        if (!Uri.TryCreate(ReaderUrl, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttp)
            throw new InvalidOperationException("ToolGateway:ReaderUrl must be an absolute http URL.");
        if (MaxCallsPerRun < 1 || MaxBodyBytes < 1024 || ReaderTimeoutSeconds < 1 || MaxSearchQueryChars < 1)
            throw new InvalidOperationException("ToolGateway: a numeric limit is out of range.");
    }
}
