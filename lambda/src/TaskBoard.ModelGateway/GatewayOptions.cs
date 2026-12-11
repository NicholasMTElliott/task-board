namespace TaskBoard.ModelGateway;

/// <summary>Settings under <c>ModelGateway:</c>. Defaults match docker-compose.yml (secret files mounted under /run/secrets).</summary>
public sealed class GatewayOptions
{
    public const string DefaultUpstream = "https://api.anthropic.com";

    /// <summary>The Claude setup-token file (<c>claude.env</c> format).</summary>
    public string ClaudeTokenFile { get; set; } = "/run/secrets/claude_token";

    /// <summary>The run-token signing key file.</summary>
    public string KeyFile { get; set; } = "/run/secrets/model_gw_key";

    /// <summary>Test override only: any value other than the default is refused outside Development.</summary>
    public string AnthropicUpstream { get; set; } = DefaultUpstream;

    /// <summary>Requests forwarded at the same time.</summary>
    public int MaxConcurrent { get; set; } = 8;

    /// <summary>Requests of one run (run token claim) at the same time, under <see cref="MaxConcurrent"/>.</summary>
    public int MaxPerRun { get; set; } = 3;

    /// <summary>Bodies parsed at the same time: parsing is the memory peak.</summary>
    public int MaxValidating { get; set; } = 2;

    /// <summary>The whole body must arrive within this many seconds (408 otherwise).</summary>
    public int BodyReadSeconds { get; set; } = 60;

    public int MaxBodyBytes { get; set; } = 16 * 1024 * 1024;

    /// <summary>Upstream read idle limit.</summary>
    public int IdleTimeoutSeconds { get; set; } = 600;

    /// <summary>Throws when the settings are unsafe for <paramref name="environmentName"/>.</summary>
    public void Validate(string environmentName)
    {
        if (!Uri.TryCreate(AnthropicUpstream, UriKind.Absolute, out var upstream) || (upstream.Scheme != "https" && upstream.Scheme != "http"))
            throw new InvalidOperationException("ModelGateway:AnthropicUpstream must be an absolute http(s) URL.");
        var isDevelopment = string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase);
        if (!isDevelopment && !string.Equals(upstream.AbsoluteUri.TrimEnd('/'), DefaultUpstream, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"ModelGateway:AnthropicUpstream may differ from {DefaultUpstream} only in Development.");
        if (MaxConcurrent < 1) throw new InvalidOperationException("ModelGateway:MaxConcurrent must be at least 1.");
        if (MaxPerRun < 1 || MaxValidating < 1 || BodyReadSeconds < 1) throw new InvalidOperationException("ModelGateway: MaxPerRun, MaxValidating and BodyReadSeconds must be at least 1.");
        if (MaxBodyBytes < 1024) throw new InvalidOperationException("ModelGateway:MaxBodyBytes is too small.");
        if (IdleTimeoutSeconds < 1) throw new InvalidOperationException("ModelGateway:IdleTimeoutSeconds must be at least 1.");
    }
}
