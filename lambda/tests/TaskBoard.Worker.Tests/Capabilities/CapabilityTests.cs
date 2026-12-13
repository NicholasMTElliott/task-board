using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TaskBoard.Board.Capabilities;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;

namespace TaskBoard.Worker.Tests.Capabilities;

/// <summary>P4-2 slice 1: the requirement grammar, the union rule (A1), the shared matcher, the validator and the shipped workflows.</summary>
public class CapabilityTests
{
    // ── Grammar ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("docker")]
    [InlineData("gpu")]
    [InlineData("harness:claude")]
    [InlineData("harness:codex")]
    [InlineData("harness:qwen")]
    [InlineData("os:windows")]
    [InlineData("os:linux")]
    [InlineData("os:macos")]
    [InlineData("executor:stub")]
    [InlineData("godot")]
    [InlineData("my-tag_2")]
    [InlineData("ram>=16")]
    [InlineData("vram>=12")]
    [InlineData("cpu>=8")]
    public void Grammar_Accepts(string text)
    {
        var r = Requirements.TryParse(text, out var problem);
        Assert.NotNull(r);
        Assert.Null(problem);
        Assert.Equal(text, r!.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("GPU")]
    [InlineData("1gpu")]
    [InlineData("harness:gemini")]
    [InlineData("os:beos")]
    [InlineData("executor:docker")]
    [InlineData("foo:bar")]
    [InlineData("ram>=0")]
    [InlineData("ram>16")]
    [InlineData("ram<=16")]
    [InlineData("ram=16")]
    [InlineData("disk>=100")]
    [InlineData("ram>=1.5")]
    [InlineData("ram>=-3")]
    [InlineData("ram>=1000000")]
    [InlineData("has space")]
    public void Grammar_Rejects(string text)
    {
        Assert.Null(Requirements.TryParse(text, out var problem));
        Assert.False(string.IsNullOrEmpty(problem));
    }

    [Fact]
    public void Grammar_RejectsOverLongText_AndOverLongLists()
    {
        Assert.Null(Requirements.TryParse(new string('a', 41), out _));
        Assert.NotNull(Requirements.TryParse(new string('a', 32), out _)); // the tag rule caps a name at 32
        Assert.Null(Requirements.TryParse(new string('a', 33), out _));
        Assert.Empty(Requirements.Validate(Enumerable.Range(0, 16).Select(i => $"tag{i}").ToList(), "x"));
        Assert.Single(Requirements.Validate(Enumerable.Range(0, 17).Select(i => $"tag{i}").ToList(), "x"), e => e.Contains("17"));
    }

    // ── Implicit requirements ────────────────────────────────────────────────

    [Theory]
    [InlineData("docker-claude-cli", "docker,harness:claude")]
    [InlineData("claude-cli", "docker,harness:claude")]
    [InlineData("docker-codex", "docker,harness:codex")]
    [InlineData("docker-claude-qwen", "docker,harness:qwen")]
    [InlineData("stub", "")]
    [InlineData("something-else", "")]
    [InlineData(null, "")]
    public void Implicit_PerProvider(string? provider, string expected) =>
        Assert.Equal(expected, string.Join(",", Requirements.Implicit(provider).Select(r => r.ToString())));

    // ── Union rule (A1) over a state ─────────────────────────────────────────

    private static WorkflowConfig Config(Dictionary<string, WorkflowRole> roles, WorkflowState state) => new WorkflowConfig(
        States: new Dictionary<string, WorkflowState> { [state.Name] = state },
        Roles: roles);

    private static WorkflowState State(List<WorkflowStep> steps, string gate = "agent_run", GateCheckConfig? gateCheck = null,
        List<OptionalStepDefinition>? optional = null, List<string>? requires = null) =>
        new("S", null, gate, null, new Dictionary<string, TransitionTarget>(), Steps: steps, GateCheck: gateCheck,
            OptionalSteps: optional, Requires: requires);

    private static WorkflowRole Role(string provider = "docker-claude-cli", List<string>? requires = null, List<RoleFallback>? fallbacks = null) =>
        new("m", "x", Provider: provider, Requires: requires, Fallbacks: fallbacks);

    private static string Spec(WorkflowConfig c) => string.Join(",", CapabilitySpecs.For(c, c.States.Values.First()).Select(r => r.ToString()));

    [Fact]
    public void Union_RoleProviderRoleRequiresAndStateRequires()
    {
        var c = Config(new() { ["r"] = Role(requires: ["gpu", "ram>=16"]) }, State([new("a", "r")], requires: ["godot"]));
        Assert.Equal("docker,godot,gpu,harness:claude,ram>=16", Spec(c));
    }

    [Fact]
    public void Union_NumericRequirementsKeepTheHighestBound_AndEqualOnesCollapse()
    {
        var c = Config(new() { ["a"] = Role(requires: ["ram>=16", "gpu"]), ["b"] = Role(requires: ["ram>=32", "gpu", "vram>=8"]) },
            State([new("one", "a"), new("two", "b")], requires: ["vram>=12"]));
        Assert.Equal("docker,gpu,harness:claude,ram>=32,vram>=12", Spec(c));
    }

    [Fact]
    public void Union_CoversGateCheckOptionalStepsCandidatesSlotsAndEvaluator()
    {
        var roles = new Dictionary<string, WorkflowRole>
        {
            ["main"] = Role("stub"), ["gate"] = Role("stub", requires: ["os:linux"]),
            ["opt"] = Role("stub", requires: ["broker"]), ["eval"] = Role("docker-codex"), ["slotrole"] = Role("stub", requires: ["cpu>=4"]),
        };
        var slotStep = new WorkflowStep("slotted", "slotrole",
            Slots: [new SlotConfig([new CandidateOverride("docker-claude-qwen"), new CandidateOverride("docker-claude-cli")], new EvaluatorConfig("eval"))]);
        var c = Config(roles, State([new("plain", "main"), slotStep], gateCheck: new GateCheckConfig("gate"),
            optional: [new OptionalStepDefinition("o", "opt", TaskPrompt: "t")]));
        Assert.Equal("broker,cpu>=4,docker,harness:claude,harness:codex,harness:qwen,os:linux", Spec(c));
    }

    [Fact]
    public void Union_StepLoopAddsDocker_AndStubNeedsNothing()
    {
        var roles = new Dictionary<string, WorkflowRole> { ["r"] = Role("stub") };
        Assert.Equal("", Spec(Config(roles, State([new("a", "r")]))));
        Assert.Equal("docker", Spec(Config(roles, State([new("a", "r")], gate: "step_loop"))));
    }

    [Fact]
    public void Union_FallbackRolesAndTheMergeResolverAreNotIncluded()
    {
        var roles = new Dictionary<string, WorkflowRole>
        {
            ["r"] = Role(fallbacks: [new RoleFallback("docker-codex")]), ["merge"] = Role("docker-codex", requires: ["gpu"]),
        };
        var c = Config(roles, State([new("a", "r")], gate: "system_merge")) with { MergeResolution = new MergeResolutionConfig("merge") };
        Assert.Equal("docker,harness:claude", Spec(c));
    }

    /// <summary>What both the worker and the API build for each state of <c>fixtures/capability-parity.workflow.json</c> (the API test asserts the same lines).</summary>
    internal static readonly string[] ParityExpected =
    [
        "Backlog:",
        "Ready for Design:docker,godot,harness:claude,ram>=16",
        "Ready for Art:docker,gpu,harness:claude,vram>=12",
        "Ready for Build:cpu>=4,docker,harness:claude,harness:codex",
        "Ready for Mixed:docker,harness:claude,harness:codex,harness:qwen",
        "Ready for Local:docker,harness:qwen",
        "Ready for Swap:docker,harness:claude",
        "Ready for Sub:docker,godot,harness:claude",
        "Steps:docker",
        "Approved:broker",
        "Designed:",
        "Done:",
    ];

    [Fact]
    public void WorkerSpec_ForTheParityWorkflow_IsTheExpectedOne()
    {
        var config = Shipped(Path.Combine("lambda", "tests", "fixtures", "capability-parity.workflow.json"));
        var lines = config.States.Select(s => s.Key + ":" + string.Join(",", CapabilitySpecs.For(config, s.Value).Select(r => r.ToString()))).ToArray();
        Assert.Equal(ParityExpected, lines);
        Assert.Empty(WorkflowConfigValidator.Validate(config).Where(e => e.Contains("requires")));
    }

    // ── Matcher ──────────────────────────────────────────────────────────────

    private static WorkerCapabilities Caps(string os = "linux", int ram = 32, int cpu = 8, int? vram = null, params string[] flags) =>
        new(os, ram, cpu, vram is { } v ? new GpuInfo("GPU", v) : null, flags);

    private static IReadOnlyList<Requirement> Req(params string[] text) => text.Select(t => Requirements.TryParse(t, out _)!).ToList();

    [Fact]
    public void Matcher_Rows()
    {
        var c = Caps("windows", 32, 16, 24, "docker", "gpu", "harness:claude", "godot");
        Assert.Empty(CapabilityMatch.Missing(Req("docker", "gpu", "godot", "harness:claude", "os:windows", "ram>=32", "vram>=24", "cpu>=16"), c));
        Assert.Equal(["harness:codex", "os:linux", "ram>=33", "vram>=25", "cpu>=17", "broker"],
            CapabilityMatch.Missing(Req("harness:codex", "os:linux", "ram>=33", "vram>=25", "cpu>=17", "broker", "docker"), c).Select(r => r.ToString()));
        Assert.Empty(CapabilityMatch.Missing([], c));
        Assert.Single(CapabilityMatch.Missing(Req("vram>=1"), Caps())); // no GPU: vram is zero
        Assert.Empty(CapabilityMatch.Missing(Req("docker"), Caps(flags: "docker"))); // flags compare exactly
        Assert.Single(CapabilityMatch.Missing(Req("docker"), Caps(flags: "docker2")));
    }

    [Fact]
    public void StubWorker_SatisfiesImplicitRequirements_ButNotExplicitOnes()
    {
        var stub = Caps(flags: ["executor:stub", "docker", "harness:claude", "harness:codex", "harness:qwen"]);
        Assert.Empty(CapabilityMatch.Missing(Requirements.Compose(["docker-claude-cli", "docker-codex", "docker-claude-qwen"], [], stepLoop: true), stub));
        Assert.Equal(["gpu"], CapabilityMatch.Missing(Req("gpu"), stub).Select(r => r.ToString()));
    }

    [Fact]
    public void Wait_IsTheSmallestMissingSet_WithADeterministicTieBreak_AndNeverForUnknownOrNoWorkers()
    {
        var need = Req("gpu", "harness:codex");
        var lacksGpu = Caps(flags: ["harness:codex"]);
        var lacksCodex = Caps(vram: 8, flags: ["gpu"]);
        var lacksBoth = Caps();

        Assert.Equal(["gpu"], CapabilityMatch.WaitFor(need, [lacksGpu, lacksCodex])!.Select(r => r.ToString()));
        Assert.Equal(["gpu"], CapabilityMatch.WaitFor(need, [lacksCodex, lacksGpu])!.Select(r => r.ToString())); // order of workers does not matter
        Assert.Equal(["gpu", "harness:codex"], CapabilityMatch.WaitFor(need, [lacksBoth])!.Select(r => r.ToString()));
        Assert.Null(CapabilityMatch.WaitFor(need, []));
        Assert.Null(CapabilityMatch.WaitFor(need, [lacksGpu, Caps(flags: ["gpu", "harness:codex"])]));
        Assert.Null(CapabilityMatch.WaitFor(need, [lacksBoth, WorkerCapabilities.Unknown])); // an old worker may be able to run it
        Assert.Null(CapabilityMatch.WaitFor([], [lacksBoth]));
    }

    [Fact]
    public void Capabilities_RoundTrip_AndOldWorkerRowIsUnknown()
    {
        var c = Caps("linux", 32, 8, 24, "b", "a") with { ProbedAt = DateTimeOffset.UtcNow };
        var back = WorkerCapabilities.FromJson(c.ToJson());
        Assert.True(c.SameFacts(back));
        Assert.Equal(["a", "b"], back.FlagList); // stored sorted
        Assert.True(WorkerCapabilities.FromJson("{}").IsUnknown);
        Assert.True(WorkerCapabilities.FromJson(null).IsUnknown);
        Assert.True(WorkerCapabilities.FromJson("not json").IsUnknown);
        Assert.False(c.SameFacts(c with { RamGb = 64 }));
        Assert.True(c.SameFacts(c with { ProbedAt = null }));
    }

    // ── Validator ────────────────────────────────────────────────────────────

    [Fact]
    public void Validator_RefusesBadRequires_OnRolesAndStates()
    {
        var roles = new Dictionary<string, WorkflowRole> { ["r"] = Role("stub", requires: ["GPU", "ram>=0", "foo:bar"]) };
        var errors = WorkflowConfigValidator.Validate(Config(roles, State([new("a", "r")], requires: ["disk>=5"])));
        Assert.Contains(errors, e => e.Contains("Role 'r' requires") && e.Contains("'GPU'"));
        Assert.Contains(errors, e => e.Contains("ram>=0") && e.Contains("above zero"));
        Assert.Contains(errors, e => e.Contains("foo:bar"));
        Assert.Contains(errors, e => e.Contains("State 'S' requires") && e.Contains("disk>=5"));
    }

    [Fact]
    public void Validator_AcceptsGoodRequires()
    {
        var roles = new Dictionary<string, WorkflowRole> { ["r"] = Role("stub", requires: ["gpu", "vram>=12", "godot"]) };
        var errors = WorkflowConfigValidator.Validate(Config(roles, State([new("a", "r")], requires: ["os:windows"])));
        Assert.DoesNotContain(errors, e => e.Contains("requires"));
    }

    // ── Review findings ──────────────────────────────────────────────────────

    [Fact]
    public async Task Stub_NeverSatisfiesExplicitRequirements_EvenOnAGpuHostWithDeclaredTags()
    {
        // A2: a stub worker advertises docker, executor:stub and the harnesses, and nothing else. A GPU on the host, its memory and
        // CPU, its OS and any declared tag are not offered, or the stub would "complete" a card that needs the real thing.
        var options = new WorkerCapabilityOptions { Tags = ["gpu", "godot"] };
        var caps = await new CapabilityProbe(dockerMode: false, new HashSet<string> { "docker-claude-cli" }, new HarnessImages("c", "x", "q"),
            options, new FakeGpu(new GpuInfo("RTX", 24)), NullLogger<CapabilityProbe>.Instance).ProbeAsync(default);

        Assert.False(caps.IsUnknown); // known, so it is judged (the unknown of an older build would be "could run anything")
        Assert.Null(caps.Gpu);
        Assert.DoesNotContain("gpu", caps.FlagList);
        Assert.DoesNotContain("godot", caps.FlagList);
        foreach (var explicitNeed in new[] { "gpu", "godot", "vram>=1", "ram>=1", "cpu>=1", "os:linux", "os:windows", "os:macos" })
            Assert.Single(CapabilityMatch.Missing(Req(explicitNeed), caps));
        Assert.Empty(CapabilityMatch.Missing(Req("docker", "executor:stub", "harness:claude", "harness:codex", "harness:qwen"), caps));
    }

    [Fact]
    public async Task OnlyARealDockerWorker_AdvertisesThatItTakesResourceLeases()
    {
        // P4-4: the board judges a card's resource wait by this flag, so a stub worker (which takes no lease) never makes a card wait.
        var real = await Probe(Docker(up: true, missingImages: [], networks: "{\"aiboard-agents\":{}}")).ProbeAsync(default);
        Assert.Contains("resource-leases", real.FlagList);
        var down = await Probe(Docker(up: false, missingImages: [], networks: "{}")).ProbeAsync(default);
        Assert.Contains("resource-leases", down.FlagList); // it takes leases whenever it runs real agents, even while Docker is briefly down

        var stub = await new CapabilityProbe(dockerMode: false, new HashSet<string> { "docker-claude-cli" }, new HarnessImages("c", "x", "q"),
            new WorkerCapabilityOptions(), new FakeGpu(null), NullLogger<CapabilityProbe>.Instance).ProbeAsync(default);
        Assert.DoesNotContain("resource-leases", stub.FlagList);
    }

    [Fact]
    public async Task DeclaredQwen_StillNeedsTheProxyOnTheLocalModelNetwork()
    {
        var options = new WorkerCapabilityOptions { Harnesses = ["qwen", "claude"] };
        var off = await Probe(Docker(up: true, missingImages: [], networks: "{\"aiboard-agents\":{}}"), options: options).ProbeAsync(default);
        Assert.DoesNotContain("harness:qwen", off.FlagList);
        Assert.Contains("harness:claude", off.FlagList); // the others are declared, trusted
        var on = await Probe(Docker(up: true, missingImages: [], networks: "{\"llm-net\":{}}"), options: options).ProbeAsync(default);
        Assert.Contains("harness:qwen", on.FlagList);
    }

    private sealed class SnapshotQuota(TaskBoard.Board.Quota.QuotaSnapshot snapshot) : IQuotaGate
    {
        public TaskBoard.Board.Quota.QuotaSnapshot Snapshot => snapshot;
        public TimeSpan? NextWake => null;
        public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;
        public TaskBoard.Board.Quota.QuotaVerdict Evaluate(BoardCard card, WorkflowState state) => TaskBoard.Board.Quota.QuotaVerdict.Free;
        public Task<QuotaProbes> TryTakeProbesAsync(BoardCard card, WorkflowState state, TaskBoard.Board.Quota.QuotaVerdict verdict, CancellationToken ct) => Task.FromResult(QuotaProbes.None);
        public Task ReleaseProbesAsync(QuotaProbes probes, CancellationToken ct) => Task.CompletedTask;
        public Task<QuotaRunPlan> PlanRunAsync(BoardCard card, WorkflowState state, string runId, CancellationToken ct) => Task.FromResult(QuotaRunPlan.None);
    }

    private static TaskBoard.Board.Quota.QuotaSnapshot ClaudeOut() => new(new Dictionary<string, TaskBoard.Board.Quota.QuotaFamilyState>
    {
        ["claude"] = new("claude", "acct", TaskBoard.Board.Quota.QuotaStatus.Out, DateTime.UtcNow, null, null, DateTime.UtcNow.AddHours(1), 3600),
    });

    private static WorkflowConfig SubstituteConfig() => Config(
        new() { ["r"] = Role(requires: ["godot"], fallbacks: [new RoleFallback("docker-codex")]) with { OnQuotaOut = "substitute" } },
        State([new("a", "r")]));

    [Fact]
    public void Gate_AWorkerThatCanOnlyRunTheFallback_TakesTheCard_WhileClaudeQuotaIsOut()
    {
        // H3: the card needs docker + harness:claude + godot normally; with Claude out and policy `substitute` it runs on Codex, so
        // a worker with Codex and godot but NO Claude is the right one, and one with Claude but no Codex is not.
        var config = SubstituteConfig();
        var state = config.States["S"];
        var card = new BoardCard("1", "t", "b", "S");
        var codexOnly = Caps(flags: ["docker", "harness:codex", "godot"]);
        var claudeOnly = Caps(flags: ["docker", "harness:claude", "godot"]);

        // Claude free: the primary's needs apply, so the Codex-only worker waits and the Claude one runs it.
        var free = new SnapshotQuota(TaskBoard.Board.Quota.QuotaSnapshot.Empty);
        Assert.NotNull(new CapabilityGate(config, new FixedCapabilities(codexOnly), free).Evaluate(card, state));
        Assert.Null(new CapabilityGate(config, new FixedCapabilities(claudeOnly), free).Evaluate(card, state));

        // Claude out: the effective role is Codex.
        var out_ = new SnapshotQuota(ClaudeOut());
        Assert.Null(new CapabilityGate(config, new FixedCapabilities(codexOnly), out_).Evaluate(card, state));
        var hold = new CapabilityGate(config, new FixedCapabilities(claudeOnly), out_).Evaluate(card, state);
        Assert.Null(hold); // it has no Codex, so no swap is possible for it: it is judged on the primary and meets it (quota holds the card, not capability)
    }

    [Fact]
    public void Gate_TheStatesOwnRequirementsStillApplyToTheFallbackWorker()
    {
        // The state needs godot whatever provider runs it. A Codex-only worker without godot is judged on the FALLBACK (no
        // harness:claude in what it lacks) and still lacks godot.
        var config = Config(new() { ["r"] = Role(fallbacks: [new RoleFallback("docker-codex")]) with { OnQuotaOut = "substitute" } },
            State([new("a", "r")], requires: ["godot"]));
        var state = config.States["S"];
        var card = new BoardCard("1", "t", "b", "S");
        var hold = new CapabilityGate(config, new FixedCapabilities(Caps(flags: ["docker", "harness:codex"])), new SnapshotQuota(ClaudeOut()))
            .Evaluate(card, state);
        Assert.NotNull(hold);
        Assert.Contains("godot", hold!.Reason);
        Assert.DoesNotContain("harness:claude", hold.Reason);
    }

    [Fact]
    public void Gate_ARoleRequirementOnTheFallbackWorkerKeepsItOnThePrimaryNeeds()
    {
        // The role's own `requires: godot` applies to its fallback too: a Codex-only worker without godot cannot use the fallback, so
        // it is judged on the primary (and lacks both Claude and godot).
        var config = SubstituteConfig();
        var hold = new CapabilityGate(config, new FixedCapabilities(Caps(flags: ["docker", "harness:codex"])), new SnapshotQuota(ClaudeOut()))
            .Evaluate(new BoardCard("1", "t", "b", "S"), config.States["S"]);
        Assert.NotNull(hold);
        Assert.Contains("harness:claude", hold!.Reason);
        Assert.Contains("godot", hold.Reason);
    }

    [Fact]
    public void DirectRun_AHeldResultExitsOne_WithItsReason_AndAnOrdinaryResultDoesNot()
    {
        var held = new AgentRunResult(AgentOutcome.COMPLETE, QuotaRunPlan.HeldMessage, Held: true);
        Assert.True(DirectRunOutcome.NotRun(held, out var reason));
        Assert.Equal(QuotaRunPlan.HeldMessage, reason);
        Assert.Equal(1, DirectRunOutcome.ExitCode(held));

        var ordinary = new AgentRunResult(AgentOutcome.COMPLETE, "ok");
        Assert.False(DirectRunOutcome.NotRun(ordinary, out _));
        Assert.Null(DirectRunOutcome.ExitCode(ordinary));
        // A message that merely looks like the held one is not held: the status is explicit, never matched on text.
        Assert.False(DirectRunOutcome.NotRun(new AgentRunResult(AgentOutcome.COMPLETE, QuotaRunPlan.HeldMessage), out _));
    }

    // ── Worker config ────────────────────────────────────────────────────────

    private static Microsoft.Extensions.Configuration.IConfiguration Settings(params (string Key, string? Value)[] values) =>
        new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact]
    public void WorkerConfig_TagsAndHarnesses_AreValidatedAtStartup()
    {
        string[] Errors(params (string, string?)[] v) => TaskBoard.Worker.Configuration.StartupConfigValidator.Validate(Settings(v))
            .Where(f => f.Key.StartsWith("Worker:Capabilities")).Select(f => f.Message).ToArray();

        Assert.Empty(Errors(("Worker:Capabilities:Tags:0", "godot"), ("Worker:Capabilities:Tags:1", "broker"),
            ("Worker:Capabilities:Harnesses:0", "Claude"), ("Worker:Capabilities:Harnesses:1", "qwen")));
        Assert.Single(Errors(("Worker:Capabilities:Tags:0", "Bad Tag")));
        Assert.Single(Errors(("Worker:Capabilities:Tags:0", "ram>=16")), e => e.Contains("probed, not declared"));
        Assert.Single(Errors(("Worker:Capabilities:Tags:0", "harness:codex")), e => e.Contains("Harnesses"));
        Assert.Single(Errors(("Worker:Capabilities:Tags:0", "os:linux")));
        Assert.Single(Errors(("Worker:Capabilities:Harnesses:0", "gemini")), e => e.Contains("claude, codex or qwen"));
    }

