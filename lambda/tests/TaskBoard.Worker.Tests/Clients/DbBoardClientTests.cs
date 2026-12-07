using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Configuration;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>
/// Integration tests for the BoardProvider=db clients against the V26 tables.
/// Uses the docker-compose Postgres (override via TASKBOARD_TEST_PG_CONNECTION).
/// Skipped (returns early) when the DB is unreachable. Each test uses a fresh project slug.
/// </summary>
public class DbBoardClientTests : IAsyncLifetime
{
    private readonly List<string> _projects = [];
    private NpgsqlDataSource? _ds;

    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>Deletes every project this test created (cards, comments, dependencies cascade).</summary>
    public async Task DisposeAsync()
    {
        if (_ds is null) return;
        foreach (var p in _projects)
        {
            await using var cmd = _ds.CreateCommand("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1");
            cmd.Parameters.AddWithValue(p);
            await cmd.ExecuteNonQueryAsync();
        }
        await _ds.DisposeAsync();
    }

    private static string ConnectionString =>
        Environment.GetEnvironmentVariable("TASKBOARD_TEST_PG_CONNECTION")
        ?? "Host=localhost;Port=5432;Database=aiboard;Username=aiboard;Password=aiboard;Include Error Detail=true";

    private sealed record Ctx(DbTaskBoardClient Board, DbCardDependencyClient Deps, DbCrossReferenceResolver Refs, string Project);

    private async Task<Ctx?> TryCreateAsync(string? project = null)
    {
        try
        {
            var ds = _ds ??= NpgsqlDataSource.Create(ConnectionString);
            await using (var cmd = ds.CreateCommand("SELECT 1 FROM board_card LIMIT 1"))
                await cmd.ExecuteScalarAsync();
            project ??= "test-" + Guid.NewGuid().ToString("N")[..10];
            _projects.Add(project);
            var opts = Options.Create(new DbBoardOptions { Project = project });
            return new Ctx(
                new DbTaskBoardClient(ds, opts, NullLogger<DbTaskBoardClient>.Instance),
                new DbCardDependencyClient(ds, opts),
                new DbCrossReferenceResolver(ds, opts),
                project);
        }
        catch
        {
            return null;
        }
    }

    [Fact]
    public async Task CreateGetMove_RoundTripsCardShape()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;

        var id = await ctx.Board.CreateCardAsync(new CreateCardRequest(
            "Add login", "# Requirements\n→ unicode ✓", CardType: "type:task", Labels: ["ui"],
            FieldValues: new Dictionary<string, string> { ["priority"] = "P1" }), ct);

        var card = await ctx.Board.GetCardAsync(id, ct);
        Assert.Equal("Add login", card.Title);
        Assert.Equal("# Requirements\n→ unicode ✓", card.Body);
        Assert.Equal("Backlog", card.ColumnId);
        Assert.Equal(["type:task", "ui"], card.Labels);
        Assert.Equal("P1", card.Metadata!["Priority"]); // case-insensitive like filters expect

        await ctx.Board.MoveCardToColumnAsync(id, "Ready for Design", ct);
        await ctx.Board.UpdateCardBodyAsync(id, "new body", ct);
        await ctx.Board.SetFieldAsync(id, "Estimate", "4", ct);
        await ctx.Board.AddLabelAsync(id, "ui", ct); // idempotent
        await ctx.Board.RemoveLabelAsync(id, "type:task", ct);
        await ctx.Board.AssignAsync(id, "agent-a", ct);

        card = await ctx.Board.GetCardAsync(id, ct);
        Assert.Equal("Ready for Design", card.ColumnId);
        Assert.Equal("new body", card.Body);
        Assert.Equal("4", card.Metadata!["Estimate"]);
        Assert.Equal(["ui"], card.Labels);
        Assert.Equal(["agent-a"], card.Assignees);

