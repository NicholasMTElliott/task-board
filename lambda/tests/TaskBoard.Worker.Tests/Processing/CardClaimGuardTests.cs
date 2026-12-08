using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Board;
using TaskBoard.Board.Claims;
using TaskBoard.Board.Events;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// One worker per card for every gate type on the DB board (workflow.steps.json): the card stays in its
/// stage while claimed, a dead worker's expired claim is taken over, a lost claim cancels the run.
/// Real Postgres; skipped (returns early) when the DB is down.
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
        catch (Exception e)
        {
            global::TaskBoard.Worker.Tests.Helpers.TestDb.FailIfRequired(e);
            return null;
        }
        var board = new DbTaskBoardClient(_ds, Options.Create(new DbBoardOptions { Project = _project }), NullLogger<DbTaskBoardClient>.Instance);
        return (board, StepLoopRunnerTests.LoadWorkflow());
    }

    internal static readonly AgentIdentity Identity = new("Test", "HOST");

    private sealed class FakeReaper : IContainerReaper
    {
        public List<string> Stopped { get; } = [];
        public List<DateTime> ClaimTimes { get; } = [];
        public Task StopCardContainersAsync(string cardId, DateTime claimedAtUtc, CancellationToken ct) { Stopped.Add(cardId); ClaimTimes.Add(claimedAtUtc); return Task.CompletedTask; }
    }

    private CardClaimGuard Guard(IContainerReaper? reaper = null, TimeSpan? lease = null) =>
        new(new PgCardClaims(_ds!), Identity, NullLogger<CardClaimGuard>.Instance, reaper, lease);

    private async Task SetClaimAsync(string cardId, string? token, string expiresIn, string? by = null, string? claimedColumn = null)
    {
        await using var cmd = _ds!.CreateCommand(
            $"UPDATE board_card SET claim_token = $2, claim_expires_utc = NOW() + interval '{expiresIn}', claimed_by = $3, claimed_at_utc = NOW(), claimed_column = COALESCE($4, column_name) WHERE card_id = $1");
        cmd.Parameters.AddWithValue(long.Parse(cardId));
        cmd.Parameters.AddWithValue(token is null ? DBNull.Value : token);
        cmd.Parameters.AddWithValue(by is null ? DBNull.Value : by);
        cmd.Parameters.AddWithValue(claimedColumn is null ? DBNull.Value : claimedColumn);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<(object? Token, object? By, object? At, object? Column)> ReadClaimAsync(string cardId)
    {
        await using var cmd = _ds!.CreateCommand("SELECT claim_token, claimed_by, claimed_at_utc, claimed_column FROM board_card WHERE card_id = $1");
        cmd.Parameters.AddWithValue(long.Parse(cardId));
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return (r.GetValue(0), r.GetValue(1), r.GetValue(2), r.GetValue(3));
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

        async Task<AgentRunResult> Run(CancellationToken _)
        {
            Interlocked.Increment(ref runs);
            await release.Task;
            await board.MoveCardToColumnAsync(cardId, "Tested", ct);
            return new AgentRunResult(AgentOutcome.COMPLETE, null);
        }

        // Both start from the same snapshot (card in Ready for Code Review); whichever claims first runs.
        var a = Task.Run(() => Guard().RunAsync(card, state, Run, ct));
        var b = Task.Run(() => Guard().RunAsync(card, state, Run, ct));
        var loser = await await Task.WhenAny(a, b); // the loser returns at once; the winner waits for release
        release.SetResult();
        var results = await Task.WhenAll(a, b);

        Assert.Equal(1, runs);
        Assert.Equal(CardClaimGuard.ClaimedElsewhere, loser.ErrorDetail);
        Assert.Single(results, r => r.ErrorDetail == CardClaimGuard.ClaimedElsewhere);
    }

    [Fact]
    public async Task ClaimShowsWorkingInPlace()
    {
        if (await TryCreateAsync() is not var (board, config)) return;
        var ct = CancellationToken.None;
        var cardId = await board.CreateCardAsync(new CreateCardRequest("Design me", "", TargetColumn: "Ready for Design"), ct);
        var card = await board.GetCardAsync(cardId, ct);
        BoardCard? during = null;

        await Guard().RunAsync(card, config.ResolveState(card), async _ =>
        {
            during = await board.GetCardAsync(cardId, ct);
            return new AgentRunResult(AgentOutcome.COMPLETE, null);
        }, ct);

        Assert.Equal("Ready for Design", during!.ColumnId);
        Assert.Equal(Identity.DisplayName, during.Working!.By);
        Assert.NotNull(during.ClaimedUntil);
        var after = await board.GetCardAsync(cardId, ct);
        Assert.Null(after.Working);
        Assert.Null(after.ClaimedUntil);
        var claim = await ReadClaimAsync(cardId);
        Assert.All(new[] { claim.Token, claim.By, claim.At, claim.Column }, v => Assert.IsType<DBNull>(v));
    }

    [Fact]
    public async Task MovedOnDuringRun_IsNotWorking()
    {
        if (await TryCreateAsync() is not var (board, config)) return;
        var ct = CancellationToken.None;
        var cardId = await board.CreateCardAsync(new CreateCardRequest("Design me", "", TargetColumn: "Ready for Design"), ct);
        var card = await board.GetCardAsync(cardId, ct);
        BoardCard? during = null;

        await Guard().RunAsync(card, config.ResolveState(card), async _ =>
        {
            await board.MoveCardToColumnAsync(cardId, "Designed", ct);
            during = await board.GetCardAsync(cardId, ct);
            return new AgentRunResult(AgentOutcome.COMPLETE, null);
        }, ct);

        Assert.Equal("Designed", during!.ColumnId);
        Assert.Null(during.Working);          // not working once it left the claimed column
        Assert.NotNull(during.ClaimedUntil);  // the lock itself is still held until release
    }

    [Fact]
    public async Task ExpiredClaim_IsTakenOver_AndTheCardsContainersAreStopped()
    {
        if (await TryCreateAsync() is not var (board, config)) return;
        var ct = CancellationToken.None;
        var cardId = await board.CreateCardAsync(new CreateCardRequest("Dead worker's card", "", TargetColumn: "Ready for Design"), ct);
        var card = await board.GetCardAsync(cardId, ct);
        await SetClaimAsync(cardId, "dead", "-1 minute", by: "Dead on HOST");
        var reaper = new FakeReaper();
        var runs = 0;

        // An expired claim reads as no claim: not working, not skipped by polling, no wake-up pending.
        var seen = await board.GetCardAsync(cardId, ct);
        Assert.Null(seen.Working);
        Assert.Null(seen.ClaimedUntil);
        Assert.Null(seen.ClaimRemaining);
        Assert.Equal("Ready for Design", seen.ColumnId);

        BoardCard? during = null;
        var result = await Guard(reaper).RunAsync(card, config.ResolveState(card), async _ =>
        {
            runs++;
            during = await board.GetCardAsync(cardId, ct);
            return new AgentRunResult(AgentOutcome.COMPLETE, null);
        }, ct);

        Assert.Equal(Identity.DisplayName, during!.Working!.By); // the new holder, not "Dead on HOST"
        Assert.Equal(1, runs);
        Assert.NotEqual(CardClaimGuard.ClaimedElsewhere, result.ErrorDetail);
        Assert.Equal([cardId], reaper.Stopped);
    }

    [Fact]
    public async Task LiveClaim_IsNotTakenOver()
    {
        if (await TryCreateAsync() is not var (board, config)) return;
        var ct = CancellationToken.None;
        var cardId = await board.CreateCardAsync(new CreateCardRequest("Busy card", "", TargetColumn: "Ready for Design"), ct);
        var card = await board.GetCardAsync(cardId, ct);
        await SetClaimAsync(cardId, "alive", "5 minutes", by: "Other on HOST");
        var reaper = new FakeReaper();
        var runs = 0;

        var result = await Guard(reaper).RunAsync(card, config.ResolveState(card), _ =>
        {
            runs++;
            return Task.FromResult(new AgentRunResult(AgentOutcome.COMPLETE, null));
        }, ct);

        Assert.Equal(0, runs);
        Assert.Equal(CardClaimGuard.ClaimedElsewhere, result.ErrorDetail);
        Assert.Empty(reaper.Stopped);
        Assert.Equal("alive", (await ReadClaimAsync(cardId)).Token); // the other worker's claim is untouched
    }

    [Fact]
    public async Task ReleasedClaim_IsNotATakeover()
    {
        if (await TryCreateAsync() is not var (board, config)) return;
        var ct = CancellationToken.None;
        var cardId = await board.CreateCardAsync(new CreateCardRequest("Fresh card", "", TargetColumn: "Ready for Design"), ct);
        var card = await board.GetCardAsync(cardId, ct);
        var reaper = new FakeReaper();

        await Guard(reaper).RunAsync(card, config.ResolveState(card),
            _ => Task.FromResult(new AgentRunResult(AgentOutcome.COMPLETE, null)), ct);

        Assert.Empty(reaper.Stopped);
    }

    [Fact]
    public async Task StepLoopCard_IsClaimedByTheGuard_AndStaysInSteps()
    {
        if (await TryCreateAsync() is not var (board, config)) return;
        var ct = CancellationToken.None;
        var cardId = await board.CreateCardAsync(new CreateCardRequest("Loop me", "", TargetColumn: "Steps"), ct);
        var card = await board.GetCardAsync(cardId, ct);
        var state = config.ResolveState(card);
        Assert.Equal(GateTypes.StepLoop, state!.GateType);
        BoardCard? during = null;

        await Guard().RunAsync(card, state, async _ =>
        {
            during = await board.GetCardAsync(cardId, ct);
            return new AgentRunResult(AgentOutcome.COMPLETE, null);
        }, ct);

        Assert.Equal("Steps", during!.ColumnId);
        Assert.Equal(Identity.DisplayName, during.Working!.By);
        // A second worker is refused while the first holds it.
        await SetClaimAsync(cardId, "alive", "5 minutes", by: "Other on HOST");
        var second = await Guard().RunAsync(card, state, _ => throw new InvalidOperationException("must not run"), ct);
        Assert.Equal(CardClaimGuard.ClaimedElsewhere, second.ErrorDetail);
    }

    [Fact]
    public async Task LostClaim_CancelsTheRun_AndSkipsItsTransitions()
    {
        if (await TryCreateAsync() is not var (board, config)) return;
        var ct = CancellationToken.None;
        var cardId = await board.CreateCardAsync(new CreateCardRequest("Stolen card", "", TargetColumn: "Ready for Design"), ct);
        var card = await board.GetCardAsync(cardId, ct);
        var reachedTransition = false;
        var sawCancel = false;

        // 600 ms lease, renewed every 200 ms.
        var result = await Guard(lease: TimeSpan.FromMilliseconds(600)).RunAsync(card, config.ResolveState(card), async runCt =>
        {
            await using (var steal = _ds!.CreateCommand("UPDATE board_card SET claim_token = 'thief' WHERE card_id = $1"))
            {
                steal.Parameters.AddWithValue(long.Parse(cardId));
                await steal.ExecuteNonQueryAsync(ct);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(30), runCt); }
            catch (OperationCanceledException) { sawCancel = true; throw; }
            reachedTransition = true;
            await board.MoveCardToColumnAsync(cardId, "Designed", ct);
            return new AgentRunResult(AgentOutcome.COMPLETE, null);
        }, ct);

        Assert.True(sawCancel);
        Assert.False(reachedTransition);
        Assert.Equal(CardClaimGuard.ClaimedElsewhere, result.ErrorDetail);
        Assert.Equal("Ready for Design", (await board.GetCardAsync(cardId, ct)).ColumnId);
        Assert.Equal("thief", (await ReadClaimAsync(cardId)).Token); // not released: it is not ours
    }

    private PgCardEvents Events() =>
        new(_ds!, Options.Create(new DbBoardOptions { Project = _project }));

    [Fact]
    public async Task Renew_NeverRevivesAnExpiredLease()
    {
        if (await TryCreateAsync() is not var (board, _)) return;
        var ct = CancellationToken.None;
        var cardId = await board.CreateCardAsync(new CreateCardRequest("Lapsed", "", TargetColumn: "Ready for Design"), ct);
        var claims = new PgCardClaims(_ds!);
        await SetClaimAsync(cardId, "tok", "-1 second");
        Assert.False(await claims.RenewAsync(long.Parse(cardId), "tok", TimeSpan.FromMinutes(2), ct));
        await SetClaimAsync(cardId, "tok", "1 minute");
        Assert.True(await claims.RenewAsync(long.Parse(cardId), "tok", TimeSpan.FromMinutes(2), ct));
    }

    private sealed class StuckClaims(Func<CancellationToken, Task<bool>> renew) : PgCardClaims(null!)
    {
        public override Task<bool> RenewAsync(long cardId, string token, TimeSpan lease, CancellationToken ct) => renew(ct);
    }

    [Fact]
    public async Task StuckRenewal_CancelsTheRunBeforeTheLeaseEnds()
    {
        var lost = new TaskCompletionSource<Exception?>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await using var hold = new StuckClaims(ct => Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => true, CancellationToken.None))
            .Hold(1, "t", TimeSpan.FromMilliseconds(800), e => lost.TrySetResult(e));
        Assert.Null(await lost.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(800), $"cancelled at {sw.Elapsed}, lease was 800 ms");
    }

    [Fact]
    public async Task ThrowingRenewal_CancelsTheRunBeforeTheLeaseEnds()
    {
        var lost = new TaskCompletionSource<Exception?>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await using var hold = new StuckClaims(_ => throw new InvalidOperationException("db down"))
            .Hold(1, "t", TimeSpan.FromMilliseconds(800), e => { if (e is null) lost.TrySetResult(null); });
        Assert.Null(await lost.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(800), $"cancelled at {sw.Elapsed}, lease was 800 ms");
    }

    [Fact]
    public async Task StaleWorker_CannotMoveOrLogAfterTakeover_ButTheLiveOwnerCan()
    {
        if (await TryCreateAsync() is not var (board, config)) return;
        var ct = CancellationToken.None;
        var cardId = await board.CreateCardAsync(new CreateCardRequest("Fenced", "", TargetColumn: "Ready for Design"), ct);
        var other = await board.CreateCardAsync(new CreateCardRequest("Other", "", TargetColumn: "Backlog"), ct);
        var card = await board.GetCardAsync(cardId, ct);
        var events = Events();

        // The live owner writes: move-free field write, event, and a write to ANOTHER card (never fenced).
        var owner = await Guard().RunAsync(card, config.ResolveState(card), async _ =>
        {
            await board.SetFieldAsync(cardId, "estimate", "3", ct);
            await events.AddAsync(new CardEvent(cardId, CardEventKind.Run, "owner event"), ct);
            await board.MoveCardToColumnAsync(other, "Done", ct);
            return new AgentRunResult(AgentOutcome.COMPLETE, null);
        }, ct);
        Assert.NotEqual(CardClaimGuard.ClaimedElsewhere, owner.ErrorDetail);
        Assert.Equal(3m, (await board.GetCardAsync(cardId, ct)).Estimate);
        Assert.Single(await events.ListAsync(cardId, ct));
        Assert.Equal("Done", (await board.GetCardAsync(other, ct)).ColumnId);

        // A worker whose claim was taken over: its move, field write and event are all refused.
        card = await board.GetCardAsync(cardId, ct);
        Exception? moveError = null, bodyError = null, eventError = null; // bodyError: a typed-field write
        var stale = await Guard().RunAsync(card, config.ResolveState(card), async _ =>
        {
            await using (var steal = _ds!.CreateCommand("UPDATE board_card SET claim_token = 'successor' WHERE card_id = $1"))
            {
                steal.Parameters.AddWithValue(long.Parse(cardId));
                await steal.ExecuteNonQueryAsync(ct);
            }
            try { await board.MoveCardToColumnAsync(cardId, "Designed", ct); } catch (Exception e) { moveError = e; }
            try { await board.SetFieldAsync(cardId, "estimate", "99", ct); } catch (Exception e) { bodyError = e; }
            try { await events.AddAsync(new CardEvent(cardId, CardEventKind.Run, "stale event"), ct); } catch (Exception e) { eventError = e; }
            return new AgentRunResult(AgentOutcome.COMPLETE, null);
        }, ct);

        Assert.IsType<ClaimLostException>(moveError);
        Assert.IsType<ClaimLostException>(bodyError);
        Assert.IsType<ClaimLostException>(eventError);
        var after = await board.GetCardAsync(cardId, ct);
        Assert.Equal("Ready for Design", after.ColumnId);
        Assert.Equal(3m, after.Estimate);
        Assert.Single(await events.ListAsync(cardId, ct));
        Assert.NotNull(stale);
    }

    [Fact]
    public async Task ClaimLostFromAFencedWrite_EndsTheRunAsClaimedElsewhere()
    {
        if (await TryCreateAsync() is not var (board, config)) return;
        var ct = CancellationToken.None;
        var cardId = await board.CreateCardAsync(new CreateCardRequest("Fenced out", "", TargetColumn: "Ready for Design"), ct);
        var card = await board.GetCardAsync(cardId, ct);

        var result = await Guard().RunAsync(card, config.ResolveState(card), async _ =>
        {
            await using (var steal = _ds!.CreateCommand("UPDATE board_card SET claim_token = 'successor' WHERE card_id = $1"))
            {
                steal.Parameters.AddWithValue(long.Parse(cardId));
                await steal.ExecuteNonQueryAsync(ct);
            }
            await board.MoveCardToColumnAsync(cardId, "Designed", ct); // throws ClaimLostException
            return new AgentRunResult(AgentOutcome.COMPLETE, null);
        }, ct);

        Assert.Equal(CardClaimGuard.ClaimedElsewhere, result.ErrorDetail);
        Assert.Equal("Ready for Design", (await board.GetCardAsync(cardId, ct)).ColumnId);
    }

    [Fact]
    public async Task OwnerMove_WaitsForARacingClaim_AndThenIsRefusedAsWorking()
    {
        if (await TryCreateAsync() is not var (board, _)) return;
        var ct = CancellationToken.None;
        var cardId = await board.CreateCardAsync(new CreateCardRequest("Racing", "", TargetColumn: "Step Review"), ct);

        // A worker's claim is in flight (row locked, not yet committed) when the owner's move arrives.
        await using var conn = await _ds!.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var claim = new NpgsqlCommand(
            "UPDATE board_card SET claim_token = 'w', claim_expires_utc = NOW() + interval '1 minute', claimed_by = 'W', claimed_at_utc = NOW(), claimed_column = column_name WHERE card_id = $1", conn, tx))
        {
            claim.Parameters.AddWithValue(long.Parse(cardId));
            await claim.ExecuteNonQueryAsync(ct);
        }

        var move = board.MoveUnlessWorkingAsync(cardId, "Steps", ct);
        await Task.Delay(300, ct);
        Assert.False(move.IsCompleted, "the owner move must wait for the row lock instead of judging a stale row");
        await tx.CommitAsync(ct);

        Assert.Equal(MoveOutcome.Working, await move);
        Assert.Equal("Step Review", (await board.GetCardAsync(cardId, ct)).ColumnId);
        Assert.Equal(MoveOutcome.NotFound, await board.MoveUnlessWorkingAsync("999999999", "Steps", ct));
    }

    [Fact]
    public async Task Takeover_PassesTheNewClaimTimeToTheReaper()
    {
        if (await TryCreateAsync() is not var (board, config)) return;
        var ct = CancellationToken.None;
        var cardId = await board.CreateCardAsync(new CreateCardRequest("Reaped", "", TargetColumn: "Ready for Design"), ct);
        await SetClaimAsync(cardId, "dead", "-1 minute", by: "Old on HOST");
        var card = await board.GetCardAsync(cardId, ct);
        var reaper = new FakeReaper();
        var before = DateTime.UtcNow.AddSeconds(-5);

        await Guard(reaper).RunAsync(card, config.ResolveState(card), _ => Task.FromResult(new AgentRunResult(AgentOutcome.COMPLETE, null)), ct);

        Assert.Single(reaper.ClaimTimes);
        Assert.InRange(reaper.ClaimTimes[0], before, DateTime.UtcNow.AddSeconds(5));
    }

    [Fact]
    public async Task CardWithoutAState_IsRefused()
    {
        if (await TryCreateAsync() is not var (board, _)) return;
        var cardId = await board.CreateCardAsync(new CreateCardRequest("No state", ""), CancellationToken.None);
        var card = await board.GetCardAsync(cardId, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Guard().RunAsync(card, null, _ => Task.FromResult(new AgentRunResult(AgentOutcome.COMPLETE, null)), CancellationToken.None));
    }
}
