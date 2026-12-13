using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TaskBoard.Board.Claims;
using TaskBoard.Board.Quota;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests.Quota;

/// <summary>P4-3 slice 3: the validator rules, and the plan a run gets (policy and owner substitution, fenced consumption).</summary>
public class QuotaPolicyTests
{
    // ── Validator ────────────────────────────────────────────────────────────

    private static WorkflowConfig Config(WorkflowRole role, List<WorkflowStep>? steps = null) => new WorkflowConfig(
        States: new Dictionary<string, WorkflowState>
        {
            ["Ready for Design"] = new("Ready for Design", null, "agent_run", null,
                new Dictionary<string, TransitionTarget> { ["COMPLETE"] = TransitionTarget.ForColumn("Designed") },
                Steps: steps ?? [new WorkflowStep("design", "se", TaskPrompt: "x")]),
            ["Designed"] = new("Designed", null, "manual_gate", null, new Dictionary<string, TransitionTarget>()),
        },
        Roles: new Dictionary<string, WorkflowRole> { ["se"] = role }).Normalised();

    private static WorkflowRole Role(string? onQuotaOut = null, string provider = "docker-claude-cli",
        List<RoleFallback>? fallbacks = null, List<FailureReason>? fallbackOn = null) =>
        new("claude-opus-4-6", "x", new List<string>(), Provider: provider, Fallbacks: fallbacks, FallbackOn: fallbackOn, OnQuotaOut: onQuotaOut);

    private static List<RoleFallback> Codex => [new("docker-codex", Model: "gpt-5.5")];

    private static List<string> Quota(WorkflowConfig c) =>
        WorkflowConfigValidator.Validate(c).Where(e => e.Contains("onQuotaOut") || e.Contains("RATE_LIMIT")).ToList();

    [Fact]
    public void ValidPolicies_AreAccepted() =>
        Assert.All(new[] { null, "wait", "ask", "substitute", "ASK" },
            p => Assert.Empty(Quota(Config(Role(p, fallbacks: Codex)))));

    [Fact]
    public void UnknownPolicy_IsRejected() =>
        Assert.Contains(Quota(Config(Role("always", fallbacks: Codex))), e => e.Contains("Accepted values: wait, ask, substitute"));

    [Theory]
    [InlineData("ask")]
    [InlineData("substitute")]
    public void AskAndSubstitute_NeedAFallbackOnAnotherProvider(string policy)
    {
        Assert.Contains(Quota(Config(Role(policy))), e => e.Contains("nothing to substitute"));
        Assert.Contains(Quota(Config(Role(policy, fallbacks: [new("docker-claude-cli", Model: "claude-haiku-4-5-20251001")]))),
            e => e.Contains("nothing to substitute")); // same family is no substitute
    }

    [Fact]
    public void FallbackOnRateLimit_IsRefused_WithTheFix()
    {
        var errors = Quota(Config(Role(fallbacks: Codex, fallbackOn: [FailureReason.RATE_LIMIT, FailureReason.TIMEOUT])));
        var e = Assert.Single(errors);
        Assert.Contains("onQuotaOut", e);
        Assert.Contains("substitute", e);
    }

    [Fact]
    public void Substitute_OnARoleUsedBySlotsOrCandidates_IsRefused()
    {
        var step = new WorkflowStep("design", "se", TaskPrompt: "x",
            Candidates: [new CandidateOverride("docker-claude-cli"), new CandidateOverride("docker-codex")],
            Evaluator: new EvaluatorConfig("se"));
        Assert.Contains(Quota(Config(Role("substitute", fallbacks: Codex), [step])), e => e.Contains("slots or candidates"));
        Assert.DoesNotContain(Quota(Config(Role("wait", fallbacks: Codex), [step])), e => e.Contains("slots or candidates"));
    }

