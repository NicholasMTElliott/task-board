using System.Net;
using System.Net.Http.Json;
using Npgsql;

namespace TaskBoard.Api.Tests;

/// <summary>
/// UX1 slice 1b: <c>POST …/decide</c> is a note and a move in one transaction, refused if the card moved,
/// has open questions or is being worked; contract approve can name the steps the owner was shown.
/// </summary>
public class DecideEndpointTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record Created(string Id);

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

        public Task<HttpResponseMessage> DecideAsync(long card, string from, string to, string? note = null, string? project = null) =>
            Http.PostAsJsonAsync($"/api/projects/{project ?? Project}/cards/{card}/decide", new { fromColumn = from, to, note });

        public async Task<string> ColumnAsync(long card) => (string)(await ScalarAsync("SELECT column_name FROM board_card WHERE card_id = $1", card))!;

        public async Task<List<(string Author, string Body)>> CommentsAsync(long card)
        {
            await using var cmd = Db.CreateCommand("SELECT author, body FROM board_comment WHERE card_id = $1 ORDER BY comment_id");
            cmd.Parameters.AddWithValue(card);
            await using var r = await cmd.ExecuteReaderAsync();
            var list = new List<(string, string)>();
            while (await r.ReadAsync()) list.Add((r.GetString(0), r.GetString(1)));
            return list;
        }

        public async Task<object?> ScalarAsync(string sql, params object[] args)
        {
            await using var cmd = Db.CreateCommand(sql);
            foreach (var a in args) cmd.Parameters.AddWithValue(a);
            return await cmd.ExecuteScalarAsync();
        }

        public async Task ExecAsync(string sql, params object[] args)
        {
            await using var cmd = Db.CreateCommand(sql);
            foreach (var a in args) cmd.Parameters.AddWithValue(a);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task ClaimAsync(long card) =>
            await ExecAsync(
                """
                UPDATE board_card SET claim_token = 'tok', claim_expires_utc = NOW() + interval '2 minutes',
                    claimed_by = 'Cairns on HOST', claimed_at_utc = NOW(), claimed_column = column_name WHERE card_id = $1
                """, card);

        public async Task OpenQuestionAsync(long card) =>
            await ExecAsync(
                "INSERT INTO card_question (card_id, batch_id, seq, asked_in, question) VALUES ($1, gen_random_uuid(), 1, 'Ready for Design', 'Which one?')", card);

        public async Task<long[]> StepsAsync(long card, params string[] titles)
        {
            var ids = new List<long>();
            for (var i = 0; i < titles.Length; i++)
                ids.Add((long)(await ScalarAsync(
                    "INSERT INTO task_step (card_id, seq, label, title) VALUES ($1, $2, $3, $4) RETURNING step_id", card, i + 1, (i + 1).ToString(), titles[i]))!);
            return [.. ids];
        }

        public async ValueTask DisposeAsync()
        {
            await ExecAsync("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1", Project);
            await Db.DisposeAsync();
        }
    }

    private async Task<Fixture?> StartAsync()
    {
        try
        {
            await using var probe = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
            await using var cmd = probe.CreateCommand("SELECT claimed_column FROM board_card LIMIT 1");
            await cmd.ExecuteScalarAsync();
        }
        catch (Exception e)
        {
            ApiFactory.FailIfDbRequired(e);
            return null;
        }
        var http = factory.ClientWith(ApiFactory.Token("owner@example.com"));
        var project = "dc-" + Guid.NewGuid().ToString("N")[..8];
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/api/projects", new { id = project })).StatusCode);
        return new Fixture { Http = http, Db = NpgsqlDataSource.Create(ApiFactory.ConnectionString), Project = project };
    }

    private static async Task AssertConflict(HttpResponseMessage r, string message)
    {
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains(message, await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Decide_MovesAndPostsTheNote_AsTheSignedInUser()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Designed");

        var r = await f.DecideAsync(card, "Designed", "Ready for Contract", "  Looks right.  ");
        Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);
        Assert.Equal("Ready for Contract", await f.ColumnAsync(card));
        var comments = await f.CommentsAsync(card);
        Assert.Equal([("owner@example.com", "Looks right.")], comments);
    }

    [Fact]
    public async Task Decide_WithoutANote_WritesNoComment()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Tested");
        Assert.Equal(HttpStatusCode.NoContent, (await f.DecideAsync(card, "Tested", "Approved", "   ")).StatusCode);
        Assert.Equal("Approved", await f.ColumnAsync(card));
        Assert.Empty(await f.CommentsAsync(card));
    }

    [Fact]
    public async Task Decide_WhenTheCardMovedSinceOpened_Is409WithNothingWritten()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Designed");
        await f.ExecAsync("UPDATE board_card SET column_name = 'Ready for Design' WHERE card_id = $1", card);

        await AssertConflict(await f.DecideAsync(card, "Designed", "Ready for Contract", "late note"), "This card moved since you opened it");
        Assert.Equal("Ready for Design", await f.ColumnAsync(card));
        Assert.Empty(await f.CommentsAsync(card));
    }

    [Fact]
    public async Task Decide_WhileAWorkerRunsTheCard_Is409WithNothingWritten()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Tested");
        await f.ClaimAsync(card);

        await AssertConflict(await f.DecideAsync(card, "Tested", "Approved", "note"), "An agent is working on this card");
        Assert.Equal("Tested", await f.ColumnAsync(card));
        Assert.Empty(await f.CommentsAsync(card));
    }

    [Fact]
    public async Task Decide_WithOpenQuestions_Is409WithNothingWritten()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Design Questions");
        await f.OpenQuestionAsync(card);

        await AssertConflict(await f.DecideAsync(card, "Design Questions", "Ready for Design", "note"), "This card has open questions");
        Assert.Equal("Design Questions", await f.ColumnAsync(card));
        Assert.Empty(await f.CommentsAsync(card));
    }

    [Fact]
    public async Task Decide_Precedence_MovedThenQuestionsThenWorking()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Design Questions");
        await f.OpenQuestionAsync(card);
        await f.ClaimAsync(card);

        await AssertConflict(await f.DecideAsync(card, "Designed", "Ready for Design"), "This card moved since you opened it");
        await AssertConflict(await f.DecideAsync(card, "Design Questions", "Ready for Design"), "This card has open questions");
    }

    [Fact]
    public async Task Decide_OtherProject_Is404_UnknownColumn_And_LongNote_Are400()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Designed");
        var other = "dc-" + Guid.NewGuid().ToString("N")[..8];
        Assert.Equal(HttpStatusCode.Created, (await f.Http.PostAsJsonAsync("/api/projects", new { id = other })).StatusCode);
        try
        {
            Assert.Equal(HttpStatusCode.NotFound, (await f.DecideAsync(card, "Designed", "Ready for Contract", project: other)).StatusCode);
            Assert.Equal("Designed", await f.ColumnAsync(card));
        }
        finally
        {
            await f.ExecAsync("DELETE FROM board_project WHERE project_id = $1", other);
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await f.DecideAsync(card, "Designed", "No Such Column")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.DecideAsync(card, "Designed", "Ready for Contract", new string('x', 4001))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await f.DecideAsync(card, "Designed", "Ready for Contract", new string('x', 4000))).StatusCode);
    }

    private static Task<HttpResponseMessage> ApproveAsync(Fixture f, long card, long[]? stepIds) =>
        stepIds is null
            ? f.Http.PostAsync($"/api/projects/{f.Project}/cards/{card}/contract/approve", null)
            : f.Http.PostAsJsonAsync($"/api/projects/{f.Project}/cards/{card}/contract/approve", new { stepIds });

    private static async Task<string?> ContractStatusAsync(Fixture f, long card) =>
        await f.ScalarAsync("SELECT contract_status FROM board_card WHERE card_id = $1", card) as string;

    [Fact]
    public async Task ContractApprove_MatchingStepIds_Is204()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Contract Review");
        await f.ExecAsync("UPDATE board_card SET contract_status = 'proposed' WHERE card_id = $1", card);
        var ids = await f.StepsAsync(card, "One", "Two");

        Assert.Equal(HttpStatusCode.NoContent, (await ApproveAsync(f, card, [.. ids.Reverse()])).StatusCode);
        Assert.Equal("approved", await ContractStatusAsync(f, card));
        Assert.Equal("Steps", await f.ColumnAsync(card));
    }

    [Fact]
    public async Task ContractApprove_ChangedPlan_Is409_StatusStillProposed()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Contract Review");
        await f.ExecAsync("UPDATE board_card SET contract_status = 'proposed' WHERE card_id = $1", card);
        var shown = await f.StepsAsync(card, "One");
        await f.ExecAsync("DELETE FROM task_step WHERE card_id = $1", card); // re-proposed after the owner opened it
        await f.StepsAsync(card, "One again", "Two");

        await AssertConflict(await ApproveAsync(f, card, shown), "The plan changed since you opened it");
        Assert.Equal("proposed", await ContractStatusAsync(f, card));
        Assert.Equal("Contract Review", await f.ColumnAsync(card));
    }

    [Fact]
    public async Task ContractApprove_NoBody_BehavesAsBefore()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Contract Review");
        await f.ExecAsync("UPDATE board_card SET contract_status = 'proposed' WHERE card_id = $1", card);
        await f.StepsAsync(card, "One");

        Assert.Equal(HttpStatusCode.NoContent, (await ApproveAsync(f, card, null)).StatusCode);
        Assert.Equal("approved", await ContractStatusAsync(f, card));
    }
}
