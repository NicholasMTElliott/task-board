using Microsoft.Extensions.Options;
using TaskBoard.RunTokens;

namespace TaskBoard.ModelGateway;

/// <summary>
/// The two secrets the gateway holds: the real Claude token and the run-token signing key. Read once at start
/// (rotation = restart the gateway, see scripts/egress-proxy.ps1). A file that is missing or breaks its format leaves
/// the store not ready; <see cref="Problem"/> names the path and the rule, never content.
/// </summary>
public sealed class Credentials
{
    public Credentials(IOptions<GatewayOptions> options, ILogger<Credentials> logger)
    {
        var o = options.Value;
        var problems = new List<string>();
        try { ClaudeToken = ClaudeEnvFile.Read(o.ClaudeTokenFile); }
        catch (OwnerFileException ex) { problems.Add("Claude token file: " + ex.Message); }
        try { Key = RunTokenKeyFile.Read(o.KeyFile); }
        catch (OwnerFileException ex) { problems.Add("run token key file: " + ex.Message); }

        Problem = problems.Count == 0 ? null : string.Join("; ", problems);
        if (Problem is not null) logger.LogError("Model gateway is not ready: {Problem}", Problem);
    }

    public string? ClaudeToken { get; }
    public byte[]? Key { get; }
    public string? Problem { get; }
    public bool Ready => ClaudeToken is not null && Key is not null;
}
