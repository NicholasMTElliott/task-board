using System.Text.Json;

namespace TaskBoard.Worker.Clients;

/// <summary>Per-run check that the agent isolation (internal network + egress proxy) is in place.</summary>
public interface IEgressCheck
{
    /// <summary>
    /// Throws <see cref="EgressUnavailableException"/> unless <c>aiboard-agents</c> exists and is internal, and the
    /// egress proxy runs on it (and on <c>llm-net</c> when <paramref name="needsLlmNet"/>).
    /// </summary>
    Task EnsureAsync(bool needsLlmNet, CancellationToken cancellationToken);
}

/// <summary>
/// Real check, via <c>docker network inspect</c> and <c>docker inspect</c> (two quick calls per run). Disabled
/// (no-op) outside agent and polling modes, and under the stub executor. Failure messages name the fix command.
/// </summary>
public sealed class EgressCheck(
    bool enabled = true,
    ProcessRunnerDelegate? processRunner = null,
    ILogger<EgressCheck>? logger = null) : IEgressCheck
{
    private readonly ProcessRunnerDelegate _run = processRunner ?? ProcessRunner.RunProcessAsync;
    /// <summary>The proxy policy this build expects: docker/egress-proxy/policy-version (a test keeps them equal).</summary>
    public const int RequiredPolicyVersion = 2;
    internal const string FixUp = "pwsh scripts/egress-proxy.ps1 up";
    internal static readonly string FixLlmNet = $"docker network connect {AgentRunProfile.LlmNetwork} {AgentRunProfile.ProxyContainer}";

    public async Task EnsureAsync(bool needsLlmNet, CancellationToken cancellationToken)
    {
        if (!enabled) return;

        var (netExit, netOut, netErr) = await Docker(
            ["network", "inspect", AgentRunProfile.AgentsNetwork, "--format", "{{.Internal}} {{.EnableIPv6}}"], cancellationToken);
        if (netExit != 0)
            throw Unavailable($"the network {AgentRunProfile.AgentsNetwork} does not exist ({First(netErr)}). Fix: {FixUp}");
        var net = netOut.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (net.Length != 2 || net[0] != "true")
            throw Unavailable($"the network {AgentRunProfile.AgentsNetwork} is not internal, so agents would have a route out. " +
                              $"Remove it (docker network rm {AgentRunProfile.AgentsNetwork}) and run: {FixUp}");
        if (net[1] != "false")
            throw Unavailable($"the network {AgentRunProfile.AgentsNetwork} has IPv6 enabled. " +
                              $"Remove it (docker network rm {AgentRunProfile.AgentsNetwork}) and run: {FixUp}");

        var (exit, stdout, err) = await Docker(
            ["inspect", AgentRunProfile.ProxyContainer, "--format", "{{.State.Running}}|{{json .NetworkSettings.Networks}}"], cancellationToken);
        if (exit != 0)
            throw Unavailable($"the egress proxy {AgentRunProfile.ProxyContainer} does not exist ({First(err)}). Fix: {FixUp}");

        var parts = stdout.Trim().Split('|', 2);
        if (parts.Length != 2 || parts[0] != "true")
            throw Unavailable($"the egress proxy {AgentRunProfile.ProxyContainer} is not running. Fix: {FixUp}");

        HashSet<string> attached;
        try
        {
            using var doc = JsonDocument.Parse(parts[1]);
            attached = doc.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            throw Unavailable($"could not read the networks of {AgentRunProfile.ProxyContainer}. Fix: {FixUp}");
        }

        if (!attached.Contains(AgentRunProfile.AgentsNetwork))
            throw Unavailable($"the egress proxy is not on {AgentRunProfile.AgentsNetwork}. Fix: {FixUp}");
        if (needsLlmNet && !attached.Contains(AgentRunProfile.LlmNetwork))
            throw Unavailable($"the egress proxy is not attached to {AgentRunProfile.LlmNetwork}, so the local model is unreachable. Fix: {FixLlmNet}");

        logger?.LogDebug("Egress check ok (proxy on {Networks})", string.Join(", ", attached.Order()));
    }

    /// <summary>
    /// Runs one docker command. Any failure other than the caller's own cancellation (timeout, docker missing,
    /// a Win32 error, anything) becomes <see cref="EgressUnavailableException"/>: the card stays, never Error.
    /// </summary>
    private async Task<(int ExitCode, string Stdout, string Stderr)> Docker(string[] args, CancellationToken ct)
    {
        try
        {
            return await _run("docker", args, Directory.GetCurrentDirectory(), 20, ct, agentName: "Egress check");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw Unavailable($"could not run `docker {args[0]}` ({ex.GetType().Name}: {First(ex.Message)}). Is Docker running? Fix: {FixUp}");
        }
    }

    private static EgressUnavailableException Unavailable(string reason) =>
        new($"Agent isolation is not in place: {reason}");

    private static string First(string text)
    {
        var line = (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "no output";
        return line.Length > 160 ? line[..160] : line;
    }
}
