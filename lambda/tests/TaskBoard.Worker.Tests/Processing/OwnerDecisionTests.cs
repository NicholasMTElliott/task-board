using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Board;
using TaskBoard.Board.Questions;
using TaskBoard.Board.Steps;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// Owner decisions are one transaction each: two tabs can't both win, and a decision that can't
/// complete leaves nothing half done. Real Postgres; skipped (returns early) when the DB is down.
/// </summary>
public class OwnerDecisionTests : IAsyncLifetime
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

    private async Task<(DbTaskBoardClient Board, PgStepStore Steps)?> TryCreateAsync()
    {
        try
        {
            _ds = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("TASKBOARD_TEST_PG_CONNECTION")
                ?? "Host=localhost;Port=5432;Database=aiboard;Username=aiboard;Password=aiboard;Include Error Detail=true");
            await using var cmd = _ds.CreateCommand("SELECT claim_token FROM board_card LIMIT 1");
            await cmd.ExecuteScalarAsync();
        }
        catch (Exception e)
        {
            global::TaskBoard.Worker.Tests.Helpers.TestDb.FailIfRequired(e);
            return null;
        }
        var board = new DbTaskBoardClient(_ds, Options.Create(new DbBoardOptions { Project = _project }), NullLogger<DbTaskBoardClient>.Instance);
        return (board, new PgStepStore(_ds));
    }

    [Fact]
    public async Task ContractApproveAndReject_AtOnce_ExactlyOneWins()
    {
        if (await TryCreateAsync() is not var (board, steps)) return;
        var ct = CancellationToken.None;
        var cardId = await board.CreateCardAsync(new CreateCardRequest("Two tabs", ""), ct);
        var id = long.Parse(cardId);
        await steps.ProposeContractAsync(id, [new StepSpec("A", ["shall a"], null, "", false)], ct);
        await board.MoveCardToColumnAsync(cardId, "Contract Review", ct);

        var results = await Task.WhenAll(
            steps.DecideContractAsync(id, approve: true, new CardEffect(MoveTo: "Steps"), ct),
            steps.DecideContractAsync(id, approve: false,
                new CardEffect(MoveTo: "Ready for Contract", Comment: "Contract change request: no", CommentAuthor: "owner"), ct));

        Assert.Single(results, r => r);
        var card = await board.GetCardAsync(cardId, ct);
        var comments = await board.GetCardCommentsAsync(cardId, ct);
        if (results[0])
        {
            Assert.Equal(("approved", "Steps"), (await steps.GetContractStatusAsync(id, ct), card.ColumnId));
            Assert.Empty(comments); // the losing reject left no comment
        }
        else
        {
            Assert.Equal(("rejected", "Ready for Contract"), (await steps.GetContractStatusAsync(id, ct), card.ColumnId));
            Assert.Single(comments);
        }
    }

    [Fact]
    public async Task AnswersForAnAlreadyDecidedAttempt_RollBack()
    {
        if (await TryCreateAsync() is not var (board, steps)) return;
        var ct = CancellationToken.None;
        var questions = new PgQuestionStore(_ds!);
        var cardId = await board.CreateCardAsync(new CreateCardRequest("Questions", ""), ct);
        var id = long.Parse(cardId);
        await steps.ProposeContractAsync(id, [new StepSpec("A", ["shall a"], null, "", false)], ct);
        var step = (await steps.GetStepsAsync(id, false, ct))[0];
        var attempt = await steps.StartAttemptAsync(step.Id, null, ct);
        await steps.FailAttemptAsync(attempt, "has questions", ct);
        await questions.AskAsync(id, "Step 1: A", "Steps", attempt,
            [new NewQuestion("Which?", "Pick", null, false, [new QuestionOptionView("X")], [])], ct);
        var open = await questions.GetOpenAsync(id, ct);

        // Another tab already answered the attempt by rejecting it.
        Assert.True(await steps.RejectAsync(attempt, "owner", "other tab", ct));

        var ok = await questions.AnswerAllAsync(id, open.ToDictionary(q => q.Id, _ => new QuestionAnswer([0], null)), "owner", ct,
            new CardEffect(MoveTo: "Steps", Comment: "Answers…", CommentAuthor: "owner"), attempt, "Answers…");

        Assert.False(ok);
        Assert.Equal(open.Select(q => q.Id), (await questions.GetOpenAsync(id, ct)).Select(q => q.Id)); // still open
        Assert.Empty(await board.GetCardCommentsAsync(cardId, ct));
    }
}
