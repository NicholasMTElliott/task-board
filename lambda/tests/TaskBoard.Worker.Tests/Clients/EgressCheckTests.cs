using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;

namespace TaskBoard.Worker.Tests.Clients;

public class EgressCheckTests
{
    private const string Networks = "{\"aiboard-agents\":{},\"aiboard-egress\":{}}";

    private static readonly (int, string, string) PolicyOk = (0, "3\n", "");

    /// <summary>Fake docker: network inspect answer + proxy inspect answer + the proxy's policy version (docker exec cat).</summary>
    private static ProcessRunnerDelegate Docker(
        (int, string, string) network, (int, string, string) proxy, List<string[]>? calls = null,
        (int, string, string)? policy = null) =>
        (exe, args, _, _, _, _, _, _, _) =>
        {
            calls?.Add(args);
            return Task.FromResult(args[0] == "network" ? network : args[0] == "exec" ? policy ?? PolicyOk : proxy);
        };

    private static readonly (int, string, string) InternalNet = (0, "true false\n", "");

    private static EgressCheck Check(ProcessRunnerDelegate run, bool enabled = true) =>
        new(enabled, run, NullLogger<EgressCheck>.Instance, []);

    [Fact]
    public async Task Healthy_Passes()
    {
        await Check(Docker(InternalNet, (0, $"true|{Networks}\n", ""))).EnsureAsync(false, CancellationToken.None);
    }

    [Fact]
    public async Task Disabled_RunsNoDockerCommands()
    {
        var calls = new List<string[]>();
        await Check(Docker((1, "", "boom"), (1, "", "boom"), calls), enabled: false).EnsureAsync(true, CancellationToken.None);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task MissingNetwork_ThrowsWithTheFixCommand()
    {
        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() =>
            Check(Docker((1, "", "Error: No such network: aiboard-agents"), (0, "", ""))).EnsureAsync(false, CancellationToken.None));

        Assert.Contains("aiboard-agents", ex.Message);
        Assert.Contains("pwsh scripts/egress-proxy.ps1 up", ex.Message);
    }

    [Theory]
    [InlineData("false false")]
    [InlineData("false true")]
    [InlineData("true true")]
    [InlineData("")]
    public async Task NetworkNotInternalOrWithIpv6_Throws(string inspect)
    {
        await Assert.ThrowsAsync<EgressUnavailableException>(() =>
            Check(Docker((0, inspect, ""), (0, $"true|{Networks}", ""))).EnsureAsync(false, CancellationToken.None));
    }

