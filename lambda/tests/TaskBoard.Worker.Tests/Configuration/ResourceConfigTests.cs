using Microsoft.Extensions.Configuration;
using TaskBoard.Board.Quota;
using TaskBoard.Board.Resources;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Configuration;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Tests.Configuration;

/// <summary>P4-4 slice 2: the <c>Resources</c> section, its range checks and the deprecated <c>ResourcePool</c> alias.</summary>
public class ResourceConfigTests
{
    private static IConfiguration Build(params (string Key, string? Value)[] pairs) =>
        new ConfigurationBuilder().AddInMemoryCollection(pairs.ToDictionary(p => p.Key, p => p.Value)).Build();

    private static IConfiguration Valid(params (string Key, string? Value)[] extra) =>
        Build([("DbBoard:Project", "p"), ("Database:ConnectionString", "Host=x"), .. extra]);

    private static ResourcePlan Resolve(IConfiguration config, params string[] providers) =>
        ResourceConfig.Resolve(config, QuotaAccounts.FromConfiguration(config), providers);

    private static ResourceDef Def(ResourcePlan plan, string name) => plan.Defs.Single(d => d.Name == name);

    // ── Defaults ────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Defaults_ClaudeTwo_CodexOne_NothingExplicit_NoLocalOrGpuWithoutQwen()
    {
        var plan = Resolve(Build(), "docker-claude-cli", "docker-codex");

        Assert.Equal(2, Def(plan, "claude:subscription").Capacity);
        Assert.Equal(1, Def(plan, "codex:default").Capacity);
        Assert.All(plan.Defs, d => Assert.False(d.CapacityIsExplicit));
        Assert.Equal(["claude:subscription", "codex:default"], plan.Defs.Select(d => d.Name).ToArray());
        Assert.Equal(TimeSpan.FromSeconds(30), plan.FirstWait);
        Assert.Equal(25, plan.GpuBusyPercent);
    }

    [Fact]
    public void AQwenWorkflow_GetsTheLocalModelSlotAndTheGpu_PerHost()
    {
        var plan = Resolve(Build(), "docker-claude-qwen");

        var local = Def(plan, "local-llm");
        Assert.Equal((1, "host"), (local.Capacity, local.Scope));
        Assert.Equal((1, "host"), (Def(plan, "gpu").Capacity, Def(plan, "gpu").Scope));
        Assert.Equal(["local-llm"], plan.For("docker-claude-qwen").ToArray());
        Assert.Equal(["docker-claude-qwen"], local.Providers.ToArray());
    }

    [Fact]
    public void TheOwnersCapacities_AreExplicit_AndCarryOver()
    {
        var plan = Resolve(Build(
            ("Resources:Claude:Capacity", "3"), ("Resources:Codex:Capacity", "1"),
            ("Resources:LocalLlm:Capacity", "2"), ("Resources:Gpu:Capacity", "4")), "docker-claude-cli");

        Assert.Equal((3, true), (Def(plan, "claude:subscription").Capacity, Def(plan, "claude:subscription").CapacityIsExplicit));
        Assert.Equal((1, true), (Def(plan, "codex:default").Capacity, Def(plan, "codex:default").CapacityIsExplicit));
        Assert.Equal(2, Def(plan, "local-llm").Capacity); // declared, so present even with no Qwen role
        Assert.Equal(4, Def(plan, "gpu").Capacity);
    }

    [Theory]
    [InlineData("polling", true, true)]
    [InlineData("agent", true, true)]
    [InlineData("POLLING", true, true)]
    [InlineData("polling", false, false)] // the stub executor: no leases, and never gated by them (M5)
    [InlineData("agent", false, false)]
    [InlineData("metrics", true, false)]
    [InlineData("validation", true, false)]
    [InlineData(null, true, false)]
    public void OnlyARealDockerAgentProcess_TakesLeases(string? mode, bool dockerMode, bool expected) =>
        Assert.Equal(expected, ResourceConfig.TakesLeases(mode, dockerMode));

    [Fact]
    public void EveryLegacyValue_IsADefault_NeverAnOverwrite()
    {
        var plan = Resolve(Valid(
            ("ResourcePool:Pools:local-llm:MaxConcurrent", "3"), ("ResourcePool:Pools:db-slot:MaxConcurrent", "4")), "docker-claude-qwen");
        Assert.All(plan.Defs.Where(d => d.Name is "local-llm" or "db-slot"), d => Assert.False(d.CapacityIsExplicit));
        Assert.Equal(3, Def(plan, "local-llm").Capacity);
        Assert.Equal(4, Def(plan, "db-slot").Capacity);
    }

