using Microsoft.Extensions.Logging.Abstractions;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Validation;

namespace TaskBoard.Worker.Tests.Validation;

public class ValidationRunnerTests
{
    // The Docker image probe is orthogonal to these tests. Use a no-op probe so missing
    // images don't pollute the findings under test.
    private static readonly IDockerImageProbe NoDockerProbe = new NullDockerImageProbe();

    private static WorkflowConfig ValidConfig() => new(
        States: new Dictionary<string, WorkflowState>
        {
            ["Ready"] = new("Ready", null, "agent_run", null,
                new Dictionary<string, TransitionTarget>
                {
                    ["COMPLETE"] = TransitionTarget.ForColumn("Done"),
                },
                PipelineOrder: 1,
                Steps: [new WorkflowStep("impl", "ba", TaskPrompt: "p")]),
            ["Done"] = new("Done", null, "terminal", null, new Dictionary<string, TransitionTarget>()),
        },
        Roles: new Dictionary<string, WorkflowRole>
        {
            ["ba"] = new("m", "s", ["S"]),
        });

    [Fact]
    public async Task HappyPath_ReturnsZero()
    {
        var runner = new ValidationRunner(
            ValidConfig(), NoDockerProbe, NullLogger<ValidationRunner>.Instance);

        var exit = await runner.RunAsync(CancellationToken.None);

        Assert.Equal(0, exit);
    }

    [Fact]
    public async Task StaticConfigErrors_CauseNonZeroExit()
    {
        var cfg = ValidConfig();
        cfg.States["Ready"] = cfg.States["Ready"] with { GateType = "bogus" };

        var runner = new ValidationRunner(
            cfg,
            NoDockerProbe, NullLogger<ValidationRunner>.Instance);

        var exit = await runner.RunAsync(CancellationToken.None);

        Assert.Equal(1, exit);
    }


    [Fact]
    public async Task MissingPromptFile_CausesNonZeroExit()
    {
        var cfg = new WorkflowConfig(
            States: new Dictionary<string, WorkflowState>
            {
                ["Ready"] = new("Ready", null, "agent_run", null,
                    new Dictionary<string, TransitionTarget>
                    {
                        ["COMPLETE"] = TransitionTarget.ForColumn("Done"),
                    },
                    PipelineOrder: 1,
                    Steps: [new WorkflowStep("impl", "ba", TaskPromptFile: "prompts/does-not-exist.md")]),
                ["Done"] = new("Done", null, "terminal", null, new Dictionary<string, TransitionTarget>()),
            },
            Roles: new Dictionary<string, WorkflowRole>
            {
                ["ba"] = new("m", "s", ["S"]),
            })
        {
            ConfigDirectory = Path.GetTempPath(),
        };

        var runner = new ValidationRunner(
            cfg,
            NoDockerProbe, NullLogger<ValidationRunner>.Instance);

        var exit = await runner.RunAsync(CancellationToken.None);

        Assert.Equal(1, exit);
    }

    // ── Docker image probe pass ───────────────────────────────────────────────

    private sealed class FakeDockerProbe(IReadOnlyList<DockerImageCheck> results) : IDockerImageProbe
    {
        public Task<IReadOnlyList<DockerImageCheck>> CheckAsync(
            IReadOnlySet<string> providerKeys, CancellationToken ct) =>
            Task.FromResult(results);
    }

    [Fact]
    public async Task DockerProbeReportsMissingImage_EmitsWarning_NotError()
    {
        // A workflow that registers docker-claude-qwen in candidates but the
        // image isn't built locally — example-project's v0.0.15 reproduction. Validation
        // should warn (not error) so the operator sees the problem before
        // running a card.
        var cfg = new WorkflowConfig(
            States: new Dictionary<string, WorkflowState>
            {
                ["Ready"] = new("Ready", null, "agent_run", null,
                    new Dictionary<string, TransitionTarget>
                    {
                        ["COMPLETE"] = TransitionTarget.ForColumn("Done"),
                    },
                    PipelineOrder: 1,
                    Steps:
                    [
                        new WorkflowStep(
                            Name: "implement", Role: "ba", TaskPrompt: "do",
                            Candidates: [new CandidateOverride("docker-claude-qwen")],
                            Evaluator: new EvaluatorConfig("ba", TaskPrompt: "judge")),
                    ]),
                ["Done"] = new("Done", null, "terminal", null, new Dictionary<string, TransitionTarget>()),
            },
            Roles: new Dictionary<string, WorkflowRole>
            {
                ["ba"] = new("m", "s", ["S"]),
            });

        var dockerProbe = new FakeDockerProbe([
            new DockerImageCheck(
                "docker-claude-qwen", "aiboard-agent-sandbox:latest",
                ExistsLocally: false,
                ProbeError: "No such image"),
        ]);

        var runner = new ValidationRunner(
            cfg,
            dockerProbe, NullLogger<ValidationRunner>.Instance);

        var exit = await runner.RunAsync(CancellationToken.None);

        // Missing image is a warning, not an error → exit 0.
        Assert.Equal(0, exit);
    }
}
