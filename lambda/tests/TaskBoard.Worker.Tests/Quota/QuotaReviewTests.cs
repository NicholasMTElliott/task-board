using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Board.Claims;
using TaskBoard.Board.Clients.Db;
using TaskBoard.Board.Quota;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests.Quota;

/// <summary>Code-review fixes of P4-3: each test pins one bug the review found.</summary>
public class QuotaReviewTests
{
    private static readonly DateTime Now = new(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);

    // ── M2: a failed Try-now probe puts the earlier schedule back ───────────

    [Fact]
    public void FailedTryNowProbe_RestoresTheEarlierSchedule_AndTheCount()
    {
        var before = Now.AddHours(3);
        var row = new QuotaRow("out", Now.AddHours(-1), null, Now, 2, Now.AddHours(-1), null, TryNowPrevProbeUtc: before);
        var m = QuotaMarkRule.Compute(row, Now, null, null);
        Assert.Equal(before, m.NextProbeUtc);
        Assert.Equal(2, m.ProbeCount); // an extra try costs nothing
        Assert.True(m.NextProbeUtc > Now);
    }

    [Fact]
    public void FailedTryNowProbe_WithALaterReset_FollowsTheReset()
    {
        var row = new QuotaRow("out", Now.AddHours(-1), null, Now, 0, Now.AddHours(-1), null, TryNowPrevProbeUtc: Now.AddMinutes(30));
        var m = QuotaMarkRule.Compute(row, Now, Now.AddHours(4), "five_hour");
        Assert.Equal(Now.AddHours(4).AddSeconds(60), m.NextProbeUtc);
        Assert.Equal(0, m.ProbeCount);
    }

    [Fact]
    public void StaleTryNowSchedule_FallsBackToAnOrdinaryFailedProbe()
    {
        var row = new QuotaRow("out", Now.AddHours(-1), null, Now, 0, Now.AddHours(-1), null, TryNowPrevProbeUtc: Now.AddMinutes(-5));
        Assert.Equal(1, QuotaMarkRule.Compute(row, Now, null, null).ProbeCount);
    }

    // ── M3: a chain with a quota-free candidate is never held ───────────────

    [Fact]
    public void Chain_WithAQuotaFreeCandidate_IsNeverHeld()
    {
        var blocked = new QuotaSnapshot(new Dictionary<string, QuotaFamilyState>
        {
            ["claude"] = new("claude", "a", QuotaStatus.Out, Now, null, null, Now.AddHours(1), 3600),
        });
        QuotaVerdict Eval(bool free) => QuotaGate.Evaluate(new QuotaStateSpec("S", [
            new QuotaRoleSpec("step", ["claude"], "wait", [], Chain: true, QuotaFree: free)]), blocked, null, Now);
        Assert.NotNull(Eval(false).Hold); // only claude candidates: held
        Assert.Null(Eval(true).Hold);     // a Qwen candidate can run
    }

    [Fact]
    public void MergeResolver_NeverHoldsACard_AndEvaluatorHoldsButIsNeverSwapped()
    {
        var blocked = new QuotaSnapshot(new Dictionary<string, QuotaFamilyState>
        {
            ["claude"] = new("claude", "a", QuotaStatus.Out, Now, null, null, Now.AddHours(1), 3600),
        });
        var merge = new QuotaRoleSpec("merger", ["claude"], "wait", [], Use: "merge");
        Assert.Null(QuotaGate.Evaluate(new QuotaStateSpec("Approved", [merge]), blocked, null, Now).Hold);
        var evaluator = new QuotaRoleSpec("judge", ["claude"], "substitute", ["codex"], Use: "evaluator");
        Assert.False(QuotaGate.SubstitutesByPolicy(evaluator, blocked)); // a plan never swaps it; it falls back by itself
        Assert.Null(QuotaGate.Evaluate(new QuotaStateSpec("S", [evaluator]), blocked, null, Now).Hold); // and it does not hold the card
    }

    // ── M4: the validator ───────────────────────────────────────────────────

