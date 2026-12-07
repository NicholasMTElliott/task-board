using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Board.Artifacts;
using TaskBoard.Board.Steps;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Configuration;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;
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

    private static string ConnectionString =>
        Environment.GetEnvironmentVariable("TASKBOARD_TEST_PG_CONNECTION")
        ?? "Host=localhost;Port=5432;Database=aiboard;Username=aiboard;Password=aiboard;Include Error Detail=true";

    private sealed record Ctx(StepLoopRunner Runner, DbTaskBoardClient Board, PgStepStore Steps, StubAgentExecutor Agent,
        string Repo, List<string> CheckCommands);

    private async Task<Ctx?> TryCreateAsync()
    {
        try
        {
            _ds ??= NpgsqlDataSource.Create(ConnectionString);
            await using (var cmd = _ds.CreateCommand("SELECT 1 FROM task_step LIMIT 1"))
                await cmd.ExecuteScalarAsync();
        }
        catch
        {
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
        var resolver = new AgentExecutorResolver(new Dictionary<string, IAgentExecutor> { ["docker-claude-cli"] = agent });
        var git = new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance, Path.Combine(root, "worktrees"));

        var commands = new List<string>();
        var checks = new StepCheckRunner(new StepLoopOptions(), new FakeTenant(), NullLogger<StepCheckRunner>.Instance)
        {
            // Fake docker: the check is "test -f X"; evaluate it inside the clean checkout (cwd).
            Run = (exe, args, cwd, timeout, ct) =>
            {
                var command = args[^1];
                commands.Add(command);
                var file = command.Replace("test -f ", "").Trim();
                return Task.FromResult(File.Exists(Path.Combine(cwd, file))
                    ? (0, "ok", "")
                    : (1, "", $"missing {file}"));
            },
        };

        var runner = new StepLoopRunner(board, resolver, new TaskFileManager(NullLogger<TaskFileManager>.Instance), git, config,
            steps, new FileArtifactStore(Path.Combine(root, "artifacts")), checks, NullLogger<StepLoopRunner>.Instance);
        return new Ctx(runner, board, steps, agent, repo, commands);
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

        // Step 1: unflagged, check passes → accepted automatically, card back in Steps.
        var r1 = await ctx.Runner.ExecuteAsync(cardId, "x", ctx.Repo, ct);
        Assert.Equal(AgentOutcome.COMPLETE, r1.Outcome);
        Assert.Equal("Steps", (await ctx.Board.GetCardAsync(cardId, ct)).ColumnId);
        var s1 = (await ctx.Steps.GetStepsAsync(id, false, ct))[0];
        Assert.Equal(StepStatus.Accepted, s1.Status);
        var a1 = Assert.Single(s1.Attempts);
        Assert.True(a1.AutoAccepted);
        Assert.Equal("pass", a1.CheckStatus);
        Assert.Equal(1, a1.FilesChanged);
        Assert.Equal(["diff", "image", "markdown", "log"], a1.Evidence.Select(e => e.Kind));
        Assert.Equal(0, a1.Evidence.Single(e => e.Kind == "image").CriterionIndex);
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
    }

    // ── helpers ──────────────────────────────────────────────────────────

    private static WorkflowConfig LoadWorkflow()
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

    private sealed class FakeTenant : ITenantIdentifier
    {
        public string Value => "db:test";
        public string Provider => "db";
        public string ShortHash => "deadbeef";
    }
}