    [Fact]
    public async Task ProxyMissing_Throws()
    {
        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() =>
            Check(Docker(InternalNet, (1, "", "Error: No such object: aiboard-egress-proxy"))).EnsureAsync(false, CancellationToken.None));
        Assert.Contains("aiboard-egress-proxy", ex.Message);
    }

    [Fact]
    public async Task ProxyStopped_Throws()
    {
        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() =>
            Check(Docker(InternalNet, (0, $"false|{Networks}", ""))).EnsureAsync(false, CancellationToken.None));
        Assert.Contains("not running", ex.Message);
    }

    [Fact]
    public async Task ProxyNotOnAgentsNetwork_Throws()
    {
        await Assert.ThrowsAsync<EgressUnavailableException>(() =>
            Check(Docker(InternalNet, (0, "true|{\"aiboard-egress\":{}}", ""))).EnsureAsync(false, CancellationToken.None));
    }

    [Fact]
    public async Task Qwen_NeedsTheProxyOnLlmNet_OthersDoNot()
    {
        var run = Docker(InternalNet, (0, $"true|{Networks}", ""));

        await Check(run).EnsureAsync(needsLlmNet: false, CancellationToken.None);
        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() =>
            Check(run).EnsureAsync(needsLlmNet: true, CancellationToken.None));
        Assert.Contains("docker network connect llm-net aiboard-egress-proxy", ex.Message);

        var withLlm = Docker(InternalNet, (0, "true|{\"aiboard-agents\":{},\"aiboard-egress\":{},\"llm-net\":{}}", ""));
        await Check(withLlm).EnsureAsync(needsLlmNet: true, CancellationToken.None);
    }

    // ── the proxy must run the policy this build expects (P3-b A1) ──

    [Fact]
    public void RequiredPolicyVersion_IsThree_TheVersionOfTheSlotNetworkStack() =>
        Assert.Equal(3, EgressCheck.RequiredPolicyVersion);

    [Theory]
    [InlineData("1\n")]
    [InlineData("2\n")] // the P3-5 stack: an old proxy must be refused by this build
    [InlineData("4\n")]
    [InlineData("two")]
    [InlineData("")]
    public async Task ProxyWithAnotherPolicyVersion_Throws_WithTheFix(string answer)
    {
        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() =>
            Check(Docker(InternalNet, (0, $"true|{Networks}", ""), policy: (0, answer, ""))).EnsureAsync(false, CancellationToken.None));

        Assert.Contains("policy", ex.Message);
        Assert.Contains("pwsh scripts/egress-proxy.ps1 up", ex.Message);
    }

    [Fact]
    public async Task ProxyWhoseVersionCannotBeRead_Throws()
    {
        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() =>
            Check(Docker(InternalNet, (0, $"true|{Networks}", ""), policy: (1, "", "cat: no such file"))).EnsureAsync(false, CancellationToken.None));

        Assert.Contains("no readable policy version", ex.Message);
    }

    [Fact]
    public async Task PolicyVersion_IsTheOneSquidApplied_NotTheBindMountedFile()
    {
        var calls = new List<string[]>();
        await Check(Docker(InternalNet, (0, $"true|{Networks}", ""), calls)).EnsureAsync(false, CancellationToken.None);

        var exec = Assert.Single(calls, c => c[0] == "exec");
        // Off the mount: the mounted file can change under a running squid, this one is written at start and after a reload.
        Assert.Equal(["exec", "aiboard-egress-proxy", "cat", "/run/aiboard-policy-applied"], exec);
        Assert.DoesNotContain(exec, a => a.StartsWith("/etc/aiboard/proxy"));
    }

    // ── the model gateway (Claude runs) ──

    private const string GwNets = "{\"aiboard-agents\":{},\"aiboard-egress\":{}}";

    private static ProcessRunnerDelegate Gateway((int, string, string) answer, List<string[]>? calls = null) =>
        (exe, args, _, _, _, _, _, _, _) => { calls?.Add(args); return Task.FromResult(answer); };

    [Fact]
    public async Task Gateway_RunningHealthyOnAgentsWithThePolicy_Passes()
    {
        await Check(Gateway((0, $"true|healthy|3|{GwNets}\n", ""))).EnsureModelGatewayAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Gateway_Disabled_RunsNothing()
    {
        var calls = new List<string[]>();
        await Check(Gateway((1, "", "boom"), calls), enabled: false).EnsureModelGatewayAsync(CancellationToken.None);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Gateway_Missing_ThrowsNamingTheContainerAndTheFix()
    {
        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() =>
            Check(Gateway((1, "", "Error: No such object: aiboard-model-gw"))).EnsureModelGatewayAsync(CancellationToken.None));

        Assert.Contains("aiboard-model-gw", ex.Message);
        Assert.Contains("claude.env", ex.Message);
        Assert.Contains("pwsh scripts/egress-proxy.ps1 up", ex.Message);
    }

    [Theory]
    [InlineData("false|healthy|2", "not running")]
    [InlineData("true|unhealthy|2", "unhealthy")]
    [InlineData("true|starting|2", "starting")]
    [InlineData("true||2", "not reporting health")]
    [InlineData("true|healthy|1", "policy 1")]
    [InlineData("true|healthy|", "policy none")]
    public async Task Gateway_NotRunningHealthyOrOnAnOldPolicy_Throws(string head, string expectedPart)
    {
        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() =>
            Check(Gateway((0, $"{head}|{GwNets}", ""))).EnsureModelGatewayAsync(CancellationToken.None));

        Assert.Contains(expectedPart, ex.Message);
    }

    [Fact]
    public async Task Gateway_NotOnTheAgentsNetwork_Throws()
    {
        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() =>
            Check(Gateway((0, "true|healthy|3|{\"aiboard-egress\":{}}", ""))).EnsureModelGatewayAsync(CancellationToken.None));

        Assert.Contains("aiboard-agents", ex.Message);
    }

    [Fact]
    public async Task Gateway_DockerFailure_BecomesEgressUnavailable()
    {
        ProcessRunnerDelegate run = (_, _, _, _, _, _, _, _, _) => throw new TimeoutException("boom");
        await Assert.ThrowsAsync<EgressUnavailableException>(() => Check(run).EnsureModelGatewayAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(typeof(TimeoutException))]
    [InlineData(typeof(System.ComponentModel.Win32Exception))]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(CliInfrastructureException))]
    public async Task AnyDockerCallFailure_BecomesEgressUnavailable_OnEitherCall(Type exceptionType)
    {
        foreach (var failOn in new[] { "network", "inspect", "exec" })
        {
            ProcessRunnerDelegate run = (_, args, _, _, _, _, _, _, _) =>
                args[0] == failOn
                    ? throw (Exception)Activator.CreateInstance(exceptionType, "boom")!
                    : Task.FromResult(args[0] == "network" ? InternalNet : args[0] == "exec" ? PolicyOk : (0, $"true|{Networks}", ""));

            var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() =>
                Check(run).EnsureAsync(false, CancellationToken.None));
            Assert.Contains("pwsh scripts/egress-proxy.ps1 up", ex.Message);
        }
    }

    [Fact]
    public async Task CallerCancellation_IsNotWrapped()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        ProcessRunnerDelegate run = (_, _, _, _, ct, _, _, _, _) => throw new OperationCanceledException(ct);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Check(run).EnsureAsync(false, cts.Token));
    }

    // ── executors: the check runs before any container, a failure never starts docker run ──

    private sealed class FailingCheck : IEgressCheck
    {
        public Task EnsureAsync(bool needsLlmNet, CancellationToken ct) =>
            throw new EgressUnavailableException("Agent isolation is not in place: test");
    }

    private static AgentExecutionContext Context() =>
        new("42", "t", Path.GetTempPath(), "do it", Path.Combine(Path.GetTempPath(), "p.md"), "m");

    [Fact]
    public async Task ClaudeExecutor_ThrowsBeforeAnyProcess_WhenTheCheckFails()
    {
        var spawned = 0;
        ProcessRunnerDelegate run = (_, _, _, _, _, _, _, _, _) => { spawned++; return Task.FromResult((0, "", "")); };
        var executor = new DockerClaudeAgentExecutor(
            Options.Create(new DockerClaudeAgentOptions()),
            Helpers.TestProject.Key, NullLogger<DockerClaudeAgentExecutor>.Instance,
            mountBuilder: null, processRunner: run, egressCheck: new FailingCheck());

        await Assert.ThrowsAsync<EgressUnavailableException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));
        Assert.Equal(0, spawned);
    }

    [Fact]
    public async Task CodexExecutor_ThrowsBeforeAnyProcess_WhenTheCheckFails()
    {
        var spawned = 0;
        ProcessRunnerDelegate run = (_, _, _, _, _, _, _, _, _) => { spawned++; return Task.FromResult((0, "", "")); };
        var executor = new DockerCodexAgentExecutor(
            Options.Create(new DockerCodexAgentOptions()),
            Helpers.TestProject.Key, NullLogger<DockerCodexAgentExecutor>.Instance,
            mountBuilder: null, processRunner: run, egressCheck: new FailingCheck());

        await Assert.ThrowsAsync<EgressUnavailableException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));
        Assert.Equal(0, spawned);
    }

    [Fact]
    public async Task QwenExecutor_AsksForLlmNet()
    {
        bool? asked = null;
        var check = new RecordingCheck(n => asked = n);
        var executor = new DockerClaudeQwenAgentExecutor(
            Options.Create(new DockerClaudeQwenAgentOptions()),
            Helpers.TestProject.Key, NullLogger<DockerClaudeQwenAgentExecutor>.Instance,
            mountBuilder: null, processRunner: (_, _, _, _, _, _, _, _, _) => throw new InvalidOperationException("stop"),
            egressCheck: check);

        await Assert.ThrowsAnyAsync<Exception>(() => executor.ExecuteAsync(Context(), CancellationToken.None));
        Assert.True(asked);
    }

    private sealed class RecordingCheck(Action<bool> record) : IEgressCheck
    {
        public Task EnsureAsync(bool needsLlmNet, CancellationToken ct) { record(needsLlmNet); return Task.CompletedTask; }
    }

    // ── handling: like a rate limit, the card stays; never a role fallback ──

    [Fact]
    public void EgressUnavailable_IsAnAgentEnvironmentFailure_AndNeverTriggersRoleFallback()
    {
        var ex = new EgressUnavailableException("x");
        Assert.IsAssignableFrom<AgentEnvironmentUnavailableException>(ex);
        Assert.False(RoleInvoker.ShouldFallback(ex, new HashSet<FailureReason>(Enum.GetValues<FailureReason>())));
        Assert.False(RoleInvoker.ShouldFallback(new ClaudeTokenUnavailableException("x"), new HashSet<FailureReason>(Enum.GetValues<FailureReason>())));
    }
}