        await ctx.Board.ClearFieldAsync(id, "Estimate", ct);
        await ctx.Board.UnassignAsync(id, null, ct);
        card = await ctx.Board.GetCardAsync(id, ct);
        Assert.False(card.Metadata!.ContainsKey("Estimate"));
        Assert.Empty(card.Assignees!);
    }

    [Fact]
    public async Task GetBoardCards_ScopedToProject_AndExcludesStatuses()
    {
        var a = await TryCreateAsync();
        if (a is null) return;
        var b = (await TryCreateAsync())!;
        var ct = CancellationToken.None;

        var a1 = await a.Board.CreateCardAsync(new CreateCardRequest("a1", ""), ct);
        await a.Board.CreateCardAsync(new CreateCardRequest("a2", "", TargetColumn: "Done"), ct);
        var b1 = await b.Board.CreateCardAsync(new CreateCardRequest("b1", ""), ct);

        var cards = await a.Board.GetBoardCardsAsync(a.Project, ct, excludeStatuses: ["Done"]);
        Assert.Equal([a1], cards.Select(c => c.Id));

        // Another project's card id is "not found", never silently readable or writable.
        await Assert.ThrowsAsync<KeyNotFoundException>(() => a.Board.GetCardAsync(b1, ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => a.Board.MoveCardToColumnAsync(b1, "Done", ct));
    }

    [Fact]
    public async Task Comments_UpsertByMarker_Append_DeleteByMarker()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var id = await ctx.Board.CreateCardAsync(new CreateCardRequest("c", ""), ct);

        await ctx.Board.UpsertAgentCommentAsync(id, "<!-- m1 --> v1", "<!-- m1 -->", ct);
        await ctx.Board.UpsertAgentCommentAsync(id, "<!-- m1 --> v2", "<!-- m1 -->", ct);
        await ctx.Board.AppendAgentCommentAsync(id, "<!-- log --> a", ct);
        await ctx.Board.AppendAgentCommentAsync(id, "<!-- log --> b", ct);

        var comments = await ctx.Board.GetCardCommentsAsync(id, ct);
        Assert.Equal(["<!-- m1 --> v2", "<!-- log --> a", "<!-- log --> b"], comments.Select(c => c.Body));
        Assert.All(comments, c => Assert.Equal("aiboard-agent", c.Author));

        await ctx.Board.DeleteAgentCommentsByMarkerAsync(id, "<!-- log -->", ct);
        comments = await ctx.Board.GetCardCommentsAsync(id, ct);
        Assert.Equal(["<!-- m1 --> v2"], comments.Select(c => c.Body));
    }

    [Fact]
    public async Task ParentChild_StructuredRefs_MatchGitHubReferenceTypes()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;

        var story = await ctx.Board.CreateCardAsync(new CreateCardRequest("story", ""), ct);
        var t1 = await ctx.Board.CreateCardAsync(new CreateCardRequest("t1", "", ParentCardId: story), ct);
        var t2 = await ctx.Board.CreateCardAsync(new CreateCardRequest("t2", "", ParentCardId: story), ct);

        var storyRefs = await ctx.Refs.GetStructuredReferencesAsync(story, ct);
        Assert.Equal([(t1, "sub_item"), (t2, "sub_item")], storyRefs.Select(r => (r.ReferencedCardId, r.ReferenceType)));

        var childRefs = await ctx.Refs.GetStructuredReferencesAsync(t1, ct);
        Assert.Equal([(story, "parent_item", (string?)"story")], childRefs.Select(r => (r.ReferencedCardId, r.ReferenceType, r.Title)));

        var mentions = await ctx.Refs.ParseTextReferencesAsync("see #12 and #12, also #7; not &#39;", ct);
        Assert.Equal(["12", "7"], mentions.Select(r => r.ReferencedCardId));
    }

    [Fact]
    public async Task Dependencies_AddGetRemove_ProjectScoped()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var other = (await TryCreateAsync())!;
        var ct = CancellationToken.None;

        var blocker = await ctx.Board.CreateCardAsync(new CreateCardRequest("blocker", "", TargetColumn: "Implementing"), ct);
        var blocked = await ctx.Board.CreateCardAsync(new CreateCardRequest("blocked", ""), ct);
        var foreign = await other.Board.CreateCardAsync(new CreateCardRequest("foreign", ""), ct);

        await ctx.Deps.AddBlockedByAsync(blocked, blocker, ct);
        await ctx.Deps.AddBlockedByAsync(blocked, blocker, ct); // idempotent
        await ctx.Deps.AddBlockedByAsync(blocked, foreign, ct); // cross-project: ignored

        var blockers = await ctx.Deps.GetBlockersAsync(blocked, ct);
        var only = Assert.Single(blockers);
        Assert.Equal((blocker, "blocker", "Implementing", (bool?)false), (only.CardId, only.Title, only.ColumnId, only.IsClosed));
        Assert.Equal([blocked], (await ctx.Deps.GetBlockedCardsAsync(blocker, ct)).Select(d => d.CardId));

        await ctx.Deps.RemoveBlockedByAsync(blocked, blocker, ct);
        Assert.Empty(await ctx.Deps.GetBlockersAsync(blocked, ct));
    }

    [Fact]
    public void StartupValidator_Db_RequiresProjectAndConnectionString()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["BoardProvider"] = "db" })
            .Build();
        var finding = Assert.Single(StartupConfigValidator.Validate(config),
            f => f.Severity == StartupConfigValidator.Severity.Error);
        Assert.Contains("DbBoard:Project", finding.Message);
        Assert.Contains("Database:ConnectionString", finding.Message);
    }

    [Fact]
    public void TenantFactory_Db_UsesProjectSlug()
    {
        var tenant = TenantIdentifierFactory.Create("db", null, null, null, new DbBoardOptions { Project = "whitehole" });
        Assert.Equal("db:whitehole", tenant.Value);
        Assert.Throws<InvalidOperationException>(() => TenantIdentifierFactory.Create("db", null, null, null, null));
    }
}
