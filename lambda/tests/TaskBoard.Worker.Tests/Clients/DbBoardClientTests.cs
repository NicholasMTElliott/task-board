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
        catch (Exception e)
        {
            global::TaskBoard.Worker.Tests.Helpers.TestDb.FailIfRequired(e);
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
            "Add login", "# Requirements\n→ unicode ✓", CardType: "task", Labels: ["ui"],
            FieldValues: new Dictionary<string, string> { ["priority"] = "P1", ["area"] = "web" }), ct);

        var card = await ctx.Board.GetCardAsync(id, ct);
        Assert.Equal("Add login", card.Title);
        Assert.Equal("# Requirements\n→ unicode ✓", card.Body);
        Assert.Equal("Backlog", card.ColumnId);
        Assert.Equal(["ui"], card.Labels); // type is a column, not a label
        Assert.Equal(("task", "P1", null), (card.CardType, card.Priority, card.Estimate));
        Assert.Equal("P1", card.Metadata!["Priority"]); // case-insensitive like filters expect
        Assert.Equal("task", card.Metadata["type"]);
        Assert.Equal("web", card.Metadata["area"]);

        await ctx.Board.MoveCardToColumnAsync(id, "Ready for Design", ct);
        await ctx.Board.SetFieldAsync(id, "Estimate", "4", ct);
        await ctx.Board.AddLabelAsync(id, "ui", ct); // idempotent
        await ctx.Board.AssignAsync(id, "agent-a", ct);

        card = await ctx.Board.GetCardAsync(id, ct);
        Assert.Equal("Ready for Design", card.ColumnId);
        Assert.Equal(4m, card.Estimate);
        Assert.Equal("4", card.Metadata!["Estimate"]);
        Assert.Equal(["ui"], card.Labels);
        Assert.Equal(["agent-a"], card.Assignees);

        await ctx.Board.ClearFieldAsync(id, "Estimate", ct);
        await ctx.Board.UnassignAsync(id, null, ct);
        card = await ctx.Board.GetCardAsync(id, ct);
        Assert.Null(card.Estimate);
        Assert.False(card.Metadata!.ContainsKey("Estimate"));
        Assert.Empty(card.Assignees!);
    }

    [Fact]
    public async Task TypedFields_RouteToColumns_AndTypeLabelsAreRefused()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;

        // CardType wins over a "type" key; typed keys never land in the fields json; others do.
        var id = await ctx.Board.CreateCardAsync(new CreateCardRequest("Typed", "", CardType: "Story",
            FieldValues: new Dictionary<string, string> { ["Type"] = "task", ["Estimate"] = "2.50", ["Priority"] = "p0", ["area"] = "web" }), ct);
        var card = await ctx.Board.GetCardAsync(id, ct);
        Assert.Equal(("story", "P0", 2.5m), (card.CardType, card.Priority, card.Estimate));
        Assert.Equal("2.5", card.Metadata!["estimate"]);
        await using (var cmd = _ds!.CreateCommand("SELECT fields::text FROM board_card WHERE card_id = $1"))
        {
            cmd.Parameters.AddWithValue(long.Parse(id));
            Assert.Equal("{\"area\": \"web\"}", (string)(await cmd.ExecuteScalarAsync())!);
        }

        // SetField / ClearField on a typed name (any case) hit the column.
        await ctx.Board.SetFieldAsync(id, "Estimate", "3", ct);
        await ctx.Board.SetFieldAsync(id, "PRIORITY", "p2", ct);
        await ctx.Board.SetFieldAsync(id, "Type", "Task", ct);
        card = await ctx.Board.GetCardAsync(id, ct);
        Assert.Equal(("task", "P2", 3m), (card.CardType, card.Priority, card.Estimate));
        await ctx.Board.ClearFieldAsync(id, "type", ct);
        await ctx.Board.ClearFieldAsync(id, "priority", ct);
        card = await ctx.Board.GetCardAsync(id, ct);
        Assert.Null(card.CardType); // untyped, not "task"
        Assert.Null(card.Priority);
        Assert.False(card.Metadata!.ContainsKey("type"));

        // Bad values are refused with a plain message and change nothing.
        await Assert.ThrowsAsync<ArgumentException>(() => ctx.Board.SetFieldAsync(id, "Priority", "urgent", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => ctx.Board.SetFieldAsync(id, "Estimate", "-1", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => ctx.Board.SetFieldAsync(id, "Type", "Not A Key!", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => ctx.Board.CreateCardAsync(
            new CreateCardRequest("Bad", "", FieldValues: new Dictionary<string, string> { ["priority"] = "P12" }), ct));
        Assert.Equal(3m, (await ctx.Board.GetCardAsync(id, ct)).Estimate);

        // type:* labels are a field now.
        var refused = await Assert.ThrowsAsync<ArgumentException>(() => ctx.Board.AddLabelAsync(id, "type:story", ct));
        Assert.Contains("Card type is a field now", refused.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => ctx.Board.CreateCardAsync(
            new CreateCardRequest("Bad", "", Labels: ["Type:Task"]), ct));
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
    public async Task Comments_AddAndRead_AreInOrderAndAttributedToTheClientUser()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var id = await ctx.Board.CreateCardAsync(new CreateCardRequest("c", ""), ct);

        await ctx.Board.AddCommentAsync(id, "first", ct);
        await ctx.Board.AddCommentAsync(id, "<!-- aiboard-log kind:step --> second", ct); // any text is a person's comment

        var comments = await ctx.Board.GetCardCommentsAsync(id, ct);
        Assert.Equal(["first", "<!-- aiboard-log kind:step --> second"], comments.Select(c => c.Body));
        Assert.All(comments, c => Assert.Equal("aiboard-agent", c.Author));
    }

    [Fact]
    public async Task ParentChild_StructuredRefs_UseSubItemAndParentItemTypes()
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

    private async Task SetClaimAsync(string cardId, int secondsLeft, string? claimedColumn)
    {
        await using var cmd = _ds!.CreateCommand(
            """
            UPDATE board_card SET claim_token = 'tok', claim_expires_utc = NOW() + make_interval(secs => $2),
                claimed_by = 'Cairns on HOST', claimed_at_utc = NOW() - interval '30 seconds', claimed_column = $3
            WHERE card_id = $1
            """);
        cmd.Parameters.AddWithValue(long.Parse(cardId));
        cmd.Parameters.AddWithValue((double)secondsLeft);
        cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)claimedColumn ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Working_IsLiveClaimInPlaceOnly()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var id = await ctx.Board.CreateCardAsync(new CreateCardRequest("t", "", TargetColumn: "Ready for Design"), ct);

        async Task<BoardCard[]> ReadAsync() =>
            [await ctx.Board.GetCardAsync(id, ct), .. (await ctx.Board.GetBoardCardsAsync(ctx.Project, ct)).Where(c => c.Id == id)];

        Assert.All(await ReadAsync(), c => Assert.Null(c.Working));

        await SetClaimAsync(id, 120, "Ready for Design");
        foreach (var c in await ReadAsync())
        {
            Assert.Equal("Cairns on HOST", c.Working!.By);
            Assert.True(c.Working.Until > c.Working.Since);
            Assert.NotNull(c.ClaimedUntil);
        }

        await SetClaimAsync(id, 120, "Designed"); // worker moved on: lock held, not working
        foreach (var c in await ReadAsync()) { Assert.Null(c.Working); Assert.NotNull(c.ClaimedUntil); }

        await SetClaimAsync(id, 120, null); // NULL claimed_column: not working
        foreach (var c in await ReadAsync()) Assert.Null(c.Working);

        await SetClaimAsync(id, -5, "Ready for Design"); // expired
        foreach (var c in await ReadAsync()) { Assert.Null(c.Working); Assert.Null(c.ClaimedUntil); }
    }

    [Fact]
    public async Task MoveUnlessWorking_MovesRefusesAndReportsMissing()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var id = await ctx.Board.CreateCardAsync(new CreateCardRequest("t", "", TargetColumn: "Ready for Design"), ct);

        Assert.Equal(TaskBoard.Board.MoveOutcome.Moved, await ctx.Board.MoveUnlessWorkingAsync(id, "Designed", ct));
        Assert.Equal("Designed", (await ctx.Board.GetCardAsync(id, ct)).ColumnId);

        await SetClaimAsync(id, 120, "Designed");
        Assert.Equal(TaskBoard.Board.MoveOutcome.Working, await ctx.Board.MoveUnlessWorkingAsync(id, "Done", ct));
        Assert.Equal("Designed", (await ctx.Board.GetCardAsync(id, ct)).ColumnId);

        // Live token but NULL claimed_column (plan decision 3): the flag is gone, so the move works.
        await SetClaimAsync(id, 120, null);
        Assert.Equal(TaskBoard.Board.MoveOutcome.Moved, await ctx.Board.MoveUnlessWorkingAsync(id, "Done", ct));

        // A move clears the working flag but keeps the lock.
        await SetClaimAsync(id, 120, "Done");
        await SetClaimAsync(id, -5, "Done");
        Assert.Equal(TaskBoard.Board.MoveOutcome.Moved, await ctx.Board.MoveUnlessWorkingAsync(id, "Designed", ct));

        Assert.Equal(TaskBoard.Board.MoveOutcome.NotFound, await ctx.Board.MoveUnlessWorkingAsync("999999999", "Done", ct));
    }

    [Fact]
    public async Task ColumnEnteredAt_MovesWithAMove_NotWithFieldLabelOrCommentChanges()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var id = await ctx.Board.CreateCardAsync(new CreateCardRequest("Wait", "", CardType: "task"), ct);
        var entered = (await ctx.Board.GetCardAsync(id, ct)).ColumnEnteredAt;
        Assert.NotNull(entered);

        await Task.Delay(30);
        await ctx.Board.SetFieldAsync(id, "Estimate", "4", ct);
        await ctx.Board.SetFieldAsync(id, "area", "web", ct);
        await ctx.Board.AddLabelAsync(id, "ui", ct);
        await ctx.Board.AssignAsync(id, "agent-a", ct);
        await ctx.Board.AddCommentAsync(id, "a note", ct);
        Assert.Equal(entered, (await ctx.Board.GetCardAsync(id, ct)).ColumnEnteredAt);

        // Moving to the column it is already in is not entering it.
        await ctx.Board.MoveCardToColumnAsync(id, "Backlog", ct);
        Assert.Equal(entered, (await ctx.Board.GetCardAsync(id, ct)).ColumnEnteredAt);

        // Plain SQL that names the column but does not change it (the trigger fires on UPDATE OF column_name) keeps it too.
        await using (var same = _ds!.CreateCommand("UPDATE board_card SET column_name = column_name, updated_at_utc = NOW() WHERE card_id = $1"))
        {
            same.Parameters.AddWithValue(long.Parse(id));
            await same.ExecuteNonQueryAsync(ct);
        }
        Assert.Equal(entered, (await ctx.Board.GetCardAsync(id, ct)).ColumnEnteredAt);

        await ctx.Board.MoveCardToColumnAsync(id, "Designed", ct);
        var moved = (await ctx.Board.GetCardAsync(id, ct)).ColumnEnteredAt;
        Assert.True(moved > entered, $"{moved} should be after {entered}");

        // Leaving and coming back is a new entry: the revision a decision is checked against changes.
        await ctx.Board.MoveCardToColumnAsync(id, "Backlog", ct);
        await ctx.Board.MoveCardToColumnAsync(id, "Designed", ct);
        Assert.True((await ctx.Board.GetCardAsync(id, ct)).ColumnEnteredAt > moved);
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
}
