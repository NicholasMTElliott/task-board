using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Board;
using TaskBoard.Board.Claims;
using TaskBoard.Board.Steps;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// Plan docs/plans/P4-fence-step-run-stores.md. Under a <see cref="ClaimFence"/> every attempt, step and run write is one
/// transaction that locks the card and checks the claim (token, lease, working flag) and the id's chain to that card;
/// a stale worker writes nothing. No fence = today's behaviour. Real Postgres (scratch DB).
/// </summary>
public class StepRunStoreFenceTests : IAsyncLifetime
{
    private NpgsqlDataSource? _ds;
    private readonly string _project = "test-" + Guid.NewGuid().ToString("N")[..10];
    private const string Mine = "mine";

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

    private sealed record Ctx(PgStepStore Steps, PgRunStore Runs, DbTaskBoardClient Board);

    private async Task<Ctx?> StartAsync()
    {
        try
        {
            _ds = NpgsqlDataSource.Create(TaskBoard.Worker.Tests.Helpers.TestDatabase.ConnectionString);
            await using var cmd = _ds.CreateCommand("SELECT claim_token FROM board_card LIMIT 1");
            await cmd.ExecuteScalarAsync();
        }
        catch (Exception e)
        {
            // A security proof that cannot run must fail, not pass by returning early.
            throw new InvalidOperationException("The claim-fence proof needs the scratch Postgres database (scripts/test-db.ps1).", e);
        }
        var board = new DbTaskBoardClient(_ds, Options.Create(new DbBoardOptions { Project = _project }), NullLogger<DbTaskBoardClient>.Instance);
        return new Ctx(new PgStepStore(_ds), new PgRunStore(_ds, new ProjectKey(_project), NullLogger<PgRunStore>.Instance), board);
    }

