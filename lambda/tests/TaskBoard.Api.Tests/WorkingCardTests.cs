using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using TaskBoard.Api.Board;
using TaskBoard.Board.Questions;
using TaskBoard.Board.Steps;

namespace TaskBoard.Api.Tests;

/// <summary>
/// B4: a card stays in its stage while a worker runs it. The claim is the "working" flag; the API
/// shows it and refuses every move of a working card (409), including owner decisions.
/// </summary>
public class WorkingCardTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record Created(string Id);
    private sealed record WorkingInfo(string By, DateTimeOffset Since, DateTimeOffset Until);
    private sealed record Summary(string Id, string Column, WorkingInfo? Working);
    private sealed record Detail(Summary Card);

    private static async Task<bool> DbUpAsync()
    {
        try
        {
            await using var ds = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
            await using var cmd = ds.CreateCommand("SELECT claimed_column FROM board_card LIMIT 1");
            await cmd.ExecuteScalarAsync();
            return true;
        }
        catch (Exception e)
        {
            ApiFactory.FailIfDbRequired(e);
            return false;
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required HttpClient Http { get; init; }
        public required NpgsqlDataSource Db { get; init; }
        public required string Project { get; init; }

        public async Task<long> CardAsync(string column)
        {
            var r = await Http.PostAsJsonAsync($"/api/projects/{Project}/cards", new { title = "t", column });
            return long.Parse((await r.Content.ReadFromJsonAsync<Created>())!.Id);
        }

        /// <summary>A live claim (or an expired one for negative seconds). claimed_column = the current column unless given.</summary>
        public async Task ClaimAsync(long card, int secondsLeft = 120, string? claimedColumn = null, bool nullColumn = false)
        {
            await using var cmd = Db.CreateCommand(
                """
                UPDATE board_card SET claim_token = 'tok', claim_expires_utc = NOW() + make_interval(secs => $2),
                    claimed_by = 'Cairns on HOST', claimed_at_utc = NOW() - interval '30 seconds',
                    claimed_column = CASE WHEN $4 THEN NULL ELSE COALESCE($3, column_name) END
                WHERE card_id = $1
                """);
            cmd.Parameters.AddWithValue(card);
            cmd.Parameters.AddWithValue((double)secondsLeft);
            cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)claimedColumn ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
            cmd.Parameters.AddWithValue(nullColumn);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task Expire(long card)
        {
            await using var cmd = Db.CreateCommand("UPDATE board_card SET claim_expires_utc = NOW() - interval '1 second' WHERE card_id = $1");
            cmd.Parameters.AddWithValue(card);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<string> ColumnAsync(long card)
        {
            await using var cmd = Db.CreateCommand("SELECT column_name FROM board_card WHERE card_id = $1");
            cmd.Parameters.AddWithValue(card);
            return (string)(await cmd.ExecuteScalarAsync())!;
        }

        public Task<HttpResponseMessage> MoveAsync(long card, string column) =>
            Http.PostAsJsonAsync($"/api/projects/{Project}/cards/{card}/move", new { column });

        public async ValueTask DisposeAsync()
        {
            await using (var cmd = Db.CreateCommand("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1"))
            {
                cmd.Parameters.AddWithValue(Project);
                await cmd.ExecuteNonQueryAsync();
            }
            await Db.DisposeAsync();
        }
    }

    private async Task<Fixture?> StartAsync()
    {
        if (!await DbUpAsync()) return null;
        var http = factory.ClientWith(ApiFactory.Token("owner@example.com"));
        var project = "wk-" + Guid.NewGuid().ToString("N")[..8];
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/api/projects", new { id = project })).StatusCode);
        return new Fixture { Http = http, Db = NpgsqlDataSource.Create(ApiFactory.ConnectionString), Project = project };
    }

    private static async Task AssertWorkingConflict(HttpResponseMessage r)
    {
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("An agent is working on this card", await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Working_IsLiveClaimInPlaceOnly_OnListAndDetail()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Ready for Design");

        async Task<(WorkingInfo? List, WorkingInfo? Detail)> ReadAsync()
        {
            var list = await f.Http.GetFromJsonAsync<List<Summary>>($"/api/projects/{f.Project}/cards");
            var detail = await f.Http.GetFromJsonAsync<Detail>($"/api/projects/{f.Project}/cards/{card}");
            return (list!.Single().Working, detail!.Card.Working);
        }

        Assert.Equal((null, null), await ReadAsync());

        await f.ClaimAsync(card);
        var (l, d) = await ReadAsync();
        Assert.NotNull(l);
        Assert.Equal("Cairns on HOST", d!.By);
        Assert.True(d.Until > DateTimeOffset.UtcNow && d.Since < d.Until);

        await f.ClaimAsync(card, claimedColumn: "Designed"); // worker moved on
        Assert.Equal((null, null), await ReadAsync());

        await f.ClaimAsync(card, secondsLeft: -5); // expired
        Assert.Equal((null, null), await ReadAsync());
    }

    [Fact]
    public async Task Move_WhileWorking_Is409AndColumnUnchanged_ThenWorksAfterExpiry()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Ready for Design");
        await f.ClaimAsync(card);

        await AssertWorkingConflict(await f.MoveAsync(card, "Designed"));
        Assert.Equal("Ready for Design", await f.ColumnAsync(card));

        await f.Expire(card);
        Assert.Equal(HttpStatusCode.NoContent, (await f.MoveAsync(card, "Designed")).StatusCode);
        Assert.Equal("Designed", await f.ColumnAsync(card));
    }

    [Fact]
    public async Task Move_WithLiveTokenButNoClaimedColumn_Succeeds()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Ready for Design");
        await f.ClaimAsync(card, nullColumn: true); // lock held, flag gone (decision 3)
        Assert.Equal(HttpStatusCode.NoContent, (await f.MoveAsync(card, "Designed")).StatusCode);
    }

    [Fact]
    public async Task Move_UnknownCard_Is404()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        Assert.Equal(HttpStatusCode.NotFound, (await f.MoveAsync(999999999, "Designed")).StatusCode);
    }

    // ── owner decisions that move the card ───────────────────────────────

    private async Task<string?> ContractStatusAsync(Fixture f, long card)
    {
        await using var cmd = f.Db.CreateCommand("SELECT contract_status FROM board_card WHERE card_id = $1");
        cmd.Parameters.AddWithValue(card);
        return await cmd.ExecuteScalarAsync() as string;
    }

    private static readonly StepSpec Spec = new("Do it", ["It works"], null, "markdown", false);

    [Theory]
    [InlineData("approve", "Steps")]
    [InlineData("reject", "Ready for Contract")]
    public async Task Contract_Decision_Is409WhileWorking_AndWorksOtherwise(string action, string expectedColumn)
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Contract Review");
        await new PgStepStore(f.Db).ProposeContractAsync(card, [Spec], default);
        await f.ClaimAsync(card);

        var url = $"/api/projects/{f.Project}/cards/{card}/contract/{action}";
        await AssertWorkingConflict(await f.Http.PostAsJsonAsync(url, new { note = "change it" }));
        Assert.Equal("Contract Review", await f.ColumnAsync(card));
        Assert.Equal("proposed", await ContractStatusAsync(f, card)); // rolled back with the move

        await f.Expire(card);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Http.PostAsJsonAsync(url, new { note = "change it" })).StatusCode);
        Assert.Equal(expectedColumn, await f.ColumnAsync(card));
    }

    /// <summary>A presented attempt on a one-step plan, card in Step Review.</summary>
    private static async Task<(long Card, long Attempt)> PresentedAttemptAsync(Fixture f)
    {
        var card = await f.CardAsync("Step Review");
        var steps = new PgStepStore(f.Db);
        await steps.ProposeContractAsync(card, [Spec], default);
        var step = (await steps.GetStepsAsync(card, false, default)).Single();
        var attempt = await steps.StartAttemptAsync(step.Id, null, default);
        await steps.PresentAsync(attempt, default);
        return (card, attempt);
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("reject")]
    public async Task StepDecision_Is409WhileWorking_AndWorksOtherwise(string action)
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var (card, attempt) = await PresentedAttemptAsync(f);
        await f.ClaimAsync(card);

        var url = $"/api/projects/{f.Project}/attempts/{attempt}/{action}";
        await AssertWorkingConflict(await f.Http.PostAsJsonAsync(url, new { note = "again" }));
        Assert.Equal("Step Review", await f.ColumnAsync(card));
        var step = (await new PgStepStore(f.Db).GetStepsAsync(card, false, default)).Single();
        Assert.Equal("presented", step.Status); // decision rolled back

        await f.Expire(card);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Http.PostAsJsonAsync(url, new { note = "again" })).StatusCode);
        Assert.Equal("Steps", await f.ColumnAsync(card));
    }

    [Fact]
    public async Task Answers_WithMoveTo_Is409WhileWorking_AndWorksOtherwise()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Design Questions");
        await new PgQuestionStore(f.Db).AskAsync(card, "Ready for Design", "Ready for Design", null,
            [new NewQuestion("Which?", "Pick", null, false, [new QuestionOptionView("A"), new QuestionOptionView("B")], [])], default);
        await f.ClaimAsync(card);

        var open = await f.Http.GetFromJsonAsync<JsonElement>($"/api/projects/{f.Project}/cards/{card}/questions");
        var qid = open[0].GetProperty("id").GetInt64();
        var url = $"/api/projects/{f.Project}/cards/{card}/questions/answers";
        var body = new { answers = new[] { new { questionId = qid, selected = new[] { 0 }, text = (string?)null } } };

        await AssertWorkingConflict(await f.Http.PostAsJsonAsync(url, body));
        Assert.Equal("Design Questions", await f.ColumnAsync(card));
        Assert.Single(await f.Http.GetFromJsonAsync<JsonElement[]>($"/api/projects/{f.Project}/cards/{card}/questions") ?? []); // still open

        await f.Expire(card);
        Assert.Equal(HttpStatusCode.OK, (await f.Http.PostAsJsonAsync(url, body)).StatusCode);
        Assert.Equal("Ready for Design", await f.ColumnAsync(card));
    }

    // ── workflow ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Workflow_HasNoWorkingColumns()
    {
        var cols = await factory.ClientWith(ApiFactory.Token()).GetFromJsonAsync<List<JsonElement>>("/api/workflow");
        Assert.DoesNotContain(cols!, c => c.GetProperty("gateType").GetString() == "in_progress");
        Assert.Equal(
            ["Backlog", "Ready for Research", "Research Review", "Ready for Design", "Design Questions", "Designed", "Ready for Contract", "Contract Review",
             "Steps", "Step Review", "Ready for Code Review", "Review Questions", "Tested", "Approved", "Done", "Error"],
            cols!.Select(c => c.GetProperty("name").GetString()!).ToArray());
    }

    [Fact]
    public void WorkflowColumns_Load_RejectsInProgressState()
    {
        var path = Path.Combine(Path.GetTempPath(), "wf-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, """{"states":{"Designing":{"name":"Designing","gateType":"in_progress"}}}""");
        try
        {
            var e = Assert.Throws<InvalidOperationException>(() =>
                WorkflowColumns.Load(path, Path.GetTempPath(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
            Assert.Contains("in_progress", e.Message);
            Assert.Contains("Working columns were removed", e.Message);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("""{"states":{"Designing":{"name":"Designing","gateType":"In_Progress"}}}""", "Working columns were removed")]
    [InlineData("""{"states":{"Ready":{"name":"Ready","gateType":"agent_run","transitions":{"IN_PROGRESS":"Designing"}}}}""", "IN_PROGRESS transition")]
    [InlineData("""{"states":{"Ready":{"name":"Ready","gateType":"agent_run","transitions":{"in_progress":"Designing"}}}}""", "IN_PROGRESS transition")]
    public void WorkflowColumns_Load_RejectsLegacyWorkingSyntax_CaseInsensitively(string json, string expected)
    {
        var path = Path.Combine(Path.GetTempPath(), "wf-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, json);
        try
        {
            var e = Assert.Throws<InvalidOperationException>(() =>
                WorkflowColumns.Load(path, Path.GetTempPath(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
            Assert.Contains(expected, e.Message);
        }
        finally { File.Delete(path); }
    }
}