    private static WorkflowConfig Config(Dictionary<string, WorkflowRole> roles, MergeResolutionConfig? merge = null, List<WorkflowStep>? steps = null) =>
        new WorkflowConfig(
            States: new Dictionary<string, WorkflowState>
            {
                ["Ready"] = new("Ready", null, "agent_run", null,
                    new Dictionary<string, TransitionTarget> { ["COMPLETE"] = TransitionTarget.ForColumn("Done") },
                    Steps: steps ?? [new WorkflowStep("go", "se", TaskPrompt: "x")]),
                ["Done"] = new("Done", null, "terminal", null, new Dictionary<string, TransitionTarget>()),
            },
            Roles: roles, MergeResolution: merge).Normalised();

    private static WorkflowRole R(string? policy) =>
        new("m", "x", new List<string>(), Provider: "docker-claude-cli", OnQuotaOut: policy,
            Fallbacks: [new RoleFallback("docker-codex", Model: "gpt")]);

    private static List<string> Quota(WorkflowConfig c) =>
        WorkflowConfigValidator.Validate(c).Where(e => e.Contains("onQuotaOut")).ToList();

    [Fact]
    public void AskOnAnEvaluatorRole_AndAnyPolicyOnTheMergeResolver_AreRefused_SubstituteOnAnEvaluatorIsFine()
    {
        var step = new WorkflowStep("go", "se", TaskPrompt: "x",
            Candidates: [new CandidateOverride("docker-claude-cli"), new CandidateOverride("docker-codex")], Evaluator: new EvaluatorConfig("judge"));
        string[] Errors(string? judgePolicy) => Quota(Config(new() { ["se"] = R("wait"), ["judge"] = R(judgePolicy) }, steps: [step])).ToArray();
        Assert.Contains(Errors("ask"), e => e.Contains("evaluator role 'judge'"));
        Assert.DoesNotContain(Errors("substitute"), e => e.Contains("evaluator"));
        Assert.DoesNotContain(Errors("wait"), e => e.Contains("evaluator"));

        Assert.Contains(Quota(Config(new() { ["se"] = R("wait"), ["merger"] = R("substitute") }, new MergeResolutionConfig("merger"))),
            e => e.Contains("merge resolver role 'merger'"));
        Assert.Contains(Quota(Config(new() { ["se"] = R("wait"), ["merger"] = R("ask") }, new MergeResolutionConfig("merger"))),
            e => e.Contains("merge resolver"));
        Assert.DoesNotContain(Quota(Config(new() { ["se"] = R("wait"), ["merger"] = R("wait") }, new MergeResolutionConfig("merger"))),
            e => e.Contains("merge resolver"));
    }

    // ── M6: only a real answer clears an account ────────────────────────────

    private sealed class FakeStore : PgHarnessQuota
    {
        public FakeStore() : base(null!) { }
        public List<string> Calls { get; } = [];
        public override Task<bool> ClearAsync(string family, string account, DateTime? episodeUtc, CancellationToken ct) { Calls.Add("clear"); return Task.FromResult(true); }
        public override Task ReleaseProbeAsync(string family, string account, DateTime episodeUtc, CancellationToken ct) { Calls.Add("release"); return Task.CompletedTask; }
        public override Task ExtendProbeAsync(string family, string account, DateTime episodeUtc, TimeSpan lease, CancellationToken ct) { Calls.Add("extend " + lease.TotalMinutes); return Task.CompletedTask; }
    }

    private sealed class Fixed(AgentOutcome outcome) : IAgentExecutor
    {
        public Task<AgentResult> ExecuteAsync(AgentExecutionContext c, CancellationToken ct) => Task.FromResult(new AgentResult(outcome, "x"));
    }

