using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using TaskBoard.Api.Board;

namespace TaskBoard.Api.Tests;

/// <summary>
/// P4-1a slice 2: <c>GET /api/projects/{p}/workers</c> (project-scoped, status and age from the database clock), the sweeper
/// that turns "stopped reporting" into a row change, and the <c>{project} 0 W</c> notification (a heartbeat alone is silent).
/// </summary>
public class WorkersApiTests
{
    private static async Task WithDbAsync(Func<LiveDb, Task> body)
    {
        var f = await LiveDb.TryCreateAsync();
        if (f is null) return;
        await using (f) await body(f);
    }

    private static async Task<Guid> AddWorkerAsync(LiveDb db, string state = "running", int seenSecondsAgo = 0, string name = "Worker one",
        string? project = null, string host = "HOST")
    {
        var id = Guid.NewGuid();
        await db.ExecAsync(
            "INSERT INTO worker (worker_id, project_id, display_name, host, os, mode, version, state, last_seen_utc) " +
            "VALUES ($1, $2, $3, $4, 'TestOS', 'polling', '1.2.3', $5, now() - make_interval(secs => $6))",
            id, project ?? db.Project, name, host, state, (double)seenSecondsAgo);
        return id;
    }

    private static async Task<JsonElement> GetAsync(ApiFactory f, string project, string? token = null)
    {
        var res = await f.ClientWith(token ?? ApiFactory.Token()).GetAsync($"/api/projects/{project}/workers");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<JsonElement>());
    }

    [Fact]
    public async Task Auth_UnknownProject_AndScoping() => await WithDbAsync(async db =>
    {
        await using var f = new ApiFactory();
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.ClientWith(null).GetAsync($"/api/projects/{db.Project}/workers")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await f.ClientWith(ApiFactory.Token("stranger@example.com")).GetAsync($"/api/projects/{db.Project}/workers")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.ClientWith(ApiFactory.Token()).GetAsync("/api/projects/no-such-project/workers")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.ClientWith(ApiFactory.Token()).GetAsync("/api/projects/Bad_Slug/workers")).StatusCode);

        var other = await LiveDb.TryCreateAsync();
        if (other is null) return;
        await using (other)
        {
            await AddWorkerAsync(db, name: "Mine");
            await AddWorkerAsync(other, name: "Theirs");
            var mine = await GetAsync(f, db.Project);
            Assert.Equal(["Mine"], mine.GetProperty("workers").EnumerateArray().Select(w => w.GetProperty("name").GetString()!).ToArray());
            Assert.Equal(45, mine.GetProperty("lostAfterSeconds").GetInt32());
        }
    });

    [Fact]
    public async Task Status_AndAge_AreDerivedInSql_AndOrdered() => await WithDbAsync(async db =>
    {
        await using var f = new ApiFactory();
        await AddWorkerAsync(db, "stopped", 3600, "Stopped one");
        await AddWorkerAsync(db, "running", 100, "Silent one");
        await AddWorkerAsync(db, "stopping", 200, "Silent stopping");
        await AddWorkerAsync(db, "running", 2, "Fresh one");
        await AddWorkerAsync(db, "stopping", 5, "Finishing one");

        var ws = (await GetAsync(f, db.Project)).GetProperty("workers").EnumerateArray().ToList();
        string Status(string name) => ws.Single(w => w.GetProperty("name").GetString() == name).GetProperty("status").GetString()!;
        Assert.Equal("running", Status("Fresh one"));
        Assert.Equal("stopping", Status("Finishing one"));
        Assert.Equal("lost", Status("Silent one"));
        Assert.Equal("lost", Status("Silent stopping"));
        Assert.Equal("stopped", Status("Stopped one")); // a stopped worker is never lost, however old
        var silent = ws.Single(w => w.GetProperty("name").GetString() == "Silent one");
        Assert.InRange(silent.GetProperty("secondsSinceSeen").GetDouble(), 99, 110);
        Assert.Equal("running", silent.GetProperty("state").GetString()); // the stored state is untouched
        // running and stopping first, then lost, then stopped
        var order = ws.Select(w => w.GetProperty("status").GetString()!).ToList();
        Assert.Equal(order.OrderBy(s => s is "running" or "stopping" ? 0 : s == "lost" ? 1 : 2).ToList(), order);
    });

    [Fact]
    public async Task Card_IsTheWorkingRuleOnly() => await WithDbAsync(async db =>
    {
        await using var f = new ApiFactory();
        var live = await AddWorkerAsync(db, name: "Has a card");
        var expired = await AddWorkerAsync(db, name: "Expired lease");
        var moved = await AddWorkerAsync(db, name: "Card moved on");
        async Task<long> Claim(Guid worker, string interval, bool sameColumn)
        {
            var card = await db.NewCardAsync("Ready for Design");
            await db.ExecAsync(
                $"UPDATE board_card SET title = 'Card for ' || $2, claim_token = 'tok' || $1::text, claim_expires_utc = now() + interval '{interval}', claimed_by = 'x', claimed_at_utc = now(), claimed_column = $4, claimed_worker_id = $3 WHERE card_id = $1",
                card, worker.ToString("N")[..6], worker, sameColumn ? "Ready for Design" : "Somewhere else");
            return card;
        }
        var c1 = await Claim(live, "90 seconds", true);
        await Claim(expired, "-5 seconds", true);
        await Claim(moved, "90 seconds", false);

        var ws = (await GetAsync(f, db.Project)).GetProperty("workers").EnumerateArray().ToList();
        JsonElement Card(string name) => ws.Single(w => w.GetProperty("name").GetString() == name).GetProperty("card");
        var card1 = Card("Has a card");
        Assert.Equal(c1.ToString(), card1.GetProperty("id").GetString());
        Assert.Equal("Ready for Design", card1.GetProperty("column").GetString());
        Assert.InRange(card1.GetProperty("secondsLeft").GetDouble(), 60, 91);
        Assert.Equal(JsonValueKind.Null, Card("Expired lease").ValueKind);
        Assert.Equal(JsonValueKind.Null, Card("Card moved on").ValueKind);
    });

    [Fact]
    public async Task NamesAndTitles_AreCutAndStrippedOfControls() => await WithDbAsync(async db =>
    {
        await using var f = new ApiFactory();
        await AddWorkerAsync(db, name: new string('N', 300) + "‮\u0007end");
        var w = (await GetAsync(f, db.Project)).GetProperty("workers")[0];
        var name = w.GetProperty("name").GetString()!;
        Assert.Equal(100, name.Length);
        Assert.DoesNotContain('‮', name);
    });

    // ── notifications ────────────────────────────────────────────────────

    [Fact]
    public async Task OnlyInsertDeleteStateAndLostChanges_Notify() => await WithDbAsync(async db =>
    {
        var w = $"{db.Project} 0 W";
        Guid id = Guid.Empty;
        Assert.Equal([w], await db.CollectAsync(async () => id = await AddWorkerAsync(db)));
        Assert.Empty(await db.CollectAsync(() => db.ExecAsync("UPDATE worker SET last_seen_utc = now() WHERE worker_id = $1", id)));
        Assert.Equal([w], await db.CollectAsync(() => db.ExecAsync("UPDATE worker SET state = 'stopping' WHERE worker_id = $1", id)));
        Assert.Equal([w], await db.CollectAsync(() => db.ExecAsync("UPDATE worker SET lost_at_utc = now() WHERE worker_id = $1", id)));
        Assert.Equal([w], await db.CollectAsync(() => db.ExecAsync("UPDATE worker SET last_seen_utc = now(), lost_at_utc = NULL WHERE worker_id = $1", id)));
        Assert.Empty(await db.CollectAsync(() => db.ExecAsync("UPDATE worker SET last_seen_utc = now(), lost_at_utc = NULL WHERE worker_id = $1", id)));
        Assert.Equal([w], await db.CollectAsync(() => db.ExecAsync("DELETE FROM worker WHERE worker_id = $1", id)));
    });

    [Fact]
    public async Task DeletingAWorkersCard_ClaimColumn_DoesNotNotifyAsAWorkerChange() => await WithDbAsync(async db =>
    {
        // Deleting a worker row sets claimed_worker_id NULL on its cards; that is a W notification only, never a card (L) one.
        var id = await AddWorkerAsync(db);
        var card = await db.NewCardAsync("Backlog");
        await db.ExecAsync("UPDATE board_card SET claimed_worker_id = $2 WHERE card_id = $1", card, id);
        var seen = await db.CollectAsync(() => db.ExecAsync("DELETE FROM worker WHERE worker_id = $1", id));
        Assert.Equal([$"{db.Project} 0 W"], seen);
    });

    // ── the sweeper ──────────────────────────────────────────────────────

    [Fact]
    public async Task Sweep_MarksLost_Once_ADeadWorkersLaterBeatClears_AndOldRowsGo() => await WithDbAsync(async db =>
    {
        var o = new WorkersOptions();
        var silent = await AddWorkerAsync(db, "running", 100, "Silent");
        var fresh = await AddWorkerAsync(db, "running", 2, "Fresh");
        var oldStopped = await AddWorkerAsync(db, "stopped", 3 * 86400, "Old stopped");
        var recentStopped = await AddWorkerAsync(db, "stopped", 3600, "Recent stopped");

        // The sweep is global and every test API host runs one at startup, so a parallel test may sweep these rows first:
        // assert on this test's rows, never on the returned counts.
        object? LostAt(Guid id) => db.ScalarAsync("SELECT lost_at_utc FROM worker WHERE worker_id = $1", id).Result;
        await WorkerSweeper.SweepAsync(db.Db, o, CancellationToken.None);
        var firstMark = LostAt(silent);
        Assert.NotEqual(DBNull.Value, firstMark);
        Assert.Equal(DBNull.Value, LostAt(fresh));
        Assert.Equal(0L, await db.ScalarAsync("SELECT count(*) FROM worker WHERE worker_id = $1", oldStopped));
        Assert.Equal(1L, await db.ScalarAsync("SELECT count(*) FROM worker WHERE worker_id = $1", recentStopped));

        // idempotent: a second sweep keeps the first mark
        await WorkerSweeper.SweepAsync(db.Db, o, CancellationToken.None);
        Assert.Equal(firstMark, LostAt(silent));

        // the worker was only slow: its next beat clears the mark, and a sweep leaves it clear
        await db.ExecAsync("UPDATE worker SET last_seen_utc = now(), lost_at_utc = NULL WHERE worker_id = $1", silent);
        Assert.Equal(DBNull.Value, LostAt(silent));
        await WorkerSweeper.SweepAsync(db.Db, o, CancellationToken.None);
        Assert.Equal(DBNull.Value, LostAt(silent));
    });

    [Fact]
    public async Task TheHostedSweeper_MarksAndNotifies() => await WithDbAsync(async db =>
    {
        await using var f = new ApiFactory { Settings = { ["Workers:SweepSeconds"] = "1", ["Workers:LostAfterSeconds"] = "5" } };
        _ = f.Server; // start the host (and its sweeper)
        var silent = await AddWorkerAsync(db, "running", 60, "Silent");
        await db.BarrierAsync(); // the insert's own notification is behind us
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && await db.ScalarAsync("SELECT lost_at_utc FROM worker WHERE worker_id = $1", silent) is DBNull)
            await Task.Delay(250);
        Assert.NotEqual(DBNull.Value, await db.ScalarAsync("SELECT lost_at_utc FROM worker WHERE worker_id = $1", silent));
        Assert.Equal($"{db.Project} 0 W", await db.NextAsync(TimeSpan.FromSeconds(5))); // the mark itself notified
    });
}