    [Fact]
    public void Audit_Warns_AboutFallbacksThatNowWait_AboutIgnoredPolicy_AndMixedStates()
    {
        Assert.Contains(WorkflowConfigValidator.Audit(Config(Role(fallbacks: Codex))), w => w.Contains("now waits"));
        Assert.DoesNotContain(WorkflowConfigValidator.Audit(Config(Role("wait", fallbacks: Codex))), w => w.Contains("now waits"));
        Assert.DoesNotContain(WorkflowConfigValidator.Audit(Config(Role("ask", fallbacks: Codex))), w => w.Contains("now waits"));
        Assert.Contains(WorkflowConfigValidator.Audit(Config(Role("ask", "docker-claude-qwen", Codex))), w => w.Contains("has no usage limit"));

        var two = Config(Role("ask", fallbacks: Codex)) with
        {
            Roles = new Dictionary<string, WorkflowRole>
            {
                ["se"] = Role("ask", fallbacks: Codex),
                ["gate"] = Role("wait"), // same family, cannot substitute
            },
        };
        var state = two.States["Ready for Design"] with { GateCheck = new GateCheckConfig("gate") };
        two = two with { States = new Dictionary<string, WorkflowState>(two.States) { ["Ready for Design"] = state } };
        Assert.Contains(WorkflowConfigValidator.Audit(two), w => w.Contains("can never substitute"));
    }

    // ── The plan a run gets ──────────────────────────────────────────────────

    private static string Account() => "t-" + Guid.NewGuid().ToString("N")[..10];

    private sealed record Fixture(NpgsqlDataSource Ds, string Project, long CardId, DateTime Entered, string Token, string Account,
        PgHarnessQuota Store, PgQuotaDecisions Decisions, PgCardClaims Claims)
    {
        public BoardCard Card => new(CardId.ToString(), "c", "b", "Ready for Design", ColumnEnteredAt: Entered);
    }

    private static async Task<Fixture?> SetUpAsync()
    {
        var ds = await TestDb.TryOpenAsync();
        if (ds is null) return null;
        var project = "t-qp-" + Guid.NewGuid().ToString("N")[..8];
        await TestDb.EnsureProjectAsync(ds, project);
        await using var ins = ds.CreateCommand(
            "INSERT INTO board_card (project_id, title, column_name) VALUES ($1, 'c', 'Ready for Design') RETURNING card_id, column_entered_utc");
        ins.Parameters.AddWithValue(project);
        await using var r = await ins.ExecuteReaderAsync();
        await r.ReadAsync();
        var id = r.GetInt64(0);
        var entered = DateTime.SpecifyKind(r.GetDateTime(1), DateTimeKind.Utc);
        await r.CloseAsync();
        var claims = new PgCardClaims(ds);
        var token = Guid.NewGuid().ToString("N");
        Assert.True((await claims.TryClaimAsync(id, "Ready for Design", token, "w", TimeSpan.FromMinutes(2), default)).Won);
        return new Fixture(ds, project, id, entered, token, Account(), new PgHarnessQuota(ds), new PgQuotaDecisions(ds), claims);
    }

    private static async Task TearDown(Fixture f)
    {
        await using var c = f.Ds.CreateCommand("DELETE FROM harness_quota WHERE account_key = $1");
        c.Parameters.AddWithValue(f.Account);
        await c.ExecuteNonQueryAsync();
        await TestDb.DeleteProjectAsync(f.Ds, f.Project);
        await f.Ds.DisposeAsync();
    }

    private static QuotaGateService Gate(Fixture f, WorkflowConfig config) => new(config, f.Store, f.Decisions,
        new QuotaAccounts(new Dictionary<string, string> { ["claude"] = f.Account }), new ProjectKey(f.Project),
        NullLogger<QuotaGateService>.Instance);

    private static QuotaGateService Gate(Fixture f, WorkflowConfig config, TaskBoard.Board.Capabilities.WorkerCapabilities caps) => new(config, f.Store, f.Decisions,
        new QuotaAccounts(new Dictionary<string, string> { ["claude"] = f.Account }), new ProjectKey(f.Project),
        NullLogger<QuotaGateService>.Instance, new FixedCapabilities(caps));

