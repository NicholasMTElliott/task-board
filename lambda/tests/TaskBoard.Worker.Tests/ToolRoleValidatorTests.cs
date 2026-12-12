using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Tests;

/// <summary>P3-3: a role with MCP tools is pinned to untrusted steps, a Claude provider with no fallback, and no shell.</summary>
public class ToolRoleValidatorTests
{
    private static RoleTools Web(Dictionary<string, int>? perRun = null) =>
        new(["web_search", "web_fetch"], perRun);

    private static WorkflowRole ToolRole(
        RoleTools? tools = null, string provider = "docker-claude-cli", List<string>? builtIn = null, List<RoleFallback>? fallbacks = null) =>
        new("claude-haiku-4-5", "p", [], Provider: provider, Fallbacks: fallbacks, BuiltInTools: builtIn ?? ["Read", "Grep"], Tools: tools ?? Web());

    private static WorkflowConfig Config(
        WorkflowRole? role = null, WorkflowStep? step = null, string? git = "discard", Dictionary<string, string>? providerParams = null,
        GateCheckConfig? gateCheck = null, List<OptionalStepDefinition>? optional = null, MergeResolutionConfig? merge = null,
        List<WorkflowStep>? extraStateSteps = null)
    {
        var states = new Dictionary<string, WorkflowState>
        {
            ["Research"] = new("Research", null, "agent_run", null,
                new Dictionary<string, TransitionTarget>
                {
                    ["COMPLETE"] = TransitionTarget.ForColumn("Review"),
                    ["NEEDS_INFO"] = TransitionTarget.ForColumn("Error"),
                    ["ERROR"] = TransitionTarget.ForColumn("Error"),
                },
                ProviderParams: providerParams, GitBehavior: git,
                Steps: [step ?? new WorkflowStep("research", "r", TaskPrompt: "x", Untrusted: true)],
                GateCheck: gateCheck, OptionalSteps: optional),
            ["Review"] = new("Review", null, "manual_gate", null, new Dictionary<string, TransitionTarget>()),
            ["Error"] = new("Error", null, "holding", null, new Dictionary<string, TransitionTarget>()),
        };
        if (extraStateSteps is not null)
            states["Build"] = new("Build", null, "agent_run", null,
                new Dictionary<string, TransitionTarget> { ["COMPLETE"] = TransitionTarget.ForColumn("Review"), ["ERROR"] = TransitionTarget.ForColumn("Error") },
                Steps: extraStateSteps);
        return new WorkflowConfig(states,
            new Dictionary<string, WorkflowRole>
            {
                ["r"] = role ?? ToolRole(),
                ["plain"] = new("claude-sonnet-4-6", "p", [], Provider: "docker-claude-cli"),
            },
            MergeResolution: merge);
    }

    private static List<string> Errors(WorkflowConfig c) => WorkflowConfigValidator.Validate(c);

    [Fact]
    public void AToolRoleOnAnUntrustedStep_IsValid() => Assert.Empty(Errors(Config()));

    [Fact]
    public void EchoOnlyRoleOnAnUntrustedStep_IsValid() =>
        Assert.Empty(Errors(Config(role: ToolRole(new RoleTools(["echo"])))));

    [Fact]
    public void ClaudeCliAlias_IsValid() => Assert.Empty(Errors(Config(role: ToolRole(provider: "claude-cli"))));

