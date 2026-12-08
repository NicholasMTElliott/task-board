using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;

namespace TaskBoard.Api.Tests;

/// <summary>
/// UX1 slice 9: the card list carries <c>waitingSince</c> (when the card entered its column, kept by the V38 trigger),
/// <c>unblocks</c> (open cards that depend on it) and <c>steps.currentAttempt</c>.
/// </summary>
public class InboxRankDataTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record Created(string Id);

    private sealed class Fixture : IAsyncDisposable
    {
        public required HttpClient Http { get; init; }
        public required NpgsqlDataSource Db { get; init; }
        public required string Project { get; init; }

        public async Task<long> CardAsync(string column)
        {
            var r = await Http.PostAsJsonAsync($"/api/projects/{Project}/cards", new { title = "t " + column, column });
            Assert.Equal(HttpStatusCode.Created, r.StatusCode);
            return long.Parse((await r.Content.ReadFromJsonAsync<Created>())!.Id);
        }

        public async Task<object?> ScalarAsync(string sql, params object[] args)
        {
            await using var cmd = Db.CreateCommand(sql);
            foreach (var a in args) cmd.Parameters.AddWithValue(a);
            return await cmd.ExecuteScalarAsync();
        }

        public Task ExecAsync(string sql, params object[] args) => ScalarAsync(sql, args);

        public async Task<JsonElement> ListEntryAsync(long card)
        {
            var list = await Http.GetFromJsonAsync<JsonElement>($"/api/projects/{Project}/cards");
            return list.EnumerateArray().Single(c => c.GetProperty("id").GetString() == card.ToString());
        }

        public async Task<DateTimeOffset> WaitingSinceAsync(long card) =>
            (await ListEntryAsync(card)).GetProperty("waitingSince").GetDateTimeOffset();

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
            await using var cmd = probe.CreateCommand("SELECT column_entered_utc FROM board_card LIMIT 1");
            await cmd.ExecuteScalarAsync();
        }
        catch (Exception e)
        {
            ApiFactory.FailIfDbRequired(e);
            return null;
        }
        var http = factory.ClientWith(ApiFactory.Token("owner@example.com"));
        var project = "ir-" + Guid.NewGuid().ToString("N")[..8];
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/api/projects", new { id = project })).StatusCode);
        return new Fixture { Http = http, Db = NpgsqlDataSource.Create(ApiFactory.ConnectionString), Project = project };
    }

    [Fact]
    public async Task WaitingSince_ChangesOnAnApiMove_ADecideAndAContractDecision()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Designed");
        var t0 = await f.WaitingSinceAsync(card);

        await Task.Delay(40);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Http.PostAsJsonAsync(
            $"/api/projects/{f.Project}/cards/{card}/move", new { column = "Tested" })).StatusCode);
        var t1 = await f.WaitingSinceAsync(card);
        Assert.True(t1 > t0);

        await Task.Delay(40);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Http.PostAsJsonAsync(
            $"/api/projects/{f.Project}/cards/{card}/decide", new { fromColumn = "Tested", to = "Approved", note = "go" })).StatusCode);
        var t2 = await f.WaitingSinceAsync(card);
        Assert.True(t2 > t1);

        var plan = await f.CardAsync("Contract Review");
        await f.ExecAsync("UPDATE board_card SET contract_status = 'proposed' WHERE card_id = $1", plan);
        await f.ExecAsync("INSERT INTO task_step (card_id, seq, label, title) VALUES ($1, 1, '1', 'One')", plan);
        var p0 = await f.WaitingSinceAsync(plan);
        await Task.Delay(40);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Http.PostAsync($"/api/projects/{f.Project}/cards/{plan}/contract/approve", null)).StatusCode);
        Assert.True(await f.WaitingSinceAsync(plan) > p0);
    }

    [Fact]
    public async Task WaitingSince_DoesNotChangeOnACommentASectionEditOrAFieldSet()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Designed");
        var t0 = await f.WaitingSinceAsync(card);

        await Task.Delay(40);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Http.PostAsJsonAsync(
            $"/api/projects/{f.Project}/cards/{card}/comments", new { body = "hello" })).StatusCode);
        await f.ExecAsync(
            "INSERT INTO card_section (card_id, section_key, content, content_hash, position, updated_by, updated_kind) VALUES ($1, 'design', 'v1', '', 0, 'agent', 'agent')", card);
        var hash = (string)(await f.ScalarAsync("SELECT content_hash FROM card_section WHERE card_id = $1 AND section_key = 'design'", card))!;
        var edit = await f.Http.PutAsJsonAsync($"/api/projects/{f.Project}/cards/{card}/sections/design", new { content = "v2", baseHash = hash });
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        await f.ExecAsync("UPDATE board_card SET priority = 'P1', estimate = 3, fields = '{\"a\":\"b\"}'::jsonb, updated_at_utc = NOW() WHERE card_id = $1", card);

        Assert.Equal(t0, await f.WaitingSinceAsync(card));
    }

    [Fact]
    public async Task Unblocks_CountsOpenDependents_NotDoneClosedOrBacklogOnes()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var blocker = await f.CardAsync("Designed");
        var waiting = await f.CardAsync("Ready for Design");
        var alsoWaiting = await f.CardAsync("Tested");
        var done = await f.CardAsync("Done");
        var closed = await f.CardAsync("Designed");
        var backlog = await f.CardAsync("Backlog");
        await f.ExecAsync("UPDATE board_card SET is_closed = TRUE WHERE card_id = $1", closed);
        foreach (var dependent in new[] { waiting, alsoWaiting, done, closed, backlog })
            await f.ExecAsync("INSERT INTO board_card_dependency (blocked_card_id, blocker_card_id) VALUES ($1, $2)", dependent, blocker);

        Assert.Equal(2, (await f.ListEntryAsync(blocker)).GetProperty("unblocks").GetInt32());
        Assert.Equal(0, (await f.ListEntryAsync(waiting)).GetProperty("unblocks").GetInt32());
    }

    [Fact]
    public async Task CurrentAttempt_IsTheLatestAttemptOfTheCurrentStep()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Step Review");
        var s1 = (long)(await f.ScalarAsync("INSERT INTO task_step (card_id, seq, label, title, status) VALUES ($1, 1, '1', 'One', 'accepted') RETURNING step_id", card))!;
        var s2 = (long)(await f.ScalarAsync("INSERT INTO task_step (card_id, seq, label, title, status) VALUES ($1, 2, '2', 'Two', 'presented') RETURNING step_id", card))!;
        foreach (var n in new[] { 1, 2, 3 })
            await f.ExecAsync("INSERT INTO step_attempt (step_id, n, status) VALUES ($1, $2, 'accepted')", s1, n);
        await f.ExecAsync("INSERT INTO step_attempt (step_id, n, status) VALUES ($1, 1, 'rejected')", s2);
        await f.ExecAsync("INSERT INTO step_attempt (step_id, n, status) VALUES ($1, 2, 'presented')", s2);

        var steps = (await f.ListEntryAsync(card)).GetProperty("steps");
        Assert.Equal("2", steps.GetProperty("currentLabel").GetString());
        Assert.Equal(2, steps.GetProperty("currentAttempt").GetInt32());

        // A card with no attempt yet reports none; one with every step accepted has no current step.
        var fresh = await f.CardAsync("Steps");
        await f.ExecAsync("INSERT INTO task_step (card_id, seq, label, title) VALUES ($1, 1, '1', 'One')", fresh);
        Assert.Equal(JsonValueKind.Null, (await f.ListEntryAsync(fresh)).GetProperty("steps").GetProperty("currentAttempt").ValueKind);
    }
}
