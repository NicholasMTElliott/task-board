using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TaskBoard.Api.Auth;
using TaskBoard.Api.Live;

namespace TaskBoard.Api.Tests;

/// <summary>UX3 slice 2: <c>GET /api/projects/{p}/live</c> (SSE) against the real database.</summary>
[Collection("UiNotify")] // see BoardUiNotifyTests: quota tests notify every project
public class LiveStreamTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private sealed record Frame(string Event, JsonElement Data);

    /// <summary>An open stream: frames are read with timeouts so a missing frame fails the test instead of hanging.</summary>
    private sealed class Sse(HttpResponseMessage response, StreamReader reader, CancellationTokenSource cts) : IAsyncDisposable
    {
        public HttpResponseMessage Response => response;

        public async Task<Frame?> NextAsync(TimeSpan timeout)
        {
            using var t = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            t.CancelAfter(timeout);
            string? name = null, data = null;
            try
            {
                while (true)
                {
                    var line = await reader.ReadLineAsync(t.Token);
                    if (line is null) return null; // stream ended
                    if (line.Length == 0)
                    {
                        if (name is not null) return new Frame(name, JsonDocument.Parse(data ?? "{}").RootElement.Clone());
                        continue;
                    }
                    if (line.StartsWith("event: ", StringComparison.Ordinal)) name = line[7..];
                    else if (line.StartsWith("data: ", StringComparison.Ordinal)) data = line[6..];
                }
            }
            catch (OperationCanceledException) when (!cts.IsCancellationRequested) { throw new TimeoutException("No frame within " + timeout); }
        }

        public async Task<Frame> ExpectAsync(string name, double seconds = 5)
        {
            var f = await NextAsync(TimeSpan.FromSeconds(seconds));
            Assert.NotNull(f);
            Assert.Equal(name, f.Event);
            return f;
        }

        /// <summary>
        /// The next <c>change</c> frame that <paramref name="wanted"/> accepts. Other change frames are skipped: the quota and worker
        /// triggers notify EVERY project, so a parallel test's change can arrive first on an idle stream. Any other event fails.
        /// </summary>
        public async Task<Frame> ExpectChangeAsync(Func<Frame, bool> wanted, double seconds = 5)
        {
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (true)
            {
                var f = await NextAsync(deadline - DateTime.UtcNow);
                Assert.NotNull(f);
                Assert.Equal("change", f.Event);
                if (wanted(f)) return f;
            }
        }

        /// <summary>The next <c>change</c> that names a card (list or detail ids), skipping quota- and workers-only frames.</summary>
        public Task<Frame> ExpectCardChangeAsync(double seconds = 5) =>
            ExpectChangeAsync(f => Ids(f, "list").Length > 0 || Ids(f, "detail").Length > 0, seconds);

        /// <summary>Reads until a frame named <paramref name="name"/>; returns it (null if the stream ends first).</summary>
        public async Task<Frame?> UntilAsync(string name, double seconds = 5)
        {
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < deadline)
            {
                var f = await NextAsync(deadline - DateTime.UtcNow);
                if (f is null || f.Event == name) return f;
            }
            throw new TimeoutException("No " + name + " frame");
        }

        public async ValueTask DisposeAsync()
        {
            await cts.CancelAsync();
            reader.Dispose();
            response.Dispose();
        }
    }

    private static async Task<Sse> OpenAsync(ApiFactory f, string project, string? token = null)
    {
        var client = f.ClientWith(token ?? ApiFactory.Token());
        var cts = new CancellationTokenSource();
        var res = await client.GetAsync($"/api/projects/{project}/live", HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return new Sse(res, new StreamReader(await res.Content.ReadAsStreamAsync(cts.Token)), cts);
    }

    private static async Task WaitListeningAsync(ApiFactory f)
    {
        var hub = f.Services.GetRequiredService<LiveHub>();
        for (var i = 0; i < 100 && !hub.Listening; i++) await Task.Delay(50);
        Assert.True(hub.Listening, "the live listener never connected");
        await Task.Delay(150); // the reset every first LISTEN broadcasts has gone out before a test's stream opens
    }

    private static string[] Ids(Frame f, string key) => f.Data.GetProperty(key).EnumerateArray().Select(e => e.GetString()!).ToArray();

    private static async Task WithAsync(ApiFactory f, Func<LiveDb, Task> body)
    {
        var db = await LiveDb.TryCreateAsync();
        if (db is null) return;
        await using (db)
        {
            await WaitListeningAsync(f);
            await body(db);
        }
    }

    [Fact]
    public async Task Auth_Project_AndFlag_Gates()
    {
        await using var f = new ApiFactory();
        var db = await LiveDb.TryCreateAsync();
        if (db is null) return;
        await using (db)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await f.ClientWith(null).GetAsync($"/api/projects/{db.Project}/live", HttpCompletionOption.ResponseHeadersRead)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await f.ClientWith(ApiFactory.Token("stranger@example.com")).GetAsync($"/api/projects/{db.Project}/live", HttpCompletionOption.ResponseHeadersRead)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await f.ClientWith(ApiFactory.Token()).GetAsync("/api/projects/no-such-project/live", HttpCompletionOption.ResponseHeadersRead)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await f.ClientWith(ApiFactory.Token()).GetAsync("/api/projects/Bad_Slug/live", HttpCompletionOption.ResponseHeadersRead)).StatusCode);

            await using var off = new ApiFactory { Settings = { ["LiveUpdates:Enabled"] = "false" } };
            Assert.Equal(HttpStatusCode.NotFound, (await off.ClientWith(ApiFactory.Token()).GetAsync($"/api/projects/{db.Project}/live", HttpCompletionOption.ResponseHeadersRead)).StatusCode);
        }
    }

    [Fact]
    public async Task Headers_AndHelloFirst()
    {
        await using var f = new ApiFactory { Settings = { ["LiveUpdates:RetryMs"] = "1234", ["LiveUpdates:HeartbeatSeconds"] = "7" } };
        await WithAsync(f, async db =>
        {
            await using var sse = await OpenAsync(f, db.Project);
            var h = sse.Response.Headers;
            Assert.Equal("text/event-stream", sse.Response.Content.Headers.ContentType?.MediaType);
            Assert.True(h.CacheControl!.NoCache && h.CacheControl.NoTransform);
            Assert.Equal("no", h.GetValues("X-Accel-Buffering").Single());
            var hello = await sse.ExpectAsync("hello");
            Assert.True(hello.Data.GetProperty("live").GetBoolean());
            Assert.True(DateTimeOffset.TryParse(hello.Data.GetProperty("serverTime").GetString(), out _));
            Assert.Equal(7, hello.Data.GetProperty("heartbeat").GetInt32()); // the client's watchdog is 2.5 x this
        });
    }

    [Fact]
    public async Task WorkersOnlyChange_IsAFrame_AndAHeartbeatIsNot()
    {
        await using var f = new ApiFactory();
        await WithAsync(f, async db =>
        {
            await using var sse = await OpenAsync(f, db.Project);
            await sse.ExpectAsync("hello");
            var id = Guid.NewGuid();
            await db.ExecAsync("INSERT INTO worker (worker_id, project_id, display_name, host, os, mode, version, state) VALUES ($1, $2, 'W', 'H', 'O', 'polling', '1', 'running')", id, db.Project);
            var change = await sse.ExpectChangeAsync(f => f.Data.GetProperty("workers").GetBoolean(), 3);
            Assert.Empty(Ids(change, "list"));
            Assert.Empty(Ids(change, "detail"));

            // A heartbeat alone sends nothing; the next frame is the card change we make ourselves.
            await db.ExecAsync("UPDATE worker SET last_seen_utc = now() WHERE worker_id = $1", id);
            var card = await db.NewCardAsync("Backlog");
            var next = await sse.ExpectCardChangeAsync(3);
            Assert.Equal([card.ToString()], Ids(next, "list"));
            Assert.False(next.Data.GetProperty("workers").GetBoolean());
        });
    }

    [Fact]
    public async Task ChangeReachesItsOwnProjectOnly()
    {
        await using var f = new ApiFactory();
        var other = await LiveDb.TryCreateAsync();
        if (other is null) return;
        await using (other)
            await WithAsync(f, async a =>
            {
                await using var sa = await OpenAsync(f, a.Project);
                await using var sb = await OpenAsync(f, other.Project);
                await sa.ExpectAsync("hello");
                await sb.ExpectAsync("hello");
                var ca = await a.NewCardAsync("Backlog");
                await sa.ExpectCardChangeAsync(2);
                var cb = await other.NewCardAsync("Backlog");
                var fb = await sb.ExpectCardChangeAsync(2);
                // B's first change names B's card only: A's change never leaked in.
                Assert.Equal([cb.ToString()], Ids(fb, "list"));
                Assert.NotEqual(ca, cb);
            });
    }

    [Fact]
    public async Task LeaseRenewal_SendsNothing_ARealChangeIsFirst()
    {
        await using var f = new ApiFactory();
        await WithAsync(f, async db =>
        {
            var renewed = await db.NewCardAsync("Ready for Design");
            await db.ExecAsync("UPDATE board_card SET claim_token = 't', claim_expires_utc = NOW() + interval '2 minutes', claimed_by = 'w', claimed_at_utc = NOW(), claimed_column = column_name WHERE card_id = $1", renewed);
            await using var sse = await OpenAsync(f, db.Project);
            await sse.ExpectAsync("hello");
            await db.ExecAsync("UPDATE board_card SET claim_expires_utc = NOW() + interval '3 minutes' WHERE card_id = $1", renewed);
            var real = await db.NewCardAsync("Backlog");
            var change = await sse.ExpectCardChangeAsync(2);
            Assert.Equal([real.ToString()], Ids(change, "list"));
        });
    }

    [Fact]
    public async Task Coalescing_OneFrame_DetailVsList()
    {
        await using var f = new ApiFactory { Settings = { ["LiveUpdates:CoalesceMs"] = "1000" } };
        await WithAsync(f, async db =>
        {
            await using var sse = await OpenAsync(f, db.Project);
            await sse.ExpectAsync("hello");
            var card = await db.NewCardAsync("Backlog");
            var other = await db.NewCardAsync("Backlog");
            // Barrier on the stream under test: the setup inserts arrive as one frame; nothing later is mixed into it.
            var setup = await sse.ExpectCardChangeAsync(4);
            Assert.Equal([card.ToString(), other.ToString()], Ids(setup, "list").Order().ToArray());
            for (var i = 0; i < 30; i++)
                await db.ExecAsync("INSERT INTO card_event (card_id, kind, author, body) VALUES ($1, 'run', 'agent', 'b')", card);
            var one = await sse.ExpectCardChangeAsync(4);
            Assert.Equal([card.ToString()], Ids(one, "detail"));
            Assert.Empty(Ids(one, "list"));
            // Exactly one frame: the next one belongs to the next change, not to the 30 events.
            await db.ExecAsync("UPDATE board_card SET column_name = 'Designed' WHERE card_id = $1", other);
            var move = await sse.ExpectCardChangeAsync(4);
            Assert.Equal([other.ToString()], Ids(move, "list"));
            Assert.Empty(Ids(move, "detail"));
            await db.ExecAsync("INSERT INTO board_comment (card_id, author, body) VALUES ($1, 'me', 'hi')", card);
            var comment = await sse.ExpectCardChangeAsync(4);
            Assert.Equal([card.ToString()], Ids(comment, "detail"));
            Assert.Empty(Ids(comment, "list"));
        });
    }

    [Fact]
    public async Task Ping_ArrivesOnAnIdleStream()
    {
        await using var f = new ApiFactory { Settings = { ["LiveUpdates:HeartbeatSeconds"] = "1" } };
        await WithAsync(f, async db =>
        {
            await using var sse = await OpenAsync(f, db.Project);
            await sse.ExpectAsync("hello");

            // The property: an idle gap on the stream is always filled by a ping. The server resets its ping timer after EVERY frame,
            // so a ping follows HeartbeatSeconds of silence, not HeartbeatSeconds after the previous ping. Changes from parallel tests
            // (a quota, a resource, a worker) reach every project's stream and can keep it busy, so wait for a ping but fail only on
            // a gap longer than 2.5 heartbeats: that is a stream that went idle without pinging.
            var perFrame = TimeSpan.FromSeconds(2.5);
            var deadline = DateTime.UtcNow.AddSeconds(20);
            var others = 0;
            while (DateTime.UtcNow < deadline)
            {
                var frame = await sse.NextAsync(perFrame); // a TimeoutException here = silent for 2.5 heartbeats: a real failure
                Assert.NotNull(frame);                     // null = the stream ended
                if (frame!.Event == "ping") return;
                others++;
            }
            output.WriteLine($"No ping seen in 20 s, but {others} other frame(s) arrived faster than the heartbeat: the stream was never idle, " +
                "so this run could not observe an idle gap. Not a failure.");
        });
    }

    [Fact]
    public async Task ShortLivedToken_Gets204()
    {
        await using var f = new ApiFactory();
        var db = await LiveDb.TryCreateAsync();
        if (db is null) return;
        await using (db)
        {
            var token = ApiFactory.Token(expires: DateTime.UtcNow.AddSeconds(20));
            var client = f.ClientWith(token);
            for (var i = 0; i < 2; i++) // a reconnect attempt gets the same answer, never a hello
            {
                var r = await client.GetAsync($"/api/projects/{db.Project}/live", HttpCompletionOption.ResponseHeadersRead);
                Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);
                Assert.Empty(await r.Content.ReadAsStringAsync());
            }
        }
    }

    [Fact]
    public async Task StreamEndsAtTokenExpiry_WithByeAuth()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
        await using var f = new ApiFactory { Time = time };
        await WithAsync(f, async db =>
        {
            var exp = DateTime.UtcNow.AddMinutes(5);
            await using var sse = await OpenAsync(f, db.Project, ApiFactory.Token(expires: exp));
            await sse.ExpectAsync("hello");
            await Task.Run(() => time.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(2)));
            var bye = await sse.UntilAsync("bye", 5);
            Assert.NotNull(bye);
            Assert.Equal("auth", bye.Data.GetProperty("reason").GetString());
            Assert.Null(await sse.NextAsync(TimeSpan.FromSeconds(3))); // and the response ends
        });
    }

    [Fact]
    public async Task HostShutdown_SendsByeShutdown_AndEndsQuickly()
    {
        await using var f = new ApiFactory();
        await WithAsync(f, async db =>
        {
            await using var sse = await OpenAsync(f, db.Project);
            await sse.ExpectAsync("hello");
            var stop = Task.Run(() => f.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication());
            var bye = await sse.UntilAsync("bye", 2);
            await stop;
            Assert.NotNull(bye);
            Assert.Equal("shutdown", bye.Data.GetProperty("reason").GetString());
            Assert.Null(await sse.NextAsync(TimeSpan.FromSeconds(2)));
        });
    }

    [Fact]
    public async Task ListenerLost_SendsDown_ThenReset()
    {
        await using var f = new ApiFactory { Settings = { ["LiveUpdates:ReconnectSeconds"] = "1" } };
        await WithAsync(f, async db =>
        {
            await using var sse = await OpenAsync(f, db.Project);
            await sse.ExpectAsync("hello");
            var hub = f.Services.GetRequiredService<LiveHub>();
            await db.ExecAsync("SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = $1", hub.ApplicationName);
            await sse.ExpectAsync("down", 5);
            await sse.ExpectAsync("reset", 8);
        });
    }

    [Fact]
    public async Task QuotaChange_ReachesEveryProject_AsAQuotaFlag_AndNothingElse()
    {
        // P4-3: harness_quota has no project; its trigger notifies "{project} 0 Q" for each project. The frame carries
        // quota:true (and no card ids), so the client refetches the card list.
        await using var f = new ApiFactory();
        await WithAsync(f, async a =>
        {
            await using var s = await OpenAsync(f, a.Project);
            await s.ExpectAsync("hello");
            var account = "t-" + Guid.NewGuid().ToString("N")[..10];
            await using var ds = Npgsql.NpgsqlDataSource.Create(ApiFactory.ConnectionString);
            var store = new TaskBoard.Board.Quota.PgHarnessQuota(ds);
            try
            {
                await store.MarkOutAsync("claude", account, null, null, null, default);
                var change = await s.ExpectChangeAsync(f => f.Data.GetProperty("quota").GetBoolean(), 3);
                Assert.Empty(Ids(change, "list"));
                Assert.Empty(Ids(change, "detail"));

                // A write that changes nothing stays silent.
                await store.ClearAsync("claude", account, null, default); // not probe-open: changes nothing
                await Assert.ThrowsAsync<TimeoutException>(() => s.NextAsync(TimeSpan.FromMilliseconds(700)));
            }
            finally
            {
                await using var del = ds.CreateCommand("DELETE FROM harness_quota WHERE account_key = $1");
                del.Parameters.AddWithValue(account);
                await del.ExecuteNonQueryAsync();
            }
        });
    }

    [Fact]
    public void Subscriber_Quota_IsPending_UntilDrained_AndNeverOverflowsTheIds()
    {
        var sub = new LiveSubscriber("p");
        sub.Quota();
        Assert.True(sub.Signaled.IsCompleted);
        var (_, reset, list, detail, workers, quota) = sub.Drain();
        Assert.True(quota);
        Assert.False(workers);
        Assert.False(reset);
        Assert.Empty(list);
        Assert.Empty(detail);
        Assert.False(sub.Drain().Quota);
    }

    [Fact]
    public async Task Subscriber_OverflowThenDown_KeepsBoth_ResetThenDown_AndUpCancelsDown()
    {
        var sub = new LiveSubscriber("p");
        for (var i = 0; i < LiveSubscriber.MaxPending + 1; i++) sub.Add(i, true);
        sub.Down();
        var (down, reset, list, _, _, _) = sub.Drain();
        Assert.True(down);
        Assert.True(reset); // data invalidation survives the health change (LiveApi writes it first, then down)
        Assert.Empty(list);

        sub.Down();
        sub.Reset(); // the listener came back before the frame was written: the client only needs a reconcile
        var (down2, reset2, _, _, _, _) = sub.Drain();
        Assert.False(down2);
        Assert.True(reset2);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task FirstListen_ResetsAStreamOpenedBeforeIt()
    {
        await using var f = new ApiFactory();
        var db = await LiveDb.TryCreateAsync();
        if (db is null) return;
        await using (db)
        {
            var hub = new LiveHub(Microsoft.Extensions.Options.Options.Create(new LiveOptions { ReconnectSeconds = 1, ListenerName = "live-first-listen-" + Guid.NewGuid().ToString("N")[..8] }),
                f.Services.GetRequiredService<TaskBoard.Board.ResolvedDatabase>(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<LiveHub>.Instance);
            var sub = hub.TryOpen(db.Project)!;
            Assert.False(hub.Listening); // a hello written now says live:false
            await hub.StartAsync(CancellationToken.None);
            try
            {
                await Task.WhenAny(sub.Signaled, Task.Delay(5000));
                Assert.True(sub.Signaled.IsCompleted, "no reset after the first LISTEN");
                var (down, reset, _, _, _, _) = sub.Drain();
                Assert.True(reset);
                Assert.False(down);
            }
            finally { await hub.StopAsync(CancellationToken.None); hub.Dispose(); }
        }
    }

    [Fact]
    public async Task ManyChanges_CollapseToOneReset()
    {
        await using var f = new ApiFactory { Settings = { ["LiveUpdates:CoalesceMs"] = "1000" } };
        await WithAsync(f, async db =>
        {
            await using var sse = await OpenAsync(f, db.Project);
            await sse.ExpectAsync("hello");
            await db.ExecAsync("INSERT INTO board_card (project_id, title, column_name) SELECT $1, 't', 'Backlog' FROM generate_series(1, 300)", db.Project);
            Assert.NotNull(await sse.UntilAsync("reset", 4)); // the burst overflowed: one reset, not 300 ids (a parallel test's quota change may come first)
            var control = await db.NewCardAsync("Backlog");
            // On a slow runner the tail of the burst can still arrive after the reset was written; those frames
            // may only name burst cards (ids below the control) and stay under the overflow limit.
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                Assert.True(DateTime.UtcNow < deadline, "No change frame naming the control card");
                var next = await sse.NextAsync(deadline - DateTime.UtcNow);
                Assert.NotNull(next);
                if (next.Event == "ping") continue;
                Assert.Equal("change", next.Event);
                var ids = Ids(next, "list").Select(long.Parse).ToArray();
                Assert.True(ids.Length <= LiveSubscriber.MaxPending);
                Assert.All(ids, id => Assert.True(id <= control));
                if (ids.Contains(control)) break;
            }
        });
    }

    [Fact]
    public async Task MaxStreams_RefusesTheNext_With503()
    {
        await using var f = new ApiFactory { Settings = { ["LiveUpdates:MaxStreams"] = "1" } };
        await WithAsync(f, async db =>
        {
            await using var first = await OpenAsync(f, db.Project);
            await first.ExpectAsync("hello");
            var r = await f.ClientWith(ApiFactory.Token()).GetAsync($"/api/projects/{db.Project}/live", HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
            Assert.Contains("error", await r.Content.ReadAsStringAsync());
        });
    }
}