    public static IEnumerable<object[]> Broken() =>
    [
        ["unknown tool 'tripo_generate'", Config(role: ToolRole(new RoleTools(["tripo_generate"])))],
        ["non-empty allow list", Config(role: ToolRole(new RoleTools([])))],
        ["more than once", Config(role: ToolRole(new RoleTools(["web_fetch", "web_fetch"])))],
        ["perRun.web_fetch is 0", Config(role: ToolRole(Web(new Dictionary<string, int> { ["web_fetch"] = 0 })))],
        ["perRun.web_search is 51", Config(role: ToolRole(Web(new Dictionary<string, int> { ["web_search"] = 51 })))],
        ["perRun names 'echo'", Config(role: ToolRole(Web(new Dictionary<string, int> { ["echo"] = 3 })))],
        ["provider 'docker-codex'", Config(role: ToolRole(provider: "docker-codex"))],
        ["provider 'docker-claude-qwen'", Config(role: ToolRole(provider: "docker-claude-qwen"))],
        ["tools and fallbacks", Config(role: ToolRole(fallbacks: [new RoleFallback("docker-claude-cli")]))],
        ["Bash", Config(role: ToolRole(builtIn: ["Read", "Bash"]))],
        ["Bash", Config(role: new WorkflowRole("m", "p", [], Provider: "docker-claude-cli", Tools: Web()))], // default built-ins include Bash
        ["NotebookEdit", Config(role: ToolRole(builtIn: ["NotebookEdit"]))],
        ["not untrusted", Config(step: new WorkflowStep("research", "r", TaskPrompt: "x"))],
        ["gitBehavior discard", Config(git: "commit_only")],
        ["permissionMode can't be 'none'", Config(providerParams: new Dictionary<string, string> { ["permissionMode"] = "none" })],
        ["gateCheck", Config(gateCheck: new GateCheckConfig(Role: "r", TaskPrompt: "g"))],
        ["optional step 'audit'", Config(optional: [new OptionalStepDefinition("audit", "r", TaskPrompt: "y")])],
        ["mergeResolution", Config(merge: new MergeResolutionConfig("r"))],
        ["step 'build' is not untrusted", Config(extraStateSteps: [new WorkflowStep("build", "r", TaskPrompt: "x")])],
        ["evaluator", Config(step: new WorkflowStep("research", "plain", TaskPrompt: "x", Candidates: [new CandidateOverride("docker-claude-cli")],
            Evaluator: new EvaluatorConfig("r")))],
    ];

    [Theory, MemberData(nameof(Broken))]
    public void BrokenRule_IsReported(string expected, WorkflowConfig config)
    {
        var errors = Errors(config);
        Assert.Contains(errors, e => e.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void ARoleWithoutTools_IsNotAffected()
    {
        var config = Config(role: new WorkflowRole("m", "p", [], Provider: "docker-codex"), step: new WorkflowStep("research", "r", TaskPrompt: "x"));
        Assert.DoesNotContain(Errors(config), e => e.Contains("tools"));
    }

    [Theory]
    [InlineData(null, null, 10, 15)]
    [InlineData(7, 3, 3, 7)]
    public void Budgets_default_and_override(int? fetch, int? search, int expectedSearch, int expectedFetch)
    {
        var perRun = new Dictionary<string, int>();
        if (fetch is { } f) perRun["web_fetch"] = f;
        if (search is { } s) perRun["web_search"] = s;
        var tools = Web(perRun);
        Assert.Equal(expectedSearch, tools.SearchBudget);
        Assert.Equal(expectedFetch, tools.FetchBudget);
    }

    [Fact]
    public void ToolsAreReadFromJson()
    {
        var json = """
            {"states":{},"roles":{"r":{"model":"m","systemPrompt":"p","provider":"docker-claude-cli","builtInTools":["Read"],
              "tools":{"allow":["web_search","web_fetch"],"perRun":{"web_fetch":12,"web_search":6}}}}}
            """;
        var config = System.Text.Json.JsonSerializer.Deserialize<WorkflowConfig>(json,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        var tools = config.Roles["r"].Tools!;
        Assert.Equal(["web_search", "web_fetch"], tools.Allow);
        Assert.Equal(12, tools.FetchBudget);
        Assert.Equal(6, tools.SearchBudget);
        Assert.True(tools.ReachesWeb);
        Assert.Equal(["mcp__aiboard__web_search", "mcp__aiboard__web_fetch"], tools.McpToolNames);
    }
}