    private async Task ExecAsync(string sql, params object[] args)
    {
        await using var cmd = _ds!.CreateCommand(sql);
        foreach (var a in args) cmd.Parameters.AddWithValue(a);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<long> CardAsync(Ctx c, string token = Mine)
    {
        var id = long.Parse(await c.Board.CreateCardAsync(new CreateCardRequest("Fence", ""), default));
        await ClaimAsync(id, token);
        return id;
    }

    private Task ClaimAsync(long card, string? token, string expiresIn = "5 minutes") => ExecAsync(
        $"UPDATE board_card SET claim_token = $2, claim_expires_utc = NOW() + interval '{expiresIn}', claimed_by = 'w', claimed_at_utc = NOW(), claimed_column = column_name WHERE card_id = $1",
        card, token is null ? DBNull.Value : token);

    /// <summary>Breaks the claim the way the three real cases do.</summary>
    private Task BreakAsync(long card, string how) => how switch
    {
        "taken" => ClaimAsync(card, "someone-else"),
        "expired" => ClaimAsync(card, Mine, "-1 minutes"),
        "moved" => ExecAsync("UPDATE board_card SET claimed_column = NULL WHERE card_id = $1", card),
        _ => throw new ArgumentException(how),
    };

    private static readonly StepSpec Spec = new("Do it", ["shall do it"], null, "", false);

    private async Task<long> StepAsync(Ctx c, long card)
    {
        await c.Steps.ProposeContractAsync(card, [Spec], default);
        return (await c.Steps.GetStepsAsync(card, false, default))[0].Id;
    }

    private async Task<string> SnapshotAsync(long card)
    {
        await using var cmd = _ds!.CreateCommand(
            """
            SELECT string_agg(s.status || '/' || a.status || '/' || COALESCE(a.commit_sha, '-') || '/' || COALESCE(a.check_status, '-') || '/'
                              || (SELECT COUNT(*) FROM step_evidence e WHERE e.attempt_id = a.attempt_id), ';' ORDER BY a.attempt_id)
            FROM task_step s JOIN step_attempt a ON a.step_id = s.step_id WHERE s.card_id = $1
            """);
        cmd.Parameters.AddWithValue(card);
        return (await cmd.ExecuteScalarAsync() as string) ?? "";
    }

    private static Task Op(string op, PgStepStore s, long attempt) => op switch
    {
        "commit" => s.RecordAttemptCommitAsync(attempt, "c0ffee", "refs/x", default),
        "result" => s.RecordAttemptResultAsync(attempt, "c0ffee", "refs/x", "ok", null, [], 1, 1, 0, default),
        "check" => s.RecordCheckAsync(attempt, "pass", 0, "out", default),
        "evidence" => s.AddEvidenceAsync(attempt, "log", "cap", null, new string('a', 64), "text/plain", 3, default),
        "present" => s.PresentAsync(attempt, default),
        "fail" => s.FailAttemptAsync(attempt, "boom", default),
        "requeue" => s.RequeueAsync(attempt, "again", default),
        "accept" => s.AcceptAsync(attempt, "w", auto: true, default),
        "reject" => s.RejectAsync(attempt, "w", "note", default),
        _ => throw new ArgumentException(op),
    };

    private static readonly string[] DecisionOps = ["accept", "reject"];

    public static TheoryData<string, string> StaleCases()
    {
        var d = new TheoryData<string, string>();
        foreach (var op in new[] { "commit", "result", "check", "evidence", "present", "fail", "requeue", "accept", "reject" })
            foreach (var how in new[] { "taken", "expired", "moved" })
                d.Add(op, how);
        return d;
    }

    [Theory]
    [MemberData(nameof(StaleCases))]
    public async Task StaleWorker_CannotWriteAnAttempt(string op, string how)
    {
        if (await StartAsync() is not { } c) return;
        var card = await CardAsync(c);
        var step = await StepAsync(c, card);
        long attempt;
        using (ClaimFence.Enter(card, Mine))
        {
            attempt = await c.Steps.StartAttemptAsync(step, "base", default);
            if (DecisionOps.Contains(op))
            {
                await c.Steps.RecordAttemptResultAsync(attempt, "c0ffee", "refs/x", "ok", null, [], 1, 1, 0, default);
                await c.Steps.PresentAsync(attempt, default);
            }
        }
        var before = await SnapshotAsync(card);
        await BreakAsync(card, how);

        using (ClaimFence.Enter(card, Mine))
            await Assert.ThrowsAsync<ClaimLostException>(() => Op(op, c.Steps, attempt));
        Assert.Equal(before, await SnapshotAsync(card));
    }

    [Fact]
    public async Task StaleWorker_CannotStartAnAttempt()
    {
        if (await StartAsync() is not { } c) return;
        foreach (var how in new[] { "taken", "expired", "moved" })
        {
            var card = await CardAsync(c);
            var step = await StepAsync(c, card);
            await BreakAsync(card, how);
            using (ClaimFence.Enter(card, Mine))
                await Assert.ThrowsAsync<ClaimLostException>(() => c.Steps.StartAttemptAsync(step, "base", default));
            Assert.Equal("", await SnapshotAsync(card));
            Assert.Equal("queued", (await c.Steps.GetStepsAsync(card, false, default))[0].Status);
        }
    }

    [Fact]
    public async Task LiveHolder_RunsTheWholeAttempt()
    {
        if (await StartAsync() is not { } c) return;
        var card = await CardAsync(c);
        var step = await StepAsync(c, card);
        using (ClaimFence.Enter(card, Mine))
        {
            var a = await c.Steps.StartAttemptAsync(step, "base", default);
            await c.Steps.RecordAttemptCommitAsync(a, "c0ffee", "refs/x", default);
            await c.Steps.RecordAttemptResultAsync(a, "c0ffee", "refs/x", "ok", null, [], 1, 1, 0, default);
            await c.Steps.AddEvidenceAsync(a, "log", "cap", null, new string('a', 64), "text/plain", 3, default);
            await c.Steps.RecordCheckAsync(a, "pass", 0, "out", default);
            await c.Steps.PresentAsync(a, default);
            Assert.Equal("presented/presented/c0ffee/pass/1", await SnapshotAsync(card));
            Assert.True(await c.Steps.AcceptAsync(a, "w", auto: true, default));
        }
        Assert.Equal("accepted/accepted/c0ffee/pass/1", await SnapshotAsync(card));
    }

    [Fact]
    public async Task LiveHolder_FailAndRequeueClosePartialAttempts()
    {
        if (await StartAsync() is not { } c) return;
        var card = await CardAsync(c);
        var step = await StepAsync(c, card);
        using (ClaimFence.Enter(card, Mine))
        {
            var a = await c.Steps.StartAttemptAsync(step, "base", default);
            await c.Steps.RequeueAsync(a, "again", default);
            Assert.Equal("queued/failed/-/-/0", await SnapshotAsync(card));
            var b = await c.Steps.StartAttemptAsync(step, "base", default);
            await c.Steps.FailAttemptAsync(b, "boom", default);
        }
        Assert.Equal("failed/failed/-/-/0;failed/failed/-/-/0", await SnapshotAsync(card));
    }

    [Fact]
    public async Task AnAttemptOfAnotherCard_IsRefused_NothingWritten()
    {
        if (await StartAsync() is not { } c) return;
        var a = await CardAsync(c);
        var b = await CardAsync(c, "theirs");
        await StepAsync(c, a);
        var stepB = await StepAsync(c, b);
        long attemptB;
        using (ClaimFence.Enter(b, "theirs"))
            attemptB = await c.Steps.StartAttemptAsync(stepB, "base", default);
        var before = await SnapshotAsync(b);

        using (ClaimFence.Enter(a, Mine))
        {
            foreach (var op in new[] { "commit", "result", "check", "evidence", "present", "fail", "requeue", "accept", "reject" })
                await Assert.ThrowsAsync<InvalidOperationException>(() => Op(op, c.Steps, attemptB));
            await Assert.ThrowsAsync<InvalidOperationException>(() => c.Steps.StartAttemptAsync(stepB, "base", default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => c.Steps.StartAttemptAsync(long.MaxValue, "base", default));
        }
        Assert.Equal(before, await SnapshotAsync(b));
    }

    [Fact]
    public async Task ADecidedAttempt_IsImmutable_WithOrWithoutAFence()
    {
        if (await StartAsync() is not { } c) return;
        var card = await CardAsync(c);
        var step = await StepAsync(c, card);
        long a;
        using (ClaimFence.Enter(card, Mine))
        {
            a = await c.Steps.StartAttemptAsync(step, "base", default);
            await c.Steps.RecordAttemptResultAsync(a, "c0ffee", "refs/x", "ok", null, [], 1, 1, 0, default);
            await c.Steps.PresentAsync(a, default);
        }
        var before = await SnapshotAsync(card);

        foreach (var op in new[] { "commit", "result", "check", "evidence", "present" })
        {
            using (ClaimFence.Enter(card, Mine))
                await Assert.ThrowsAsync<InvalidOperationException>(() => Op(op, c.Steps, a));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Op(op, c.Steps, a)); // owner path: the status guard
        }
        Assert.Equal(before, await SnapshotAsync(card));

        // A step that is not queued cannot start another attempt under a fence.
        using (ClaimFence.Enter(card, Mine))
            await Assert.ThrowsAsync<InvalidOperationException>(() => c.Steps.StartAttemptAsync(step, "base", default));
        Assert.Equal(before, await SnapshotAsync(card));
    }

    [Fact]
    public async Task NoFence_KeepsTodaysBehaviour()
    {
        if (await StartAsync() is not { } c) return;
        var card = await CardAsync(c, "someone-else");
        var step = await StepAsync(c, card);
        var a = await c.Steps.StartAttemptAsync(step, "base", default);
        await c.Steps.AddEvidenceAsync(a, "log", "cap", null, new string('b', 64), "text/plain", 3, default);
        await c.Steps.PresentAsync(a, default);
        Assert.Equal("presented/presented/-/-/1", await SnapshotAsync(card));
    }

    // ── run store ─────────────────────────────────────────────────────────

    private static RunRecord Run(string id, long card) => new(id, card.ToString(), "Steps", "w", null, 1);

    private static StepResultRecord Result(string run, long card) => new(
        run, card.ToString(), "Steps", "s", 0, "implementer", "m", AgentOutcome.COMPLETE, null, null, null, null, null, null,
        DateTimeOffset.UtcNow.AddSeconds(-1), DateTimeOffset.UtcNow);

    private async Task<string> RunSnapshotAsync(long card)
    {
        await using var cmd = _ds!.CreateCommand(
            """
            SELECT COALESCE(string_agg(run_id || '/' || completed_steps || '/' || COALESCE(outcome, '-') || '/'
                   || (SELECT COUNT(*) FROM step_result r WHERE r.run_id = a.run_id AND r.project_id = a.project_id), ';' ORDER BY run_id), '')
            FROM agent_run a WHERE card_id = $1
            """);
        cmd.Parameters.AddWithValue(card.ToString());
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    [Theory]
    [InlineData("taken")]
    [InlineData("expired")]
    [InlineData("moved")]
    public async Task StaleWorker_CannotWriteRuns(string how)
    {
        if (await StartAsync() is not { } c) return;
        var card = await CardAsync(c);
        var run = "r-" + Guid.NewGuid().ToString("N")[..8];
        using (ClaimFence.Enter(card, Mine))
            await c.Runs.CreateRunAsync(Run(run, card), default);
        var before = await RunSnapshotAsync(card);
        await BreakAsync(card, how);

        using (ClaimFence.Enter(card, Mine))
        {
            await Assert.ThrowsAsync<ClaimLostException>(() => c.Runs.CreateRunAsync(Run("r-new", card), default));
            await Assert.ThrowsAsync<ClaimLostException>(() => c.Runs.UpdateRunProgressAsync(run, 1, default));
            await Assert.ThrowsAsync<ClaimLostException>(() => c.Runs.SaveStepResultAsync(Result(run, card), default));
            await Assert.ThrowsAsync<ClaimLostException>(() => c.Runs.UpdateCandidateEvaluationAsync(run, Guid.NewGuid(), 0, true, 1m, "r", default));
            await Assert.ThrowsAsync<ClaimLostException>(() => c.Runs.UpdateRunEstimateAsync(run, 3, default));
            await Assert.ThrowsAsync<ClaimLostException>(() => c.Runs.UpdateRunSessionStartupMsAsync(run, 5, default));
            await Assert.ThrowsAsync<ClaimLostException>(() => c.Runs.SetStateEntryShaAsync(run, "abc", default));
            await Assert.ThrowsAsync<ClaimLostException>(() => c.Runs.UpdateStateEntryShaForCardStateAsync(card.ToString(), "Steps", "abc", default));
            await Assert.ThrowsAsync<ClaimLostException>(() => c.Runs.CompleteRunAsync(run, AgentOutcome.COMPLETE, null, null, default));
            // Best-effort counters never turn a lost claim into a quiet success: the cancellation passes through.
            await Assert.ThrowsAsync<ClaimLostException>(() => c.Runs.IncrementRateLimitEventsAsync(run, default));
            await Assert.ThrowsAsync<ClaimLostException>(() => c.Runs.FlagWinnersRegressedForRunAsync(run, default));
        }
        Assert.Equal(before, await RunSnapshotAsync(card));
    }

    [Fact]
    public async Task LiveHolder_WritesRuns_AndARunOfAnotherCardIsRefused()
    {
        if (await StartAsync() is not { } c) return;
        var a = await CardAsync(c);
        var b = await CardAsync(c, "theirs");
        var runA = "r-" + Guid.NewGuid().ToString("N")[..8];
        var runB = "r-" + Guid.NewGuid().ToString("N")[..8];
        using (ClaimFence.Enter(b, "theirs"))
            await c.Runs.CreateRunAsync(Run(runB, b), default);
        var beforeB = await RunSnapshotAsync(b);

        using (ClaimFence.Enter(a, Mine))
        {
            await c.Runs.CreateRunAsync(Run(runA, a), default);
            await c.Runs.UpdateRunProgressAsync(runA, 1, default);
            await c.Runs.SaveStepResultAsync(Result(runA, a), default);
            await c.Runs.CompleteRunAsync(runA, AgentOutcome.COMPLETE, null, null, default);

            await Assert.ThrowsAsync<InvalidOperationException>(() => c.Runs.CreateRunAsync(Run("r-x", b), default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => c.Runs.UpdateRunProgressAsync(runB, 1, default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => c.Runs.UpdateCandidateEvaluationAsync(runB, Guid.NewGuid(), 0, true, 1m, "r", default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => c.Runs.CompleteRunAsync(runB, AgentOutcome.ERROR, "x", null, default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => c.Runs.SaveStepResultAsync(Result(runB, b), default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => c.Runs.UpdateStateEntryShaForCardStateAsync(b.ToString(), "Steps", "abc", default));
        }
        Assert.Equal($"{runA}/1/COMPLETE/1", await RunSnapshotAsync(a));
        Assert.Equal(beforeB, await RunSnapshotAsync(b));
    }

    [Fact]
    public async Task AnAbsentRun_IsRefusedUnderAFence_NothingCreated()
    {
        if (await StartAsync() is not { } c) return;
        var card = await CardAsync(c);
        using (ClaimFence.Enter(card, Mine))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => c.Runs.UpdateRunProgressAsync("r-absent", 1, default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => c.Runs.CompleteRunAsync("r-absent", AgentOutcome.COMPLETE, null, null, default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => c.Runs.SaveStepResultAsync(Result("r-absent", card), default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => c.Runs.SetStateEntryShaAsync("r-absent", "abc", default));
        }
        // Another card creates that id afterwards: the fenced worker still cannot touch it.
        var other = await CardAsync(c, "theirs");
        using (ClaimFence.Enter(other, "theirs"))
            await c.Runs.CreateRunAsync(Run("r-absent", other), default);
        using (ClaimFence.Enter(card, Mine))
            await Assert.ThrowsAsync<InvalidOperationException>(() => c.Runs.UpdateRunProgressAsync("r-absent", 9, default));
        Assert.Equal("r-absent/0/-/0", await RunSnapshotAsync(other));
    }

    // ── races: the takeover or move commits while the store op waits on the card lock ──

    /// <summary>
    /// Holds the card lock in another transaction, starts <paramref name="op"/> under the fence (it blocks on the lock),
    /// then commits the takeover or move. A check-then-write without the row lock would already have passed its check.
    /// </summary>
    private async Task RaceAsync(long card, Func<Task> op, string how)
    {
        await using var conn = await _ds!.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var l = new NpgsqlCommand("SELECT 1 FROM board_card WHERE card_id = $1 FOR UPDATE", conn, tx))
        {
            l.Parameters.AddWithValue(card);
            await l.ExecuteScalarAsync();
        }
        Task running;
        using (ClaimFence.Enter(card, Mine)) running = op();
        await Task.Delay(700);
        Assert.False(running.IsCompleted, "the write must wait for the card lock");
        await using (var u = new NpgsqlCommand(
            how == "taken"
                ? "UPDATE board_card SET claim_token = 'someone-else' WHERE card_id = $1"
                : "UPDATE board_card SET claimed_column = NULL WHERE card_id = $1", conn, tx))
        {
            u.Parameters.AddWithValue(card);
            await u.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
        await Assert.ThrowsAsync<ClaimLostException>(() => running);
    }

    [Theory]
    [InlineData("check", "taken")]
    [InlineData("check", "moved")]
    [InlineData("evidence", "taken")]
    [InlineData("present", "moved")]
    [InlineData("accept", "taken")]
    [InlineData("reject", "moved")]
    public async Task StepWrite_WaitingOnTheCardLock_IsRefusedWhenTheClaimIsLostMeanwhile(string op, string how)
    {
        if (await StartAsync() is not { } c) return;
        var card = await CardAsync(c);
        var step = await StepAsync(c, card);
        long attempt;
        using (ClaimFence.Enter(card, Mine))
        {
            attempt = await c.Steps.StartAttemptAsync(step, "base", default);
            if (DecisionOps.Contains(op))
            {
                await c.Steps.RecordAttemptResultAsync(attempt, "c0ffee", "refs/x", "ok", null, [], 1, 1, 0, default);
                await c.Steps.PresentAsync(attempt, default);
            }
        }
        var before = await SnapshotAsync(card);
        await RaceAsync(card, () => Op(op, c.Steps, attempt), how);
        Assert.Equal(before, await SnapshotAsync(card));
    }

    [Theory]
    [InlineData("taken")]
    [InlineData("moved")]
    public async Task RunWrite_WaitingOnTheCardLock_IsRefusedWhenTheClaimIsLostMeanwhile(string how)
    {
        if (await StartAsync() is not { } c) return;
        var card = await CardAsync(c);
        var run = "r-" + Guid.NewGuid().ToString("N")[..8];
        using (ClaimFence.Enter(card, Mine))
            await c.Runs.CreateRunAsync(Run(run, card), default);
        var before = await RunSnapshotAsync(card);
        await RaceAsync(card, () => c.Runs.CompleteRunAsync(run, AgentOutcome.COMPLETE, null, null, default), how);
        Assert.Equal(before, await RunSnapshotAsync(card));
    }

    [Fact]
    public async Task Runs_WithNoFence_KeepTodaysBehaviour()
    {
        if (await StartAsync() is not { } c) return;
        var card = await CardAsync(c, "someone-else");
        var run = "r-" + Guid.NewGuid().ToString("N")[..8];
        await c.Runs.CreateRunAsync(Run(run, card), default);
        await c.Runs.UpdateRunProgressAsync(run, 1, default);
        Assert.Equal($"{run}/1/-/0", await RunSnapshotAsync(card));
    }
}
