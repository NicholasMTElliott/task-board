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

/// <summary>
/// P4-3 slice 5: the whole path on the scratch database, with stub executors. A Claude run hits its usage limit; the card waits and
/// the owner is asked; another provider's card keeps running; the owner chooses the alternative and the next pickup runs on it
/// once; later the probe comes back, succeeds and the account clears. The poller, the executor wrapper, the gate, the store and
/// the decision table are the real ones; the "run" is a stand-in for AgentRunner that resolves its role the same way (plan, then executor).
/// </summary>
public class QuotaEndToEndTests
{
    private const string Design = "Ready for Design";
    private const string Review = "Ready for Review";

    private static WorkflowConfig Config() => new WorkflowConfig(
        States: new Dictionary<string, WorkflowState>
        {
            [Design] = new(Design, null, "agent_run", null,
                new Dictionary<string, TransitionTarget> { ["COMPLETE"] = TransitionTarget.ForColumn("Designed") },
                PipelineOrder: 2, Steps: [new WorkflowStep("design", "se", TaskPrompt: "x")]),
            [Review] = new(Review, null, "agent_run", null,
                new Dictionary<string, TransitionTarget> { ["COMPLETE"] = TransitionTarget.ForColumn("Designed") },
                PipelineOrder: 1, Steps: [new WorkflowStep("review", "cx", TaskPrompt: "x")]),
            ["Designed"] = new("Designed", null, "manual_gate", null, new Dictionary<string, TransitionTarget>()),
        },
        Roles: new Dictionary<string, WorkflowRole>
        {
            ["se"] = new("claude-opus-4-6", "x", new List<string>(), Provider: "docker-claude-cli", OnQuotaOut: "ask",
                Fallbacks: [new RoleFallback("docker-codex", Model: "gpt-5.5")]),
            ["cx"] = new("gpt-5.5", "x", new List<string>(), Provider: "docker-codex"),
        }).Normalised();

    private sealed class Inner(Func<AgentExecutionContext, AgentResult> run) : IAgentExecutor
    {
        public List<string?> Models { get; } = [];
        public Task<AgentResult> ExecuteAsync(AgentExecutionContext context, CancellationToken ct)
        {
            lock (Models) Models.Add(context.Model);
            return Task.FromResult(run(context));
        }
    }

    /// <summary>Claims the card for real, runs the role the way AgentRunner resolves it (plan, then executor), moves the card on.</summary>
    private sealed class EmulatedRun(NpgsqlDataSource ds, WorkflowConfig config, IQuotaGate gate, IAgentExecutorResolver executors) : ICardClaimGuard
    {
        public List<string> Dispatched { get; } = [];
        public List<string> Providers { get; } = [];

        public async Task<AgentRunResult> RunAsync(BoardCard card, WorkflowState? state, Func<CancellationToken, Task<AgentRunResult>> run, CancellationToken ct)
        {
            lock (Dispatched) Dispatched.Add(card.Id);
            var id = long.Parse(card.Id);
            var token = Guid.NewGuid().ToString("N");
            var claims = new PgCardClaims(ds);
            if (!(await claims.TryClaimAsync(id, card.ColumnId, token, "e2e", TimeSpan.FromMinutes(2), ct)).Won)
                return new AgentRunResult(AgentOutcome.COMPLETE, "claimed elsewhere");
            try
            {
                using var fence = ClaimFence.Enter(id, token);
                var plan = await gate.PlanRunAsync(card, state!, "run-" + card.Id, ct);
                var roleKey = state!.Steps![0].Role;
                var role = plan.Effective(roleKey, config.Roles[roleKey]);
                lock (Providers) Providers.Add($"{card.Id}:{role.Provider}");
                await executors.Resolve(role.Provider).ExecuteAsync(
                    new AgentExecutionContext(card.Id, "t", "w", "p", "s", role.Model), ct); // may throw RateLimitException
                await using var move = ds.CreateCommand("UPDATE board_card SET column_name = 'Designed', claim_token = NULL, claim_expires_utc = NULL, claimed_column = NULL WHERE card_id = $1");
                move.Parameters.AddWithValue(id);
                await move.ExecuteNonQueryAsync(ct);
                return new AgentRunResult(AgentOutcome.COMPLETE, "ok");
            }
            finally
            {
                await claims.ReleaseAsync(id, token, CancellationToken.None);
            }
        }
    }

