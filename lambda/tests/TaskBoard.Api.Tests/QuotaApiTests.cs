using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using TaskBoard.Api.Board;
using TaskBoard.Board.Quota;

namespace TaskBoard.Api.Tests;

/// <summary>P4-3 slice 4: <c>card.wait</c>, the quota decision endpoint, and the spec the API builds from the workflow file.</summary>
[Collection("UiNotify")] // a quota change notifies every project, so these never overlap the live and notify tests
public class QuotaApiTests
{
    private static string WorkflowFile()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "fixtures", "quota-parity.workflow.json"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "fixtures", "quota-parity.workflow.json");
    }

    // ── The spec the API builds (the Worker test asserts the same lines) ─────

    [Fact]
    public void ApiSpec_ForTheParityWorkflow_IsTheExpectedOne()
    {
        var wf = WorkflowColumns.Load(WorkflowFile(), AppContext.BaseDirectory, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var lines = wf.States.Select(s => Describe(s.Quota!)).ToArray();
        Assert.Equal(
        [
            "Backlog:",
            "Ready for Design:se|claude|ask|codex|S|main;gate|claude|wait|codex|S|main;sec_role|claude|substitute|-|S|main",
            "Ready for Build:se2|claude,codex|wait||C|main;judge|codex|wait||S|evaluator",
            "Ready for Mixed:se3|claude|wait||CQ|main;judge|codex|wait||S|evaluator",
            "Ready for Local:local||wait||S|main",
            "Approved:merger|claude|wait||S|merge",
            "Designed:",
            "Done:",
        ], lines);
    }

    private static string Describe(QuotaStateSpec spec) => spec.StateName + ":" + string.Join(";", spec.Roles.Select(r =>
        $"{r.Name}|{string.Join(",", r.Families)}|{r.Policy}|{string.Join(",", r.FallbackFamilies.Select(f => f ?? "-"))}|{(r.Chain ? (r.QuotaFree ? "CQ" : "C") : "S")}|{r.Use}"));

    // ── card.wait and the decision ───────────────────────────────────────────

    private sealed class Fx : IAsyncDisposable
    {
        public required ApiFactory Factory { get; init; }
        public required HttpClient Http { get; init; }
        public required NpgsqlDataSource Db { get; init; }
        public required string Project { get; init; }
        public required string Account { get; init; }
        public PgHarnessQuota Quota => new(Db);

        public async Task<long> CardAsync(string column)
        {
            var r = await Http.PostAsJsonAsync($"/api/projects/{Project}/cards", new { title = "t", column });
            return long.Parse((await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!);
        }

        public Task MarkOutAsync(string family = "claude", DateTime? resets = null, string? type = null) =>
            Quota.MarkOutAsync(family, family == "claude" ? Account : Account + "-" + family, resets, type, null, default);

        public async Task<JsonElement> ListAsync(long card)
        {
            var all = await Http.GetFromJsonAsync<JsonElement>($"/api/projects/{Project}/cards");
            return all.EnumerateArray().Single(c => c.GetProperty("id").GetString() == card.ToString());
        }

        public async Task<JsonElement?> WaitAsync(long card)
        {
            var c = await ListAsync(card);
            return c.TryGetProperty("wait", out var w) && w.ValueKind == JsonValueKind.Object ? w : null;
        }

        public Task<HttpResponseMessage> DecideAsync(long card, string choice, string episode) =>
            Http.PostAsJsonAsync($"/api/projects/{Project}/cards/{card}/quota-decision", new { choice, episode });

        public async Task<string> ScalarAsync(string sql, params object[] args)
        {
            await using var cmd = Db.CreateCommand(sql);
            foreach (var a in args) cmd.Parameters.AddWithValue(a);
            return (await cmd.ExecuteScalarAsync())?.ToString() ?? "";
        }

        public async ValueTask DisposeAsync()
        {
            await using (var cmd = Db.CreateCommand("DELETE FROM harness_quota WHERE account_key LIKE $1"))
            {
                cmd.Parameters.AddWithValue(Account + "%");
                await cmd.ExecuteNonQueryAsync();
            }
            await using (var cmd = Db.CreateCommand("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1"))
            {
                cmd.Parameters.AddWithValue(Project);
                await cmd.ExecuteNonQueryAsync();
            }
            await Db.DisposeAsync();
            await Factory.DisposeAsync();
        }
    }

    private static async Task<Fx?> StartAsync()
    {
        try
        {
            await using var probe = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
            await using var cmd = probe.CreateCommand("SELECT 1 FROM harness_quota LIMIT 1");
            await cmd.ExecuteScalarAsync();
        }
        catch (Exception e)
        {
            ApiFactory.FailIfDbRequired(e);
            return null;
        }
        var account = "t-" + Guid.NewGuid().ToString("N")[..10];
        var factory = new ApiFactory { WorkflowPath = WorkflowFile(), Settings = { ["Quota:ClaudeAccount"] = account, ["Quota:CodexAccount"] = account + "-codex" } };
        var http = factory.ClientWith(ApiFactory.Token("owner@example.com"));
        var project = "q-" + Guid.NewGuid().ToString("N")[..8];
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/api/projects", new { id = project })).StatusCode);
        return new Fx { Factory = factory, Http = http, Db = NpgsqlDataSource.Create(ApiFactory.ConnectionString), Project = project, Account = account };
    }

    [Fact]
    public async Task NoQuotaRows_NoCardWaits()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Ready for Design");
        Assert.Null(await f.WaitAsync(card));
    }

    [Fact]
    public async Task ClaudeOut_AskCardAsksTheOwner_ChainAndLocalCardsDoNotWait_DetailAgrees()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var design = await f.CardAsync("Ready for Design");
        var build = await f.CardAsync("Ready for Build");
        var local = await f.CardAsync("Ready for Local");
        var backlog = await f.CardAsync("Backlog");
        var reset = DateTime.UtcNow.AddHours(2);
        await f.MarkOutAsync(resets: reset, type: "five_hour");

        var w = (await f.WaitAsync(design))!.Value;
        Assert.Equal("quota", w.GetProperty("reason").GetString());
        Assert.Equal("Claude", w.GetProperty("provider").GetString());
        Assert.Equal("ask", w.GetProperty("policy").GetString());
        Assert.True(w.GetProperty("needsOwner").GetBoolean());
        Assert.True(w.GetProperty("canSubstitute").GetBoolean());
        Assert.Equal("Codex", w.GetProperty("substituteProvider").GetString());
        Assert.Equal("five_hour", w.GetProperty("limitType").GetString());
        Assert.InRange((w.GetProperty("resetsAt").GetDateTimeOffset() - reset).TotalSeconds, -2, 2);
        Assert.Equal(JsonValueKind.Null, w.GetProperty("decided").ValueKind);

        Assert.Null(await f.WaitAsync(build));   // the chain has Codex
        Assert.Null(await f.WaitAsync(local));   // a local model has no quota
        Assert.Null(await f.WaitAsync(backlog)); // not an agent column

        var detail = await f.Http.GetFromJsonAsync<JsonElement>($"/api/projects/{f.Project}/cards/{design}");
        Assert.Equal(w.GetProperty("episode").GetString(), detail.GetProperty("card").GetProperty("wait").GetProperty("episode").GetString());
    }

    [Fact]
    public async Task BothOut_NothingCanSubstitute_ChainIsHeldToo()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var design = await f.CardAsync("Ready for Design");
        var build = await f.CardAsync("Ready for Build");
        await f.MarkOutAsync();
        await f.MarkOutAsync("codex");

        var w = (await f.WaitAsync(design))!.Value;
        Assert.False(w.GetProperty("canSubstitute").GetBoolean());
        Assert.False(w.GetProperty("needsOwner").GetBoolean());
        Assert.NotNull(await f.WaitAsync(build));
    }

    [Fact]
    public async Task WorkingCard_NeverWaits()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var design = await f.CardAsync("Ready for Design");
        await f.MarkOutAsync();
        await f.ScalarAsync("UPDATE board_card SET claim_token='t', claim_expires_utc=now()+interval '2 minutes', claimed_column=column_name, claimed_by='w', claimed_at_utc=now() WHERE card_id=$1", design);
        Assert.Null(await f.WaitAsync(design));
    }

    [Fact]
    public async Task ProbeOpen_ShowsNoWait_UntilSomeoneHoldsTheSlot()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var design = await f.CardAsync("Ready for Design");
        await f.MarkOutAsync();
        Assert.NotNull(await f.WaitAsync(design));
        await f.ScalarAsync("UPDATE harness_quota SET next_probe_utc = now() - interval '1 second' WHERE account_key = $1", f.Account);
        Assert.Null(await f.WaitAsync(design)); // the primary runs: it is the probe
        await f.ScalarAsync("UPDATE harness_quota SET probe_until_utc = now() + interval '5 minutes' WHERE account_key = $1", f.Account);
        Assert.NotNull(await f.WaitAsync(design)); // another run holds the slot
    }

    [Fact]
    public async Task Decisions_WaitSubstituteTryNow_AndTheirRefusals()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var design = await f.CardAsync("Ready for Design");
        var comments = await f.ScalarAsync("SELECT count(*) FROM board_comment WHERE card_id = $1", design);
        await f.MarkOutAsync();
        var episode = (await f.WaitAsync(design))!.Value.GetProperty("episode").GetString()!;

        Assert.Equal(HttpStatusCode.BadRequest, (await f.DecideAsync(design, "burn", episode)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.DecideAsync(999999999, "wait", episode)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await f.DecideAsync(design, "wait", "2020-01-01T00:00:00.0000000Z")).StatusCode); // stale page

        // Wait: stops the question, keeps the hold, touches no claim column.
        Assert.Equal(HttpStatusCode.NoContent, (await f.DecideAsync(design, "wait", episode)).StatusCode);
        var after = (await f.WaitAsync(design))!.Value;
        Assert.Equal("wait", after.GetProperty("decided").GetString());
        Assert.False(after.GetProperty("needsOwner").GetBoolean());
        Assert.Equal("", await f.ScalarAsync("SELECT coalesce(claim_token, '') FROM board_card WHERE card_id = $1", design));
        Assert.Equal(comments, await f.ScalarAsync("SELECT count(*) FROM board_comment WHERE card_id = $1", design)); // no comment: it would change the rerun hash
        Assert.Equal("1", await f.ScalarAsync("SELECT count(*) FROM card_event WHERE card_id = $1 AND outcome = 'quota_decision'", design));
        // The history shows it as the owner's, not an agent's (it is still not a comment).
        var detail = await f.Http.GetFromJsonAsync<JsonElement>($"/api/projects/{f.Project}/cards/{design}");
        var entry = detail.GetProperty("history").EnumerateArray().Single(h => h.GetProperty("outcome").GetString() == "quota_decision");
        Assert.False(entry.GetProperty("isAgent").GetBoolean());

        // Substitute: the card is no longer held; the decision waits for the worker.
        Assert.Equal(HttpStatusCode.NoContent, (await f.DecideAsync(design, "substitute", episode)).StatusCode);
        var chosen = (await f.WaitAsync(design))!.Value; // still shown, as chosen, until a worker picks the card up
        Assert.Equal("substitute", chosen.GetProperty("decided").GetString());
        Assert.False(chosen.GetProperty("needsOwner").GetBoolean());
        Assert.Equal("Codex", chosen.GetProperty("substituteProvider").GetString());
        Assert.Equal("substitute", await f.ScalarAsync("SELECT choice FROM card_quota_decision WHERE card_id = $1 AND consumed_at_utc IS NULL ORDER BY decision_id DESC LIMIT 1", design));

        // A later wait cancels it.
        Assert.Equal(HttpStatusCode.NoContent, (await f.DecideAsync(design, "wait", episode)).StatusCode);
        Assert.Equal("wait", (await f.WaitAsync(design))!.Value.GetProperty("decided").GetString());

        // Try now opens the probe account-wide: the card is not held any more.
        Assert.Equal(HttpStatusCode.NoContent, (await f.DecideAsync(design, "try_now", episode)).StatusCode);
        Assert.Null(await f.WaitAsync(design));

        // The quota is no longer out (a probe came back; try_now above had opened it): refused.
        await f.Quota.ClearAsync("claude", f.Account, null, default);
        Assert.Equal(HttpStatusCode.Conflict, (await f.DecideAsync(design, "wait", episode)).StatusCode);
    }

    [Fact]
    public async Task Substitute_WithoutAnAlternative_Is400_AndAWorkingCardIs409()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var design = await f.CardAsync("Ready for Design");
        await f.MarkOutAsync();
        await f.MarkOutAsync("codex"); // no usable fallback
        var episode = (await f.WaitAsync(design))!.Value.GetProperty("episode").GetString()!;
        Assert.Equal(HttpStatusCode.BadRequest, (await f.DecideAsync(design, "substitute", episode)).StatusCode);

        await f.ScalarAsync("UPDATE board_card SET claim_token='t', claim_expires_utc=now()+interval '2 minutes', claimed_column=column_name, claimed_by='w', claimed_at_utc=now() WHERE card_id=$1", design);
        var r = await f.DecideAsync(design, "wait", episode);
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("An agent is working on this card", await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task OtherProject_CannotDecideThisCard()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var design = await f.CardAsync("Ready for Design");
        await f.MarkOutAsync();
        var episode = (await f.WaitAsync(design))!.Value.GetProperty("episode").GetString()!;
        var other = "q-" + Guid.NewGuid().ToString("N")[..8];
        await f.Http.PostAsJsonAsync("/api/projects", new { id = other });
        try
        {
            Assert.Equal(HttpStatusCode.NotFound, (await f.Http.PostAsJsonAsync(
                $"/api/projects/{other}/cards/{design}/quota-decision", new { choice = "wait", episode })).StatusCode);
        }
        finally { await f.ScalarAsync("DELETE FROM board_project WHERE project_id = $1", other); }
    }
}