    [Fact]
    public async Task P42_AWorkerThatCannotRunTheOnlyFallback_HoldsTheCard_AndOneThatCanSwaps()
    {
        if (await SetUpAsync() is not { } f) return;
        try
        {
            // Policy substitute, the only fallback is Codex. Claude's quota is out.
            var config = Config(Role("substitute", fallbacks: Codex));
            var state = config.States["Ready for Design"];
            await f.Store.MarkOutAsync("claude", f.Account, null, null, null, default);

            var withoutCodex = new TaskBoard.Board.Capabilities.WorkerCapabilities("linux", 32, 8, null, ["docker", "harness:claude"]);
            var blocked = Gate(f, config, withoutCodex);
            await blocked.RefreshAsync(default);
            Assert.NotNull(blocked.Evaluate(f.Card, state).Hold); // no usable fallback here: held, not run on Claude
            using (ClaimFence.Enter(f.CardId, f.Token))
            {
                // Not "no swap needed": HELD, so the caller releases the claim instead of running Claude on an account that is out.
                var plan = await blocked.PlanRunAsync(f.Card, state, "r1", default);
                Assert.True(plan.IsHeld);
                Assert.True(plan.IsEmpty);
            }

            var withCodex = new TaskBoard.Board.Capabilities.WorkerCapabilities("linux", 32, 8, null, ["docker", "harness:claude", "harness:codex"]);
            var able = Gate(f, config, withCodex);
            await able.RefreshAsync(default);
            Assert.Null(able.Evaluate(f.Card, state).Hold);
            using (ClaimFence.Enter(f.CardId, f.Token))
                Assert.Equal("docker-codex", Assert.Single((await able.PlanRunAsync(f.Card, state, "r2", default)).Swaps.Values).Role.Provider);

            // A worker that has not reported its capabilities can use any fallback.
            var unknown = Gate(f, config, TaskBoard.Board.Capabilities.WorkerCapabilities.Unknown);
            await unknown.RefreshAsync(default);
            Assert.Null(unknown.Evaluate(f.Card, state).Hold);
        }
        finally { await TearDown(f); }
    }

    [Fact]
    public async Task P42_TheRolesOwnRequires_AlsoApplyToItsFallback()
    {
        if (await SetUpAsync() is not { } f) return;
        try
        {
            var role = Role("substitute", fallbacks: Codex) with { Requires = ["gpu"] };
            var config = Config(role);
            var state = config.States["Ready for Design"];
            await f.Store.MarkOutAsync("claude", f.Account, null, null, null, default);
            var noGpu = Gate(f, config, new TaskBoard.Board.Capabilities.WorkerCapabilities("linux", 32, 8, null, ["docker", "harness:codex"]));
            await noGpu.RefreshAsync(default);
            Assert.NotNull(noGpu.Evaluate(f.Card, state).Hold);
        }
        finally { await TearDown(f); }
    }

    [Fact]
    public async Task PolicySubstitute_WhenBlocked_SwapsToTheFallback_WithItsModelAndParams()
    {
        if (await SetUpAsync() is not { } f) return;
        try
        {
            var config = Config(Role("substitute", fallbacks: [new("docker-codex", Model: "gpt-5.5", ProviderParams: new() { ["sandbox"] = "read-only" })]));
            await f.Store.MarkOutAsync("claude", f.Account, null, null, null, default);
            using var _ = ClaimFence.Enter(f.CardId, f.Token);
            var plan = await Gate(f, config).PlanRunAsync(f.Card, config.States["Ready for Design"], "run-1", default);

            var swap = Assert.Single(plan.Swaps.Values);
            Assert.Equal("policy", swap.Reason);
            Assert.Equal("docker-codex", swap.Role.Provider);
            Assert.Equal("gpt-5.5", swap.Role.Model);
            Assert.Equal("read-only", swap.Role.SubstitutedParams!["sandbox"]);
            Assert.Empty(swap.Role.Fallbacks!);
            Assert.Equal("docker-codex", plan.Effective("se", config.Roles["se"]).Provider);
        }
        finally { await TearDown(f); }
    }

    [Fact]
    public async Task NothingBlocked_Or_ProbeFree_MeansNoSwap()
    {
        if (await SetUpAsync() is not { } f) return;
        try
        {
            var config = Config(Role("substitute", fallbacks: Codex));
            var gate = Gate(f, config);
            using var _ = ClaimFence.Enter(f.CardId, f.Token);
            Assert.True((await gate.PlanRunAsync(f.Card, config.States["Ready for Design"], "r", default)).IsEmpty);

            await f.Store.MarkOutAsync("claude", f.Account, null, null, null, default);
            await using var open = f.Ds.CreateCommand("UPDATE harness_quota SET next_probe_utc = now() WHERE account_key = $1");
            open.Parameters.AddWithValue(f.Account);
            await open.ExecuteNonQueryAsync();
            Assert.True((await gate.PlanRunAsync(f.Card, config.States["Ready for Design"], "r", default)).IsEmpty); // the primary is the probe
        }
        finally { await TearDown(f); }
    }

