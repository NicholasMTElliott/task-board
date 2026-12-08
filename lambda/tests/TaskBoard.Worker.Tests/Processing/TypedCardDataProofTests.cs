using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Npgsql;
using TaskBoard.Board;
using TaskBoard.Board.Claims;
using TaskBoard.Board.Events;
using TaskBoard.Board.Sections;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;
using TaskBoard.Worker.Tests.Helpers;
using Xunit.Abstractions;
using static TaskBoard.Worker.Tests.Helpers.TestGitHelper;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// The B5 proof (real Postgres; returns early when the DB is down). Classic's "Ready for Design" state: four steps
/// plus a gate, with the checked-in <c>section</c>/<c>reads</c> declarations. After the owner edits the design,
/// exactly the steps that read it run again; the step that wrote it does not (it would overwrite the owner's text).
/// Each run goes through <see cref="CardClaimGuard"/>, as polling does. The hit/miss table is built from
/// <c>step_result.execution_kind</c> and printed to the test output.
/// </summary>
public class TypedCardDataProofTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string Review = "review_related_tickets";
    private const string Design = "create_design";
    private const string Conflicts = "review_design_conflicts";
    private const string Estimate = "estimate_ticket";
    private const string Gate = "gate_check";
    private static readonly string[] Steps = [Review, Design, Conflicts, Estimate, Gate];

    private NpgsqlDataSource? _ds;
    private readonly string _project = "proof-" + Guid.NewGuid().ToString("N")[..10];
    private readonly ProofTenant _tenant = new("db:proof-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly List<string> _dirs = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_ds is not null)
        {
            await Exec("DELETE FROM step_result WHERE tenant_id = $1", _tenant.Value);
            await Exec("DELETE FROM agent_run WHERE tenant_id = $1", _tenant.Value);
            await Exec("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1", _project);
            await _ds.DisposeAsync();
        }
        foreach (var d in _dirs)
        {
            try { Directory.Delete(d, recursive: true); } catch { /* best effort */ }
            try { Directory.Delete(d + "-worktrees", recursive: true); } catch { /* best effort */ }
        }
    }

    private async Task Exec(string sql, params object[] args)
    {
        await using var cmd = _ds!.CreateCommand(sql);
        foreach (var a in args) cmd.Parameters.AddWithValue(a);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class ProofTenant(string value) : ITenantIdentifier
    {
        public string Value => value;
        public string Provider => "db";
        public string ShortHash => "proof0000";
    }

    /// <summary>Answers by step; records which steps called it, in order.</summary>
    private sealed class RecordingExecutor : IAgentExecutor
    {
        public List<string> Calls { get; } = [];
        public int DesignWrites { get; private set; }

        public Task<AgentResult> ExecuteAsync(AgentExecutionContext context, CancellationToken ct)
        {
            var step = Steps.First(s => context.TaskPrompt.Contains("STEP:" + s, StringComparison.Ordinal));
            Calls.Add(step);
            return Task.FromResult(step switch
            {
                Review => Section("Related tickets reviewed.", "No related tickets."),
                Design => Section("Design written.", $"AGENT DESIGN #{++DesignWrites}"),
                Conflicts => Section("Conflicts reviewed.", "No cross-ticket conflicts."),
                Estimate => new AgentResult(AgentOutcome.COMPLETE, "Estimated 2.", Estimate: 2,
                    Section: new SectionUpdate(SectionUpdateStrategy.Replace, "Estimate: 2 points.")),
                _ => new AgentResult(AgentOutcome.COMPLETE, "PASS"),
            });
        }

        private static AgentResult Section(string detail, string content) =>
            new(AgentOutcome.COMPLETE, detail, Section: new SectionUpdate(SectionUpdateStrategy.Replace, content));
    }

    /// <summary>Classic's design state with its checked-in section/reads; prompts swapped for identifiable text.</summary>
    private static WorkflowConfig LoadClassicDesignFixture()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "workflow.classic.json"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var config = JsonSerializer.Deserialize<WorkflowConfig>(
            File.ReadAllText(Path.Combine(dir!.FullName, "workflow.classic.json")),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        config.ConfigDirectory = dir.FullName;

        var design = config.States["Ready for Design"];
        Assert.Equal(4, design.Steps!.Count);
        config.States["Ready for Design"] = design with
        {
            Steps = design.Steps.Select(s => s with { TaskPromptFile = null, TaskPrompt = $"STEP:{s.Name} {{TaskName}}" }).ToList(),
            GateCheck = design.GateCheck! with
            {
                TaskPromptFile = null,
                TaskPrompt = $"STEP:{Gate}\n## Body\n{{TaskBody}}\n## Diff\n{{Diff}}\n## Report\n{{AgentReport}}\n{{StepHistory}}",
            },
        };
        return config;
    }

    private async Task<bool> TryConnectAsync()
    {
        try
        {
            _ds = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("TASKBOARD_TEST_PG_CONNECTION")
                ?? "Host=localhost;Port=5432;Database=aiboard;Username=aiboard;Password=aiboard;Include Error Detail=true");
            await using var cmd = _ds.CreateCommand("SELECT 1 FROM card_section LIMIT 1");
            await cmd.ExecuteScalarAsync();
            return true;
        }
        catch
        {
            return false;
        }
    }

    [Fact]
    public async Task DesignEdit_RerunsExactlyTheStepsThatReadIt()
    {
        if (!await TryConnectAsync()) return;
        var ct = CancellationToken.None;

        // ── wiring: real board, sections, run store, claims, events; a temp git repo; a recording executor ──
        var root = Path.Combine(Path.GetTempPath(), "aiboard-proof-" + Guid.NewGuid().ToString("N")[..8]);
        var repo = Path.Combine(root, "repo");
        Directory.CreateDirectory(repo);
        _dirs.Add(repo);
        _dirs.Add(root);
        InitGitRepo(repo);

        var options = Options.Create(new DbBoardOptions { Project = _project });
        var board = new DbTaskBoardClient(_ds!, options, NullLogger<DbTaskBoardClient>.Instance);
        var sections = new PgCardSections(_ds!, options, NullLogger<PgCardSections>.Instance);
        var events = new PgCardEvents(_ds!, options);
        var runStore = new PgRunStore(_ds!, _tenant, NullLogger<PgRunStore>.Instance);
        var config = LoadClassicDesignFixture();
        var executor = new RecordingExecutor();
        var identity = new AgentIdentity("Proof", "HOST");
        var runner = new AgentRunner(
            board, AgentExecutorResolver.ForSingleExecutor(executor),
            new TaskFileManager(NullLogger<TaskFileManager>.Instance),
            new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance),
            config, new StubCrossReferenceResolver(), identity,
            new UpdateFileProcessor(board, config, identity, NullLogger<UpdateFileProcessor>.Instance, cardEvents: events),
            runStore,
            new ImageDownloader(Substitute.For<IHttpClientFactory>(), NullLogger<ImageDownloader>.Instance),
            _tenant, NullLogger<AgentRunner>.Instance,
            cacheGate: new RerunCacheGate(runStore, NullLogger<RerunCacheGate>.Instance),
            cardEvents: events, cardSections: sections);
        var guard = new CardClaimGuard(new PgCardClaims(_ds!), identity, NullLogger<CardClaimGuard>.Instance);

        var cardId = await board.CreateCardAsync(new CreateCardRequest(
            "Add audit logging", "Log every login and logout with the user id.",
            CardType: "task", TargetColumn: "Ready for Design",
            FieldValues: new Dictionary<string, string> { ["priority"] = "P2" }), ct);

        // One run exactly as polling makes it: back to the trigger column, claim, run, release.
        async Task<IReadOnlyList<string>> RunAsync()
        {
            await board.MoveCardToColumnAsync(cardId, "Ready for Design", ct);
            var card = await board.GetCardAsync(cardId, ct);
            var state = config.ResolveState(card)!;
            var before = executor.Calls.Count;
            var result = await guard.RunAsync(card, state,
                token => runner.ExecuteAsync(cardId, _project, repo, token), ct);
            Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
            Assert.NotEqual(CardClaimGuard.ClaimedElsewhere, result.ErrorDetail);
            return executor.Calls.Skip(before).ToList();
        }

        async Task<string> DesignText() => (await sections.ListAsync(cardId, ct)).Single(s => s.Key == "design").Content;

        var changes = new List<string>();
        var executed = new List<IReadOnlyList<string>>();

        // Run 1: nothing cached, everything runs.
        changes.Add("-");
        executed.Add(await RunAsync());
        Assert.Equal(Steps, executed[0]);
        Assert.Equal("AGENT DESIGN #1\n", await DesignText());

        // Run 2: no change, nothing runs.
        changes.Add("none");
        executed.Add(await RunAsync());
        Assert.Empty(executed[1]);

        // Run 3: the owner edits the design. Only the readers run; the design keeps the owner's text.
        var current = (await sections.ListAsync(cardId, ct)).Single(s => s.Key == "design");
        var edit = await sections.WriteOwnerAsync(cardId, "design", "OWNER DESIGN: use a queue.", current.ContentHash, "owner@example.com", ct);
        Assert.Equal(OwnerEdit.Saved, edit.Outcome);
        changes.Add("owner edits design");
        executed.Add(await RunAsync());
        Assert.Equal([Conflicts, Estimate, Gate], executed[2]);
        Assert.Equal("OWNER DESIGN: use a queue.\n", await DesignText());
        Assert.Equal("owner", (await sections.ListAsync(cardId, ct)).Single(s => s.Key == "design").UpdatedKind);

        // Run 4: reprioritising is not an input.
        await board.SetFieldAsync(cardId, "priority", "P0", ct);
        changes.Add("priority P2 -> P0");
        executed.Add(await RunAsync());
        Assert.Empty(executed[3]);
        Assert.Equal("P0", (await board.GetCardAsync(cardId, ct)).Priority);

        // Run 5: the owner rewrites the brief. Everything runs again, and the design writer replaces the
        // owner's edit (expected: the brief changed, so the design is regenerated from the new brief).
        await Exec("UPDATE board_card SET body = $2 WHERE card_id = $1", long.Parse(cardId), "Log every login, logout and failed login.");
        changes.Add("brief edited");
        executed.Add(await RunAsync());
        Assert.Equal(Steps, executed[4]);
        Assert.Equal("AGENT DESIGN #2\n", await DesignText());

        // ── the table, from step_result.execution_kind ──
        var table = await ReadTableAsync(cardId);
        PrintTable(changes, table);
        for (var run = 0; run < 5; run++)
        {
            foreach (var step in Steps)
            {
                var ran = executed[run].Contains(step);
                Assert.True(table[run].TryGetValue(step, out var kind), $"run {run + 1}: no step_result row for {step}");
                Assert.Equal(ran ? "full_run" : "cache_hit", kind);
            }
        }
    }

    private async Task<List<Dictionary<string, string>>> ReadTableAsync(string cardId)
    {
        var runs = new List<Dictionary<string, string>>();
        await using var cmd = _ds!.CreateCommand(
            """
            SELECT r.run_id, s.step_name, s.execution_kind
            FROM agent_run r JOIN step_result s ON s.tenant_id = r.tenant_id AND s.run_id = r.run_id
            WHERE r.tenant_id = $1 AND r.card_id = $2 AND s.candidate_group_id IS NULL
            ORDER BY r.started_at_utc, r.run_id
            """);
        cmd.Parameters.AddWithValue(_tenant.Value);
        cmd.Parameters.AddWithValue(cardId);
        string? lastRun = null;
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var runId = reader.GetString(0);
            if (runId != lastRun)
            {
                runs.Add([]);
                lastRun = runId;
            }
            runs[^1][reader.GetString(1)] = reader.GetString(2);
        }
        return runs;
    }

    private void PrintTable(List<string> changes, List<Dictionary<string, string>> table)
    {
        output.WriteLine($"{"Run",-4}{"Change before it",-22}" + string.Join("", Steps.Select(s => $"{s,-26}")));
        for (var i = 0; i < table.Count; i++)
        {
            output.WriteLine($"{i + 1,-4}{changes[i],-22}" + string.Join("", Steps.Select(s =>
                $"{(table[i].TryGetValue(s, out var k) ? (k == "cache_hit" ? "hit" : "MISS (ran)") : "-"),-26}")));
        }
    }
}