    private static async Task<long> CardAsync(NpgsqlDataSource ds, string project, string column, string title)
    {
        await using var cmd = ds.CreateCommand("INSERT INTO board_card (project_id, title, column_name) VALUES ($1, $2, $3) RETURNING card_id");
        cmd.Parameters.AddWithValue(project);
        cmd.Parameters.AddWithValue(title);
        cmd.Parameters.AddWithValue(column);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task PollAsync(PollingRunner runner, string project, int ms)
    {
        using var cts = new CancellationTokenSource(ms);
        await runner.RunAsync(project, "C:/fake", TimeSpan.FromMilliseconds(40), cts.Token);
    }

    private static async Task<string> ColumnAsync(NpgsqlDataSource ds, long card)
    {
        await using var cmd = ds.CreateCommand("SELECT column_name FROM board_card WHERE card_id = $1");
        cmd.Parameters.AddWithValue(card);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task QuotaOut_ThenAsk_ThenUseTheAlternative_ThenTheProbeComesBack()
    {
        await using var ds = await TestDb.TryOpenAsync();
        if (ds is null) return;
        var project = "t-qe-" + Guid.NewGuid().ToString("N")[..8];
        var account = "t-" + Guid.NewGuid().ToString("N")[..10];
        await TestDb.EnsureProjectAsync(ds, project);
        try
        {
            var config = Config();
            var store = new PgHarnessQuota(ds);
            var decisions = new PgQuotaDecisions(ds);
            var accounts = new QuotaAccounts(new Dictionary<string, string> { ["claude"] = account, ["codex"] = account + "-codex" });
            var claudeCalls = 0;
            var claudeInner = new Inner(_ => ++claudeCalls == 1
                ? throw new RateLimitException("usage limit", signal: new RateLimitSignal("claude", DateTimeOffset.UtcNow.AddSeconds(90), "five_hour"))
                : new AgentResult(AgentOutcome.COMPLETE, "claude"));
            var codexInner = new Inner(_ => new AgentResult(AgentOutcome.COMPLETE, "codex"));
            var executors = new AgentExecutorResolver(new Dictionary<string, IAgentExecutor>(StringComparer.OrdinalIgnoreCase)
            {
                ["docker-claude-cli"] = new QuotaTrackingExecutor(claudeInner, "claude", store, accounts, NullLogger.Instance),
                ["docker-codex"] = new QuotaTrackingExecutor(codexInner, "codex", store, accounts, NullLogger.Instance),
            });
            var gate = new QuotaGateService(config, store, decisions, accounts, new ProjectKey(project), NullLogger<QuotaGateService>.Instance);
            var run = new EmulatedRun(ds, config, gate, executors);
            var board = new DbTaskBoardClient(ds, Options.Create(new DbBoardOptions { Project = project }), NullLogger<DbTaskBoardClient>.Instance);
            PollingRunner Poller() => new(board, null!, null!, null!, config, executors, NullLogger<PollingRunner>.Instance,
                claimGuard: run, boardChanges: null, quotaGate: gate);

            var a = await CardAsync(ds, project, Design, "Design the greeter");
            var b = await CardAsync(ds, project, Review, "Review the greeter");

            // 1. A's run hits the Claude limit. The card waits; B (Codex) runs in the same pass: the worker did not go to sleep.
            await PollAsync(Poller(), project, 2500);
            Assert.Equal("Designed", await ColumnAsync(ds, b));
            Assert.Equal(Design, await ColumnAsync(ds, a));
            Assert.Equal(1, run.Dispatched.Count(d => d == a.ToString())); // not picked again while held
            await gate.RefreshAsync(default);
            Assert.Equal(QuotaStatus.Out, gate.Snapshot.ByFamily["claude"].Status);
            Assert.NotNull(gate.Snapshot.ByFamily["claude"].ResetsAtUtc);
            var card = (await board.GetBoardCardsAsync(project, default)).Single(c => c.Id == a.ToString());
            var hold = gate.Evaluate(card, config.States[Design]).Hold!;
            Assert.True(hold.NeedsOwner); // ask, and Codex can take every role of the stage
            Assert.True(hold.CanSubstitute);

            // 2. The owner chooses the alternative (what the API writes). The next pickup runs A once on Codex, with Codex's model.
            await using (var conn = await ds.OpenConnectionAsync())
            await using (var tx = await conn.BeginTransactionAsync())
            {
                await decisions.AddAsync(project, a, Design, card.ColumnEnteredAt!.Value.UtcDateTime, "claude", hold.OutSinceUtc!.Value, "substitute", "owner", conn, tx, default);
                await tx.CommitAsync();
            }
            await PollAsync(Poller(), project, 2500);
            Assert.Equal("Designed", await ColumnAsync(ds, a));
            Assert.Contains($"{a}:docker-codex", run.Providers);
            Assert.Equal(1, claudeCalls); // Claude was not asked again
            Assert.Contains("gpt-5.5", codexInner.Models);
            Assert.Empty(await decisions.LoadLatestAsync(project, null, default)); // one decision, one run

            // 3. Later the probe is due. Another Design card is the probe: it runs on Claude, succeeds, and the account clears.
            var c = await CardAsync(ds, project, Design, "Design the importer");
            await using (var due = ds.CreateCommand("UPDATE harness_quota SET next_probe_utc = now() - interval '1 second' WHERE account_key = $1"))
            {
                due.Parameters.AddWithValue(account);
                await due.ExecuteNonQueryAsync();
            }
            await PollAsync(Poller(), project, 2500);
            Assert.Equal("Designed", await ColumnAsync(ds, c));
            Assert.Contains($"{c}:docker-claude-cli", run.Providers); // the primary was the probe, not the alternative
            Assert.Equal(2, claudeCalls);
            await gate.RefreshAsync(default);
            Assert.True(gate.Snapshot.IsEmpty); // cleared by the successful probe
        }
        finally
        {
            await using (var q = ds.CreateCommand("DELETE FROM harness_quota WHERE account_key LIKE $1"))
            {
                q.Parameters.AddWithValue(account + "%");
                await q.ExecuteNonQueryAsync();
            }
            await TestDb.DeleteProjectAsync(ds, project);
        }
    }
}
