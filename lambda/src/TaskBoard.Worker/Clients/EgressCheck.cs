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

    /// <summary>
    /// For Claude runs (P3-b): throws <see cref="EgressUnavailableException"/> unless the model gateway container is
    /// running, healthy, on <c>aiboard-agents</c> and built for the policy version this build expects.
    /// </summary>
    Task EnsureModelGatewayAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// For runs with web tools (P3-3): throws <see cref="EgressUnavailableException"/> unless the tool gateway, the web reader and
    /// SearXNG run healthy, the tool gateway is on <c>aiboard-agents</c>, and <c>aiboard-tools</c> is internal.
    /// </summary>
    Task EnsureToolGatewayAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Real check, via <c>docker network inspect</c> and <c>docker inspect</c> (two quick calls per run). Disabled
/// (no-op) outside agent and polling modes, and under the stub executor. Failure messages name the fix command.
/// </summary>
public sealed class EgressCheck(
    bool enabled = true,
    ProcessRunnerDelegate? processRunner = null,
    ILogger<EgressCheck>? logger = null,
    IReadOnlyList<string>? slotNames = null) : IEgressCheck
{
    /// <summary>
    /// The slot networks (P3-6) the proxy and both gateways must be attached to. Required: the worker and
    /// <c>--mode validation</c> pass <see cref="NetworkSlots.DefaultSlotNames"/>; a test that scripts docker and does not care
    /// passes <c>[]</c> explicitly. Omitting it throws, so a forgotten argument cannot silently skip the check.
    /// </summary>
    private readonly IReadOnlyList<string> _slotNames = slotNames
        ?? throw new ArgumentNullException(nameof(slotNames), "EgressCheck needs the slot network names (NetworkSlots.DefaultSlotNames(), or [] in a test).");

    private void RequireSlots(HashSet<string> attached, string what)
    {
        var missing = _slotNames.Where(s => !attached.Contains(s)).ToList();
        if (missing.Count > 0)
            throw Unavailable($"{what} is not attached to {missing.Count} of {_slotNames.Count} agent slot networks ({missing[0]}" +
                              $"{(missing.Count > 1 ? ", ..." : "")}), so an agent on those could not reach it. Fix: {FixUp}");
    }

    private readonly ProcessRunnerDelegate _run = processRunner ?? ProcessRunner.RunProcessAsync;
    /// <summary>The proxy policy this build expects: docker/egress-proxy/policy-version (a test keeps them equal).</summary>
    public const int RequiredPolicyVersion = 3; // 3 = P3-6: the proxy and gateways are on the slot networks (an older worker must fail closed against this stack)
    /// <summary>
    /// The version squid applied, written inside the container at start and after each reload by scripts/egress-proxy.ps1.
    /// Not the bind-mounted <c>policy-version</c>, which can change under a running squid.
    /// </summary>
    internal const string AppliedPolicyFile = "/run/aiboard-policy-applied";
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
        RequireSlots(attached, "the egress proxy");
        if (needsLlmNet && !attached.Contains(AgentRunProfile.LlmNetwork))
            throw Unavailable($"the egress proxy is not attached to {AgentRunProfile.LlmNetwork}, so the local model is unreachable. Fix: {FixLlmNet}");

        // A proxy started from an older checkout can still carry a policy that lets Anthropic through (A1).
        var (policyExit, policyOut, _) = await Docker(
            [.. new[] { "exec", AgentRunProfile.ProxyContainer, "cat" }, AppliedPolicyFile], cancellationToken);
        var running = policyExit == 0 && int.TryParse(policyOut.Trim(), out var v) ? v : (int?)null;
        if (running != RequiredPolicyVersion)
            throw Unavailable($"the egress proxy runs {(running is null ? "no readable policy version" : $"policy {running}")}; " +
                              $"this build needs policy {RequiredPolicyVersion}. Run from this checkout: {FixUp}");

        logger?.LogDebug("Egress check ok (proxy on {Networks})", string.Join(", ", attached.Order()));
    }

    public async Task EnsureModelGatewayAsync(CancellationToken cancellationToken)
    {
        if (!enabled) return;

        var (exit, stdout, err) = await Docker(
            ["inspect", AgentRunProfile.ModelGatewayContainer, "--format",
             "{{.State.Running}}|{{if .State.Health}}{{.State.Health.Status}}{{end}}|{{index .Config.Labels \"aiboard.policy-version\"}}|{{json .NetworkSettings.Networks}}"],
            cancellationToken);
        if (exit != 0)
            throw Unavailable($"the model gateway {AgentRunProfile.ModelGatewayContainer} does not exist ({First(err)}). " +
                              $"It needs ~/.aiboard/claude.env, then: {FixUp}");

        var parts = stdout.Trim().Split('|', 4);
        if (parts.Length != 4 || parts[0] != "true")
            throw Unavailable($"the model gateway {AgentRunProfile.ModelGatewayContainer} is not running. Fix: {FixUp}");
        if (parts[1] != "healthy")
            throw Unavailable($"the model gateway is {(parts[1].Length == 0 ? "not reporting health" : parts[1])}; it is healthy only with a valid " +
                              $"~/.aiboard/claude.env and model-gw.key. Check: pwsh scripts/egress-proxy.ps1 status; then {FixUp}");
        if (!int.TryParse(parts[2], out var built) || built != RequiredPolicyVersion)
            throw Unavailable($"the model gateway image was built for policy {(parts[2].Length == 0 ? "none" : parts[2])}; this build needs {RequiredPolicyVersion}. Fix: {FixUp}");

        try
        {
            using var doc = JsonDocument.Parse(parts[3]);
            var names = doc.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            if (!names.Contains(AgentRunProfile.AgentsNetwork))
                throw Unavailable($"the model gateway is not on {AgentRunProfile.AgentsNetwork}. Fix: {FixUp}");
            RequireSlots(names, "the model gateway");
        }
        catch (JsonException)
        {
            throw Unavailable($"could not read the networks of {AgentRunProfile.ModelGatewayContainer}. Fix: {FixUp}");
        }
    }

    internal const string WebReaderContainer = "aiboard-web-reader";
    internal const string SearxngContainer = "aiboard-searxng";

    public async Task EnsureToolGatewayAsync(CancellationToken cancellationToken)
    {
        if (!enabled) return;

        var (netExit, netOut, netErr) = await Docker(
            ["network", "inspect", AgentRunProfile.ToolsNetwork, "--format", "{{.Internal}} {{.EnableIPv6}}"], cancellationToken);
        if (netExit != 0)
            throw Unavailable($"the network {AgentRunProfile.ToolsNetwork} does not exist ({First(netErr)}). Fix: {FixUp}");
        var net = netOut.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (net.Length != 2 || net[0] != "true" || net[1] != "false")
            throw Unavailable($"the network {AgentRunProfile.ToolsNetwork} is not internal without IPv6, so the web reader's neighbours could reach out. " +
                              $"Remove it (docker network rm {AgentRunProfile.ToolsNetwork}) and run: {FixUp}");

        foreach (var container in new[] { AgentRunProfile.ToolGatewayContainer, WebReaderContainer, SearxngContainer })
        {
            var (exit, stdout, err) = await Docker(
                ["inspect", container, "--format",
                 "{{.State.Running}}|{{if .State.Health}}{{.State.Health.Status}}{{end}}|{{index .Config.Labels \"aiboard.policy-version\"}}|{{json .NetworkSettings.Networks}}"],
                cancellationToken);
            if (exit != 0)
                throw Unavailable($"{container} does not exist ({First(err)}). Fix: {FixUp}");

            var parts = stdout.Trim().Split('|', 4);
            if (parts.Length != 4 || parts[0] != "true")
                throw Unavailable($"{container} is not running. Fix: {FixUp}");
            if (parts[1] != "healthy")
                throw Unavailable($"{container} is {(parts[1].Length == 0 ? "not reporting health" : parts[1])}. Check: pwsh scripts/egress-proxy.ps1 status; then {FixUp}");
            // SearXNG is a third-party image with no policy label; the two services built here carry the policy they were built for.
            if (container != SearxngContainer && (!int.TryParse(parts[2], out var built) || built != RequiredPolicyVersion))
                throw Unavailable($"{container} was built for policy {(parts[2].Length == 0 ? "none" : parts[2])}; this build needs {RequiredPolicyVersion}. Fix: {FixUp}");

            if (container == AgentRunProfile.ToolGatewayContainer)
            {
                try
                {
                    using var doc = JsonDocument.Parse(parts[3]);
                    var names = doc.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
                    if (!names.Contains(AgentRunProfile.AgentsNetwork))
                        throw Unavailable($"the tool gateway is not on {AgentRunProfile.AgentsNetwork}. Fix: {FixUp}");
                    RequireSlots(names, "the tool gateway");
                }
                catch (JsonException)
                {
                    throw Unavailable($"could not read the networks of {container}. Fix: {FixUp}");
                }
            }
        }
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
