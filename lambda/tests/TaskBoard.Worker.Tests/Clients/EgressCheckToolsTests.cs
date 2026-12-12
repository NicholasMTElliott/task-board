using Microsoft.Extensions.Logging.Abstractions;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>P3-3: a run with web tools needs the tool gateway, the web reader and SearXNG up, and aiboard-tools internal.</summary>
public class EgressCheckToolsTests
{
    private const string AgentsAndTools = "{\"aiboard-agents\":{},\"aiboard-tools\":{}}";
    private const string ToolsOnly = "{\"aiboard-tools\":{},\"aiboard-reader-egress\":{}}";

    /// <summary>Fake docker: the network inspect answer, then one inspect answer per container name.</summary>
    private static ProcessRunnerDelegate Docker(
        (int, string, string) network, Dictionary<string, (int, string, string)> containers, List<string[]>? calls = null) =>
        (exe, args, _, _, _, _, _, _, _) =>
        {
            calls?.Add(args);
            if (args[0] == "network") return Task.FromResult(network);
            return Task.FromResult(containers.TryGetValue(args[1], out var a) ? a : (1, "", "Error: No such object: " + args[1]));
        };

    private static readonly (int, string, string) InternalNet = (0, "true false\n", "");

    private static Dictionary<string, (int, string, string)> Healthy() => new()
    {
        ["aiboard-tool-gw"] = (0, $"true|healthy|3|{AgentsAndTools}\n", ""),
        ["aiboard-web-reader"] = (0, $"true|healthy|3|{ToolsOnly}\n", ""),
        ["aiboard-searxng"] = (0, $"true|healthy||{ToolsOnly}\n", ""), // third-party image: no policy label
    };

    private static EgressCheck Check(ProcessRunnerDelegate run, bool enabled = true) => new(enabled, run, NullLogger<EgressCheck>.Instance, []);

    [Fact]
    public async Task Healthy_Passes() =>
        await Check(Docker(InternalNet, Healthy())).EnsureToolGatewayAsync(CancellationToken.None);

    [Fact]
    public async Task Disabled_RunsNothing()
    {
        var calls = new List<string[]>();
        await Check(Docker((1, "", "boom"), [], calls), enabled: false).EnsureToolGatewayAsync(CancellationToken.None);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task MissingToolsNetwork_Throws()
    {
        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() =>
            Check(Docker((1, "", "Error: No such network: aiboard-tools"), Healthy())).EnsureToolGatewayAsync(CancellationToken.None));
        Assert.Contains("aiboard-tools", ex.Message);
        Assert.Contains("pwsh scripts/egress-proxy.ps1 up", ex.Message);
    }

    [Theory]
    [InlineData("false false")]
    [InlineData("true true")]
    public async Task AToolsNetworkThatIsNotInternalWithoutIpv6_Throws(string answer)
    {
        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() =>
            Check(Docker((0, answer + "\n", ""), Healthy())).EnsureToolGatewayAsync(CancellationToken.None));
        Assert.Contains("internal", ex.Message);
    }

    [Theory]
    [InlineData("aiboard-tool-gw")]
    [InlineData("aiboard-web-reader")]
    [InlineData("aiboard-searxng")]
    public async Task AMissingService_Throws_NamingIt(string container)
    {
        var containers = Healthy();
        containers.Remove(container);
        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() =>
            Check(Docker(InternalNet, containers)).EnsureToolGatewayAsync(CancellationToken.None));
        Assert.Contains(container, ex.Message);
        Assert.Contains("pwsh scripts/egress-proxy.ps1 up", ex.Message);
    }

    [Theory]
    [InlineData("false|healthy|2", "not running")]
    [InlineData("true|unhealthy|2", "unhealthy")]
    [InlineData("true|starting|2", "starting")]
    [InlineData("true||2", "not reporting health")]
    [InlineData("true|healthy|1", "policy 1")]
    [InlineData("true|healthy|", "policy none")]
    public async Task AServiceNotRunningHealthyOnThisPolicy_Throws(string head, string expectedPart)
    {
        var containers = Healthy();
        containers["aiboard-web-reader"] = (0, $"{head}|{ToolsOnly}", "");
        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() =>
            Check(Docker(InternalNet, containers)).EnsureToolGatewayAsync(CancellationToken.None));
        Assert.Contains("aiboard-web-reader", ex.Message);
        Assert.Contains(expectedPart, ex.Message);
    }

    [Fact]
    public async Task SearxngUnhealthy_Throws_ButItsMissingPolicyLabelIsFine()
    {
        var containers = Healthy();
        containers["aiboard-searxng"] = (0, $"true|unhealthy||{ToolsOnly}", "");
        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() =>
            Check(Docker(InternalNet, containers)).EnsureToolGatewayAsync(CancellationToken.None));
        Assert.Contains("aiboard-searxng", ex.Message);
    }

    [Fact]
    public async Task TheToolGatewayNotOnTheAgentsNetwork_Throws()
    {
        var containers = Healthy();
        containers["aiboard-tool-gw"] = (0, "true|healthy|3|{\"aiboard-tools\":{}}", "");
        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() =>
            Check(Docker(InternalNet, containers)).EnsureToolGatewayAsync(CancellationToken.None));
        Assert.Contains("aiboard-agents", ex.Message);
    }

    [Fact]
    public async Task ADockerFailure_BecomesEgressUnavailable_NotAnError()
    {
        var run = new ProcessRunnerDelegate((exe, args, _, _, _, _, _, _, _) => throw new System.ComponentModel.Win32Exception("docker not found"));
        await Assert.ThrowsAsync<EgressUnavailableException>(() => Check(run).EnsureToolGatewayAsync(CancellationToken.None));
        Assert.IsAssignableFrom<AgentEnvironmentUnavailableException>(new EgressUnavailableException("x"));
    }

    [Fact]
    public void TheToolServicesAreOnTheAgentsNetworkOnlyThroughTheGateway()
    {
        // The agents network is the one agents run on; the tools network never appears in their docker run flags.
        var flags = AgentRunProfile.Build(new DockerClaudeAgentOptions(), AgentKind.Claude, "aiboard-slot-07", withTools: true);
        Assert.Equal("aiboard-slot-07", flags[Array.IndexOf(flags.ToArray(), "--network") + 1]);
        Assert.DoesNotContain(flags, f => f.Contains(AgentRunProfile.ToolsNetwork));
    }
}
