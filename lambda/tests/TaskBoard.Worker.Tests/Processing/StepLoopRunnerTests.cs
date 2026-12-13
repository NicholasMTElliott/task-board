using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Npgsql;
using TaskBoard.Board.Artifacts;
using TaskBoard.Board.Events;
using TaskBoard.Board.Resources;
using TaskBoard.Board.Steps;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Configuration;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;
using TaskBoard.Worker.Tests.Helpers;
using TaskBoard.Worker.Processing.Steps;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// End-to-end step loop against real Postgres (V26–V28) and a real temp git repo, with the stub
/// agent and a fake docker that evaluates "test -f X" inside the clean check checkout.
/// Skipped (returns early) when the DB is unreachable.
/// </summary>
public class StepLoopRunnerTests : IAsyncLifetime
{
    private readonly List<string> _projects = [];
    private readonly List<string> _dirs = [];
    private NpgsqlDataSource? _ds;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_ds is not null)
        {
            foreach (var p in _projects)
            {
                await using var cmd = _ds.CreateCommand("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1");
                cmd.Parameters.AddWithValue(p);
                await cmd.ExecuteNonQueryAsync();
            }
            await _ds.DisposeAsync();
        }
        foreach (var d in _dirs) TryDelete(d);
    }

    private static string ConnectionString => Helpers.TestDatabase.ConnectionString;

    private sealed record Ctx(StepLoopRunner Runner, DbTaskBoardClient Board, PgStepStore Steps, StubAgentExecutor Agent,
        string Repo, List<string> CheckCommands, AgentRunner Agents, TaskBoard.Board.Questions.PgQuestionStore Questions, string Project, PgCardEvents Events)
    {
        /// <summary>Runs when the (fake) check starts, i.e. mid-attempt.</summary>
        public Func<Task>? OnCheck { get => Hook!.OnCheck; set => Hook!.OnCheck = value; }
        public CheckHook? Hook { get; init; }
        public TaskBoard.Board.Sections.PgCardSections? Sections { get; init; }
    }

    private sealed class CheckHook { public Func<Task>? OnCheck; }

    private async Task<Ctx?> TryCreateAsync(Func<IAgentExecutor, IAgentExecutor>? wrapAgent = null, bool withSections = false,
        IQuotaGate? quotaGate = null, IRunStore? runStore = null)
    {
        try
        {
            _ds ??= NpgsqlDataSource.Create(ConnectionString);
            await using (var cmd = _ds.CreateCommand("SELECT 1 FROM task_step LIMIT 1"))
                await cmd.ExecuteScalarAsync();
        }
        catch (Exception e)
        {
            global::TaskBoard.Worker.Tests.Helpers.TestDb.FailIfRequired(e);
            return null;
        }

        var project = "test-" + Guid.NewGuid().ToString("N")[..10];
        _projects.Add(project);
        var board = new DbTaskBoardClient(_ds, Options.Create(new DbBoardOptions { Project = project }), NullLogger<DbTaskBoardClient>.Instance);
        var steps = new PgStepStore(_ds);

        var root = Path.Combine(Path.GetTempPath(), "aiboard-steploop-" + Guid.NewGuid().ToString("N")[..8]);
        _dirs.Add(root);
        var repo = Path.Combine(root, "repo");
        Directory.CreateDirectory(repo);
        await Git(repo, "init", "-q", "-b", "main");
        await Git(repo, "config", "user.email", "test@example.com");
        await Git(repo, "config", "user.name", "Test");
        await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "hello\n");
        await Git(repo, "add", ".");
        await Git(repo, "commit", "-q", "-m", "init");

        var config = LoadWorkflow();
        var agent = new StubAgentExecutor(NullLogger<StubAgentExecutor>.Instance);
        var wrapped = wrapAgent?.Invoke(agent) ?? agent;
        var resolver = new AgentExecutorResolver(new Dictionary<string, IAgentExecutor>
        {
            ["docker-claude-cli"] = wrapped,
            ["docker-codex"] = wrapped, // a quota substitute (P4-3) runs here
        });
        var git = new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance, Path.Combine(root, "worktrees"));

        var commands = new List<string>();
        var hook = new CheckHook();
        var checks = new StepCheckRunner(new StepLoopOptions(), TestProject.Key, NullLogger<StepCheckRunner>.Instance)
        {
            // Fake docker: the check is "test -f X"; evaluate it inside the clean checkout (cwd).
            Run = async (exe, args, cwd, timeout, ct) =>
            {
                if (hook.OnCheck is { } onCheck) await onCheck();
                var command = args[^1];
                commands.Add(command);
                if (command.Contains("cancel-me")) throw new OperationCanceledException(); // worker stopped mid-check
                var file = command.Replace("test -f ", "").Trim();
                return File.Exists(Path.Combine(cwd, file))
                    ? (0, "ok", "")
                    : (1, "", $"missing {file}");
            },
        };

        var artifactStore = new FileArtifactStore(Path.Combine(root, "artifacts"));
        var questions = new TaskBoard.Board.Questions.PgQuestionStore(_ds);
        var recorder = new QuestionRecorder(questions, artifactStore, NullLogger<QuestionRecorder>.Instance);
        var events = new PgCardEvents(_ds, Options.Create(new DbBoardOptions { Project = project }));
        var dbOptions = Options.Create(new DbBoardOptions { Project = project });
        var sectionStore = withSections ? new TaskBoard.Board.Sections.PgCardSections(_ds, dbOptions, NullLogger<TaskBoard.Board.Sections.PgCardSections>.Instance) : null;
        var runner = new StepLoopRunner(board, resolver, new TaskFileManager(NullLogger<TaskFileManager>.Instance), git, config,
            steps, artifactStore, checks, NullLogger<StepLoopRunner>.Instance,
            questionRecorder: recorder, cardEvents: events, cardSections: sectionStore, quotaGate: quotaGate);
        var identity = new AgentIdentity("Agent", "TestMachine");
        var agents = new AgentRunner(board, resolver, new TaskFileManager(NullLogger<TaskFileManager>.Instance), git, config,
            new StubCrossReferenceResolver(), identity,
            new UpdateFileProcessor(board, config, identity, NullLogger<UpdateFileProcessor>.Instance),
            runStore ?? NullRunStore.Instance,
            new ImageDownloader(NSubstitute.Substitute.For<IHttpClientFactory>(), NullLogger<ImageDownloader>.Instance),
            TaskBoard.Worker.Tests.Helpers.TestProject.Key, NullLogger<AgentRunner>.Instance,
            stepStore: steps, questionRecorder: recorder, cardEvents: events);
        return new Ctx(runner, board, steps, agent, repo, commands, agents, questions, project, events) { Hook = hook, Sections = sectionStore };
    }

    private sealed class TaskFileRecorder(IAgentExecutor inner, List<string> seen) : IAgentExecutor
    {
        public Task<AgentResult> ExecuteAsync(AgentExecutionContext context, CancellationToken cancellationToken)
        {
            var tasks = Path.Combine(context.WorkspacePath, ".aiboard", "tasks");
            foreach (var f in Directory.Exists(tasks) ? Directory.GetFiles(tasks, "*.md") : [])
                seen.Add(File.ReadAllText(f));
            return inner.ExecuteAsync(context, cancellationToken);
        }
    }

    [Fact]
    public async Task StepLoop_TaskFile_LeavesOutUntrustedSections()
    {
        var seen = new List<string>();
        var ctx = await TryCreateAsync(inner => new TaskFileRecorder(inner, seen), withSections: true);
        if (ctx is null) return;
        var ct = CancellationToken.None;

        var cardId = await ctx.Board.CreateCardAsync(new CreateCardRequest("Untrusted", "One file."), ct);
        await ctx.Sections!.WriteAgentAsync(cardId, "design", "TRUSTED-DESIGN-TEXT", "x", "design", "r0", ct);
        await ctx.Sections.WriteAgentAsync(cardId, "research", "UNTRUSTED-RESEARCH-TEXT", "x", "research", "r0", ct, untrusted: true);
        await ctx.Steps.ProposeContractAsync(long.Parse(cardId), [
            new StepSpec("Add the file", ["shall create stub-steps/1.txt"], "test -f stub-steps/1.txt", "md", false),
        ], ct);
        await ctx.Steps.SetContractStatusAsync(long.Parse(cardId), "approved", ct);
        await ctx.Board.MoveCardToColumnAsync(cardId, "Steps", ct);

        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);

        Assert.NotEmpty(seen);
        Assert.All(seen, t => Assert.DoesNotContain("UNTRUSTED-RESEARCH-TEXT", t));
        Assert.Contains(seen, t => t.Contains("TRUSTED-DESIGN-TEXT"));
    }

    private sealed class ToolsRecorder(IAgentExecutor inner, List<IReadOnlyList<string>?> seen) : IAgentExecutor
    {
        public Task<AgentResult> ExecuteAsync(AgentExecutionContext context, CancellationToken cancellationToken)
        {
            seen.Add(context.BuiltInTools);
            return inner.ExecuteAsync(context, cancellationToken);
        }
    }

    private sealed class SwapGate(string roleKey, WorkflowRole effective) : IQuotaGate
    {
        public TaskBoard.Board.Quota.QuotaSnapshot Snapshot => TaskBoard.Board.Quota.QuotaSnapshot.Empty;
        public TimeSpan? NextWake => null;
        public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;
        public TaskBoard.Board.Quota.QuotaVerdict Evaluate(BoardCard card, WorkflowState state) => TaskBoard.Board.Quota.QuotaVerdict.Free;
        public Task<QuotaProbes> TryTakeProbesAsync(BoardCard card, WorkflowState state, TaskBoard.Board.Quota.QuotaVerdict v, CancellationToken ct) => Task.FromResult(QuotaProbes.None);
        public Task ReleaseProbesAsync(QuotaProbes probes, CancellationToken ct) => Task.CompletedTask;
        public Task<QuotaRunPlan> PlanRunAsync(BoardCard card, WorkflowState state, string runId, CancellationToken ct) =>
            Task.FromResult(new QuotaRunPlan(new Dictionary<string, QuotaSwap>
            {
                [roleKey] = new(roleKey, effective, "docker-claude-cli", effective.Provider, "owner"),
            }));
    }

    private sealed class ModelRecorder(IAgentExecutor inner, List<string?> models) : IAgentExecutor
    {
        public Task<AgentResult> ExecuteAsync(AgentExecutionContext context, CancellationToken cancellationToken)
        {
            models.Add(context.Model);
            return inner.ExecuteAsync(context, cancellationToken);
        }
    }

    [Fact]
    public async Task StepLoop_RunsTheQuotaSubstitute_AndSaysSoInTheHistory()
    {
        // The step loop has no role fallback: the quota plan moves the step's role to its fallback for one pickup (P4-3).
        var models = new List<string?>();
        var effective = LoadWorkflow().Roles["implementer"] with { Provider = "docker-codex", Model = "gpt-5.5" };
        var ctx = await TryCreateAsync(inner => new ModelRecorder(inner, models), quotaGate: new SwapGate("implementer", effective));
        if (ctx is null) return;
        var (cardId, _) = await ReadyCardAsync(ctx);

        await GuardedRunAsync(ctx, cardId);

        Assert.Equal(["gpt-5.5"], models);
        var note = Assert.Single((await ctx.Events.ListAsync(cardId, CancellationToken.None)).Where(e => e.Outcome == "substituted"));
        Assert.Equal("owner", note.Data["reason"]);
        Assert.Equal("docker-codex", note.Data["to"]);
    }

    private sealed class LeaseCounter(IAgentExecutor inner, NpgsqlDataSource ds, string resource, List<long> seen) : IAgentExecutor
    {
        public async Task<AgentResult> ExecuteAsync(AgentExecutionContext context, CancellationToken cancellationToken)
        {
            await using var cmd = ds.CreateCommand("SELECT count(*) FROM resource_lease WHERE resource_name = $1 AND expires_at_utc > now()");
            cmd.Parameters.AddWithValue(resource);
            seen.Add(Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken)));
            return await inner.ExecuteAsync(context, cancellationToken);
        }
    }

    [Fact]
    public async Task StepLoop_AnAttempt_NowTakesTheClaudeLease_ItDidNotBefore()
    {
        // P4-4: the step loop called the executor directly and so sat outside the old in-process pool. The lease is taken inside
        // the executor the resolver returns, so the main flow of workflow.steps.json is under the Claude cap.
        var name = "t44-steploop-" + Guid.NewGuid().ToString("N")[..10];
        var seen = new List<long>();
        PgResourceStore? store = null;
        var ctx = await TryCreateAsync(inner =>
        {
            store = new PgResourceStore(_ds!);
            var timing = new ResourceLeaseTiming(TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(5));
            var leases = new ResourceLeaseContext(store, new ResourceLeaseKeeper(store, timing, NullLogger<ResourceLeaseKeeper>.Instance), timing,
                "steploop-test", "host-a", TimeSpan.FromSeconds(10), () => null, NullLogger.Instance, null, TimeSpan.FromMilliseconds(50));
            return new ResourceLeasingExecutor(new LeaseCounter(inner, _ds!, name, seen), "docker-claude-cli", [name], leases);
        });
        if (ctx is null) return;
        try
        {
            await store!.UpsertAsync([new ResourceDef(name, "custom", "global", 2, [], true)], "test", default);
            var (cardId, _) = await ReadyCardAsync(ctx);

            await GuardedRunAsync(ctx, cardId);

            Assert.Equal([1L], seen); // one lease held while the attempt's agent ran
            await using var cmd = _ds!.CreateCommand("SELECT count(*) FROM resource_lease WHERE resource_name = $1");
            cmd.Parameters.AddWithValue(name);
            Assert.Equal(0L, Convert.ToInt64(await cmd.ExecuteScalarAsync())); // and none left
        }
        finally
        {
            await using var del = _ds!.CreateCommand("DELETE FROM resource WHERE name = $1");
            del.Parameters.AddWithValue(name);
            await del.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task StepLoop_AFullCap_RequeuesTheAttempt_AndLeavesTheCardInSteps()
    {
        // The first lease cannot be had in the wait: the attempt is put back and the card stays where it is (no Error).
        var name = "t44-steploop-" + Guid.NewGuid().ToString("N")[..10];
        PgResourceStore? store = null;
        var ctx = await TryCreateAsync(inner =>
        {
            store = new PgResourceStore(_ds!);
            var timing = new ResourceLeaseTiming(TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(5));
            var leases = new ResourceLeaseContext(store, new ResourceLeaseKeeper(store, timing, NullLogger<ResourceLeaseKeeper>.Instance), timing,
                "steploop-test", "host-a", TimeSpan.FromMilliseconds(200), () => null, NullLogger.Instance, null, TimeSpan.FromMilliseconds(50));
            return new ResourceLeasingExecutor(inner, "docker-claude-cli", [name], leases);
        });
        if (ctx is null) return;
        try
        {
            await store!.UpsertAsync([new ResourceDef(name, "custom", "global", 1, [], true)], "test", default);
            var (cardId, id) = await ReadyCardAsync(ctx);
            // Someone else holds the only slot (their own live card claim).
            var (otherId, _) = await ReadyCardAsync(ctx);
            await using (var claim = _ds!.CreateCommand("UPDATE board_card SET claim_token = 'other', claim_expires_utc = now() + interval '5 minutes' WHERE card_id = $1"))
            {
                claim.Parameters.AddWithValue(long.Parse(otherId));
                await claim.ExecuteNonQueryAsync();
            }
            Assert.True((await store.TryAcquireAsync([name], new LeaseOwner("steploop-test", long.Parse(otherId), "other", null, "host-a"),
                TimeSpan.FromMinutes(5), default)).Acquired);

            await Assert.ThrowsAsync<ResourceBusyException>(() => GuardedRunAsync(ctx, cardId));

            var card = await ctx.Board.GetCardAsync(cardId, CancellationToken.None);
            Assert.Equal("Steps", card.ColumnId);
            Assert.Null(card.ClaimedUntil); // the claim was given back
        }
        finally
        {
            await using var del = _ds!.CreateCommand("DELETE FROM resource WHERE name = $1");
            del.Parameters.AddWithValue(name);
            await del.ExecuteNonQueryAsync();
        }
    }

    private sealed class HeldGate : IQuotaGate
    {
        public TaskBoard.Board.Quota.QuotaSnapshot Snapshot => TaskBoard.Board.Quota.QuotaSnapshot.Empty;
        public TimeSpan? NextWake => null;
        public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;
        public TaskBoard.Board.Quota.QuotaVerdict Evaluate(BoardCard card, WorkflowState state) => TaskBoard.Board.Quota.QuotaVerdict.Free;
        public Task<QuotaProbes> TryTakeProbesAsync(BoardCard card, WorkflowState state, TaskBoard.Board.Quota.QuotaVerdict v, CancellationToken ct) => Task.FromResult(QuotaProbes.None);
        public Task ReleaseProbesAsync(QuotaProbes probes, CancellationToken ct) => Task.CompletedTask;
        public Task<QuotaRunPlan> PlanRunAsync(BoardCard card, WorkflowState state, string runId, CancellationToken ct) => Task.FromResult(QuotaRunPlan.Held());
    }

    [Fact]
    public async Task StepLoop_HeldPlan_StartsNoAttempt_RunsNoAgent_AndReleasesTheClaim()
    {
        // P4-2 (H3): quota changed after selection and this worker can run no fallback. The step loop must not start an attempt,
        // call an agent, or write a run: the result says Held and the card stays in Steps with its claim released.
        var models = new List<string?>();
        var ctx = await TryCreateAsync(inner => new ModelRecorder(inner, models), quotaGate: new HeldGate());
        if (ctx is null) return;
        var (cardId, _) = await ReadyCardAsync(ctx);

        var result = await GuardedRunAsync(ctx, cardId);

        Assert.True(result.Held);
        Assert.Empty(models);
        async Task<object?> Scalar(string sql)
        {
            await using var c = _ds!.CreateCommand(sql);
            c.Parameters.AddWithValue(long.Parse(cardId));
            var v = await c.ExecuteScalarAsync();
            return v is DBNull ? null : v;
        }
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM step_attempt a JOIN task_step s ON s.step_id = a.step_id WHERE s.card_id = $1"));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM agent_run WHERE card_id = $1::bigint::text"));
        Assert.Equal("Steps", await Scalar("SELECT column_name FROM board_card WHERE card_id = $1"));
        Assert.Null(await Scalar("SELECT claim_token FROM board_card WHERE card_id = $1"));
    }

    [Fact]
    public async Task StepLoop_AgentCall_CarriesTheRolesBuiltInTools()
    {
        var seen = new List<IReadOnlyList<string>?>();
        var ctx = await TryCreateAsync(inner => new ToolsRecorder(inner, seen));
        if (ctx is null) return;
        var ct = CancellationToken.None;

        var cardId = await ctx.Board.CreateCardAsync(new CreateCardRequest("Tools", "One file."), ct);
        await ctx.Steps.ProposeContractAsync(long.Parse(cardId), [
            new StepSpec("Add the file", ["shall create stub-steps/1.txt"], "test -f stub-steps/1.txt", "md", false),
        ], ct);
        await ctx.Steps.SetContractStatusAsync(long.Parse(cardId), "approved", ct);
        await ctx.Board.MoveCardToColumnAsync(cardId, "Steps", ct);

        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);

        Assert.Equal([BuiltInToolPolicy.Default], seen);
    }

    [Fact]
    public async Task StepLoop_AutoAccepts_PresentsFlagged_CyclesOnReject_AndCompletes()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;

        var cardId = await ctx.Board.CreateCardAsync(new CreateCardRequest("Greeting files", "Make three files."), ct);
        var id = long.Parse(cardId);
        await ctx.Steps.ProposeContractAsync(id, [
            new StepSpec("Add the greeting file", ["shall create stub-steps/1.txt"], "test -f stub-steps/1.txt", "png", false),
            new StepSpec("Add the farewell file", ["shall create stub-steps/2.txt"], "test -f stub-steps/2.txt", "md", true),
            new StepSpec("Add the summary file", ["shall create stub-steps/3.txt"], "test -f stub-steps/3.txt", "log", false),
        ], ct);
        await ctx.Steps.SetContractStatusAsync(id, "approved", ct);
        await ctx.Board.MoveCardToColumnAsync(cardId, "Steps", ct);

        // Step 1: unflagged, check passes → accepted automatically; the card stays in Steps and asks to run again.
        var r1 = await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);
        Assert.Equal(AgentOutcome.COMPLETE, r1.Outcome);
        Assert.True(r1.RunAgain);
        Assert.Equal("Steps", (await ctx.Board.GetCardAsync(cardId, ct)).ColumnId);
        var s1 = (await ctx.Steps.GetStepsAsync(id, false, ct))[0];
        Assert.Equal(StepStatus.Accepted, s1.Status);
        var a1 = Assert.Single(s1.Attempts);
        Assert.True(a1.AutoAccepted);
        Assert.Equal("pass", a1.CheckStatus);
        Assert.Equal(1, a1.FilesChanged);
        Assert.Equal(["diff", "image", "markdown", "log"], a1.Evidence.Select(e => e.Kind));
        Assert.Equal(0, a1.Evidence.Single(e => e.Kind == "image").CriterionIndex);
        // The worker stores the check output as a log of exactly those bytes; the API recognises it as a duplicate of
        // the database column (UX1 slice 3) but never calls it "server".
        Assert.Equal("ok", a1.CheckOutput);
        var checkLog = a1.Evidence.Single(e => e.Kind == "log");
        Assert.True(checkLog.DuplicatesCheckOutput);
        Assert.Equal("agent", checkLog.Source);
        Assert.Equal("server", a1.Evidence.Single(e => e.Kind == "diff").Source);
        Assert.Contains(a1.Callouts, c => c.Text.Contains("Stub agent"));

        // Step 2: flagged → presented, card waits in Step Review.
        var r2 = await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);
        Assert.Equal(AgentOutcome.NEEDS_INFO, r2.Outcome);
        Assert.Equal("Step Review", (await ctx.Board.GetCardAsync(cardId, ct)).ColumnId);
        var a2 = (await ctx.Steps.GetCurrentStepAsync(id, ct))!.Attempts.Single();
        Assert.Equal(StepStatus.Presented, a2.Status);

        // A pickup while it waits does not start a new attempt.
        await ctx.Board.MoveCardToColumnAsync(cardId, "Steps", ct);
        Assert.Equal(AgentOutcome.NEEDS_INFO, (await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct)).Outcome);
        Assert.Single((await ctx.Steps.GetCurrentStepAsync(id, ct))!.Attempts);

        // Owner rejects (CYCLE) → attempt 2 starts from the same base, with the note.
        Assert.True(await ctx.Steps.RejectAsync(a2.Id, "owner", "Say goodbye politely", ct));
        await ctx.Board.MoveCardToColumnAsync(cardId, "Steps", ct);
        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);
        var step2 = (await ctx.Steps.GetCurrentStepAsync(id, ct))!;
        var retry = step2.Attempts.Last();
        Assert.Equal(2, retry.N);
        Assert.Equal("Say goodbye politely", retry.OwnerNote);
        Assert.Equal(a2.BaseSha, retry.BaseSha);
        Assert.NotEqual(a2.CommitSha, retry.CommitSha);
        Assert.True(await ctx.Steps.AcceptAsync(retry.Id, "owner", auto: false, ct));

        // Step 3 auto-accepts; the next pickup finds nothing left and completes the state.
        await ctx.Board.MoveCardToColumnAsync(cardId, "Steps", ct);
        Assert.Equal(AgentOutcome.COMPLETE, (await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct)).Outcome);
        Assert.Equal(AgentOutcome.COMPLETE, (await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct)).Outcome);
        Assert.Equal("Ready for Code Review", (await ctx.Board.GetCardAsync(cardId, ct)).ColumnId);

        // One commit per accepted step on the branch; the rejected attempt stays reachable by ref.
        var branch = (await Git(ctx.Repo, "for-each-ref", "--format=%(refname:short)", "refs/heads/aiboard/")).Trim();
        var log = (await Git(ctx.Repo, "log", "--format=%s", "main.." + branch)).Trim().Split('\n').Select(l => l.Trim());
        Assert.Equal(["Step 3: Add the summary file", "Step 2: Add the farewell file", "Step 1: Add the greeting file"], log);
        var rejectedRef = (await Git(ctx.Repo, "rev-parse", $"refs/aiboard/attempts/{cardId}/2/1")).Trim();
        Assert.Equal(a2.CommitSha, rejectedRef);
        var accepted2 = await Git(ctx.Repo, "show", $"{branch}~1:stub-steps/2.txt");
        Assert.Contains("Owner asked: Say goodbye politely", accepted2);

        // Agent scratch files never land in step commits.
        Assert.DoesNotContain(".aiboard", await Git(ctx.Repo, "log", "--name-only", "--format=", "main.." + branch));
        Assert.Equal(4, ctx.CheckCommands.Count);

        // The step loop's progress notes are card events (kind step_loop, step = label | done), not board comments.
        var history = await ctx.Events.ListAsync(cardId, ct);
        Assert.Contains(history, e => e.Kind == CardEventKind.StepLoop && e.Step == "1" && e.Body.Contains("accepted automatically"));
        Assert.Contains(history, e => e.Kind == CardEventKind.StepLoop && e.Step == "2" && e.Body.Contains("ready for your review"));
        Assert.Contains(history, e => e.Kind == CardEventKind.StepLoop && e.Step == "done" && e.Body.Contains("All 3 steps accepted"));
        Assert.Empty(await ctx.Board.GetCardCommentsAsync(cardId, ct));
    }

    private async Task<(string CardId, long Id)> ReadyCardAsync(Ctx ctx, string check = "test -f stub-steps/1.txt")
    {
        var ct = CancellationToken.None;
        var cardId = await ctx.Board.CreateCardAsync(new CreateCardRequest("Claims", ""), ct);
        var id = long.Parse(cardId);
        await ctx.Steps.ProposeContractAsync(id, [new StepSpec("Add a file", ["shall create stub-steps/1.txt"], check, "", false)], ct);
        await ctx.Steps.SetContractStatusAsync(id, "approved", ct);
        await ctx.Board.MoveCardToColumnAsync(cardId, "Steps", ct);
        return (cardId, id);
    }

    private async Task<(string? Token, bool Expired)> ClaimAsync(long id)
    {
        await using var cmd = _ds!.CreateCommand("SELECT claim_token, claim_expires_utc < NOW() FROM board_card WHERE card_id = $1");
        cmd.Parameters.AddWithValue(id);
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return (r.IsDBNull(0) ? null : r.GetString(0), !r.IsDBNull(1) && r.GetBoolean(1));
    }

    private async Task<AgentRunResult> GuardedRunAsync(Ctx ctx, string cardId, CardClaimGuard? guard = null)
    {
        var card = await ctx.Board.GetCardAsync(cardId, CancellationToken.None);
        var state = LoadWorkflow().ResolveState(card);
        return await (guard ?? Guard(ctx)).RunAsync(card, state,
            runCt => ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, runCt), CancellationToken.None);
    }

    [Fact]
    public async Task StepLoop_CardClaimedByAnotherWorker_IsLeftAlone()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var (cardId, id) = await ReadyCardAsync(ctx);
        await using (var cmd = _ds!.CreateCommand(
            "UPDATE board_card SET claim_token = 'other-worker', claim_expires_utc = NOW() + interval '5 minutes', claimed_by = 'Other on HOST', claimed_at_utc = NOW(), claimed_column = column_name WHERE card_id = $1"))
        {
            cmd.Parameters.AddWithValue(id);
            await cmd.ExecuteNonQueryAsync();
        }

        var r = await GuardedRunAsync(ctx, cardId);

        Assert.Equal("Claimed by another worker.", r.ErrorDetail);
        Assert.Empty((await ctx.Steps.GetCurrentStepAsync(id, CancellationToken.None))!.Attempts);
        Assert.Equal("Steps", (await ctx.Board.GetCardAsync(cardId, CancellationToken.None)).ColumnId);
        Assert.Equal("other-worker", (await ClaimAsync(id)).Token);
    }

    [Fact]
    public async Task StepLoop_TheCardStaysInStepsWhileItRuns_AndTheClaimIsReleasedAfterwards()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var (cardId, id) = await ReadyCardAsync(ctx);
        // The check runs mid-attempt: look at the card then.
        string? columnDuring = null;
        string? workingBy = null;
        ctx.OnCheck = async () =>
        {
            var c = await ctx.Board.GetCardAsync(cardId, ct);
            (columnDuring, workingBy) = (c.ColumnId, c.Working?.By);
        };

        var r = await GuardedRunAsync(ctx, cardId);

        Assert.True(r.RunAgain);
        Assert.Equal("Steps", columnDuring);
        Assert.Equal(CardClaimGuardTests.Identity.DisplayName, workingBy);
        Assert.Null((await ClaimAsync(id)).Token);
    }

    [Fact]
    public async Task StepLoop_ClaimLostMidAttempt_DoesNotFailTheAttemptOrSendTheCardToError()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var (cardId, id) = await ReadyCardAsync(ctx, check: "test -f stub-steps/1.txt");
        ctx.OnCheck = async () =>
        {
            await using var steal = _ds!.CreateCommand("UPDATE board_card SET claim_token = 'successor' WHERE card_id = $1");
            steal.Parameters.AddWithValue(id);
            await steal.ExecuteNonQueryAsync();
            throw new TaskBoard.Board.Claims.ClaimLostException(id);
        };

        var result = await GuardedRunAsync(ctx, cardId);

        Assert.Equal(CardClaimGuard.ClaimedElsewhere, result.ErrorDetail);
        Assert.Equal("Steps", (await ctx.Board.GetCardAsync(cardId, ct)).ColumnId);
        var attempt = (await ctx.Steps.GetCurrentStepAsync(id, ct))!.Attempts.Single();
        Assert.NotEqual(StepStatus.Failed, attempt.Status); // left for the next pickup to requeue
        Assert.Empty((await ctx.Events.ListAsync(cardId, ct)).Where(e => e.Outcome == "ERROR"));
        Assert.Equal("successor", (await ClaimAsync(id)).Token); // the successor's claim is untouched
    }

    /// <summary>Leaks the token in the step result, and (first call only) has the claim taken over just before the leak is seen.</summary>
    private sealed class LeakAndLoseClaimExecutor(IAgentExecutor inner, string token, Func<Task> steal) : IAgentExecutor
    {
        public int Calls;
        public async Task<AgentResult> ExecuteAsync(AgentExecutionContext context, CancellationToken cancellationToken)
        {
            Calls++;
            var result = await inner.ExecuteAsync(context, cancellationToken);
            if (Calls == 1)
            {
                await File.WriteAllTextAsync(Path.Combine(context.WorkspacePath, ".aiboard", "step-result.json"),
                    "{\"verdict\":\"done " + token + "\",\"callouts\":[]}", cancellationToken);
                await steal();
            }
            return result;
        }
    }

    [Fact]
    public async Task StepLoop_LeakThenClaimStolen_SuccessorHandsTheCardToTheOwner_AndTheAgentIsNotRunAgain()
    {
        var token = "sk-test-" + Guid.NewGuid().ToString("N");
        SecretRedactor.Register(token);
        LeakAndLoseClaimExecutor? probe = null;
        long cardNo = 0;
        var ctx = await TryCreateAsync(inner => probe = new LeakAndLoseClaimExecutor(inner, token, async () =>
        {
            await using var steal = _ds!.CreateCommand(
                "UPDATE board_card SET claim_token = 'successor', claim_expires_utc = NOW() + interval '5 minutes', claimed_by = 'Succ on HOST', claimed_at_utc = NOW(), claimed_column = column_name WHERE card_id = $1");
            steal.Parameters.AddWithValue(cardNo);
            await steal.ExecuteNonQueryAsync();
        }));
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var (cardId, id) = await ReadyCardAsync(ctx);
        cardNo = id;

        var first = await GuardedRunAsync(ctx, cardId);

        Assert.Equal(CardClaimGuard.ClaimedElsewhere, first.ErrorDetail);
        Assert.Equal(1, probe!.Calls);
        var attempt = (await ctx.Steps.GetCurrentStepAsync(id, ct))!.Attempts.Single();
        Assert.Equal(StepStatus.Failed, attempt.Status); // closed despite the lost claim
        Assert.DoesNotContain(token, attempt.Verdict ?? "");

        // The successor (its lease ends; a clean pickup, no worktree of the first run involved) must not run the agent again.
        await using (var expire = _ds!.CreateCommand("UPDATE board_card SET claim_expires_utc = NOW() - interval '1 minute' WHERE card_id = $1"))
        {
            expire.Parameters.AddWithValue(id);
            await expire.ExecuteNonQueryAsync();
        }
        await GuardedRunAsync(ctx, cardId);

        Assert.Equal(1, probe.Calls);
        Assert.Equal("Step Review", (await ctx.Board.GetCardAsync(cardId, ct)).ColumnId);
        Assert.Single((await ctx.Steps.GetCurrentStepAsync(id, ct))!.Attempts);
    }

    private static IRunStore ThrowingRunStore(Action<IRunStore> arrange)
    {
        var store = NSubstitute.Substitute.For<IRunStore>();
        arrange(store);
        return store;
    }

    [Fact]
    public async Task AgentRunner_ALostClaimInTheRunStore_StopsTheRun_NotLoggedAndIgnored()
    {
        var lost = new TaskBoard.Board.Claims.ClaimLostException(1);
        foreach (var arrange in new Action<IRunStore>[]
        {
            s => s.CreateRunAsync(NSubstitute.Arg.Any<RunRecord>(), NSubstitute.Arg.Any<CancellationToken>()).Returns(Task.FromException(lost)),
            s => s.SaveStepResultAsync(NSubstitute.Arg.Any<StepResultRecord>(), NSubstitute.Arg.Any<CancellationToken>()).Returns(Task.FromException(lost)),
            s => s.SetStateEntryShaAsync(NSubstitute.Arg.Any<string>(), NSubstitute.Arg.Any<string>(), NSubstitute.Arg.Any<CancellationToken>()).Returns(Task.FromException(lost)),
        })
        {
            var ctx = await TryCreateAsync(runStore: ThrowingRunStore(arrange));
            if (ctx is null) return;
            var ct = CancellationToken.None;
            var cardId = await ctx.Board.CreateCardAsync(new CreateCardRequest("Review", ""), ct);
            await ctx.Board.MoveCardToColumnAsync(cardId, "Ready for Code Review", ct);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ctx.Agents.ExecuteAsync(cardId, "x", ctx.Repo, ct));
        }
    }

    [Fact]
    public async Task StepLoop_StoppedDuringTheCheck_RequeuesAndTheCardStaysInSteps()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var (cardId, id) = await ReadyCardAsync(ctx, check: "cancel-me");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GuardedRunAsync(ctx, cardId));

        Assert.Equal("Steps", (await ctx.Board.GetCardAsync(cardId, ct)).ColumnId);
        var step = (await ctx.Steps.GetCurrentStepAsync(id, ct))!;
        Assert.Equal(StepStatus.Queued, step.Status);
        Assert.Equal(StepStatus.Failed, step.Attempts.Single().Status);
        Assert.Null((await ClaimAsync(id)).Token);
    }

    [Fact]
    public async Task StepLoop_ExpiredClaimWithARunningAttempt_IsTakenOver_RequeuedAndRetried()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var (cardId, id) = await ReadyCardAsync(ctx);
        // A worker died mid-attempt: card still in Steps, attempt still running, lease expired.
        var step = (await ctx.Steps.GetCurrentStepAsync(id, ct))!;
        var dead = await ctx.Steps.StartAttemptAsync(step.Id, null, ct);
        await using (var cmd = _ds!.CreateCommand(
            "UPDATE board_card SET claim_token = 'dead', claim_expires_utc = NOW() - interval '1 minute', claimed_by = 'Dead on HOST', claimed_at_utc = NOW(), claimed_column = column_name WHERE card_id = $1"))
        {
            cmd.Parameters.AddWithValue(id);
            await cmd.ExecuteNonQueryAsync();
        }

        await GuardedRunAsync(ctx, cardId);

        var attempts = (await ctx.Steps.GetStepsAsync(id, false, ct))[0].Attempts;
        Assert.Equal([StepStatus.Failed, StepStatus.Accepted], attempts.Select(a => a.Status));
        Assert.Equal(dead, attempts[0].Id);
        Assert.Equal(2, attempts[1].N);
    }

    [Fact]
    public async Task StepLoop_LiveClaimWithARunningAttempt_IsNotTouched()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var (cardId, id) = await ReadyCardAsync(ctx);
        var step = (await ctx.Steps.GetCurrentStepAsync(id, ct))!;
        await ctx.Steps.StartAttemptAsync(step.Id, null, ct);
        await using (var cmd = _ds!.CreateCommand(
            "UPDATE board_card SET claim_token = 'alive', claim_expires_utc = NOW() + interval '5 minutes', claimed_by = 'Other on HOST', claimed_at_utc = NOW(), claimed_column = column_name WHERE card_id = $1"))
        {
            cmd.Parameters.AddWithValue(id);
            await cmd.ExecuteNonQueryAsync();
        }

        var r = await GuardedRunAsync(ctx, cardId);

        Assert.Equal("Claimed by another worker.", r.ErrorDetail);
        Assert.Equal("Steps", (await ctx.Board.GetCardAsync(cardId, ct)).ColumnId);
        var attempt = Assert.Single((await ctx.Steps.GetCurrentStepAsync(id, ct))!.Attempts);
        Assert.Equal(StepStatus.Running, attempt.Status);
    }

    [Fact]
    public async Task StepLoop_Push_NeverOverwritesRemoteWorkItDidNotMake()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var origin = Path.Combine(Path.GetDirectoryName(ctx.Repo)!, "origin.git");
        await Git(Path.GetDirectoryName(ctx.Repo)!, "init", "-q", "--bare", "origin.git");
        await Git(ctx.Repo, "remote", "add", "origin", origin);

        var cardId = await ctx.Board.CreateCardAsync(new CreateCardRequest("Push", ""), ct);
        var id = long.Parse(cardId);
        await ctx.Steps.ProposeContractAsync(id, [
            new StepSpec("One", ["shall create stub-steps/1.txt"], "test -f stub-steps/1.txt", "", false),
            new StepSpec("Two", ["shall create stub-steps/2.txt"], "test -f stub-steps/2.txt", "", false),
        ], ct);
        await ctx.Steps.SetContractStatusAsync(id, "approved", ct);
        await ctx.Board.MoveCardToColumnAsync(cardId, "Steps", ct);

        // Step 1 pushes normally.
        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);
        var a1 = (await ctx.Steps.GetStepsAsync(id, false, ct))[0].Attempts.Single();
        var branch = (await Git(ctx.Repo, "for-each-ref", "--format=%(refname:short)", "refs/heads/aiboard/")).Trim();
        Assert.Equal(a1.CommitSha, (await Git(origin, "rev-parse", branch)).Trim());

        // Someone else pushes to the card branch.
        var other = Path.Combine(Path.GetDirectoryName(ctx.Repo)!, "other");
        await Git(Path.GetDirectoryName(ctx.Repo)!, "clone", "-q", "-b", branch, origin, "other");
        await Git(other, "config", "user.email", "o@example.com");
        await Git(other, "config", "user.name", "Other");
        await File.WriteAllTextAsync(Path.Combine(other, "theirs.txt"), "not the worker's\n");
        await Git(other, "add", ".");
        await Git(other, "commit", "-q", "-m", "someone else's work");
        await Git(other, "push", "-q", "origin", branch);
        var theirs = (await Git(other, "rev-parse", "HEAD")).Trim();

        // Step 2 is committed locally but not pushed over their work; the owner is told.
        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);
        Assert.Equal(theirs, (await Git(origin, "rev-parse", branch)).Trim());
        var a2 = (await ctx.Steps.GetStepsAsync(id, false, ct))[1].Attempts.Single();
        // A push problem is a BLOCKER (D14): the step is not on the branch, so it is not accepted automatically.
        Assert.Contains(a2.Callouts, c => c.Level == "BLOCKER" && c.Text.StartsWith("Not pushed") && c.Text.Contains("merge will refuse"));
        Assert.NotNull(a2.CommitSha);
        Assert.Equal(StepStatus.Presented, a2.Status);
        Assert.False(a2.AutoAccepted);
        Assert.Equal("Step Review", (await ctx.Board.GetCardAsync(cardId, ct)).ColumnId);
    }

    private static async Task<string> AddOriginAsync(Ctx ctx)
    {
        var dir = Path.GetDirectoryName(ctx.Repo)!;
        await Git(dir, "init", "-q", "--bare", "origin.git");
        var origin = Path.Combine(dir, "origin.git");
        await Git(ctx.Repo, "remote", "add", "origin", origin);
        return origin;
    }

    private async Task<(string CardId, long Id)> TwoStepCardAsync(Ctx ctx, bool firstNeedsOwner = false)
    {
        var ct = CancellationToken.None;
        var cardId = await ctx.Board.CreateCardAsync(new CreateCardRequest("Order", ""), ct);
        var id = long.Parse(cardId);
        await ctx.Steps.ProposeContractAsync(id, [
            new StepSpec("One", ["shall create stub-steps/1.txt"], "test -f stub-steps/1.txt", "", firstNeedsOwner),
            new StepSpec("Two", ["shall create stub-steps/2.txt"], "test -f stub-steps/2.txt", "", false),
        ], ct);
        await ctx.Steps.SetContractStatusAsync(id, "approved", ct);
        await ctx.Board.MoveCardToColumnAsync(cardId, "Steps", ct);
        return (cardId, id);
    }

    [Fact]
    public async Task StepLoop_CrashBetweenPushAndSave_TheNextAttemptPushesOverTheDeadCommit()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var origin = await AddOriginAsync(ctx);
        var (cardId, id) = await TwoStepCardAsync(ctx);
        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct); // step 1 pushed and auto-accepted
        var a1 = (await ctx.Steps.GetStepsAsync(id, false, ct))[0].Attempts.Single();
        var branch = (await Git(ctx.Repo, "for-each-ref", "--format=%(refname:short)", "refs/heads/aiboard/")).Trim();

        // Step 2's attempt committed and pushed, then the worker died before saving the result: simulated by a
        // commit on origin recorded (as the new order does, before the push) on an attempt that is then requeued.
        var step2 = (await ctx.Steps.GetCurrentStepAsync(id, ct))!;
        var dead = await ctx.Steps.StartAttemptAsync(step2.Id, a1.CommitSha, ct);
        var other = Path.Combine(Path.GetDirectoryName(ctx.Repo)!, "other");
        await Git(Path.GetDirectoryName(ctx.Repo)!, "clone", "-q", "-b", branch, origin, "other");
        await Git(other, "config", "user.email", "o@example.com");
        await Git(other, "config", "user.name", "Other");
        await File.WriteAllTextAsync(Path.Combine(other, "dead.txt"), "unreviewed\n");
        await Git(other, "add", ".");
        await Git(other, "commit", "-q", "-m", "dead attempt");
        await Git(other, "push", "-q", "origin", branch);
        var deadSha = (await Git(other, "rev-parse", "HEAD")).Trim();
        await ctx.Steps.RecordAttemptCommitAsync(dead, deadSha, "refs/aiboard/attempts/x/2/1", ct);
        await ctx.Steps.RequeueAsync(dead, "worker died", ct);

        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);

        var attempts = (await ctx.Steps.GetStepsAsync(id, false, ct))[1].Attempts;
        var a2 = attempts.Last();
        Assert.Equal(2, a2.N);
        Assert.Equal(StepStatus.Accepted, a2.Status);
        Assert.DoesNotContain(a2.Callouts, c => c.Level == "BLOCKER");
        Assert.Equal(a2.CommitSha, (await Git(origin, "rev-parse", branch)).Trim());
        Assert.NotEqual(deadSha, a2.CommitSha);
    }

    [Fact]
    public async Task StepLoop_PushFailure_SavesTheCommit_AndIsABlocker_NotAutoAccepted()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var origin = await AddOriginAsync(ctx);
        var (cardId, id) = await TwoStepCardAsync(ctx);
        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct); // step 1 pushes normally
        // Reads still work (the lease lookup), pushes go nowhere: portable, no hooks.
        await Git(ctx.Repo, "remote", "set-url", "--push", "origin", Path.Combine(Path.GetDirectoryName(origin)!, "no-such-origin.git"));

        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);

        var a2 = (await ctx.Steps.GetStepsAsync(id, false, ct))[1].Attempts.Single();
        Assert.Contains(a2.Callouts, c => c.Level == "BLOCKER" && c.Text.StartsWith("Push to origin failed") && c.Text.Contains("merge will refuse"));
        Assert.NotNull(a2.CommitSha);
        Assert.Equal(StepStatus.Presented, a2.Status);
        Assert.False(a2.AutoAccepted);
        Assert.Equal("Step Review", (await ctx.Board.GetCardAsync(cardId, ct)).ColumnId);
    }

    [Fact]
    public async Task StepLoop_OnlyTheAttemptRefPushFails_IsACaution_NotABlocker()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var origin = await AddOriginAsync(ctx);
        await Git(origin, "config", "receive.hideRefs", "refs/aiboard"); // origin refuses updates to the attempt refs only
        var (cardId, id) = await TwoStepCardAsync(ctx);

        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);

        var a1 = (await ctx.Steps.GetStepsAsync(id, false, ct))[0].Attempts.Single();
        var branch = (await Git(ctx.Repo, "for-each-ref", "--format=%(refname:short)", "refs/heads/aiboard/")).Trim();
        Assert.Equal(a1.CommitSha, (await Git(origin, "rev-parse", branch)).Trim()); // the branch itself was pushed
        Assert.Contains(a1.Callouts, c => c.Level == "CAUTION" && c.Text.Contains("attempt ref"));
        Assert.DoesNotContain(a1.Callouts, c => c.Level == "BLOCKER");
        Assert.Equal(StepStatus.Accepted, a1.Status); // a caution does not block auto-accept
        Assert.True(a1.AutoAccepted);
    }

    [Fact]
    public async Task StepLoop_TheCommitIsSavedBeforeThePush_SoItSurvivesAFailureRightAfterIt()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var origin = await AddOriginAsync(ctx);
        var (cardId, id) = await ReadyCardAsync(ctx);
        var stepId = (await ctx.Steps.GetCurrentStepAsync(id, ct))!.Id;
        // The result write (the step after the push) fails, as if the worker died right after pushing.
        await using (var ddl = _ds!.CreateCommand(
            "CREATE OR REPLACE FUNCTION test_b8_block_result() RETURNS trigger AS $$ BEGIN RAISE EXCEPTION 'blocked by test'; END $$ LANGUAGE plpgsql"))
            await ddl.ExecuteNonQueryAsync();
        await using (var trg = _ds!.CreateCommand(
            $"CREATE TRIGGER test_b8_block_{stepId} BEFORE UPDATE ON step_attempt FOR EACH ROW WHEN (NEW.status = 'verifying' AND NEW.step_id = {stepId}) EXECUTE FUNCTION test_b8_block_result()"))
            await trg.ExecuteNonQueryAsync();
        try
        {
            await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);
        }
        finally
        {
            await using var drop = _ds!.CreateCommand($"DROP TRIGGER IF EXISTS test_b8_block_{stepId} ON step_attempt");
            await drop.ExecuteNonQueryAsync();
        }

        var branch = (await Git(ctx.Repo, "for-each-ref", "--format=%(refname:short)", "refs/heads/aiboard/")).Trim();
        var pushed = (await Git(origin, "rev-parse", branch)).Trim();
        var attempt = (await ctx.Steps.GetStepsAsync(id, false, ct))[0].Attempts.Single();
        Assert.Equal(pushed, attempt.CommitSha); // saved before the push; the result write never happened
        Assert.Equal(StepStatus.Failed, attempt.Status);
    }

    [Fact]
    public async Task StepLoop_AStepStartsFromThePreviousAcceptedCommit_NotFromWhateverTheWorktreeHolds()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var (cardId, id) = await TwoStepCardAsync(ctx);
        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct); // step 1 accepted
        var a1 = (await ctx.Steps.GetStepsAsync(id, false, ct))[0].Attempts.Single();
        var worktree = (await Git(ctx.Repo, "worktree", "list", "--porcelain")).Split('\n')
            .Where(l => l.StartsWith("worktree ")).Select(l => l["worktree ".Length..].Trim()).Last();
        // A foreign commit lands in the card's worktree (as a fresh clone of a foreign remote tip would).
        await Git(worktree, "commit", "-q", "--allow-empty", "-m", "foreign tip");
        var foreignSha = (await Git(worktree, "rev-parse", "HEAD")).Trim();

        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);

        var a2 = (await ctx.Steps.GetStepsAsync(id, false, ct))[1].Attempts.Single();
        Assert.Equal(a1.CommitSha, a2.BaseSha);
        var branch = (await Git(ctx.Repo, "for-each-ref", "--format=%(refname:short)", "refs/heads/aiboard/")).Trim();
        Assert.DoesNotContain("foreign tip", await Git(ctx.Repo, "log", "--format=%s", "main.." + branch));

        // Nothing committed locally is lost: the displaced commit is kept under a recovery ref, and the card says so.
        var recovery = (await Git(ctx.Repo, "for-each-ref", "--format=%(objectname) %(refname)", $"refs/aiboard/recovery/{cardId}/")).Trim();
        Assert.StartsWith(foreignSha, recovery);
        Assert.Contains(await ctx.Events.ListAsync(cardId, ct), e => e.Kind == CardEventKind.Run && e.Body.Contains("refs/aiboard/recovery/"));
    }

    [Fact]
    public async Task StepLoop_ThePreviousCommitThatOnlyOriginHas_IsFetchedBeforeTheNextStep()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var origin = await AddOriginAsync(ctx);
        var (cardId, id) = await TwoStepCardAsync(ctx);
        // Another worker accepted step 1 with commit C and pushed it; this clone has never seen C and has a stale local branch.
        var dir = Path.GetDirectoryName(ctx.Repo)!;
        var elsewhere = Path.Combine(dir, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        await Git(elsewhere, "init", "-q", "-b", "x");
        await Git(elsewhere, "config", "user.email", "o@example.com");
        await Git(elsewhere, "config", "user.name", "Other");
        await File.WriteAllTextAsync(Path.Combine(elsewhere, "stub-steps-1.txt"), "step one elsewhere\n");
        await Git(elsewhere, "add", ".");
        await Git(elsewhere, "commit", "-q", "-m", "Step 1: elsewhere");
        var c = (await Git(elsewhere, "rev-parse", "HEAD")).Trim();
        var branch = $"aiboard/{id}-order";
        await Git(elsewhere, "push", "-q", origin, $"HEAD:refs/heads/{branch}");
        await Git(ctx.Repo, "branch", branch, "main");
        var step1 = (await ctx.Steps.GetCurrentStepAsync(id, ct))!;
        var attempt = await ctx.Steps.StartAttemptAsync(step1.Id, (await Git(ctx.Repo, "rev-parse", "main")).Trim(), ct);
        await ctx.Steps.RecordAttemptCommitAsync(attempt, c, "refs/aiboard/attempts/x/1/1", ct);
        await ctx.Steps.RecordAttemptResultAsync(attempt, c, "refs/aiboard/attempts/x/1/1", "done", null, [], 1, 1, 0, ct);
        await ctx.Steps.PresentAsync(attempt, ct);
        Assert.True(await ctx.Steps.AcceptAsync(attempt, "owner", auto: false, ct));

        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);

        var a2 = (await ctx.Steps.GetStepsAsync(id, false, ct))[1].Attempts.Single();
        Assert.Equal(c, a2.BaseSha);
        Assert.Equal(StepStatus.Accepted, a2.Status);
        Assert.Equal(a2.CommitSha, (await Git(origin, "rev-parse", branch)).Trim());
    }

    private async Task<string> OriginWithDefaultAsync(Ctx ctx)
    {
        var origin = await AddOriginAsync(ctx);
        await Git(ctx.Repo, "push", "-q", "origin", "main");
        await Git(ctx.Repo, "fetch", "-q", "origin");
        await Git(ctx.Repo, "remote", "set-head", "origin", "main");
        return origin;
    }

    [Fact]
    public async Task StepLoop_ANewCardBranchStartsAtTheFetchedDefaultBranch_NotAtTheWorkspaceTopicBranch()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        await OriginWithDefaultAsync(ctx);
        var mainSha = (await Git(ctx.Repo, "rev-parse", "main")).Trim();
        await Git(ctx.Repo, "checkout", "-q", "-b", "topic");
        await File.WriteAllTextAsync(Path.Combine(ctx.Repo, "topic.txt"), "not on main\n");
        await Git(ctx.Repo, "add", ".");
        await Git(ctx.Repo, "commit", "-q", "-m", "topic work");
        var (cardId, id) = await ReadyCardAsync(ctx);

        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);

        var a1 = (await ctx.Steps.GetStepsAsync(id, false, ct))[0].Attempts.Single();
        Assert.Equal(mainSha, a1.BaseSha);
        var branch = (await Git(ctx.Repo, "for-each-ref", "--format=%(refname:short)", "refs/heads/aiboard/")).Trim();
        Assert.DoesNotContain("topic work", await Git(ctx.Repo, "log", "--format=%s", branch));
    }

    [Fact]
    public async Task StepLoop_AReusedBranchThatIsNotOnTheDefaultBranch_HaltsBeforeAnyStepRuns()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        await OriginWithDefaultAsync(ctx);
        await Git(ctx.Repo, "checkout", "-q", "-b", "topic");
        await File.WriteAllTextAsync(Path.Combine(ctx.Repo, "topic.txt"), "not on main\n");
        await Git(ctx.Repo, "add", ".");
        await Git(ctx.Repo, "commit", "-q", "-m", "topic work");
        var (cardId, id) = await ReadyCardAsync(ctx);
        await Git(ctx.Repo, "branch", $"aiboard/{id}-claims", "topic");

        var result = await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        Assert.Contains("not on main", result.ErrorDetail);
        Assert.Equal("Error", (await ctx.Board.GetCardAsync(cardId, ct)).ColumnId);
        Assert.Empty((await ctx.Steps.GetCurrentStepAsync(id, ct))!.Attempts);
    }

    [Fact]
    public async Task StepLoop_TheCommitIsAlreadySavedWhenThePushReachesOrigin()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var origin = await AddOriginAsync(ctx);
        var (cardId, id) = await ReadyCardAsync(ctx);
        // The push waits inside origin's pre-receive hook until the test has looked at the database.
        var hook = Path.Combine(origin, "hooks", "pre-receive");
        await File.WriteAllTextAsync(hook,
            "#!/bin/sh\ntouch \"$GIT_DIR/pushing\"\nwhile [ ! -f \"$GIT_DIR/proceed\" ]; do sleep 1; done\nexit 0\n", ct);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var run = Task.Run(() => ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct));
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(90);
            while (!File.Exists(Path.Combine(origin, "pushing")) && DateTime.UtcNow < deadline && !run.IsCompleted)
                await Task.Delay(100, ct);
            Assert.True(File.Exists(Path.Combine(origin, "pushing")), "the push never reached origin");

            var attempt = (await ctx.Steps.GetStepsAsync(id, false, ct))[0].Attempts.Single();
            Assert.Equal(StepStatus.Running, attempt.Status); // the result is not written yet
            Assert.NotNull(attempt.CommitSha);                // but the commit already is
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(origin, "proceed"), "", ct);
        }
        await run;
    }

    [Fact]
    public async Task StepLoop_NoChangeAttemptAfterAPushedRejectedOne_MovesTheRemoteBackToTheBase()
    {
        var agent = new DeleteOutputExecutor();
        var ctx = await TryCreateAsync(inner => { agent.Inner = inner; return agent; });
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var origin = await AddOriginAsync(ctx);
        var (cardId, id) = await TwoStepCardAsync(ctx, firstNeedsOwner: true);
        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct); // step 1 presented (owner flag), pushed
        var branch = (await Git(ctx.Repo, "for-each-ref", "--format=%(refname:short)", "refs/heads/aiboard/")).Trim();
        var first = (await ctx.Steps.GetStepsAsync(id, false, ct))[0].Attempts.Single();
        Assert.Equal(first.CommitSha, (await Git(origin, "rev-parse", branch)).Trim());
        Assert.True(await ctx.Steps.RejectAsync(first.Id, "owner", "not like this", ct));
        await ctx.Board.MoveCardToColumnAsync(cardId, "Steps", ct);
        agent.Delete = true;

        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);

        var second = (await ctx.Steps.GetStepsAsync(id, false, ct))[0].Attempts.Last();
        Assert.Equal(2, second.N);
        Assert.Null(second.CommitSha);
        Assert.Equal(first.BaseSha, (await Git(origin, "rev-parse", branch)).Trim()); // the rejected commit is off the remote
        Assert.Contains(second.Callouts, c => c.Level == "NOTE");
        Assert.DoesNotContain(second.Callouts, c => c.Level == "BLOCKER");
    }

    /// <summary>Runs the stub agent, then (when asked) removes what it wrote, so the attempt changes nothing.</summary>
    private sealed class DeleteOutputExecutor : IAgentExecutor
    {
        public IAgentExecutor Inner { get; set; } = null!;
        public bool Delete { get; set; }

        public async Task<AgentResult> ExecuteAsync(AgentExecutionContext context, CancellationToken cancellationToken)
        {
            var result = await Inner.ExecuteAsync(context, cancellationToken);
            var dir = Path.Combine(context.WorkspacePath, "stub-steps");
            if (Delete && Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            return result;
        }
    }

    [Fact]
    public async Task StepLoop_UnexpectedWorktreeChanges_AreStashedNotLostOrCommitted()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var cardId = await ctx.Board.CreateCardAsync(new CreateCardRequest("Stash", ""), ct);
        var id = long.Parse(cardId);
        await ctx.Steps.ProposeContractAsync(id, [
            new StepSpec("One", ["shall create stub-steps/1.txt"], "test -f stub-steps/1.txt", "", false),
            new StepSpec("Two", ["shall create stub-steps/2.txt"], "test -f stub-steps/2.txt", "", false),
        ], ct);
        await ctx.Steps.SetContractStatusAsync(id, "approved", ct);
        await ctx.Board.MoveCardToColumnAsync(cardId, "Steps", ct);
        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);

        var worktree = (await Git(ctx.Repo, "worktree", "list", "--porcelain")).Split('\n')
            .Where(l => l.StartsWith("worktree ")).Select(l => l["worktree ".Length..].Trim()).Last();
        await File.WriteAllTextAsync(Path.Combine(worktree, "owner-edit.txt"), "keep me\n");

        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);

        Assert.Contains("aiboard: changes found before step 2 attempt 1", await Git(ctx.Repo, "stash", "list"));
        var branch = (await Git(ctx.Repo, "for-each-ref", "--format=%(refname:short)", "refs/heads/aiboard/")).Trim();
        Assert.DoesNotContain("owner-edit.txt", await Git(ctx.Repo, "log", "--name-only", "--format=", "main.." + branch));
    }

    [Fact]
    public async Task StepLoop_TokenStagedButWorkingCopyClean_NothingIsStashed_CardToError()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var token = "sk-test-" + Guid.NewGuid().ToString("N");
        SecretRedactor.Register(token);
        var cardId = await ctx.Board.CreateCardAsync(new CreateCardRequest("Staged leak", ""), ct);
        var id = long.Parse(cardId);
        await ctx.Steps.ProposeContractAsync(id, [
            new StepSpec("One", ["shall create stub-steps/1.txt"], "test -f stub-steps/1.txt", "", false),
            new StepSpec("Two", ["shall create stub-steps/2.txt"], "test -f stub-steps/2.txt", "", false),
        ], ct);
        await ctx.Steps.SetContractStatusAsync(id, "approved", ct);
        await ctx.Board.MoveCardToColumnAsync(cardId, "Steps", ct);
        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);

        var worktree = (await Git(ctx.Repo, "worktree", "list", "--porcelain")).Split('\n')
            .Where(l => l.StartsWith("worktree ")).Select(l => l["worktree ".Length..].Trim()).Last();
        // The token is in the INDEX; the working file has been cleaned. A scan of working files alone sees nothing.
        var leak = Path.Combine(worktree, "staged-leak.txt");
        await File.WriteAllTextAsync(leak, token);
        await Git(worktree, "add", "staged-leak.txt");
        await File.WriteAllTextAsync(leak, "clean now\n");

        var result = await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        Assert.Equal("", (await Git(ctx.Repo, "stash", "list")).Trim()); // nothing was stashed: the token never reached an object
        Assert.Equal("Error", (await ctx.Board.GetCardAsync(cardId, ct)).ColumnId);
        Assert.DoesNotContain(token, result.ErrorDetail ?? "");
    }

    [Fact]
    public async Task StepLoop_JsonEscapedTokenInStepResultVerdict_StopsTheAttempt_NothingStored()
    {
        var token = "sk-test-" + Guid.NewGuid().ToString("N");
        SecretRedactor.Register(token);
        var ctx = await TryCreateAsync(inner => new RewriteStepResultExecutor(inner, "\\u0073" + token[1..]));
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var (cardId, id) = await ReadyCardAsync(ctx);

        var result = await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        Assert.Equal("Error", (await ctx.Board.GetCardAsync(cardId, ct)).ColumnId);
        var step = (await ctx.Steps.GetStepsAsync(id, false, ct))[0];
        Assert.All(step.Attempts, a =>
        {
            Assert.DoesNotContain(token, a.Verdict ?? "");
            Assert.All(a.Callouts, c => Assert.DoesNotContain(token, c.Text));
        });
        Assert.All(await ctx.Events.ListAsync(cardId, ct), e => Assert.DoesNotContain(token, e.Body ?? ""));
    }

    /// <summary>Runs the stub agent, then rewrites its step-result.json with a verdict that hides the token behind a JSON escape.</summary>
    private sealed class RewriteStepResultExecutor(IAgentExecutor inner, string escapedToken) : IAgentExecutor
    {
        public async Task<AgentResult> ExecuteAsync(AgentExecutionContext context, CancellationToken cancellationToken)
        {
            var result = await inner.ExecuteAsync(context, cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(context.WorkspacePath, ".aiboard", "step-result.json"),
                "{\"verdict\":\"done " + escapedToken + "\",\"callouts\":[]}", cancellationToken);
            return result;
        }
    }

    [Fact]
    public async Task StepLoop_FailingCheck_IsPresentedNotAccepted()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;

        var cardId = await ctx.Board.CreateCardAsync(new CreateCardRequest("Bad check", ""), ct);
        var id = long.Parse(cardId);
        await ctx.Steps.ProposeContractAsync(id, [
            new StepSpec("Make a file", ["shall exist"], "test -f not-created.txt", "", false),
        ], ct);
        await ctx.Board.MoveCardToColumnAsync(cardId, "Steps", ct);

        Assert.Equal(AgentOutcome.NEEDS_INFO, (await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct)).Outcome);
        var attempt = (await ctx.Steps.GetCurrentStepAsync(id, ct))!.Attempts.Single();
        Assert.Equal("fail", attempt.CheckStatus);
        Assert.Equal(StepStatus.Presented, attempt.Status);
        Assert.False(attempt.AutoAccepted);
        Assert.Equal("Step Review", (await ctx.Board.GetCardAsync(cardId, ct)).ColumnId);
    }

    [Fact]
    public async Task StepLoop_AgentQuestions_FailAttemptAndWaitForOwner()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;

        var cardId = await ctx.Board.CreateCardAsync(new CreateCardRequest("Unclear", ""), ct);
        var id = long.Parse(cardId);
        await ctx.Steps.ProposeContractAsync(id, [new StepSpec("Do it", ["shall work"], null, "", false)], ct);
        await ctx.Board.MoveCardToColumnAsync(cardId, "Steps", ct);
        ctx.Agent.NextOutcome = AgentOutcome.NEEDS_INFO;

        Assert.Equal(AgentOutcome.NEEDS_INFO, (await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct)).Outcome);
        var step = (await ctx.Steps.GetCurrentStepAsync(id, ct))!;
        Assert.Equal(StepStatus.Failed, step.Status);
        Assert.Contains("questions", step.Attempts.Single().Verdict);
        Assert.Equal("Step Review", (await ctx.Board.GetCardAsync(cardId, ct)).ColumnId);

        // Stored as structured owner questions tied to the failed attempt; legacy recommendations become options.
        var asked = await ctx.Questions.GetOpenAsync(id, ct);
        Assert.Equal(2, asked.Count);
        Assert.All(asked, q => Assert.Equal(step.Attempts.Single().Id, q.AttemptId));
        Assert.Equal("Steps", asked[0].ReturnColumn);
        Assert.Equal(["Small", "Medium", "Large"], asked[0].Options.Select(o => o.Label));
        Assert.All(asked[0].Options, o => Assert.Null(o.MoveTo));
    }

    [Fact]
    public async Task CodeReview_AddsFixSteps_LoopsBack_ThenPasses_AndKeepsTheBranch()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;

        var cardId = await ctx.Board.CreateCardAsync(new CreateCardRequest("Reviewed work", "One step."), ct);
        var id = long.Parse(cardId);
        await ctx.Steps.ProposeContractAsync(id, [
            new StepSpec("Add the greeting file", ["shall create stub-steps/1.txt"], "test -f stub-steps/1.txt", "", false),
        ], ct);
        await ctx.Board.MoveCardToColumnAsync(cardId, "Steps", ct);
        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct); // step 1 auto-accepted
        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct); // nothing left → Ready for Code Review
        Assert.Equal("Ready for Code Review", (await ctx.Board.GetCardAsync(cardId, ct)).ColumnId);

        // Round 1: review finds a problem → fix step F-1, card back in the step loop.
        var review1 = await ctx.Agents.ExecuteAsync(cardId, "x", ctx.Repo, ct);
        Assert.Equal(AgentOutcome.COMPLETE, review1.Outcome);
        Assert.Equal("Steps", (await ctx.Board.GetCardAsync(cardId, ct)).ColumnId);
        var fix = (await ctx.Steps.GetStepsAsync(id, false, ct)).Last();
        Assert.Equal(("F-1", "fix", 1, StepStatus.Queued), (fix.Label, fix.Kind, fix.ReworkRound, fix.Status));
        var history = await ctx.Events.ListAsync(cardId, ct);
        Assert.Contains(history, e => e.Kind == CardEventKind.StepLoop && e.Step == "rework"
            && e.Body.Contains("Code review round 1 found 1 problem(s)") && e.Body.Contains("F-1: Add the review fix file"));
        // Run output is not a board comment.
        Assert.DoesNotContain(await ctx.Board.GetCardCommentsAsync(cardId, ct), c => c.Body.Contains("Code review round"));

        // The review stage (discard) must not delete the branch holding the accepted step.
        var branch = (await Git(ctx.Repo, "for-each-ref", "--format=%(refname:short)", "refs/heads/aiboard/")).Trim();
        Assert.NotEmpty(branch);
        Assert.Contains("Step 1:", await Git(ctx.Repo, "log", "--format=%s", branch));

        // The fix runs like any step, then review round 2 passes → Tested.
        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);
        await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);
        Assert.Equal("Ready for Code Review", (await ctx.Board.GetCardAsync(cardId, ct)).ColumnId);
        var review2 = await ctx.Agents.ExecuteAsync(cardId, "x", ctx.Repo, ct);
        Assert.Equal(AgentOutcome.COMPLETE, review2.Outcome);
        Assert.Equal("Tested", (await ctx.Board.GetCardAsync(cardId, ct)).ColumnId);
        Assert.Equal(1, await ctx.Steps.GetReworkRoundAsync(id, ct));

        var log = (await Git(ctx.Repo, "log", "--format=%s", "main.." + branch)).Trim().Split('\n').Select(l => l.Trim());
        Assert.Equal(["Step F-1: Add the review fix file", "Step 1: Add the greeting file"], log);
    }

    [Fact]
    public async Task CodeReview_AfterMaxRounds_AsksTheOwnerInsteadOfAddingMoreFixes()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;

        var cardId = await ctx.Board.CreateCardAsync(new CreateCardRequest("Endless review", ""), ct);
        var id = long.Parse(cardId);
        for (var i = 0; i < AgentRunner.MaxReworkRounds; i++)
            await ctx.Steps.AppendFixRoundAsync(id, [new StepSpec($"Old fix {i}", ["shall"], null, "", false)], ct);
        await ctx.Board.MoveCardToColumnAsync(cardId, "Ready for Code Review", ct);

        var result = await ctx.Agents.ExecuteAsync(cardId, "x", ctx.Repo, ct);
        Assert.Equal(AgentOutcome.NEEDS_INFO, result.Outcome);
        Assert.Contains("after 3 rounds", Assert.Single(result.Questions!).Context);
        Assert.Equal("Review Questions", (await ctx.Board.GetCardAsync(cardId, ct)).ColumnId);
        Assert.Equal(3, (await ctx.Steps.GetStepsAsync(id, false, ct)).Count); // nothing appended

        // The owner question is orchestrator-authored: "Accept as it is" may move the card to final approval.
        var q = Assert.Single(await ctx.Questions.GetOpenAsync(id, ct));
        Assert.Equal("Code review", q.Header);
        Assert.Equal("Ready for Code Review", q.ReturnColumn);
        Assert.Equal([("Accept as it is", "Tested"), ("Send back to code review", (string?)null)], q.Options.Select(o => (o.Label, o.MoveTo)));
    }

    // ── helpers ──────────────────────────────────────────────────────────

    private CardClaimGuard Guard(Ctx ctx) =>
        new(new TaskBoard.Board.Claims.PgCardClaims(_ds!), CardClaimGuardTests.Identity, NullLogger<CardClaimGuard>.Instance);

    internal static WorkflowConfig LoadWorkflow()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "workflow.steps.json"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var config = JsonSerializer.Deserialize<WorkflowConfig>(
            File.ReadAllText(Path.Combine(dir!.FullName, "workflow.steps.json")),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!;
        Assert.Empty(WorkflowConfigValidator.Validate(config));
        config.ConfigDirectory = dir.FullName;
        return config;
    }

    private static async Task<string> Git(string cwd, params string[] args)
    {
        var (exit, stdout, stderr) = await GitWorkspaceManager.RunGitAsync(cwd, args, CancellationToken.None);
        Assert.True(exit == 0, stderr);
        return stdout;
    }

    private static void TryDelete(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal); // git object files are read-only
            Directory.Delete(dir, recursive: true);
        }
        catch { /* temp dir; best effort */ }
    }
}
