using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Board.Claims;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// One worker per card, and no card stranded in a working column, for every agent stage on the DB
/// board (workflow.steps.json). Real Postgres; skipped (returns early) when the DB is down.
/// </summary>
public class CardClaimGuardTests : IAsyncLifetime
{
    private NpgsqlDataSource? _ds;
    private readonly string _project = "test-" + Guid.NewGuid().ToString("N")[..10];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_ds is null) return;
        await using (var cmd = _ds.CreateCommand("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1"))
        {
            cmd.Parameters.AddWithValue(_project);
            await cmd.ExecuteNonQueryAsync();
        }
        await _ds.DisposeAsync();
    }

    private async Task<(DbTaskBoardClient Board, WorkflowConfig Config)?> TryCreateAsync()
    {
        try
        {
            _ds = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("TASKBOARD_TEST_PG_CONNECTION")
                ?? "Host=localhost;Port=5432;Database=aiboard;Username=aiboard;Password=aiboard;Include Error Detail=true");
            await using var cmd = _ds.CreateCommand("SELECT claim_token FROM board_card LIMIT 1");
            await cmd.ExecuteScalarAsync();
        }
        catch
        {
            return null;
        }
        var board = new DbTaskBoardClient(_ds, Options.Create(new DbBoardOptions { Project = _project }), NullLogger<DbTaskBoardClient>.Instance);
        return (board, StepLoopRunnerTests.LoadWorkflow());
    }

    private CardClaimGuard Guard(WorkflowConfig config) => new(new PgCardClaims(_ds!), config, NullLogger<CardClaimGuard>.Instance);

    private async Task SetClaimAsync(string cardId, string column, string? token, string expiresIn)
    {
        await using var cmd = _ds!.CreateCommand(
            $"UPDATE board_card SET column_name = $2, claim_token = $3, claim_expires_utc = NOW() + interval '{expiresIn}' WHERE card_id = $1");
        cmd.Parameters.AddWithValue(long.Parse(cardId));
        cmd.Parameters.AddWithValue(column);
        cmd.Parameters.AddWithValue(token is null ? DBNull.Value : token);
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task TwoWorkersPickingTheSameCard_OnlyOneRunsIt()
    {
        if (await TryCreateAsync() is not var (board, config)) return;
        var ct = CancellationToken.None;
        var cardId = await board.CreateCardAsync(new CreateCardRequest("Review me", "", TargetColumn: "Ready for Code Review"), ct);
        var card = await board.GetCardAsync(cardId, ct);
        var state = config.ResolveState(card);
        var runs = 0;
        var release = new TaskCompletionSource();

        async Task<AgentRunResult> Run()
        {
            Interlocked.Increment(ref runs);
            await board.MoveCardToColumnAsync(cardId, "Reviewing Code", ct); // what AgentRunner does first
            await release.Task;
            await board.MoveCardToColumnAsync(cardId, "Tested", ct);
            return new AgentRunResult(AgentOutcome.COMPLETE, null);
        }

        // Both start from the same snapshot (card in Ready for Code Review); whichever claims first runs.
        var a = Task.Run(() => Guard(config).RunAsync(card, state, Run, ct));
        var b = Task.Run(() => Guard(config).RunAsync(card, state, Run, ct));
        var loser = await await Task.WhenAny(a, b); // the loser returns at once; the winner waits for release
        release.SetResult();
        var results = await Task.WhenAll(a, b);

        Assert.Equal(1, runs);
        Assert.Equal(CardClaimGuard.ClaimedElsewhere, loser.ErrorDetail);
        Assert.Single(results, r => r.ErrorDetail == CardClaimGuard.ClaimedElsewhere);
    }

    [Fact]
    public async Task RunningCard_IsNotRecovered_AndTheClaimIsReleasedAfterwards()
    {
        if (await TryCreateAsync() is not var (board, config)) return;
        var ct = CancellationToken.None;
        var cardId = await board.CreateCardAsync(new CreateCardRequest("Design me", "", TargetColumn: "Ready for Design"), ct);
        var card = await board.GetCardAsync(cardId, ct);
        string? columnDuringRun = null;

        await Guard(config).RunAsync(card, config.ResolveState(card), async () =>
        {
            await board.MoveCardToColumnAsync(cardId, "Designing", ct);
            await Guard(config).RecoverAbandonedAsync(_project, ct); // another worker's poll cycle
            columnDuringRun = (await board.GetCardAsync(cardId, ct)).ColumnId;
            await board.MoveCardToColumnAsync(cardId, "Designed", ct);
            return new AgentRunResult(AgentOutcome.COMPLETE, null);
        }, ct);

        Assert.Equal("Designing", columnDuringRun);
        await using var cmd = _ds!.CreateCommand("SELECT claim_token FROM board_card WHERE card_id = $1");
        cmd.Parameters.AddWithValue(long.Parse(cardId));
        Assert.IsType<DBNull>(await cmd.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData("Designing", "Ready for Design")]
    [InlineData("Writing Contract", "Ready for Contract")]
    [InlineData("Reviewing Code", "Ready for Code Review")]
    [InlineData("Running Step", "Steps")]
    [InlineData("Merging", "Approved")]
    public async Task CardLeftInAWorkingColumnByADeadWorker_GoesBack(string working, string trigger)
    {
        if (await TryCreateAsync() is not var (board, config)) return;
        var ct = CancellationToken.None;
        var expired = await board.CreateCardAsync(new CreateCardRequest("Expired lease", ""), ct);
        var none = await board.CreateCardAsync(new CreateCardRequest("No lease (crashed before this release)", ""), ct);
        var live = await board.CreateCardAsync(new CreateCardRequest("Live lease", ""), ct);
        await SetClaimAsync(expired, working, "dead", "-1 minute");
        await SetClaimAsync(none, working, null, "0 seconds");
        await SetClaimAsync(live, working, "alive", "5 minutes");

        await Guard(config).RecoverAbandonedAsync(_project, ct);

        Assert.Equal(trigger, (await board.GetCardAsync(expired, ct)).ColumnId);
        Assert.Equal(trigger, (await board.GetCardAsync(none, ct)).ColumnId);
        Assert.Equal(working, (await board.GetCardAsync(live, ct)).ColumnId);
    }

    [Fact]
    public void WorkingColumns_MapEachToTheStageThatLeadsThere()
    {
        var config = StepLoopRunnerTests.LoadWorkflow();
        var map = Guard(config).WorkingColumns();
        Assert.Equal(["Ready for Design"], map["Designing"]);
        Assert.Equal(["Steps"], map["Running Step"]);
        Assert.DoesNotContain("Step Review", map.Keys); // manual columns are never "working"
    }
}