    [Fact]
    public async Task OwnerDecision_SwapsOnce_ConsumedUnderTheClaim_AndAStaleClaimConsumesNothing()
    {
        if (await SetUpAsync() is not { } f) return;
        try
        {
            var config = Config(Role("ask", fallbacks: Codex));
            var state = config.States["Ready for Design"];
            var gate = Gate(f, config);
            await f.Store.MarkOutAsync("claude", f.Account, null, null, null, default);
            await gate.RefreshAsync(default);
            var episode = gate.Snapshot.ByFamily["claude"].OutSinceUtc!.Value;

            // Before any decision: held, and the owner is asked.
            var hold = gate.Evaluate(f.Card, state).Hold!;
            Assert.True(hold.NeedsOwner);
            Assert.True(hold.CanSubstitute);
            Assert.True((await gate.PlanRunAsync(f.Card, state, "r0", default)).IsEmpty);

            await using (var conn = await f.Ds.OpenConnectionAsync())
            await using (var tx = await conn.BeginTransactionAsync())
            {
                await f.Decisions.AddAsync(f.Project, f.CardId, state.Name, f.Entered, "claude", episode, "substitute", "me", conn, tx, default);
                await tx.CommitAsync();
            }
            await gate.RefreshAsync(default);
            Assert.Null(gate.Evaluate(f.Card, state).Hold); // chosen: not held

            // A worker that no longer holds the claim consumes nothing and gets no swap.
            using (ClaimFence.Enter(f.CardId, "stale-token"))
                Assert.True((await gate.PlanRunAsync(f.Card, state, "r1", default)).IsEmpty);
            Assert.Single(await f.Decisions.LoadLatestAsync(f.Project, null, default)); // still unconsumed

            // The holder gets the swap once.
            using (ClaimFence.Enter(f.CardId, f.Token))
            {
                var plan = await gate.PlanRunAsync(f.Card, state, "r2", default);
                Assert.Equal("owner", Assert.Single(plan.Swaps.Values).Reason);
                Assert.Equal("docker-codex", plan.Effective("se", config.Roles["se"]).Provider);
                Assert.True((await gate.PlanRunAsync(f.Card, state, "r3", default)).IsEmpty); // one decision, one run
            }
            await gate.RefreshAsync(default);
            Assert.True(gate.Evaluate(f.Card, state).Hold!.NeedsOwner); // asks again, on the next pickup
        }
        finally { await TearDown(f); }
    }

    [Fact]
    public async Task LaterWait_CancelsAnEarlierSubstitute()
    {
        if (await SetUpAsync() is not { } f) return;
        try
        {
            var config = Config(Role("ask", fallbacks: Codex));
            var state = config.States["Ready for Design"];
            var gate = Gate(f, config);
            await f.Store.MarkOutAsync("claude", f.Account, null, null, null, default);
            await gate.RefreshAsync(default);
            var episode = gate.Snapshot.ByFamily["claude"].OutSinceUtc!.Value;
            foreach (var choice in new[] { "substitute", "wait" })
            {
                await using var conn = await f.Ds.OpenConnectionAsync();
                await using var tx = await conn.BeginTransactionAsync();
                await f.Decisions.AddAsync(f.Project, f.CardId, state.Name, f.Entered, "claude", episode, choice, "me", conn, tx, default);
                await tx.CommitAsync();
            }
            await gate.RefreshAsync(default);
            var hold = gate.Evaluate(f.Card, state).Hold!;
            Assert.Equal("wait", hold.Decided);
            Assert.False(hold.NeedsOwner);
            using var _ = ClaimFence.Enter(f.CardId, f.Token);
            Assert.True((await gate.PlanRunAsync(f.Card, state, "r", default)).IsEmpty);
        }
        finally { await TearDown(f); }
    }

    [Fact]
    public async Task DecisionFromAnotherColumnVisit_IsIgnored()
    {
        if (await SetUpAsync() is not { } f) return;
        try
        {
            var config = Config(Role("ask", fallbacks: Codex));
            var state = config.States["Ready for Design"];
            var gate = Gate(f, config);
            await f.Store.MarkOutAsync("claude", f.Account, null, null, null, default);
            await gate.RefreshAsync(default);
            var episode = gate.Snapshot.ByFamily["claude"].OutSinceUtc!.Value;
            await using (var conn = await f.Ds.OpenConnectionAsync())
            await using (var tx = await conn.BeginTransactionAsync())
            {
                await f.Decisions.AddAsync(f.Project, f.CardId, state.Name, f.Entered.AddMinutes(-5), "claude", episode, "substitute", "me", conn, tx, default);
                await tx.CommitAsync();
            }
            await gate.RefreshAsync(default);
            Assert.True(gate.Evaluate(f.Card, state).Hold!.NeedsOwner);
        }
        finally { await TearDown(f); }
    }
}
