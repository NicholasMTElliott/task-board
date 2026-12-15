using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests;

/// <summary>P3-2 (D18): the built-in tool allowlist: policy, validator, argument builders, cache serialisation.</summary>
public class BuiltInToolPolicyTests
{
    private static WorkflowConfig ConfigWith(WorkflowRole role) => new(
        States: new Dictionary<string, WorkflowState>
        {
            ["list-req"] = new WorkflowState("Requirements", null, "agent_run", null,
                new Dictionary<string, TransitionTarget>
                {
                    ["COMPLETE"] = TransitionTarget.ForColumn("list-review"),
                    ["ERROR"] = TransitionTarget.ForColumn("list-error"),
                },
                Steps: [new("analyze", "ba", TaskPrompt: "Analyze the card.")]),
            ["list-review"] = new WorkflowState("Review", null, "manual_gate", null, new Dictionary<string, TransitionTarget>()),
            ["list-error"] = new WorkflowState("Error", null, "holding", null, new Dictionary<string, TransitionTarget>()),
        },
        Roles: new Dictionary<string, WorkflowRole> { ["ba"] = role });

    private static WorkflowRole Role(List<string>? tools) => new("claude-sonnet-4-6", "You are a BA.", new List<string>(), BuiltInTools: tools);

    [Fact]
    public void NoList_MeansTheDefault_NeverStar()
    {
        var role = Role(null);
        Assert.Equal(["Bash", "Read", "Write", "Edit", "Glob", "Grep", "Skill"], role.EffectiveBuiltInTools);
        Assert.DoesNotContain("*", role.EffectiveBuiltInTools);
        Assert.Empty(WorkflowConfigValidator.Validate(ConfigWith(role)));
    }

    [Fact]
    public void EmptyList_IsAllowed_AndMeansNoTools()
    {
        var role = Role([]);
        Assert.Empty(role.EffectiveBuiltInTools);
        Assert.Empty(WorkflowConfigValidator.Validate(ConfigWith(role)));
    }

    [Fact]
    public void NarrowedList_AndNotebookEdit_AreAllowed()
        => Assert.Empty(WorkflowConfigValidator.Validate(ConfigWith(Role(["Read", "Grep", "NotebookEdit"]))));

    [Fact]
    public void Skill_IsAllowed_AndCanBeLeftOut()
    {
        Assert.Empty(WorkflowConfigValidator.Validate(ConfigWith(Role(["Read", "Skill"]))));
        Assert.DoesNotContain("Skill", Role(["Read", "Grep"]).EffectiveBuiltInTools);
    }

    [Theory]
    [InlineData("WebSearch")]
    [InlineData("WebFetch")]
    [InlineData("Task")]
    [InlineData("Agent")]
    [InlineData("CronCreate")]
    public void HostedTools_AreRefused_NamingD18(string tool)
    {
        var errors = WorkflowConfigValidator.Validate(ConfigWith(Role(["Read", tool])));
        var error = Assert.Single(errors);
        Assert.Contains(tool, error);
        Assert.Contains("hosted service", error);
        Assert.Contains("D18", error);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("bash")]   // case-sensitive
    [InlineData("TodoWrite")]
    [InlineData("Frobnicate")]
    public void UnknownTools_AreRefused(string tool)
    {
        var error = Assert.Single(WorkflowConfigValidator.Validate(ConfigWith(Role([tool]))));
        Assert.Contains("unknown tool", error);
        Assert.Contains("Allowed:", error);
    }

    [Fact]
    public void DuplicateTools_AreRefused()
    {
        var error = Assert.Single(WorkflowConfigValidator.Validate(ConfigWith(Role(["Read", "Read"]))));
        Assert.Contains("more than once", error);
    }

    [Fact]
    public void JsonField_IsCamelCaseBuiltInTools()
    {
        var role = JsonSerializer.Deserialize<WorkflowRole>(
            """{"model":"m","systemPrompt":"s","builtInTools":["Read","Grep"]}""",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!;
        Assert.Equal(["Read", "Grep"], role.BuiltInTools);
    }

    [Fact]
    public void CacheKey_ChangesOnlyWhenTheListIsSet()
    {
        var step = new WorkflowStep("analyze", "ba", TaskPrompt: "x");
        var unset = RerunCacheGate.SerializeStepConfig(step, Role(null), null);
        Assert.DoesNotContain("builtInTools", unset);
        var set = RerunCacheGate.SerializeStepConfig(step, Role(["Read"]), null);
        Assert.Contains("builtInTools", set);
        Assert.NotEqual(unset, set);
    }

    // ── argument builders ───────────────────────────────────────────────────

    private static AgentExecutionContext Context(IReadOnlyList<string>? tools, string? permissionMode = null) => new(
        "1", "t", "/workspace", "x", "/mnt/p/system.md", "m",
        permissionMode is null ? null : new Dictionary<string, string> { ["permissionMode"] = permissionMode },
        BuiltInTools: tools);

    private static DockerClaudeQwenAgentExecutor Qwen() =>
        new(Options.Create(new DockerClaudeQwenAgentOptions()), TestProject.Key, NullLogger<DockerClaudeQwenAgentExecutor>.Instance);

    [Fact]
    public void Qwen_SendsTheToolFlags_NeverStar()
    {
        var args = Qwen().BuildClaudeArgumentList(Context(null), "qwen", "/mnt/p/system.md");
        Assert.DoesNotContain("*", args);
        Assert.Equal("Bash,Read,Write,Edit,Glob,Grep,Skill", args[Array.IndexOf(args, "--tools") + 1]);
        Assert.Equal("Bash,Read,Write,Edit,Glob,Grep,Skill", args[Array.IndexOf(args, "--allowedTools") + 1]);
        Assert.Contains("--permission-mode", args);
        var d = Array.IndexOf(args, "--disallowedTools");
        Assert.Equal(["WebFetch", "WebSearch", "--strict-mcp-config"], args[(d + 1)..(d + 4)]);
        Assert.DoesNotContain("--mcp-config", args);
        Assert.Equal("--print", args[^1]);
    }

    [Fact]
    public void Qwen_PermissionModeNone_KeepsToolsAndStrictMcp_DropsAutoApprove()
    {
        var args = Qwen().BuildClaudeArgumentList(Context(["Read"], "none"), "qwen", "/mnt/p/system.md");
        Assert.Equal("Read", args[Array.IndexOf(args, "--tools") + 1]);
        Assert.DoesNotContain("--allowedTools", args);
        Assert.DoesNotContain("--permission-mode", args);
        Assert.Contains("--strict-mcp-config", args);
        Assert.Contains("--disallowedTools", args);
    }

    [Fact]
    public void Codex_DisablesWebSearchAndMcp_BeforeTheStdinDash()
    {
        var executor = new DockerCodexAgentExecutor(Options.Create(new DockerCodexAgentOptions()), TestProject.Key,
            NullLogger<DockerCodexAgentExecutor>.Instance);
        var args = executor.BuildCodexArgumentList(Context(null), "/tmp/schema.json");

        var web = Array.IndexOf(args, "web_search=\"disabled\"");
        Assert.True(web > 0);
        Assert.Equal("-c", args[web - 1]);
        var mcp = Array.IndexOf(args, "mcp_servers={}");
        Assert.True(mcp > 0);
        Assert.Equal("-c", args[mcp - 1]);
        Assert.Equal("-", args[^1]);
        Assert.True(web < args.Length - 1 && mcp < args.Length - 1);
    }
}