    // ── The shipped workflows ────────────────────────────────────────────────

    private static WorkflowConfig Shipped(string file)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, file))) dir = dir.Parent;
        Assert.NotNull(dir);
        return JsonSerializer.Deserialize<WorkflowConfig>(File.ReadAllText(Path.Combine(dir!.FullName, file)),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!;
    }

    [Theory]
    [InlineData("workflow.steps.json")]
    [InlineData("workflow.classic.json")]
    public void ShippedWorkflows_NeedOnlyDockerAndTheirHarnesses(string file)
    {
        var config = Shipped(file);
        foreach (var (key, state) in config.States)
        {
            var needs = CapabilitySpecs.For(config, state).Select(r => r.ToString()).ToList();
            Assert.All(needs, n => Assert.True(n is "docker" or "harness:claude" or "harness:codex" or "harness:qwen", $"{file} state {key} needs {n}"));
            if (state.GateType == "step_loop") Assert.Contains("docker", needs);
            if (state.Steps is { Count: > 0 } && state.GateType == "agent_run") Assert.Contains("harness:claude", needs);
        }
    }

    [Theory]
    [InlineData("workflow.steps.json", true)]
    [InlineData("workflow.steps.json", false)]
    [InlineData("workflow.classic.json", true)]
    [InlineData("workflow.classic.json", false)]
    public async Task ShippedSetups_ProduceNoCapabilityWait_UnderDockerModesAndStub(string file, bool dockerMode)
    {
        var config = Shipped(file);
        // A worker with Docker and all three sandbox images present (the docker-* mode does not matter: all three executors register).
        var probe = new CapabilityProbe(dockerMode, config.GetAllReferencedProviders(), new HarnessImages("c", "x", "q"),
            new WorkerCapabilityOptions(), new FakeGpu(null), NullLogger<CapabilityProbe>.Instance, run: Docker(up: true, missingImages: []));
        var caps = await probe.ProbeAsync(default);
        var gate = new CapabilityGate(config, new FixedCapabilities(caps));
        var card = new BoardCard("1", "t", "b", "x");
        foreach (var state in config.States.Values)
        {
            var needs = CapabilitySpecs.For(config, state);
            // Qwen also needs our proxy on the local-model network, which this fake does not provide: a workflow that references it is skipped.
            if (needs.Any(n => n.Name == "harness:qwen")) continue;
            Assert.Empty(CapabilityMatch.Missing(needs, caps));
            Assert.Null(gate.Evaluate(card, state));
        }
    }

    [Fact]
    public async Task StubMode_RunsTheWholeStepsWorkflowThroughSelection()
    {
        // H2: a stub worker advertises docker and every harness, so no card of workflow.steps.json is held by capability.
        var config = Shipped("workflow.steps.json");
        var caps = await new CapabilityProbe(dockerMode: false, config.GetAllReferencedProviders(), new HarnessImages("c", "x", "q"),
            new WorkerCapabilityOptions(), new FakeGpu(null), NullLogger<CapabilityProbe>.Instance).ProbeAsync(default);
        Assert.Contains("executor:stub", caps.FlagList);
        var gate = new CapabilityGate(config, new FixedCapabilities(caps));
        Assert.All(config.States.Values, s => Assert.Null(gate.Evaluate(new BoardCard("1", "t", "b", s.Name), s)));
    }

    // ── Probe ────────────────────────────────────────────────────────────────

    internal sealed class FakeGpu(GpuInfo? gpu) : IGpuReader
    {
        public Task<GpuInfo?> ReadAsync(CancellationToken ct) => Task.FromResult(gpu);
    }

    /// <summary>A scripted docker: <c>info</c> succeeds when <paramref name="up"/>, <c>image inspect</c> fails for the named images, <c>inspect</c> shows <paramref name="networks"/>.</summary>
    internal static ProcessRunnerDelegate Docker(bool up, string[] missingImages, string networks = "{}") =>
        (exe, args, _, _, _, _, _, _, _) =>
        {
            if (exe != "docker") return Task.FromResult((127, "", "not docker"));
            return Task.FromResult(args switch
            {
                ["info"] => up ? (0, "ok", "") : (1, "", "Cannot connect to the Docker daemon"),
                ["image", "inspect", var image] => missingImages.Contains(image) ? (1, "", "No such image") : (0, "[]", ""),
                ["inspect", _, "--format", _] => (0, networks, ""),
                _ => (1, "", "unexpected"),
            });
        };

    private static CapabilityProbe Probe(ProcessRunnerDelegate run, WorkflowConfig? config = null, WorkerCapabilityOptions? options = null,
        GpuInfo? gpu = null, bool dockerMode = true)
    {
        config ??= Config(new() { ["a"] = Role(), ["b"] = Role("docker-codex"), ["c"] = Role("docker-claude-qwen") },
            State([new("1", "a"), new("2", "b"), new("3", "c")]));
        return new CapabilityProbe(dockerMode, config.GetAllReferencedProviders(), new HarnessImages("claude-img", "codex-img", "claude-img"),
            options ?? new WorkerCapabilityOptions(), new FakeGpu(gpu), NullLogger<CapabilityProbe>.Instance, run);
    }

    [Fact]
    public async Task Probe_DockerDown_RemovesDockerAndEveryHarness()
    {
        var caps = await Probe(Docker(up: false, missingImages: [])).ProbeAsync(default);
        Assert.DoesNotContain("docker", caps.FlagList);
        Assert.DoesNotContain(caps.FlagList, f => f.StartsWith("harness:"));
    }

    [Fact]
    public async Task Probe_AMissingImage_RemovesThatHarnessOnly()
    {
        var caps = await Probe(Docker(up: true, missingImages: ["codex-img"],
            networks: "{\"aiboard-agents\":{},\"llm-net\":{}}")).ProbeAsync(default);
        Assert.Contains("docker", caps.FlagList);
        Assert.Contains("harness:claude", caps.FlagList);
        Assert.Contains("harness:qwen", caps.FlagList);
        Assert.DoesNotContain("harness:codex", caps.FlagList);
    }

    [Fact]
    public async Task Probe_Qwen_NeedsTheProxyOnTheLocalModelNetwork_AndNothingElse()
    {
        var off = await Probe(Docker(up: true, missingImages: [], networks: "{\"aiboard-agents\":{}}")).ProbeAsync(default);
        Assert.DoesNotContain("harness:qwen", off.FlagList);
        Assert.Contains("harness:codex", off.FlagList);
        var on = await Probe(Docker(up: true, missingImages: [], networks: "{\"llm-net\":{}}")).ProbeAsync(default);
        Assert.Contains("harness:qwen", on.FlagList);
    }

    [Fact]
    public async Task Probe_OnlyOffersHarnessesTheWorkflowReferences()
    {
        var onlyClaude = Config(new() { ["a"] = Role() }, State([new("1", "a")]));
        var caps = await Probe(Docker(up: true, missingImages: []), onlyClaude).ProbeAsync(default);
        Assert.Contains("harness:claude", caps.FlagList);
        Assert.DoesNotContain("harness:codex", caps.FlagList);
    }

    [Fact]
    public async Task Probe_DeclaredTagsAndHarnesses_AreTrusted_AndBadTagsAreIgnored()
    {
        var options = new WorkerCapabilityOptions { Tags = ["godot", "BAD TAG", "ram>=16", "broker"], Harnesses = ["codex", "gemini"] };
        var caps = await Probe(Docker(up: true, missingImages: ["codex-img"]), options: options).ProbeAsync(default);
        Assert.Contains("godot", caps.FlagList);
        Assert.Contains("broker", caps.FlagList);
        Assert.DoesNotContain("ram>=16", caps.FlagList);
        Assert.DoesNotContain("BAD TAG", caps.FlagList);
        Assert.Contains("harness:codex", caps.FlagList); // declared, so the missing image does not matter
        Assert.DoesNotContain("harness:claude", caps.FlagList);
        Assert.DoesNotContain("harness:gemini", caps.FlagList);
    }

    [Fact]
    public async Task Probe_ReportsOsMemoryCpuAndGpu()
    {
        var caps = await Probe(Docker(up: true, missingImages: []), gpu: new GpuInfo("RTX", 24)).ProbeAsync(default);
        Assert.Contains("gpu", caps.FlagList);
        Assert.Equal(24, caps.Gpu!.VramGb);
        Assert.Equal(Environment.ProcessorCount, caps.Cpu);
        Assert.True(caps.RamGb > 0);
        Assert.Contains(caps.Os, new[] { "windows", "linux", "macos" });
        Assert.NotNull(caps.ProbedAt);
        Assert.DoesNotContain("gpu", (await Probe(Docker(up: true, missingImages: [])).ProbeAsync(default)).FlagList);
    }

    [Fact]
    public void NvidiaSmi_ParsesCsv_RoundsMiBToGb_PicksTheBiggest()
    {
        Assert.Equal(new GpuInfo("NVIDIA GeForce RTX 4090", 24), NvidiaSmiGpuReader.Parse("NVIDIA GeForce RTX 4090, 24564\n"));
        Assert.Equal(new GpuInfo("Big, one", 80), NvidiaSmiGpuReader.Parse("Small, 8192\r\nBig, one, 81920\r\n"));
        Assert.Equal(12, NvidiaSmiGpuReader.Parse("X, 12288")!.VramGb);
        Assert.Equal(12, NvidiaSmiGpuReader.Parse("X, 11999")!.VramGb);
        Assert.Null(NvidiaSmiGpuReader.Parse(""));
        Assert.Null(NvidiaSmiGpuReader.Parse("no commas here"));
        Assert.Null(NvidiaSmiGpuReader.Parse("X, notanumber"));
    }

    [Fact]
    public async Task NvidiaSmi_AbsentBinaryOrFailure_MeansNoGpu_NotAnError()
    {
        Assert.Null(await new NvidiaSmiGpuReader((_, _, _, _, _, _, _, _, _) => throw new System.ComponentModel.Win32Exception("not found")).ReadAsync(default));
        Assert.Null(await new NvidiaSmiGpuReader((_, _, _, _, _, _, _, _, _) => Task.FromResult((9, "", "NVIDIA-SMI has failed"))).ReadAsync(default));
        Assert.Equal(8, (await new NvidiaSmiGpuReader((_, _, _, _, _, _, _, _, _) => Task.FromResult((0, "G, 8192", ""))).ReadAsync(default))!.VramGb);
    }

    [Fact]
    public void ProbeCode_NeverNamesACredentialFile_OrALocalModelServer()
    {
        // M4 and "no credential file is read or stat'd": the guard reads the probe's own source.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "task-board.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var source = string.Join("\n", new[] { "CapabilityProbe.cs", "CapabilitySpecs.cs", "SelectionGates.cs" }
            .Select(f => File.ReadAllText(Path.Combine(dir!.FullName, "lambda", "src", "TaskBoard.Worker", "Processing", f))));
        foreach (var forbidden in new[] { "/.codex", "\\.codex", "\".codex\"", "/.claude", "\\.claude", "\".claude\"", "claude.env", "auth.json", "credentials", "llama-server", "llm-proxy", "model-gw.key", "tools.key", "File.Exists", "File.ReadAll" })
            Assert.DoesNotContain(forbidden, source, StringComparison.OrdinalIgnoreCase);
    }

    // ── The gate and the polling runner ──────────────────────────────────────

    private const string BoardId = "board-1";

    private static readonly WorkflowConfig GpuConfig = new WorkflowConfig(
        States: new Dictionary<string, WorkflowState>
        {
            ["Ready for Design"] = new("Ready for Design", null, "agent_run", null,
                new Dictionary<string, TransitionTarget> { ["COMPLETE"] = TransitionTarget.ForColumn("Designed") },
                PipelineOrder: 1, Steps: [new WorkflowStep("design", "se", TaskPrompt: "x")]),
            ["Ready for Art"] = new("Ready for Art", null, "agent_run", null,
                new Dictionary<string, TransitionTarget> { ["COMPLETE"] = TransitionTarget.ForColumn("Designed") },
                PipelineOrder: 2, Steps: [new WorkflowStep("art", "gpu", TaskPrompt: "x")]),
            ["Designed"] = new("Designed", null, "manual_gate", null, new Dictionary<string, TransitionTarget>()),
        },
        Roles: new Dictionary<string, WorkflowRole>
        {
            ["se"] = new("m", "x", new List<string>(), Provider: "stub"),
            ["gpu"] = new("m", "x", new List<string>(), Provider: "stub", Requires: ["gpu"]),
        }).Normalised();

    private sealed class Guard : ICardClaimGuard
    {
        public List<string> Dispatched { get; } = [];
        public Task<AgentRunResult> RunAsync(BoardCard card, WorkflowState? state,
            Func<CancellationToken, Task<AgentRunResult>> run, CancellationToken ct)
        {
            lock (Dispatched) Dispatched.Add(card.Id);
            return Task.FromResult(new AgentRunResult(AgentOutcome.COMPLETE, "ok"));
        }
    }

    private sealed class CapturingLogger : ILogger<PollingRunner>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines) Lines.Add(formatter(state, exception));
        }
    }

    private static async Task<(Guard Guard, CapturingLogger Log)> RunPollingAsync(WorkerCapabilities caps, params (string Id, string Column)[] cards)
    {
        var board = Substitute.For<ITaskBoardClient>();
        IReadOnlyList<BoardCard> list = cards.Select(c => new BoardCard(c.Id, $"Card {c.Id}", "b", c.Column)).ToList();
        board.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>()).Returns(Task.FromResult(list));
        board.GetCardAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(list.First(c => c.Id == ci.Arg<string>())));
        var guard = new Guard();
        var log = new CapturingLogger();
        var gates = new SelectionGates([new CapabilityGate(GpuConfig, new FixedCapabilities(caps))]);
        var runner = new PollingRunner(board, null!, null!, null!, GpuConfig,
            AgentExecutorResolver.ForSingleExecutor(new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance)),
            log, claimGuard: guard, gates: gates);
        using var cts = new CancellationTokenSource(1500);
        await runner.RunAsync(BoardId, "C:/fake", TimeSpan.FromMilliseconds(20), cts.Token);
        return (guard, log);
    }

    [Fact]
    public async Task Polling_AWorkerWithoutTheCapability_SkipsTheCard_WithoutAClaim_AndRunsTheNextOne()
    {
        var (guard, log) = await RunPollingAsync(Caps(flags: "docker"), ("1", "Ready for Art"), ("2", "Ready for Design"));
        Assert.DoesNotContain("1", guard.Dispatched); // never handed to the claim guard
        Assert.Contains("2", guard.Dispatched);
        // One line when the hold begins, not one per cycle.
        Assert.Single(log.Lines, l => l.Contains("Card 1 is held (Capability)") && l.Contains("gpu"));
    }

    [Fact]
    public async Task Polling_AWorkerWithTheCapability_PicksItUp()
    {
        var (guard, log) = await RunPollingAsync(Caps(vram: 8, flags: ["gpu"]), ("1", "Ready for Art"));
        Assert.Contains("1", guard.Dispatched);
        Assert.DoesNotContain(log.Lines, l => l.Contains("is held"));
    }

    [Fact]
    public async Task Polling_AWorkerThatHasNotReportedItsCapabilities_HoldsNothing()
    {
        var (guard, _) = await RunPollingAsync(WorkerCapabilities.Unknown, ("1", "Ready for Art"));
        Assert.Contains("1", guard.Dispatched);
    }

    [Fact]
    public void Gate_RefusalNamesWhatIsMissing_AndWhatTheWorkerHas()
    {
        var gate = new CapabilityGate(GpuConfig, new FixedCapabilities(Caps("windows", 16, 8, null, "docker", "godot")));
        var refusal = gate.Refusal("7", GpuConfig.States["Ready for Art"]);
        Assert.NotNull(refusal);
        Assert.StartsWith("This worker cannot run card #7: it needs `gpu`.", refusal);
        Assert.Contains("windows, 16 GB RAM, 8 CPUs", refusal);
        Assert.Contains("`godot`", refusal);
        Assert.Null(gate.Refusal("7", GpuConfig.States["Ready for Design"]));
        Assert.Null(new CapabilityGate(GpuConfig, new FixedCapabilities(WorkerCapabilities.Unknown)).Refusal("7", GpuConfig.States["Ready for Art"]));
    }

    [Fact]
    public void SelectionGates_AreAskedInOrder_AndTheFirstHoldWins()
    {
        var cap = Substitute.For<ISelectionGate>();
        var quota = Substitute.For<ISelectionGate>();
        var state = GpuConfig.States["Ready for Design"];
        var card = new BoardCard("1", "t", "b", "x");
        cap.Evaluate(card, state).Returns(new SelectionHold(SelectionHoldKind.Capability, "c"));
        quota.Evaluate(card, state).Returns(new SelectionHold(SelectionHoldKind.Quota, "q"));
        Assert.Equal(SelectionHoldKind.Capability, new SelectionGates([cap, quota]).Evaluate(card, state)!.Kind);
        cap.Evaluate(card, state).Returns((SelectionHold?)null);
        Assert.Equal(SelectionHoldKind.Quota, new SelectionGates([cap, quota]).Evaluate(card, state)!.Kind);
        Assert.Null(new SelectionGates([]).Evaluate(card, state));
    }
}