    [Fact]
    public async Task ErrorResult_DoesNotClear_ItOnlyGivesBackAHeldSlot()
    {
        var store = new FakeStore();
        var ctx = new AgentExecutionContext("1", "t", "w", "p", "s", "m");
        var plain = new QuotaTrackingExecutor(new Fixed(AgentOutcome.ERROR), "claude", store, new QuotaAccounts(), NullLogger.Instance);
        await plain.ExecuteAsync(ctx, default);
        Assert.Empty(store.Calls); // a gateway 403/404 comes back in-band as ERROR: nothing to clear, nothing held

        var probe = new FakeStore();
        using (QuotaProbeScope.Enter(new Dictionary<string, DateTime> { ["claude"] = Now }))
            await new QuotaTrackingExecutor(new Fixed(AgentOutcome.ERROR), "claude", probe, new QuotaAccounts(), NullLogger.Instance, TimeSpan.FromMinutes(70))
                .ExecuteAsync(ctx, default);
        Assert.Equal(["extend 70", "release"], probe.Calls); // the lease follows the executor's own timeout

        var ok = new FakeStore();
        await new QuotaTrackingExecutor(new Fixed(AgentOutcome.NEEDS_INFO), "claude", ok, new QuotaAccounts(), NullLogger.Instance).ExecuteAsync(ctx, default);
        Assert.Equal(["clear"], ok.Calls); // NEEDS_INFO and COMPLETE are real answers
    }

    // ── DB: H1, M1, M2, M5 ─────────────────────────────────────────────────

    private static string Account() => "t-" + Guid.NewGuid().ToString("N")[..10];

    private static WorkflowConfig PolicyConfig(string policy) => new WorkflowConfig(
        States: new Dictionary<string, WorkflowState>
        {
            ["Ready for Design"] = new("Ready for Design", null, "agent_run", null,
                new Dictionary<string, TransitionTarget> { ["COMPLETE"] = TransitionTarget.ForColumn("Designed") },
                Steps: [new WorkflowStep("design", "se", TaskPrompt: "x")]),
            ["Designed"] = new("Designed", null, "manual_gate", null, new Dictionary<string, TransitionTarget>()),
        },
        Roles: new Dictionary<string, WorkflowRole>
        {
            ["se"] = new("claude-opus-4-6", "x", new List<string>(), Provider: "docker-claude-cli", OnQuotaOut: policy,
                Fallbacks: [new RoleFallback("docker-codex", Model: "gpt-5.5")]),
        }).Normalised();

    private sealed record Fx(NpgsqlDataSource Ds, string Project, long CardId, DateTime Entered, string Token, string Account,
        PgHarnessQuota Store, PgQuotaDecisions Decisions)
    {
        public BoardCard Card => new(CardId.ToString(), "c", "b", "Ready for Design", ColumnEnteredAt: Entered);
    }

    private static async Task<Fx?> SetUpAsync()
    {
        var ds = await TestDb.TryOpenAsync();
        if (ds is null) return null;
        var project = "t-qr-" + Guid.NewGuid().ToString("N")[..8];
        await TestDb.EnsureProjectAsync(ds, project);
        await using var ins = ds.CreateCommand(
            "INSERT INTO board_card (project_id, title, column_name) VALUES ($1, 'c', 'Ready for Design') RETURNING card_id, column_entered_utc");
        ins.Parameters.AddWithValue(project);
        await using var r = await ins.ExecuteReaderAsync();
        await r.ReadAsync();
        var id = r.GetInt64(0);
        var entered = DateTime.SpecifyKind(r.GetDateTime(1), DateTimeKind.Utc);
        await r.CloseAsync();
        var token = Guid.NewGuid().ToString("N");
        Assert.True((await new PgCardClaims(ds).TryClaimAsync(id, "Ready for Design", token, "w", TimeSpan.FromMinutes(2), default)).Won);
        return new Fx(ds, project, id, entered, token, Account(), new PgHarnessQuota(ds), new PgQuotaDecisions(ds));
    }

    private static async Task TearDown(Fx f)
    {
        await using var c = f.Ds.CreateCommand("DELETE FROM harness_quota WHERE account_key = $1");
        c.Parameters.AddWithValue(f.Account);
        await c.ExecuteNonQueryAsync();
        await TestDb.DeleteProjectAsync(f.Ds, f.Project);
        await f.Ds.DisposeAsync();
    }

