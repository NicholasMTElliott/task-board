using Microsoft.Extensions.Logging;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Validation;

namespace TaskBoard.Worker.Tests.Validation;

public class ValidationRunnerEgressTests
{
    private sealed class RecordingCheck(bool fail) : IEgressCheck
    {
        public List<bool> Calls { get; } = [];

        public Task EnsureAsync(bool needsLlmNet, CancellationToken ct)
        {
            Calls.Add(needsLlmNet);
            return fail ? throw new EgressUnavailableException("Agent isolation is not in place: test") : Task.CompletedTask;
        }
    }

    private sealed class CaptureLogger : ILogger<ValidationRunner>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }

    private sealed class NoProbe : IDockerImageProbe
    {
        public List<string> Probed { get; } = [];

        public Task<IReadOnlyList<DockerImageCheck>> CheckAsync(IReadOnlySet<string> providerKeys, CancellationToken ct)
        {
            Probed.AddRange(providerKeys);
            return Task.FromResult<IReadOnlyList<DockerImageCheck>>([]);
        }
    }

    private static WorkflowConfig Config(string provider) => new(
        States: new Dictionary<string, WorkflowState>
        {
            ["Ready"] = new("Ready", null, "agent_run", null,
                new Dictionary<string, TransitionTarget> { ["COMPLETE"] = TransitionTarget.ForColumn("Done") },
                PipelineOrder: 1,
                Steps: [new WorkflowStep("impl", "ba", TaskPrompt: "p")]),
            ["Done"] = new("Done", null, "terminal", null, new Dictionary<string, TransitionTarget>()),
        },
        Roles: new Dictionary<string, WorkflowRole>
        {
            ["ba"] = new("m", "s", ["S"], Provider: provider),
        });

    [Theory]
    [InlineData(null, false)]
    [InlineData("stub", false)]
    [InlineData("docker-claude-cli", true)]
    [InlineData("docker-codex", true)]
    public async Task ClaudeCliImage_IsProbedOnlyInDockerMode(string? agentExecutor, bool probed)
    {
        var probe = new NoProbe();

        await new ValidationRunner(Config("claude-cli"), probe, new CaptureLogger(), null, agentExecutor).RunAsync(CancellationToken.None);

        Assert.Equal(probed, probe.Probed.Contains("claude-cli"));
    }

    [Fact]
    public async Task DockerProvider_RunsTheCheck_AndAFailureIsAWarningWithTheFix()
    {
        var check = new RecordingCheck(fail: true);
        var log = new CaptureLogger();

        var exit = await new ValidationRunner(Config("docker-claude-cli"), new NoProbe(), log, check).RunAsync(CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal(new[] { false }, check.Calls);
        Assert.Contains(log.Lines, l => l.Contains("Agent isolation is not in place"));
    }

    [Fact]
    public async Task QwenProvider_AsksForLlmNet()
    {
        var check = new RecordingCheck(fail: false);

        await new ValidationRunner(Config("docker-claude-qwen"), new NoProbe(), new CaptureLogger(), check).RunAsync(CancellationToken.None);

        Assert.Equal(new[] { true }, check.Calls);
    }

    [Fact]
    public async Task ClaudeCliRole_WithTheDockerClaudeExecutor_RunsTheCheck()
    {
        var check = new RecordingCheck(fail: false);

        await new ValidationRunner(Config("claude-cli"), new NoProbe(), new CaptureLogger(), check, "docker-claude-cli")
            .RunAsync(CancellationToken.None);

        Assert.Equal(new[] { false }, check.Calls);
    }

    [Theory]
    [InlineData("docker-codex")]
    [InlineData("docker-claude-qwen")]
    [InlineData("claude-cli")]
    public async Task ClaudeCliRole_UnderAnyDockerMode_RunsTheCheck_BecauseClaudeCliIsTheDockerExecutor(string executor)
    {
        var check = new RecordingCheck(fail: false);

        await new ValidationRunner(Config("claude-cli"), new NoProbe(), new CaptureLogger(), check, executor)
            .RunAsync(CancellationToken.None);

        Assert.Equal(new[] { false }, check.Calls);
    }

    [Fact]
    public async Task ClaudeCliRole_WithNoExecutorSet_SkipsTheCheck()
    {
        var check = new RecordingCheck(fail: true);

        await new ValidationRunner(Config("claude-cli"), new NoProbe(), new CaptureLogger(), check, null)
            .RunAsync(CancellationToken.None);

        Assert.Empty(check.Calls);
    }

    [Fact]
    public async Task RolesWithoutAProvider_DefaultToClaudeCli_AndAreCovered()
    {
        // workflow.classic.json names no provider: the record default (claude-cli) applies.
        var cfg = Config("ignored") with
        {
            Roles = new Dictionary<string, WorkflowRole> { ["ba"] = new("m", "s", ["S"]) },
        };
        var check = new RecordingCheck(fail: false);

        await new ValidationRunner(cfg, new NoProbe(), new CaptureLogger(), check, "docker-claude-cli")
            .RunAsync(CancellationToken.None);

        Assert.Single(check.Calls);
    }

    [Fact]
    public async Task ClaudeCliRole_WithAnotherExecutor_SkipsTheCheck()
    {
        var check = new RecordingCheck(fail: true);

        await new ValidationRunner(Config("claude-cli"), new NoProbe(), new CaptureLogger(), check, "stub")
            .RunAsync(CancellationToken.None);

        Assert.Empty(check.Calls);
    }

    [Fact]
    public async Task NoDockerProvider_SkipsTheCheck()
    {
        var check = new RecordingCheck(fail: true);

        var exit = await new ValidationRunner(Config("stub"), new NoProbe(), new CaptureLogger(), check).RunAsync(CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Empty(check.Calls);
    }
}
