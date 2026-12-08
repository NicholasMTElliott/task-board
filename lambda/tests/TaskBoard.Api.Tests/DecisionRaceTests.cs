using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Npgsql;
using TaskBoard.Board;
using TaskBoard.Board.Claims;
using TaskBoard.Board.Questions;
using TaskBoard.Board.Steps;

namespace TaskBoard.Api.Tests;

/// <summary>
/// Review fixes for the UX1 decision paths: stale pages cannot skip open questions, a card that left and came back refuses
/// the old decision, a worker that lost its claim cannot record questions, approvals and proposals cannot deadlock, reads are
/// project-scoped in SQL, and a contract body is read whatever its framing.
/// </summary>
public class DecisionRaceTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record Created(string Id);

    private static readonly StepSpec Spec = new("Do it", ["It works"], null, "markdown", false);

    private static readonly NewQuestion Question =
        new("Which?", "Pick", null, false, [new QuestionOptionView("A"), new QuestionOptionView("B")], []);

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

        public async Task<object?> ScalarAsync(string sql, params object[] args)
        {
            await using var cmd = Db.CreateCommand(sql);
            foreach (var a in args) cmd.Parameters.AddWithValue(a);
            return await cmd.ExecuteScalarAsync();
        }

        public Task ExecAsync(string sql, params object[] args) => ScalarAsync(sql, args);

        public async Task<string> ColumnAsync(long card) => (string)(await ScalarAsync("SELECT column_name FROM board_card WHERE card_id = $1", card))!;

        public async Task<long> OpenQuestionCountAsync(long card) =>
            (long)(await ScalarAsync("SELECT COUNT(*) FROM card_question WHERE card_id = $1 AND status = 'open'", card))!;

        public async Task<long> CommentCountAsync(long card) =>
            (long)(await ScalarAsync("SELECT COUNT(*) FROM board_comment WHERE card_id = $1", card))!;

        /// <summary>The card as a worker holds it: token set, working flag set, in its column.</summary>
        public Task ClaimAsync(long card, string token) =>
            ExecAsync(
                """
                UPDATE board_card SET claim_token = $2, claim_expires_utc = NOW() + interval '2 minutes',
                    claimed_by = 'Cairns on HOST', claimed_at_utc = NOW(), claimed_column = column_name WHERE card_id = $1
                """, card, token);

        /// <summary>Waits until at least <paramref name="n"/> sessions are blocked on a lock held by another session.</summary>
        public async Task WaitForBlockedSessionsAsync(int n)
        {
            for (var i = 0; i < 200; i++)
            {
                var blocked = (long)(await ScalarAsync(
                    "SELECT COUNT(*) FROM pg_stat_activity WHERE datname = current_database() AND cardinality(pg_blocking_pids(pid)) > 0"))!;
                if (blocked >= n) return;
                await Task.Delay(50);
            }
            throw new TimeoutException($"Fewer than {n} sessions became blocked.");
        }

        public async Task<string> WaitingSinceAsync(long card)
        {
            var doc = await Http.GetFromJsonAsync<JsonElement>($"/api/projects/{Project}/cards/{card}");
            return doc.GetProperty("card").GetProperty("waitingSince").GetString()!;
        }

        public Task<HttpResponseMessage> DecideAsync(long card, string from, string to, string? enteredAt) =>
            Http.PostAsJsonAsync($"/api/projects/{Project}/cards/{card}/decide", new { fromColumn = from, to, note = "n", fromColumnEnteredAt = enteredAt });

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
        var project = "dr-" + Guid.NewGuid().ToString("N")[..8];
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/api/projects", new { id = project })).StatusCode);
        return new Fixture { Http = http, Db = NpgsqlDataSource.Create(ApiFactory.ConnectionString), Project = project };
    }

    private static async Task AssertConflict(HttpResponseMessage r, string message)
    {
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains(message, await r.Content.ReadAsStringAsync());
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

    // ── 1. stale "Retry with this answer" ────────────────────────────────

    [Theory]
    [InlineData("accept")]
    [InlineData("reject")]
    public async Task StepDecision_WithOpenQuestions_Is409_AndNothingMoves(string action)
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var (card, attempt) = await PresentedAttemptAsync(f);
        // The page read "no questions", then the worker recorded a batch: the standalone endpoint must not skip it.
        await new PgQuestionStore(f.Db).AskAsync(card, "Steps", "Steps", attempt, [Question], default);

        var r = await f.Http.PostAsJsonAsync($"/api/projects/{f.Project}/attempts/{attempt}/{action}", new { note = "again" });
        await AssertConflict(r, "This card has open questions");

        Assert.Equal("Step Review", await f.ColumnAsync(card));
        Assert.Equal("presented", (await new PgStepStore(f.Db).GetStepsAsync(card, false, default)).Single().Status);
        Assert.Equal(1, await f.OpenQuestionCountAsync(card));
        Assert.Equal(0, await f.CommentCountAsync(card));
    }

    // ── 2. move away and back ────────────────────────────────────────────

    [Fact]
    public async Task Decide_AfterTheCardLeftAndCameBack_IsRefused_UnlessTheClientSentNoRevision()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Designed");
        var seen = await f.WaitingSinceAsync(card);

        // Each move is its own transaction, so the card gets a new column-entry time.
        await f.ExecAsync("UPDATE board_card SET column_name = 'Ready for Design' WHERE card_id = $1", card);
        await Task.Delay(20);
        await f.ExecAsync("UPDATE board_card SET column_name = 'Designed' WHERE card_id = $1", card);

        await AssertConflict(await f.DecideAsync(card, "Designed", "Ready for Contract", seen), "This card moved since you opened it");
        Assert.Equal("Designed", await f.ColumnAsync(card));
        Assert.Equal(0, await f.CommentCountAsync(card));

        // The revision the page shows now works; an old client (no revision) gets the column-only check.
        var now = await f.WaitingSinceAsync(card);
        Assert.NotEqual(seen, now);
        Assert.Equal(HttpStatusCode.NoContent, (await f.DecideAsync(card, "Designed", "Ready for Contract", now)).StatusCode);

        var other = await f.CardAsync("Designed");
        Assert.Equal(HttpStatusCode.NoContent, (await f.DecideAsync(other, "Designed", "Ready for Contract", null)).StatusCode);
    }

    // ── 3. a worker that lost its claim cannot record questions ──────────

    [Fact]
    public async Task Ask_UnderALostClaim_WritesNothing()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var questions = new PgQuestionStore(f.Db);

        var taken = await f.CardAsync("Steps");
        await f.ClaimAsync(taken, "someone-else");
        using (ClaimFence.Enter(taken, "mine"))
            await Assert.ThrowsAsync<ClaimLostException>(() => questions.AskAsync(taken, "Steps", "Steps", null, [Question], default));
        Assert.Equal(0, await f.OpenQuestionCountAsync(taken));

        // The owner moved the card: the lock stays, the working flag is gone.
        var moved = await f.CardAsync("Steps");
        await f.ClaimAsync(moved, "mine");
        await f.ExecAsync("UPDATE board_card SET column_name = 'Step Review', claimed_column = NULL WHERE card_id = $1", moved);
        using (ClaimFence.Enter(moved, "mine"))
            await Assert.ThrowsAsync<ClaimLostException>(() => questions.AskAsync(moved, "Steps", "Steps", null, [Question], default));
        Assert.Equal(0, await f.OpenQuestionCountAsync(moved));

        // Still holding the claim: recorded.
        var held = await f.CardAsync("Steps");
        await f.ClaimAsync(held, "mine");
        using (ClaimFence.Enter(held, "mine"))
            await questions.AskAsync(held, "Steps", "Steps", null, [Question], default);
        Assert.Equal(1, await f.OpenQuestionCountAsync(held));
    }

    [Fact]
    public async Task Ask_RacingAnOwnerMove_ComesAfterTheMove_AndWritesNothing()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Steps");
        await f.ClaimAsync(card, "mine");

        // The owner's decision holds the card lock (it already checked "no open questions").
        await using var conn = await f.Db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var lockCmd = new NpgsqlCommand("SELECT 1 FROM board_card WHERE card_id = $1 FOR UPDATE", conn, tx))
        {
            lockCmd.Parameters.AddWithValue(card);
            await lockCmd.ExecuteScalarAsync();
        }

        Task ask;
        using (ClaimFence.Enter(card, "mine"))
            ask = new PgQuestionStore(f.Db).AskAsync(card, "Steps", "Steps", null, [Question], default);
        await Task.Delay(300);
        Assert.False(ask.IsCompleted); // waiting on the card lock, not inserting past it

        await using (var move = new NpgsqlCommand("UPDATE board_card SET column_name = 'Step Review', claimed_column = NULL WHERE card_id = $1", conn, tx))
        {
            move.Parameters.AddWithValue(card);
            await move.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();

        await Assert.ThrowsAsync<ClaimLostException>(() => ask);
        Assert.Equal(0, await f.OpenQuestionCountAsync(card));
    }

    // ── 4. approval and re-proposal cannot deadlock ──────────────────────

    [Fact]
    public async Task Approve_And_Repropose_Overlapping_BothFinish()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Contract Review");
        var steps = new PgStepStore(f.Db);
        await steps.ProposeContractAsync(card, [Spec], default);
        var shown = (await steps.GetStepsAsync(card, false, default)).Select(s => s.Id).ToArray();

        // Hold the card; both paths start and queue behind it. Release only once both are really waiting, so they
        // are granted together: with the old lock order that is a certain deadlock (the proposal holds a share lock
        // from its inserts and wants the update lock; the approval holds the update lock and wants the full lock).
        await using var conn = await f.Db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var lockCmd = new NpgsqlCommand("SELECT 1 FROM board_card WHERE card_id = $1 FOR UPDATE", conn, tx))
        {
            lockCmd.Parameters.AddWithValue(card);
            await lockCmd.ExecuteScalarAsync();
        }
        var approve = Task.Run(async () =>
        {
            try { return await steps.DecideContractAsync(card, true, new CardEffect(MoveTo: "Steps", Project: f.Project), default, shown, f.Project); }
            catch (PlanChangedException) { return false; }
        });
        var propose = Task.Run(() => steps.ProposeContractAsync(card, [Spec, Spec], default));
        await f.WaitForBlockedSessionsAsync(2);
        await tx.CommitAsync();

        var all = Task.WhenAll(approve, propose);
        Assert.Same(all, await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(20)))); // a deadlock would surface as an error or a hang
        await all;

        var status = await steps.GetContractStatusAsync(card, default);
        // Approve first, then the re-proposal reopens the plan; or the re-proposal first and the approval of the old plan is refused.
        Assert.Equal("proposed", status);
        Assert.Equal(2, (await steps.GetStepsAsync(card, false, default)).Count);
    }

    [Fact]
    public async Task FixRoundAppend_And_Repropose_Overlapping_BothFinish()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Ready for Code Review");
        var steps = new PgStepStore(f.Db);
        await steps.ProposeContractAsync(card, [Spec], default);

        // A row lock on the planned step stalls the proposal right after it took the card lock (its delete waits).
        await using var conn = await f.Db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand("SELECT 1 FROM task_step WHERE card_id = $1 FOR UPDATE", conn, tx))
        {
            hold.Parameters.AddWithValue(card);
            await hold.ExecuteScalarAsync();
        }
        var propose = Task.Run(() => steps.ProposeContractAsync(card, [Spec, Spec], default));
        await f.WaitForBlockedSessionsAsync(1);
        // The fix append now allocates its sequence number. Without the card lock first it reserves (card, seq) and waits
        // for the card the proposal holds, while the proposal waits for that same sequence number.
        var append = Task.Run(() => steps.AppendFixRoundAsync(card, [Spec], default));
        await f.WaitForBlockedSessionsAsync(2);
        await tx.CommitAsync();

        var all = Task.WhenAll(propose, append);
        Assert.Same(all, await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(20))));
        await all;
        Assert.Equal(3, (await steps.GetStepsAsync(card, false, default)).Count);
    }

    [Fact]
    public async Task FixRoundAppend_UnderAnExpiredClaim_WritesNothing()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Ready for Code Review");
        var steps = new PgStepStore(f.Db);
        await steps.ProposeContractAsync(card, [Spec], default);
        await f.ClaimAsync(card, "mine");
        await f.ExecAsync("UPDATE board_card SET claim_expires_utc = NOW() - interval '1 second' WHERE card_id = $1", card);
        using (ClaimFence.Enter(card, "mine"))
            await Assert.ThrowsAsync<ClaimLostException>(() => steps.AppendFixRoundAsync(card, [Spec], default));
        Assert.Single(await steps.GetStepsAsync(card, false, default));
    }

    [Fact]
    public async Task Ask_UnderAnExpiredButUnreplacedClaim_WritesNothing()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Steps");
        await f.ClaimAsync(card, "mine");
        await f.ExecAsync("UPDATE board_card SET claim_expires_utc = NOW() - interval '1 second' WHERE card_id = $1", card);
        using (ClaimFence.Enter(card, "mine"))
            await Assert.ThrowsAsync<ClaimLostException>(() => new PgQuestionStore(f.Db).AskAsync(card, "Steps", "Steps", null, [Question], default));
        Assert.Equal(0, await f.OpenQuestionCountAsync(card));
    }

    // ── 5. project scoping in SQL ────────────────────────────────────────

    [Fact]
    public async Task CardIdReads_AreScopedToTheProjectInSql()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var (card, attempt) = await PresentedAttemptAsync(f);
        var steps = new PgStepStore(f.Db);
        var questions = new PgQuestionStore(f.Db);
        await questions.AskAsync(card, "Steps", "Steps", attempt, [Question], default);
        const string other = "not-this-project";

        Assert.Single(await questions.GetOpenAsync(card, default, f.Project));
        Assert.Empty(await questions.GetOpenAsync(card, default, other));
        Assert.Single(await steps.GetStepsAsync(card, true, default, f.Project));
        Assert.Empty(await steps.GetStepsAsync(card, true, default, other));
        Assert.False((await steps.GetMergeExpectationAsync(card, default, other)).HasStepRows);
        Assert.True((await steps.GetMergeExpectationAsync(card, default, f.Project)).HasStepRows);
        Assert.Null(await steps.GetContractStatusAsync(card, default, other));

        await f.ExecAsync("UPDATE board_card SET contract_status = 'proposed' WHERE card_id = $1", card);
        Assert.False(await steps.DecideContractAsync(card, true, new CardEffect(MoveTo: "Steps"), default, null, other));
        Assert.Equal("proposed", await steps.GetContractStatusAsync(card, default));
    }

    // ── 6. request body framing ──────────────────────────────────────────

    /// <summary>A body whose length the client does not know: sent chunked (HTTP/1.1) or as DATA frames (HTTP/2).</summary>
    private sealed class UnknownLengthJson(string json) : HttpContent
    {
        public UnknownLengthJson(string json, string mediaType) : this(json) => Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            stream.WriteAsync(Encoding.UTF8.GetBytes(json)).AsTask();
        protected override bool TryComputeLength(out long length) { length = -1; return false; }
    }

    private sealed class BodyMayFollow : Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("{\"stepIds\":[1]}", true)]
    public async Task HasRequestBody_WhenTheServerSaysABodyMayFollow_ChecksThereIsOne_AndLeavesItReadable(string payload, bool expected)
    {
        // HTTP/2: headers without END_STREAM, then an empty terminating DATA frame. The server reports CanHaveBody = true.
        var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        ctx.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>(new BodyMayFollow());
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        Assert.Equal(expected, await TaskBoard.Api.Board.BoardApi.HasRequestBodyAsync(ctx.Request, default));
        using var reader = new StreamReader(ctx.Request.Body);
        Assert.Equal(payload, await reader.ReadToEndAsync()); // nothing was consumed
    }

    [Fact]
    public async Task ContractApprove_BodyWithoutContentLength_IsRead_NotTreatedAsBodyless()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.CardAsync("Contract Review");
        await f.ExecAsync("UPDATE board_card SET contract_status = 'proposed' WHERE card_id = $1", card);
        await new PgStepStore(f.Db).ProposeContractAsync(card, [Spec], default);
        var url = $"/api/projects/{f.Project}/cards/{card}/contract/approve";

        // The body names a plan that is not this one. If it were ignored, this would approve.
        // HTTP/2 framing where the test server supports it (no Content-Length, body in DATA frames).
        HttpRequestMessage Post(HttpContent? content) =>
            new(HttpMethod.Post, url) { Content = content, Version = new Version(2, 0), VersionPolicy = HttpVersionPolicy.RequestVersionExact };

        // The body names a step id no plan can have (ids are positive). If it were ignored, this would approve.
        var stale = Post(new UnknownLengthJson("""{"stepIds":[-1]}""", "application/json"));
        Assert.Null(stale.Content!.Headers.ContentLength);
        await AssertConflict(await f.Http.SendAsync(stale), "The plan changed since you opened it");
        Assert.Equal("Contract Review", await f.ColumnAsync(card));

        // A body that is not JSON is refused, not ignored.
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await f.Http.SendAsync(Post(new UnknownLengthJson("hello", "text/plain")))).StatusCode);
        Assert.Equal("Contract Review", await f.ColumnAsync(card));

        // A stream that ends with no bytes and has no content type (an empty terminating DATA frame) is bodyless: the legacy approval.
        Assert.Equal(HttpStatusCode.NoContent, (await f.Http.SendAsync(Post(new UnknownLengthJson("")))).StatusCode);
        Assert.Equal("Steps", await f.ColumnAsync(card));

        // No body at all is the legacy approval too.
        var second = await f.CardAsync("Contract Review");
        await f.ExecAsync("UPDATE board_card SET contract_status = 'proposed' WHERE card_id = $1", second);
        await new PgStepStore(f.Db).ProposeContractAsync(second, [Spec], default);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Http.PostAsync($"/api/projects/{f.Project}/cards/{second}/contract/approve", null)).StatusCode);
    }
}
