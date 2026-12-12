using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Board;
using TaskBoard.Board.Artifacts;
using TaskBoard.Board.Events;
using TaskBoard.Board.Sections;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;
using TaskBoard.Worker.Tests.Helpers;
using static TaskBoard.Worker.Tests.Helpers.TestGitHelper;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// P3-3: what happens to a step's web tool calls after its container is gone (real Postgres with V42; returns early when the DB
/// is down). The executor is a fake that leaves an export in the step's <see cref="ToolRun"/>, as the real one does.
/// </summary>
public class ToolIngestTests : IAsyncLifetime
{
    private const string A = "Ready for Research";
    private const string Review = "Research Review";

    private NpgsqlDataSource? _ds;
    private readonly string _project = "tools-" + Guid.NewGuid().ToString("N")[..10];
    private ProjectKey Key => new(_project);
    private readonly List<string> _dirs = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_ds is not null)
        {
            await using (var cmd = _ds.CreateCommand("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1"))
            {
                cmd.Parameters.AddWithValue(_project);
                await cmd.ExecuteNonQueryAsync();
            }
            await _ds.DisposeAsync();
        }
        foreach (var d in _dirs)
        {
            try { Directory.Delete(d, recursive: true); } catch { /* best effort */ }
            try { Directory.Delete(d + "-worktrees", recursive: true); } catch { /* best effort */ }
        }
    }

    private async Task<bool> TryConnectAsync()
    {
        try
        {
            _ds = NpgsqlDataSource.Create(TestDatabase.ConnectionString);
            await using var cmd = _ds.CreateCommand("SELECT count(*) FROM tool_call");
            await cmd.ExecuteScalarAsync();
            return true;
        }
        catch (Exception e)
        {
            TestDb.FailIfRequired(e);
            return false;
        }
    }

    // ── fakes ────────────────────────────────────────────────────────────────

    private sealed class Researcher : IAgentExecutor
    {
        public ToolRun? Seen { get; private set; }
        public Func<ToolRun, ToolExport?>? Leave { get; set; }
        public Exception? Throw { get; set; }
        public string? WorkspaceHeld { get; private set; }

        public Task<AgentResult> ExecuteAsync(AgentExecutionContext ctx, CancellationToken ct)
        {
            Seen = ctx.Tools;
            WorkspaceHeld = ctx.WorkspacePath;
            if (ctx.Tools is { } run && Leave?.Invoke(run) is { } export) run.AddExport(export);
            if (Throw is not null) throw Throw;
            return Task.FromResult(new AgentResult(AgentOutcome.COMPLETE, "Found pages.",
                Section: new SectionUpdate(SectionUpdateStrategy.Replace, "Research notes.")));
        }
    }

    private sealed class FakeDocker
    {
        public List<string[]> Calls { get; } = [];
        public ProcessRunnerDelegate Runner => (exe, args, wd, timeout, ct, stdin, remove, name, inactivity) =>
        {
            lock (Calls) Calls.Add(args);
            return Task.FromResult((0, "", ""));
        };
    }

    private static WorkflowConfig Config()
    {
        var researcher = new WorkflowRole("claude-haiku-4-5", "You research.", [], Provider: "docker-claude-cli",
            BuiltInTools: ["Read", "Grep"], Tools: new RoleTools(["web_search", "web_fetch"], new Dictionary<string, int> { ["web_fetch"] = 4 }));
        return new WorkflowConfig(
            States: new Dictionary<string, WorkflowState>
            {
                [A] = new(A, null, "agent_run", null,
                    new Dictionary<string, TransitionTarget>
                    {
                        ["COMPLETE"] = TransitionTarget.ForColumn(Review),
                        ["NEEDS_INFO"] = TransitionTarget.ForColumn("Error"),
                        ["ERROR"] = TransitionTarget.ForColumn("Error"),
                    },
                    GitBehavior: "discard",
                    Steps: [new WorkflowStep("research", "researcher", TaskPrompt: "Look it up: {TaskName}", Section: "research", Untrusted: true)]),
                [Review] = new(Review, null, "manual_gate", null, new Dictionary<string, TransitionTarget>()),
                ["Error"] = new("Error", null, "holding", null, new Dictionary<string, TransitionTarget>()),
            },
            Roles: new Dictionary<string, WorkflowRole> { ["researcher"] = researcher });
    }

    private sealed record Rig(DbTaskBoardClient Board, PgCardEvents Events, Researcher Executor, FakeDocker Docker, FileArtifactStore Artifacts, ToolCallIngest Ingest, string Repo, AgentRunner Runner);

    private Rig Build()
    {
        var root = Path.Combine(Path.GetTempPath(), "aiboard-toolingest-" + Guid.NewGuid().ToString("N")[..8]);
        var repo = Path.Combine(root, "repo");
        Directory.CreateDirectory(repo);
        _dirs.Add(repo);
        _dirs.Add(root);
        InitGitRepo(repo);

        var options = Options.Create(new DbBoardOptions { Project = _project });
        var board = new DbTaskBoardClient(_ds!, options, NullLogger<DbTaskBoardClient>.Instance);
        var sections = new PgCardSections(_ds!, options, NullLogger<PgCardSections>.Instance);
        var events = new PgCardEvents(_ds!, options);
        var runStore = new PgRunStore(_ds!, Key, NullLogger<PgRunStore>.Instance);
        var executor = new Researcher();
        var docker = new FakeDocker();
        var artifacts = new FileArtifactStore(Path.Combine(root, "artifacts"));
        var gateway = new ToolGatewayClient(Options.Create(new ToolGatewayOptions()), NullLogger<ToolGatewayClient>.Instance, docker.Runner);
        var ingest = new ToolCallIngest(_ds!, Key, artifacts, gateway, NullLogger<ToolCallIngest>.Instance);
        var identity = new AgentIdentity("Proof", "HOST");
        var config = Config();
        var runner = new AgentRunner(
            board, AgentExecutorResolver.ForSingleExecutor(executor),
            new TaskFileManager(NullLogger<TaskFileManager>.Instance),
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            config, new DbCrossReferenceResolver(_ds!, options), identity,
            new UpdateFileProcessor(board, config, identity, NullLogger<UpdateFileProcessor>.Instance, cardEvents: events),
            runStore,
            new ImageDownloader(NSubstitute.Substitute.For<IHttpClientFactory>(), NullLogger<ImageDownloader>.Instance),
            Key, NullLogger<AgentRunner>.Instance,
            cardEvents: events, cardSections: sections, toolIngest: ingest);
        return new Rig(board, events, executor, docker, artifacts, ingest, repo, runner);
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));

    private static ToolCallLine CallLine(string container, string tool, string args, string verdict = "allowed", string? reason = null,
        int status = 200, int bytes = 12345, string? sha = null, string? finalUrl = null, string? marker = null, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), DateTimeOffset.UtcNow, "run-x", container, 42, tool, args, verdict, reason, status, bytes, sha, finalUrl, marker);

    private async Task<long> CountAsync(string sql, params object[] args)
    {
        await using var cmd = _ds!.CreateCommand(sql);
        foreach (var a in args) cmd.Parameters.AddWithValue(a);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private async Task<(string Id, string Column)> NewCardAsync(Rig rig, string brief = "Find out how audit logging works. See https://docs.example.com/audit and https://docs.example.com/audit#x.")
    {
        var id = await rig.Board.CreateCardAsync(new CreateCardRequest("Research audit logs", brief, TargetColumn: A), CancellationToken.None);
        return (id, A);
    }

    // ── the proof ────────────────────────────────────────────────────────────

    [Fact]
    public async Task CallsAreStored_TextsKeptBySha_OneUntrustedSummaryEvent_AndTheGatewayIsToldToForget()
    {
        if (!await TryConnectAsync()) return;
        var rig = Build();
        var page = Encoding.UTF8.GetBytes("Page text with a § sign.");
        var sha = Sha(page);
        string? container = null;
        rig.Executor.Leave = run => ToolExportOf(run, c => container = c, sha, page);
        var (card, _) = await NewCardAsync(rig);

        var result = await rig.Runner.ExecuteAsync(card, _project, rig.Repo, CancellationToken.None);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal(Review, (await rig.Board.GetCardAsync(card, CancellationToken.None)).ColumnId);

        // what the executor was given: the role's tools and budgets, the brief's URLs (canonical, once), the run's own id
        var run = rig.Executor.Seen!;
        Assert.Equal(["web_search", "web_fetch"], run.Allow);
        Assert.Equal((10, 4), (run.BudgetSearch, run.BudgetFetch));
        Assert.Equal(["https://docs.example.com/audit"], run.Seeds);
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM agent_run WHERE project_id = $1 AND run_id = $2", _project, run.RunId));
        // an isolated workspace, not a repo checkout
        Assert.Contains(GitWorkspaceManager.IsolatedRunDir, rig.Executor.WorkspaceHeld);

        // rows
        await using (var cmd = _ds!.CreateCommand("SELECT tool, args->>'value', verdict, reason, status, bytes, text_sha, run_id, container FROM tool_call WHERE card_id = $1 AND project_id = $2 ORDER BY created_at_utc, tool"))
        {
            cmd.Parameters.AddWithValue(long.Parse(card));
            cmd.Parameters.AddWithValue(_project);
            await using var r = await cmd.ExecuteReaderAsync();
            var rows = new List<(string Tool, string Arg, string Verdict, string? Reason, int Status, int Bytes, string? Sha, string Run, string Container)>();
            while (await r.ReadAsync())
                rows.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetInt32(4), r.GetInt32(5), r.IsDBNull(6) ? null : r.GetString(6), r.GetString(7), r.GetString(8)));
            Assert.Equal(3, rows.Count);
            Assert.Contains(rows, x => x is { Tool: "web_fetch", Verdict: "allowed", Status: 200, Bytes: 12345 } && x.Sha == sha && x.Arg == "https://docs.example.com/audit");
            Assert.Contains(rows, x => x is { Tool: "web_search", Verdict: "allowed" } && x.Arg == "postgres listen");
            Assert.Contains(rows, x => x is { Tool: "web_fetch", Verdict: "denied", Reason: "no provenance" });
            Assert.All(rows, x => { Assert.Equal(run.RunId, x.Run); Assert.Equal(container, x.Container); });
        }

        // the text is in the artifact store under its sha
        var stored = Path.Combine(rig.Artifacts.Root, sha[..2], sha);
        Assert.True(File.Exists(stored), stored);
        Assert.Equal(page, await File.ReadAllBytesAsync(stored));

        // exactly one summary event, plain text, flagged untrusted
        await using (var cmd = _ds!.CreateCommand("SELECT body, untrusted, step_name, run_id FROM card_event WHERE card_id = $1 AND kind = 'tool'"))
        {
            cmd.Parameters.AddWithValue(long.Parse(card));
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            var body = r.GetString(0);
            Assert.True(r.GetBoolean(1));
            Assert.Equal("research", r.GetString(2));
            Assert.Equal(run.RunId, r.GetString(3));
            Assert.Contains("Web tools: 3 call(s), 2 allowed, 1 denied.", body);
            Assert.Contains("web_fetch https://docs.example.com/audit -> 200, 12,345 chars", body);
            Assert.Contains("web_search \"postgres listen\" -> ", body);
            Assert.Contains("web_fetch https://invented.example.com/ denied (no provenance)", body);
            Assert.False(await r.ReadAsync());
        }
        // and it never reaches a later agent's history
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM card_event WHERE card_id = $1 AND kind = 'tool' AND NOT untrusted", long.Parse(card)));

        // the gateway was told to forget the container, after the rows were in
        Assert.Contains(rig.Docker.Calls, c => c.SequenceEqual(["exec", "aiboard-tool-gw", "/app/aiboard-tool-gw", "export", "--ack", container!]));
        Assert.Empty(run.Exports);
    }

    private ToolExport ToolExportOf(ToolRun run, Action<string> container, string sha, byte[] page)
    {
        var name = "aiboard-run-test-" + Guid.NewGuid().ToString("N")[..8];
        container(name);
        return new ToolExport(name,
        [
            CallLine(name, "web_fetch", "https://docs.example.com/audit", sha: sha),
            CallLine(name, "web_search", "postgres listen", bytes: 900),
            CallLine(name, "web_fetch", "https://invented.example.com/", verdict: "denied", reason: "no provenance", status: 0, bytes: 0),
        ],
        new Dictionary<string, byte[]> { [sha] = page }, 0);
    }

    [Fact]
    public async Task ARunThatFails_IsStillIngested_AndItsFailureStands()
    {
        if (!await TryConnectAsync()) return;
        var rig = Build();
        rig.Executor.Leave = run => new ToolExport("aiboard-run-fail", [CallLine("aiboard-run-fail", "web_search", "something")], new Dictionary<string, byte[]>(), 0);
        rig.Executor.Throw = new TimeoutException("the agent took too long");
        var (card, _) = await NewCardAsync(rig);

        var result = await rig.Runner.ExecuteAsync(card, _project, rig.Repo, CancellationToken.None);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        Assert.Contains("too long", result.ErrorDetail);
        Assert.Equal("Error", (await rig.Board.GetCardAsync(card, CancellationToken.None)).ColumnId);
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM tool_call WHERE card_id = $1", long.Parse(card)));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM card_event WHERE card_id = $1 AND kind = 'tool'", long.Parse(card)));
    }

    [Fact]
    public async Task ACredentialInTheCalls_FailsTheRun_KeepsNoPageText_AndStoresOnlyTheRedactedLog()
    {
        if (!await TryConnectAsync()) return;
        var rig = Build();
        const string registered = "registered-credential-0123456789abcdef";
        SecretRedactor.Register(registered);
        var page = Encoding.UTF8.GetBytes("page text that must not be kept");
        var sha = Sha(page);
        rig.Executor.Leave = run => new ToolExport("aiboard-run-leak",
        [
            CallLine("aiboard-run-leak", "web_fetch", "https://docs.example.com/audit", sha: sha),
            CallLine("aiboard-run-leak", "web_search", "query with " + registered),
        ], new Dictionary<string, byte[]> { [sha] = page }, 0);
        var (card, _) = await NewCardAsync(rig);

        var result = await rig.Runner.ExecuteAsync(card, _project, rig.Repo, CancellationToken.None);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        Assert.Equal("Error", (await rig.Board.GetCardAsync(card, CancellationToken.None)).ColumnId);
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM tool_call WHERE card_id = $1 AND args::text LIKE '%' || $2 || '%'", long.Parse(card), registered));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM tool_call WHERE card_id = $1 AND args->>'value' = 'query with [REDACTED]'", long.Parse(card)));
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM card_event WHERE card_id = $1 AND body LIKE '%' || $2 || '%'", long.Parse(card), registered));
        Assert.False(File.Exists(Path.Combine(rig.Artifacts.Root, sha[..2], sha)), "no page text is kept from a run that leaked");
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM card_event WHERE card_id = $1 AND kind = 'tool' AND outcome = 'leak'", long.Parse(card)));
    }

    [Fact]
    public async Task TheGatewaysLeakMarker_FailsTheRun()
    {
        if (!await TryConnectAsync()) return;
        var rig = Build();
        rig.Executor.Leave = run => new ToolExport("aiboard-run-marker",
            [CallLine("aiboard-run-marker", "web_fetch", "(withheld)", verdict: "denied", reason: "leak", status: 0, bytes: 0, marker: ToolCallLine.LeakMarker)],
            new Dictionary<string, byte[]>(), 0);
        var (card, _) = await NewCardAsync(rig);

        var result = await rig.Runner.ExecuteAsync(card, _project, rig.Repo, CancellationToken.None);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        Assert.Equal("Error", (await rig.Board.GetCardAsync(card, CancellationToken.None)).ColumnId);
    }

    [Fact]
    public async Task IngestingTheSameCallsTwice_AddsNoRows()
    {
        if (!await TryConnectAsync()) return;
        var rig = Build();
        var (card, _) = await NewCardAsync(rig);
        var id = Guid.NewGuid();
        ToolRun NewRun()
        {
            var run = new ToolRun("run-x", _project, long.Parse(card), ["web_fetch"], 1, 1, []);
            run.AddExport(new ToolExport("aiboard-run-twice", [CallLine("aiboard-run-twice", "web_fetch", "https://docs.example.com/a", id: id)], new Dictionary<string, byte[]>(), 0));
            return run;
        }

        var first = await rig.Ingest.IngestAsync(NewRun(), card, CancellationToken.None);
        var second = await rig.Ingest.IngestAsync(NewRun(), card, CancellationToken.None);

        Assert.Equal(1, first.Calls);
        Assert.Equal(1, second.Calls);
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM tool_call WHERE call_id = $1", id));
    }

    [Fact]
    public async Task ARunWithNoToolCalls_WritesNoEvent()
    {
        if (!await TryConnectAsync()) return;
        var rig = Build();
        rig.Executor.Leave = run => new ToolExport("aiboard-run-none", [], new Dictionary<string, byte[]>(), 0);
        var (card, _) = await NewCardAsync(rig);

        var result = await rig.Runner.ExecuteAsync(card, _project, rig.Repo, CancellationToken.None);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM card_event WHERE card_id = $1 AND kind = 'tool'", long.Parse(card)));
    }

    [Fact]
    public async Task AToolCallRow_NeedsItsProjectAndCard_AndGoesWhenTheyDo()
    {
        if (!await TryConnectAsync()) return;
        var rig = Build();
        var (card, _) = await NewCardAsync(rig);
        var run = new ToolRun("run-y", _project, long.Parse(card), ["web_fetch"], 1, 1, []);
        run.AddExport(new ToolExport("aiboard-run-fk", [CallLine("aiboard-run-fk", "web_fetch", "https://docs.example.com/a")], new Dictionary<string, byte[]>(), 0));
        await rig.Ingest.IngestAsync(run, card, CancellationToken.None);
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM tool_call WHERE project_id = $1", _project));

        await using (var del = _ds!.CreateCommand("DELETE FROM board_card WHERE card_id = $1"))
        {
            del.Parameters.AddWithValue(long.Parse(card));
            await del.ExecuteNonQueryAsync();
        }
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM tool_call WHERE project_id = $1", _project)); // cascades with the card
    }

    // ── M1: the audit trail fails closed ─────────────────────────────────────

    private async Task<long> SectionCountAsync(string card) =>
        await CountAsync("SELECT count(*) FROM card_section WHERE card_id = $1 AND section_key = 'research'", long.Parse(card));

    [Fact]
    public async Task ACallLogThatCouldNotBeCollected_FailsTheRun_WritesNoSection_AndSaysSoOnTheCard()
    {
        if (!await TryConnectAsync()) return;
        var rig = Build();
        rig.Executor.Leave = run => { run.ExportFailure = "The tool gateway export failed (exit 1)."; return null; };
        var (card, _) = await NewCardAsync(rig);

        var result = await rig.Runner.ExecuteAsync(card, _project, rig.Repo, CancellationToken.None);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        Assert.Equal("Error", (await rig.Board.GetCardAsync(card, CancellationToken.None)).ColumnId);
        Assert.Equal(0, await SectionCountAsync(card));
        await using var cmd = _ds!.CreateCommand("SELECT body, outcome, untrusted FROM card_event WHERE card_id = $1 AND kind = 'tool'");
        cmd.Parameters.AddWithValue(long.Parse(card));
        await using var r = await cmd.ExecuteReaderAsync();
        Assert.True(await r.ReadAsync());
        Assert.Contains("could not be collected", r.GetString(0));
        Assert.Equal("error", r.GetString(1));
        Assert.True(r.GetBoolean(2));
    }

    [Fact]
    public async Task ACallLogThatCouldNotBeStored_FailsTheRun_Too()
    {
        if (!await TryConnectAsync()) return;
        var rig = Build();
        var page = Encoding.UTF8.GetBytes("page");
        var sha = Sha(page);
        // The artifact store's root is a file: storing a page text fails.
        Directory.CreateDirectory(Path.GetDirectoryName(rig.Artifacts.Root)!);
        File.WriteAllText(rig.Artifacts.Root, "not a folder");
        rig.Executor.Leave = run => new ToolExport("aiboard-run-store", [CallLine("aiboard-run-store", "web_fetch", "https://docs.example.com/audit", sha: sha)],
            new Dictionary<string, byte[]> { [sha] = page }, 0);
        var (card, _) = await NewCardAsync(rig);

        var result = await rig.Runner.ExecuteAsync(card, _project, rig.Repo, CancellationToken.None);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        Assert.Equal("Error", (await rig.Board.GetCardAsync(card, CancellationToken.None)).ColumnId);
        Assert.Equal(0, await SectionCountAsync(card));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM card_event WHERE card_id = $1 AND kind = 'tool' AND outcome = 'error' AND body LIKE '%could not be%'", long.Parse(card)));
        // nothing was acknowledged: the gateway still holds the log
        Assert.DoesNotContain(rig.Docker.Calls, c => c.Contains("--ack"));
    }

    [Fact]
    public async Task AnIncompleteLog_IsAWarningEvent_NotAFailure()
    {
        if (!await TryConnectAsync()) return;
        var rig = Build();
        rig.Executor.Leave = run => new ToolExport("aiboard-run-cut", [CallLine("aiboard-run-cut", "web_search", "q")], new Dictionary<string, byte[]>(), 3, Truncated: true);
        var (card, _) = await NewCardAsync(rig);

        var result = await rig.Runner.ExecuteAsync(card, _project, rig.Repo, CancellationToken.None);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal(1, await SectionCountAsync(card));
        await using var cmd = _ds!.CreateCommand("SELECT body FROM card_event WHERE card_id = $1 AND kind = 'tool' AND outcome = 'warning'");
        cmd.Parameters.AddWithValue(long.Parse(card));
        var body = (string)(await cmd.ExecuteScalarAsync())!;
        Assert.Contains("cut its call log", body);
        Assert.Contains("3 line(s)", body);
    }

    [Fact]
    public async Task ACancelledRun_IsStillIngested_AndStillCancelled()
    {
        if (!await TryConnectAsync()) return;
        var rig = Build();
        rig.Executor.Leave = run => new ToolExport("aiboard-run-cancel", [CallLine("aiboard-run-cancel", "web_search", "q")], new Dictionary<string, byte[]>(), 0);
        rig.Executor.Throw = new OperationCanceledException("shutdown");
        var (card, _) = await NewCardAsync(rig);

        Exception? thrown = null;
        AgentRunResult? result = null;
        try { result = await rig.Runner.ExecuteAsync(card, _project, rig.Repo, CancellationToken.None); }
        catch (Exception ex) { thrown = ex; }

        Assert.True(thrown is OperationCanceledException || result?.Outcome == AgentOutcome.ERROR, "the cancellation was not swallowed into a success");
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM tool_call WHERE card_id = $1", long.Parse(card)));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM card_event WHERE card_id = $1 AND kind = 'tool'", long.Parse(card)));
        Assert.Equal(0, await SectionCountAsync(card));
    }

    [Fact]
    public async Task ALostClaim_StillCopiesTheCalls_AndWritesNoEventOnTheClaimlessCard()
    {
        if (!await TryConnectAsync()) return;
        var rig = Build();
        rig.Executor.Leave = run => new ToolExport("aiboard-run-claim", [CallLine("aiboard-run-claim", "web_search", "q")], new Dictionary<string, byte[]>(), 0);
        rig.Executor.Throw = new TaskBoard.Board.Claims.ClaimLostException(1);
        var (card, _) = await NewCardAsync(rig);

        Exception? thrown = null;
        AgentRunResult? result = null;
        try { result = await rig.Runner.ExecuteAsync(card, _project, rig.Repo, CancellationToken.None); }
        catch (Exception ex) { thrown = ex; }

        Assert.True(thrown is OperationCanceledException || result is not null);
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM tool_call WHERE card_id = $1", long.Parse(card)));
        Assert.Equal(0, await SectionCountAsync(card));
        Assert.NotEqual(Review, (await rig.Board.GetCardAsync(card, CancellationToken.None)).ColumnId); // no transition on a lost claim
    }

    // ── M4: seeds only from a brief a person wrote ───────────────────────────

    [Fact]
    public async Task AnAgentCreatedCard_GetsNoSeeds_AnOwnerCardDoes()
    {
        if (!await TryConnectAsync()) return;
        var rig = Build();
        var agentBoard = new DbTaskBoardClient(_ds!,
            Options.Create(new DbBoardOptions { Project = _project, CreatedKind = "agent" }), NullLogger<DbTaskBoardClient>.Instance);
        var brief = "Read https://docs.example.com/audit please.";
        var generated = await agentBoard.CreateCardAsync(new CreateCardRequest("Generated task", brief, TargetColumn: A), CancellationToken.None);
        var owned = await rig.Board.CreateCardAsync(new CreateCardRequest("Owner task", brief, TargetColumn: A), CancellationToken.None);

        Assert.Equal("agent", (await rig.Board.GetCardAsync(generated, CancellationToken.None)).CreatedKind);
        Assert.Equal("owner", (await rig.Board.GetCardAsync(owned, CancellationToken.None)).CreatedKind);

        await rig.Runner.ExecuteAsync(generated, _project, rig.Repo, CancellationToken.None);
        Assert.Empty(rig.Executor.Seen!.Seeds);

        await rig.Runner.ExecuteAsync(owned, _project, rig.Repo, CancellationToken.None);
        Assert.Equal(["https://docs.example.com/audit"], rig.Executor.Seen!.Seeds);
    }

    // ── M1: the startup sweep ────────────────────────────────────────────────

    private static string ExportText(params string[] logLines) =>
        "LOG " + Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Concat(logLines.Select(l => l + "\n")))) + "\nEND\n";

    private static string LogLine(string container, string project, long card, Guid id, string verdict = "allowed", string args = "https://docs.example.com/audit") =>
        JsonSerializer.Serialize(new { callId = id, t = "2026-12-11T10:00:00Z", run = "run-dead", container, card, project, tool = "web_fetch", args, verdict, reason = (string?)null, status = 200, bytes = 10 });

    [Fact]
    public async Task TheStartupSweep_CollectsALeftoverLog_PostsOneEventOnItsCard_AndAcknowledgesIt()
    {
        if (!await TryConnectAsync()) return;
        var rig = Build();
        var (card, _) = await NewCardAsync(rig);
        var mine = Guid.NewGuid();
        var calls = new List<string[]>();
        ProcessRunnerDelegate runner = (exe, args, wd, timeout, ct, stdin, remove, name, inactivity) =>
        {
            lock (calls) calls.Add(args);
            var command = args[Array.IndexOf(args, "/app/aiboard-tool-gw") + 1];
            return Task.FromResult(command switch
            {
                "list" => (0, "aiboard-run-left\naiboard-run-foreign\naiboard-run-empty\n", ""),
                "export" when args.Contains("aiboard-run-left") => (0, ExportText(LogLine("aiboard-run-left", _project, long.Parse(card), mine), LogLine("aiboard-run-left", _project, long.Parse(card), Guid.NewGuid(), "intent")), ""),
                "export" when args.Contains("aiboard-run-foreign") => (0, ExportText(LogLine("aiboard-run-foreign", "some-other-project", 999, Guid.NewGuid())), ""),
                "export" when args.Contains("aiboard-run-empty") => (0, ExportText(), ""),
                _ => (0, "", ""),
            });
        };
        var gateway = new ToolGatewayClient(Options.Create(new ToolGatewayOptions()), NullLogger<ToolGatewayClient>.Instance, runner);
        var ingest = new ToolCallIngest(_ds!, Key, rig.Artifacts, gateway, NullLogger<ToolCallIngest>.Instance);
        var sweep = new ToolLogSweep(gateway, ingest, rig.Events, Key, NullLogger<ToolLogSweep>.Instance);

        var collected = await sweep.RunAsync(CancellationToken.None);

        Assert.Equal(1, collected);
        Assert.Equal(2, await CountAsync("SELECT count(*) FROM tool_call WHERE card_id = $1", long.Parse(card))); // the call and the intent with no result
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM tool_call WHERE card_id = $1 AND reason = 'no result'", long.Parse(card)));
        await using var cmd = _ds!.CreateCommand("SELECT body, untrusted FROM card_event WHERE card_id = $1 AND kind = 'tool'");
        cmd.Parameters.AddWithValue(long.Parse(card));
        await using var r = await cmd.ExecuteReaderAsync();
        Assert.True(await r.ReadAsync());
        Assert.Contains("collected at the next start", r.GetString(0));
        Assert.True(r.GetBoolean(1));
        Assert.False(await r.ReadAsync()); // one event
        Assert.Contains(calls, c => c.Contains("--ack") && c.Contains("aiboard-run-left"));
        Assert.Contains(calls, c => c.Contains("--ack") && c.Contains("aiboard-run-empty"));
        Assert.DoesNotContain(calls, c => c.Contains("--ack") && c.Contains("aiboard-run-foreign")); // another project's log is left alone
    }

    [Fact]
    public async Task TheStartupSweep_NeverThrows_WhenTheGatewayIsDown()
    {
        if (!await TryConnectAsync()) return;
        var rig = Build();
        var gateway = new ToolGatewayClient(Options.Create(new ToolGatewayOptions()), NullLogger<ToolGatewayClient>.Instance,
            (exe, args, wd, timeout, ct, stdin, remove, name, inactivity) => throw new System.ComponentModel.Win32Exception("docker not found"));
        var ingest = new ToolCallIngest(_ds!, Key, rig.Artifacts, gateway, NullLogger<ToolCallIngest>.Instance);
        Assert.Equal(0, await new ToolLogSweep(gateway, ingest, rig.Events, Key, NullLogger<ToolLogSweep>.Instance).RunAsync(CancellationToken.None));
    }

    // ── pure ─────────────────────────────────────────────────────────────────

    [Fact]
    public void SummaryLines_ReadAsPlainText()
    {
        var m = (ToolCallLine c) => ToolCallIngest.Describe(c);
        Assert.Equal("web_fetch https://a.example.com/x -> 200, 1,234 chars", m(CallLine("c", "web_fetch", "https://a.example.com/x", bytes: 1234)));
        Assert.Equal("web_fetch https://a.example.com/x -> 200, 5 chars, redirected to https://a.example.com/y",
            m(CallLine("c", "web_fetch", "https://a.example.com/x", bytes: 5, finalUrl: "https://a.example.com/y")));
        Assert.Equal("web_fetch https://a.example.com/x failed: reader: blocked address", m(CallLine("c", "web_fetch", "https://a.example.com/x", reason: "reader: blocked address", status: 0)));
        Assert.Equal("web_search \"two words\" denied (budget)", m(CallLine("c", "web_search", "two words", verdict: "denied", reason: "budget")));
        Assert.Equal("web_fetch https://a.example.com/x denied (refused)", m(CallLine("c", "web_fetch", "https://a.example.com/x", verdict: "denied")));
    }
}