    [Fact]
    public void TheQuotaAccountLabel_IsTheResourceName()
    {
        var plan = Resolve(Build(("Quota:ClaudeAccount", "claude:team-a")), "docker-claude-cli");

        Assert.Equal(["claude:team-a"], plan.For("docker-claude-cli").ToArray());
        Assert.Equal(["claude:team-a"], plan.For("claude-cli").ToArray());
        Assert.Contains(plan.Defs, d => d.Name == "claude:team-a");
    }

    [Fact]
    public void EveryProviderKey_MapsToItsResources_AndStubToNone()
    {
        var plan = Resolve(Build(), "docker-claude-qwen");

        Assert.Equal(["claude:subscription"], plan.For("claude-cli").ToArray());
        Assert.Equal(["claude:subscription"], plan.For("docker-claude-cli").ToArray());
        Assert.Equal(["codex:default"], plan.For("docker-codex").ToArray());
        Assert.Empty(plan.For("stub"));
        Assert.Empty(plan.For("unknown-provider"));
    }

    [Fact]
    public void WaitSeconds_BusyPercent_AndHost_AreRead()
    {
        var plan = Resolve(Build(("Resources:WaitSeconds", "90"), ("Resources:Gpu:BusyUtilizationPercent", "40"), ("Worker:Host", "  box-1 ")));
        Assert.Equal(TimeSpan.FromSeconds(90), plan.FirstWait);
        Assert.Equal(40, plan.GpuBusyPercent);
        Assert.Equal("box-1", plan.Host);
        Assert.Equal(Environment.MachineName, Resolve(Build()).Host);
    }

    [Fact]
    public void ProviderCapacities_FollowTheConfig()
    {
        var caps = ResourceConfig.ProviderCapacities(Build(("Resources:Claude:Capacity", "5"), ("Resources:LocalLlm:Capacity", "2")));
        Assert.Equal(5, caps["claude-cli"]);
        Assert.Equal(5, caps["docker-claude-cli"]);
        Assert.Equal(1, caps["docker-codex"]); // the default
        Assert.Equal(2, caps["docker-claude-qwen"]);
    }

    // ── Range checks ────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Resources:Claude:Capacity", "0")]
    [InlineData("Resources:Claude:Capacity", "65")]
    [InlineData("Resources:Codex:Capacity", "-1")]
    [InlineData("Resources:LocalLlm:Capacity", "two")]
    [InlineData("Resources:Gpu:Capacity", "1.5")]
    [InlineData("Resources:WaitSeconds", "0")]
    [InlineData("Resources:WaitSeconds", "3601")]
    [InlineData("Resources:Gpu:BusyUtilizationPercent", "0")]
    [InlineData("Resources:Gpu:BusyUtilizationPercent", "101")]
    public void BadNumbers_AreStartupErrors_NamingTheKey(string key, string value)
    {
        var findings = StartupConfigValidator.Validate(Valid((key, value)));
        Assert.Single(findings, f => f.Severity == StartupConfigValidator.Severity.Error && f.Key == key);
    }

    [Theory]
    [InlineData("Resources:Claude:Capacity", "1")]
    [InlineData("Resources:Claude:Capacity", "64")]
    [InlineData("Resources:Gpu:Capacity", "2")]
    [InlineData("Resources:WaitSeconds", "3600")]
    [InlineData("Resources:Gpu:BusyUtilizationPercent", "100")]
    public void NumbersInRange_AreFine(string key, string value) =>
        Assert.DoesNotContain(StartupConfigValidator.Validate(Valid((key, value))), f => f.Key == key);

    [Fact]
    public void NoResourcesSection_IsFine() =>
        Assert.DoesNotContain(StartupConfigValidator.Validate(Valid()), f => f.Key.StartsWith("Resources") || f.Key.StartsWith("ResourcePool"));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ABlankHostName_IsRefused(string host) =>
        Assert.Single(StartupConfigValidator.Validate(Valid(("Worker:Host", host))), f => f.Key == "Worker:Host");

    [Fact]
    public void AQuotaLabel_CannotBeAFixedResourceName() =>
        Assert.Single(StartupConfigValidator.Validate(Valid(("Quota:CodexAccount", "gpu"))),
            f => f.Severity == StartupConfigValidator.Severity.Error && f.Key == "Quota:CodexAccount");

    // ── The deprecated ResourcePool alias ───────────────────────────────────────────────────────────

