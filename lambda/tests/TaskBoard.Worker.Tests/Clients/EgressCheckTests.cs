using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;

namespace TaskBoard.Worker.Tests.Clients;

public class EgressCheckTests
{
    private const string Networks = "{\"aiboard-agents\":{},\"aiboard-egress\":{}}";

    /// <summary>Fake docker: network inspect answer + proxy inspect answer.</summary>
    private static ProcessRunnerDelegate Docker(
        (int, string, string) network, (int, string, string) proxy, List<string[]>? calls = null) =>
        (exe, args, _, _, _, _, _, _, _) =>
        {
            calls?.Add(args);
            return Task.FromResult(args[0] == "network" ? network : proxy);
        };

    private static readonly (int, string, string) InternalNet = (0, "true false\n", "");

    private static EgressCheck Check(ProcessRunnerDelegate run, bool enabled = true) =>
        new(enabled, run, NullLogger<EgressCheck>.Instance);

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

    [Theory]
    [InlineData(typeof(TimeoutException))]
    [InlineData(typeof(System.ComponentModel.Win32Exception))]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(CliInfrastructureException))]
    public async Task AnyDockerCallFailure_BecomesEgressUnavailable_OnEitherCall(Type exceptionType)
    {
        foreach (var failOn in new[] { "network", "inspect" })
        {
            ProcessRunnerDelegate run = (_, args, _, _, _, _, _, _, _) =>
                args[0] == failOn
                    ? throw (Exception)Activator.CreateInstance(exceptionType, "boom")!
                    : Task.FromResult(args[0] == "network" ? InternalNet : (0, $"true|{Networks}", ""));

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
            Options.Create(new DockerClaudeAgentOptions { TokenFile = "" }),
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
