using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Board.Events;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>
/// Integration tests for <see cref="PgCardEvents"/> against V34 <c>card_event</c>.
/// Returns early when the docker-compose Postgres is unreachable. Each test uses a fresh project slug.
/// </summary>
public class PgCardEventsTests : IAsyncLifetime
{
    private readonly List<string> _projects = [];
    private NpgsqlDataSource? _ds;

    public Task InitializeAsync() => Task.CompletedTask;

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

    private sealed record Ctx(DbTaskBoardClient Board, PgCardEvents Events, string Project, IOptions<DbBoardOptions> Options);

    private async Task<Ctx?> TryCreateAsync(string? project = null)
    {
        try
        {
            var ds = _ds ??= NpgsqlDataSource.Create(ConnectionString);
            await using (var cmd = ds.CreateCommand("SELECT 1 FROM card_event LIMIT 1"))
                await cmd.ExecuteScalarAsync();
            project ??= "test-" + Guid.NewGuid().ToString("N")[..10];
            _projects.Add(project);
            var opts = Options.Create(new DbBoardOptions { Project = project });
            return new Ctx(new DbTaskBoardClient(ds, opts, NullLogger<DbTaskBoardClient>.Instance),
                new PgCardEvents(ds, opts), project, opts);
        }
        catch (Exception e)
        {
            global::TaskBoard.Worker.Tests.Helpers.TestDb.FailIfRequired(e);
            return null;
        }
    }

    [Fact]
    public async Task Append_KeepsOrderAndAuthor()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var id = await ctx.Board.CreateCardAsync(new CreateCardRequest("c", ""), ct);

        await ctx.Events.AddAsync(new CardEvent(id, CardEventKind.Step, "one", Step: "create_design"), ct);
        await ctx.Events.AddAsync(new CardEvent(id, CardEventKind.Gate, "two", Outcome: "COMPLETE"), ct);
        await ctx.Events.AddAsync(new CardEvent(id, CardEventKind.Run, "three"), ct);

        var list = await ctx.Events.ListAsync(id, ct);
        Assert.Equal(["one", "two", "three"], list.Select(e => e.Body));
        Assert.Equal(["step", "gate", "run"], list.Select(e => e.Kind));
        Assert.Equal("create_design", list[0].Step);
        Assert.Equal("COMPLETE", list[1].Outcome);
        Assert.All(list, e => Assert.Equal("aiboard-agent", e.Author));
    }

    [Fact]
    public async Task ReplaceKey_MovesTheEntryToTheBottomAndKeepsOneRow()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var id = await ctx.Board.CreateCardAsync(new CreateCardRequest("c", ""), ct);

        await ctx.Events.AddAsync(new CardEvent(id, CardEventKind.RateLimitNotice, "waiting v1", ReplaceKey: "rate_limit_notice"), ct);
        await ctx.Events.AddAsync(new CardEvent(id, CardEventKind.Run, "between"), ct);
        await ctx.Events.AddAsync(new CardEvent(id, CardEventKind.RateLimitNotice, "waiting v2", ReplaceKey: "rate_limit_notice"), ct);

        var list = await ctx.Events.ListAsync(id, ct);
        Assert.Equal(["between", "waiting v2"], list.Select(e => e.Body));
    }

    [Fact]
    public async Task FinalEvent_IsNotReplacedByStaleNonFinal_ButFinalReplacesNonFinal()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var id = await ctx.Board.CreateCardAsync(new CreateCardRequest("c", ""), ct);
        CardEvent Progress(string body, bool final) => new(id, CardEventKind.CompletionProgress, body,
            ReplaceKey: "completion_progress", Data: final ? CardEventData.Final : null);

        await ctx.Events.AddAsync(Progress("1/2", false), ct);
        await ctx.Events.AddAsync(Progress("All 2 child tasks complete", true), ct);
        await ctx.Events.AddAsync(Progress("1/2 stale", false), ct); // slow worker, must be a no-op, no throw

        Assert.Equal(["All 2 child tasks complete"], (await ctx.Events.ListAsync(id, ct)).Select(e => e.Body));
    }

    [Fact]
    public async Task ReplaceKey_IsPerCard()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var a = await ctx.Board.CreateCardAsync(new CreateCardRequest("a", ""), ct);
        var b = await ctx.Board.CreateCardAsync(new CreateCardRequest("b", ""), ct);

        await ctx.Events.AddAsync(new CardEvent(a, CardEventKind.CompletionProgress, "A", ReplaceKey: "completion_progress"), ct);
        await ctx.Events.AddAsync(new CardEvent(b, CardEventKind.CompletionProgress, "B", ReplaceKey: "completion_progress"), ct);

        Assert.Equal(["A"], (await ctx.Events.ListAsync(a, ct)).Select(e => e.Body));
        Assert.Equal(["B"], (await ctx.Events.ListAsync(b, ct)).Select(e => e.Body));
    }

    [Fact]
    public async Task CardFromAnotherProject_IsKeyNotFound()
    {
        var a = await TryCreateAsync();
        if (a is null) return;
        var b = await TryCreateAsync();
        var ct = CancellationToken.None;
        var foreign = await b!.Board.CreateCardAsync(new CreateCardRequest("foreign", ""), ct);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => a.Events.AddAsync(new CardEvent(foreign, CardEventKind.Run, "x"), ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => a.Events.ListAsync(foreign, ct));
        Assert.Empty(await b.Events.ListAsync(foreign, ct));
    }

    [Fact]
    public async Task Data_RoundTrips()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var id = await ctx.Board.CreateCardAsync(new CreateCardRequest("c", ""), ct);

        var data = new Dictionary<string, string> { ["slug"] = "add-login", ["source_card"] = "7" };
        await ctx.Events.AddAsync(new CardEvent(id, CardEventKind.CreatedTicketDedupe, "created #9: Add login",
            State: "Tasking", RunId: "run-1", Attempt: 2, Data: data), ct);

        var e = Assert.Single(await ctx.Events.ListAsync(id, ct));
        Assert.Equal(data, e.Data);
        Assert.Equal(("Tasking", "run-1", 2), (e.State, e.RunId, e.Attempt));
    }

    [Fact]
    public async Task DeletingTheCard_CascadesToItsEvents()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var id = await ctx.Board.CreateCardAsync(new CreateCardRequest("c", ""), ct);
        await ctx.Events.AddAsync(new CardEvent(id, CardEventKind.Run, "x"), ct);

        await using (var del = _ds!.CreateCommand("DELETE FROM board_card WHERE card_id = $1"))
        {
            del.Parameters.AddWithValue(long.Parse(id));
            await del.ExecuteNonQueryAsync(ct);
        }
        await using var cnt = _ds!.CreateCommand("SELECT count(*) FROM card_event WHERE card_id = $1");
        cnt.Parameters.AddWithValue(long.Parse(id));
        Assert.Equal(0L, (long)(await cnt.ExecuteScalarAsync(ct))!);
    }

    [Fact]
    public async Task UnknownKind_IsRejectedByTheDatabase()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var id = await ctx.Board.CreateCardAsync(new CreateCardRequest("c", ""), ct);
        await Assert.ThrowsAsync<PostgresException>(() => ctx.Events.AddAsync(new CardEvent(id, "not_a_kind", "x"), ct));
    }
}