    [Fact]
    public void LegacyPool_StillWorks_AsAResourceOfThatName_WithADeprecationWarning()
    {
        var config = Valid(
            ("ResourcePool:Pools:local-llm:MaxConcurrent", "1"),
            ("ResourcePool:ProviderResources:docker-claude-qwen:0", "local-llm"),
            ("ResourcePool:ProviderResources:docker-codex:0", "local-llm"));

        var plan = Resolve(config, "docker-claude-qwen", "docker-codex");

        var local = Def(plan, "local-llm");
        Assert.Equal((1, false, "host"), (local.Capacity, local.CapacityIsExplicit, local.Scope)); // a legacy value never overwrites an existing row (M4)
        Assert.Equal(["codex:default", "local-llm"], plan.For("docker-codex").ToArray()); // its own login, plus the legacy binding
        Assert.Equal(["local-llm"], plan.For("docker-claude-qwen").ToArray());

        var warnings = StartupConfigValidator.Validate(config).Where(f => f.Severity == StartupConfigValidator.Severity.Warning).ToList();
        Assert.Contains(warnings, f => f.Key == "ResourcePool:Pools:local-llm" && f.Message.Contains("deprecated") && f.Message.Contains("Resources:LocalLlm:Capacity"));
        Assert.Contains(warnings, f => f.Key == "ResourcePool:ProviderResources:docker-claude-qwen");
        Assert.DoesNotContain(StartupConfigValidator.Validate(config), f => f.Severity == StartupConfigValidator.Severity.Error);
    }

    [Fact]
    public void LegacyCustomPool_BecomesAGlobalCustomResource_AndBindingsToUnknownPoolsAreIgnored()
    {
        var plan = Resolve(Valid(
            ("ResourcePool:Pools:db-slot:MaxConcurrent", "3"),
            ("ResourcePool:ProviderResources:docker-codex:0", "db-slot"),
            ("ResourcePool:ProviderResources:docker-codex:1", "typo-pool")), "docker-codex");

        var def = Def(plan, "db-slot");
        Assert.Equal(("custom", "global", 3), (def.Kind, def.Scope, def.Capacity));
        Assert.Equal(["codex:default", "db-slot"], plan.For("docker-codex").ToArray());
    }

    [Fact]
    public void LegacyPool_AndAResourcesCapacityForTheSameResource_IsAnError()
    {
        var findings = StartupConfigValidator.Validate(Valid(
            ("ResourcePool:Pools:local-llm:MaxConcurrent", "1"), ("Resources:LocalLlm:Capacity", "2")));

        var error = Assert.Single(findings, f => f.Severity == StartupConfigValidator.Severity.Error && f.Key == "ResourcePool:Pools:local-llm");
        Assert.Contains("Resources:LocalLlm:Capacity", error.Message);
    }

    [Fact]
    public void LegacyPool_ABadMaxConcurrent_IsAnError()
    {
        var findings = StartupConfigValidator.Validate(Valid(("ResourcePool:Pools:x:MaxConcurrent", "0")));
        Assert.Single(findings, f => f.Severity == StartupConfigValidator.Severity.Error && f.Key == "ResourcePool:Pools:x:MaxConcurrent");
    }

    // ── The workflow audit (H1) ─────────────────────────────────────────────────────────────────────

    private static WorkflowConfig Fanout(int candidates, string provider) => new(
        States: new Dictionary<string, WorkflowState>
        {
            ["impl"] = new("Implementing", null, "agent_run", null,
                new Dictionary<string, TransitionTarget>
                {
                    ["COMPLETE"] = TransitionTarget.ForColumn("impl"),
                    ["ERROR"] = TransitionTarget.ForColumn("impl"),
                },
                Steps:
                [
                    new WorkflowStep(
                        Name: "implement", Role: "implementer", TaskPrompt: "do it",
                        Candidates: Enumerable.Range(0, candidates).Select(_ => new CandidateOverride(provider, "claude-sonnet-4-6")).ToList(),
                        Evaluator: new EvaluatorConfig("evaluator", TaskPrompt: "judge")),
                ]),
        },
        Roles: new Dictionary<string, WorkflowRole>
        {
            ["implementer"] = new("claude-opus-4-6", "sys", [], Provider: "claude-cli"),
            ["evaluator"] = new("claude-opus-4-6", "sys", [], Provider: "claude-cli"),
        });

    [Fact]
    public void Audit_WarnsWhenCandidatesExceedTheCapacity_NamingBothNumbers()
    {
        var caps = ResourceConfig.ProviderCapacities(Build(("Resources:Claude:Capacity", "2")));

        var warnings = WorkflowConfigValidator.Audit(Fanout(3, "docker-claude-cli"), caps);

        var w = Assert.Single(warnings, x => x.Contains("candidates, capacity"));
        Assert.Contains("3 Claude candidates, capacity 2", w);
        Assert.Contains("waits for a sibling", w);
    }

    [Fact]
    public void Audit_NoWarning_WhenTheyFit_OrWhenNoCapacitiesAreGiven()
    {
        var caps = ResourceConfig.ProviderCapacities(Build(("Resources:Claude:Capacity", "3")));
        Assert.DoesNotContain(WorkflowConfigValidator.Audit(Fanout(3, "docker-claude-cli"), caps), x => x.Contains("capacity"));
        Assert.DoesNotContain(WorkflowConfigValidator.Audit(Fanout(3, "docker-claude-cli")), x => x.Contains("capacity"));
    }
}