    private static QuotaGateService Gate(Fx f, WorkflowConfig config) => new(config, f.Store, f.Decisions,
        new QuotaAccounts(new Dictionary<string, string> { ["claude"] = f.Account }), new ProjectKey(f.Project),
        NullLogger<QuotaGateService>.Instance);

    private static async Task SqlAsync(Fx f, string sql, params object[] args)
    {
        await using var cmd = f.Ds.CreateCommand(sql);
        foreach (var a in args) cmd.Parameters.AddWithValue(a);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task AddDecisionAsync(Fx f, string choice, DateTime episode, DateTime? entered = null)
    {
        await using var conn = await f.Ds.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await f.Decisions.AddAsync(f.Project, f.CardId, "Ready for Design", entered ?? f.Entered, "claude", episode, choice, "me", conn, tx, default);
        await tx.CommitAsync();
    }

    [Theory]
    [InlineData("substitute")]
    [InlineData("ask")]
    public async Task ARunHoldingItsOwnProbeSlot_RunsThePrimary_AndConsumesNoDecision(string policy)
    {
        // H1: the slot taken at selection made PlanRunAsync see "ProbeTaken", swap the role and consume the decision, so a
        // substitute role never probed and the account never came back.
        if (await SetUpAsync() is not { } f) return;
        try
        {
            var config = PolicyConfig(policy);
            var state = config.States["Ready for Design"];
            var gate = Gate(f, config);
            await f.Store.MarkOutAsync("claude", f.Account, null, null, null, default);
            await SqlAsync(f, "UPDATE harness_quota SET next_probe_utc = now() - interval '1 second' WHERE account_key = $1", f.Account);
            await gate.RefreshAsync(default);
            var episode = gate.Snapshot.ByFamily["claude"].OutSinceUtc!.Value;
            if (policy == "ask") await AddDecisionAsync(f, "substitute", episode);
            await gate.RefreshAsync(default);

            var probes = await gate.TryTakeProbesAsync(f.Card, state, gate.Evaluate(f.Card, state), default);
            Assert.True(probes.Won);
            Assert.Single(probes.Episodes);

            using var scope = QuotaProbeScope.Enter(probes.Episodes);
            using var fence = ClaimFence.Enter(f.CardId, f.Token);
            var plan = await gate.PlanRunAsync(f.Card, state, "run", default);
            Assert.True(plan.IsEmpty, "the probe runs on the primary");
            Assert.False(plan.IsHeld, "a run that holds its own probe slot sees ProbeFree, so it is never held");
            if (policy == "ask") Assert.Single(await f.Decisions.LoadLatestAsync(f.Project, null, default)); // not consumed

            // Another run, not holding the slot, does see it taken and (policy substitute) goes to the fallback.
            if (policy == "substitute")
            {
                using var other = QuotaProbeScope.Enter(new Dictionary<string, DateTime>());
                Assert.False((await gate.PlanRunAsync(f.Card, state, "run2", default)).IsEmpty);
            }
        }
        finally { await TearDown(f); }
    }

    [Fact]
    public async Task AStaleProbeSlot_FromAnEarlierEpisode_IsNotThisRunsProbe_SoTheRunIsHeld()
    {
        // Quota cleared and went out again (episode E2), and ANOTHER run holds E2's probe slot. A run that still carries E1's slot
        // must not read the account as ProbeFree and run the primary.
        if (await SetUpAsync() is not { } f) return;
        try
        {
            var config = PolicyConfig("wait");
            var state = config.States["Ready for Design"];
            var gate = Gate(f, config);
            await f.Store.MarkOutAsync("claude", f.Account, null, null, null, default);
            await SqlAsync(f, "UPDATE harness_quota SET next_probe_utc = now() - interval '1 second' WHERE account_key = $1", f.Account);
            await gate.RefreshAsync(default);
            var e1 = gate.Snapshot.ByFamily["claude"].OutSinceUtc!.Value;

            await f.Store.ClearAsync("claude", f.Account, null, default);
            await Task.Delay(20); // a new episode has a later start
            await f.Store.MarkOutAsync("claude", f.Account, null, null, null, default);
            await SqlAsync(f, "UPDATE harness_quota SET next_probe_utc = now() - interval '1 second', probe_until_utc = now() + interval '5 minutes' WHERE account_key = $1", f.Account);
            await gate.RefreshAsync(default);
            var e2 = gate.Snapshot.ByFamily["claude"].OutSinceUtc!.Value;
            Assert.NotEqual(e1, e2);
            Assert.Equal(QuotaStatus.ProbeTaken, gate.Snapshot.Status("claude"));

            using var fence = ClaimFence.Enter(f.CardId, f.Token);
            using (QuotaProbeScope.Enter(new Dictionary<string, DateTime> { ["claude"] = e1 }))
                Assert.True((await gate.PlanRunAsync(f.Card, state, "stale", default)).IsHeld);

            // The slot of the CURRENT episode is the run's own probe: it runs the primary.
            using (QuotaProbeScope.Enter(new Dictionary<string, DateTime> { ["claude"] = e2 }))
                Assert.False((await gate.PlanRunAsync(f.Card, state, "own", default)).IsHeld);
        }
        finally { await TearDown(f); }
    }

    [Fact]
    public async Task TryNow_ThenAFailedProbe_PutsTheEarlierScheduleBack()
    {
        if (await SetUpAsync() is not { } f) return;
        try
        {
            await f.Store.MarkOutAsync("claude", f.Account, DateTime.UtcNow.AddHours(3), "five_hour", null, default);
            var before = (await f.Store.LoadAsync(["claude"], new QuotaAccounts(new Dictionary<string, string> { ["claude"] = f.Account }), default)).ByFamily["claude"];
            Assert.True(await f.Store.TryNowAsync("claude", f.Account, default));

            var episode = await f.Store.TryTakeProbeAsync("claude", f.Account, TimeSpan.FromMinutes(5), default);
            Assert.NotNull(episode);
            await f.Store.MarkOutAsync("claude", f.Account, null, null, "probe failed", default); // the Try-now probe fails

            var after = (await f.Store.LoadAsync(["claude"], new QuotaAccounts(new Dictionary<string, string> { ["claude"] = f.Account }), default)).ByFamily["claude"];
            Assert.Equal(QuotaStatus.Out, after.Status);
            Assert.InRange((after.NextProbeUtc!.Value - before.NextProbeUtc!.Value).TotalSeconds, -1, 1); // the reset-based schedule is back
            Assert.InRange((after.ResetsAtUtc!.Value - before.ResetsAtUtc!.Value).TotalSeconds, -1, 1);
            await using var cmd = f.Ds.CreateCommand("SELECT probe_count, try_now_prev_probe_utc IS NULL FROM harness_quota WHERE account_key = $1");
            cmd.Parameters.AddWithValue(f.Account);
            await using var r = await cmd.ExecuteReaderAsync();
            await r.ReadAsync();
            Assert.Equal(0, r.GetInt32(0));
            Assert.True(r.GetBoolean(1)); // used up
        }
        finally { await TearDown(f); }
    }

    [Fact]
    public async Task ExtendProbe_OnlyExtendsASlotThisRunStillHolds()
    {
        if (await SetUpAsync() is not { } f) return;
        try
        {
            await f.Store.MarkOutAsync("claude", f.Account, null, null, null, default);
            await SqlAsync(f, "UPDATE harness_quota SET next_probe_utc = now() - interval '1 second' WHERE account_key = $1", f.Account);
            var episode = (await f.Store.TryTakeProbeAsync("claude", f.Account, TimeSpan.FromMinutes(5), default))!.Value;
            await SqlAsync(f, "UPDATE harness_quota SET probe_until_utc = now() - interval '1 second' WHERE account_key = $1", f.Account); // the lease ran out
            await f.Store.ExtendProbeAsync("claude", f.Account, episode, TimeSpan.FromMinutes(5), default);
            var state = (await f.Store.LoadAsync(["claude"], new QuotaAccounts(new Dictionary<string, string> { ["claude"] = f.Account }), default)).ByFamily["claude"];
            Assert.Equal(QuotaStatus.ProbeFree, state.Status); // not revived: another run may take it
        }
        finally { await TearDown(f); }
    }

    [Fact]
    public async Task Consume_NeedsTheSameColumnVisit_AndSupersedesOlderRows()
    {
        if (await SetUpAsync() is not { } f) return;
        try
        {
            var config = PolicyConfig("ask");
            var state = config.States["Ready for Design"];
            await f.Store.MarkOutAsync("claude", f.Account, null, null, null, default);
            var gate = Gate(f, config);
            await gate.RefreshAsync(default);
            var episode = gate.Snapshot.ByFamily["claude"].OutSinceUtc!.Value;

            // Two substitute rows (the same visit): the later supersedes the earlier at insert, consuming it leaves none.
            await AddDecisionAsync(f, "substitute", episode);
            await AddDecisionAsync(f, "substitute", episode);
            Assert.Equal(1, await CountAsync(f, "consumed_at_utc IS NULL"));
            var latest = (await f.Decisions.LoadLatestAsync(f.Project, null, default))[f.CardId.ToString()];
            Assert.True(await f.Decisions.ConsumeAsync(latest.DecisionId, f.CardId, f.Token, "r1", default));
            Assert.Equal(0, await CountAsync(f, "consumed_at_utc IS NULL"));
            Assert.False(await f.Decisions.ConsumeAsync(latest.DecisionId, f.CardId, f.Token, "r2", default)); // once

            // A card moved away and back is a new visit: a decision made for the old one is refused.
            await AddDecisionAsync(f, "substitute", episode);
            var stale = (await f.Decisions.LoadLatestAsync(f.Project, null, default))[f.CardId.ToString()];
            await SqlAsync(f, "UPDATE board_card SET column_name = 'Designed' WHERE card_id = $1", f.CardId);
            await SqlAsync(f, "UPDATE board_card SET column_name = 'Ready for Design', claim_token = $2, claim_expires_utc = now() + interval '2 minutes', claimed_column = 'Ready for Design' WHERE card_id = $1", f.CardId, f.Token);
            Assert.False(await f.Decisions.ConsumeAsync(stale.DecisionId, f.CardId, f.Token, "r3", default));

            // The claim must be on the column it was taken in: an owner move clears claimed_column.
            await SqlAsync(f, "UPDATE board_card SET claimed_column = NULL WHERE card_id = $1", f.CardId);
            var entered = DateTime.SpecifyKind((DateTime)(await ScalarAsync(f, "SELECT column_entered_utc FROM board_card WHERE card_id = $1", f.CardId))!, DateTimeKind.Utc);
            await AddDecisionAsync(f, "substitute", episode, entered);
            var fresh = (await f.Decisions.LoadLatestAsync(f.Project, null, default))[f.CardId.ToString()];
            Assert.False(await f.Decisions.ConsumeAsync(fresh.DecisionId, f.CardId, f.Token, "r4", default));
            await SqlAsync(f, "UPDATE board_card SET claimed_column = column_name WHERE card_id = $1", f.CardId);
            Assert.True(await f.Decisions.ConsumeAsync(fresh.DecisionId, f.CardId, f.Token, "r5", default));
        }
        finally { await TearDown(f); }
    }

    private static async Task<object?> ScalarAsync(Fx f, string sql, params object[] args)
    {
        await using var cmd = f.Ds.CreateCommand(sql);
        foreach (var a in args) cmd.Parameters.AddWithValue(a);
        return await cmd.ExecuteScalarAsync();
    }

    private static async Task<long> CountAsync(Fx f, string where) =>
        (long)(await ScalarAsync(f, $"SELECT count(*) FROM card_quota_decision WHERE card_id = $1 AND {where}", f.CardId))!;

    // ── M1: a failed probe whose mark does not land is not retried at once ──

    private sealed class FailingMarkStore(NpgsqlDataSource ds) : PgHarnessQuota(ds)
    {
        public override Task MarkOutAsync(string family, string account, DateTime? resetsAtUtc, string? limitType, string? message, CancellationToken ct) =>
            throw new InvalidOperationException("the database dropped the write");
    }

    private sealed class Dispatcher(NpgsqlDataSource ds) : ICardClaimGuard
    {
        public List<string> Dispatched { get; } = [];
        public Func<BoardCard, Task>? Run { get; set; }
        public async Task<AgentRunResult> RunAsync(BoardCard card, WorkflowState? state, Func<CancellationToken, Task<AgentRunResult>> run, CancellationToken ct)
        {
            lock (Dispatched) Dispatched.Add(card.Id);
            if (Run is not null) await Run(card);
            return new AgentRunResult(AgentOutcome.COMPLETE, "ok");
        }
    }

    [Fact]
    public async Task FailedProbe_WhoseMarkDoesNotLand_IsNotPickedAgainAtOnce()
    {
        if (await SetUpAsync() is not { } f) return;
        try
        {
            var config = PolicyConfig("wait");
            await new PgCardClaims(f.Ds).ReleaseAsync(f.CardId, f.Token, default); // the poller picks an unclaimed card
            var goodStore = f.Store;
            await goodStore.MarkOutAsync("claude", f.Account, null, null, null, default);
            await SqlAsync(f, "UPDATE harness_quota SET next_probe_utc = now() - interval '1 second' WHERE account_key = $1", f.Account);
            var accounts = new QuotaAccounts(new Dictionary<string, string> { ["claude"] = f.Account });
            var failing = new FailingMarkStore(f.Ds);
            var inner = new RateLimiting();
            var executors = new AgentExecutorResolver(new Dictionary<string, IAgentExecutor>(StringComparer.OrdinalIgnoreCase)
            {
                ["docker-claude-cli"] = new QuotaTrackingExecutor(inner, "claude", failing, accounts, NullLogger.Instance),
                ["docker-codex"] = new Fixed(AgentOutcome.COMPLETE),
            });
            var gate = new QuotaGateService(config, failing, f.Decisions, accounts, new ProjectKey(f.Project), NullLogger<QuotaGateService>.Instance);
            var dispatcher = new Dispatcher(f.Ds)
            {
                // The run is the probe: it calls the executor, which hits the limit, and its mark does not land.
                Run = async card => await executors.Resolve("docker-claude-cli").ExecuteAsync(
                    new AgentExecutionContext(card.Id, "t", "w", "p", "s", "m"), default),
            };
            var board = new DbTaskBoardClient(f.Ds, Options.Create(new DbBoardOptions { Project = f.Project }), NullLogger<DbTaskBoardClient>.Instance);
            var poller = new PollingRunner(board, null!, null!, null!, config, executors, NullLogger<PollingRunner>.Instance,
                claimGuard: new ThrowThrough(dispatcher), boardChanges: null, quotaGate: gate);
            using var cts = new CancellationTokenSource(2500);
            await poller.RunAsync(f.Project, "C:/fake", TimeSpan.FromMilliseconds(30), cts.Token);

            Assert.Equal(1, dispatcher.Dispatched.Count); // one probe; not a second inside the defer window
        }
        finally { await TearDown(f); }
    }

    private sealed class RateLimiting : IAgentExecutor
    {
        public Task<AgentResult> ExecuteAsync(AgentExecutionContext c, CancellationToken ct) =>
            throw new RateLimitException("usage limit", signal: new RateLimitSignal("claude", DateTimeOffset.UtcNow.AddHours(2), "five_hour"));
    }

    /// <summary>Runs the dispatcher's stand-in for the run; lets its RateLimitException reach the poller as a real run's would.</summary>
    private sealed class ThrowThrough(Dispatcher inner) : ICardClaimGuard
    {
        public Task<AgentRunResult> RunAsync(BoardCard card, WorkflowState? state, Func<CancellationToken, Task<AgentRunResult>> run, CancellationToken ct) =>
            inner.RunAsync(card, state, run, ct);
    }
}
