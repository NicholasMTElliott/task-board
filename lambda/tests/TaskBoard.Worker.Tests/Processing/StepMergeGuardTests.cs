using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using TaskBoard.Board.Steps;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Configuration;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;
using TaskBoard.Worker.Tests.Helpers;
using static TaskBoard.Worker.Tests.Helpers.TestGitHelper;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// D14 merge guard: real Postgres step data, a real bare origin and a clone; only the last accepted step
/// commit may merge. Skipped when the DB is unreachable (fails with AIBOARD_TEST_REQUIRE_DB=1).
/// </summary>
public class StepMergeGuardTests : IAsyncLifetime
{
    private const string BoardId = "board-1";
    private const string AcceptedCol = "Accepted";
    private const string DoneCol = "Done";
    private const string ErrorCol = "Error";
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly List<string> _projects = [];
    private readonly List<string> _dirs = [];
    private NpgsqlDataSource? _ds;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_ds is not null)
        {
            foreach (var p in _projects)
            {
                await using var cmd = _ds.CreateCommand("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1");
                cmd.Parameters.AddWithValue(p);
                await cmd.ExecuteNonQueryAsync();
            }
            await _ds.DisposeAsync();
        }
        foreach (var d in _dirs) TryDelete(d);
    }

    private sealed class Fx(PgStepStore steps, ITaskBoardClient board, string origin, string ws, long id, string branch, string baseSha, MergeRunner runner, FakeCardEvents events)
    {
        public FakeCardEvents Events { get; } = events;

        /// <summary>Installs a hook in the bare origin (made executable where that matters).</summary>
        public void InstallHook(string name, string script)
        {
            var path = Path.Combine(Origin, "hooks", name);
            File.WriteAllText(path, "#!/bin/sh\n" + script + "\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        /// <summary>A commit nobody recorded, pushed to a side ref of origin; returns its SHA.</summary>
        public string PushForeignCommit(string file)
        {
            RunGitSync(Ws, "checkout", "-q", "-b", "foreign-" + Guid.NewGuid().ToString("N")[..6], BaseSha);
            var sha = Commit(file);
            RunGitSync(Ws, "push", "-q", "origin", $"{sha}:refs/heads/foreign-side");
            End();
            return sha;
        }

        public PgStepStore Steps { get; } = steps;
        public ITaskBoardClient Board { get; } = board;
        public string Origin { get; } = origin;
        public string Ws { get; } = ws;
        public long Id { get; } = id;
        public string Branch { get; } = branch;
        public string BaseSha { get; } = baseSha;
        public MergeRunner Runner { get; } = runner;

        public void Begin() => RunGitSync(Ws, "checkout", "-q", "-b", Branch);
        public void End() => RunGitSync(Ws, "checkout", "-q", "main");

        public string Commit(string file)
        {
            File.WriteAllText(Path.Combine(Ws, file), file);
            RunGitSync(Ws, "add", ".");
            RunGitSync(Ws, "commit", "-q", "-m", file);
            return RunGitSyncWithOutput(Ws, "rev-parse", "HEAD");
        }

        /// <summary>Force-sets origin's card branch to <paramref name="sha"/>.</summary>
        public void PushBranch(string sha)
        {
            RunGitSync(Ws, "push", "-q", "-f", "origin", $"{sha}:refs/heads/{Branch}");
            RunGitSync(Ws, "fetch", "-q", "origin"); // the clone's tracking ref follows (a later fetch does not prune)
        }

        /// <summary>A real --no-ff merge of <paramref name="sha"/> onto main (in the clone); pushed to origin's main unless told not to.</summary>
        public string MergeIntoMain(string sha, bool push = true)
        {
            RunGitSync(Ws, "checkout", "-q", "-b", "pre-" + Guid.NewGuid().ToString("N")[..6], "main");
            RunGitSync(Ws, "merge", "-q", "--no-ff", "-m", "merge of the work", sha);
            var merged = RunGitSyncWithOutput(Ws, "rev-parse", "HEAD");
            if (push) RunGitSync(Ws, "push", "-q", "origin", $"{merged}:refs/heads/main");
            End();
            return merged;
        }

        public string OriginTip(string name) => RunGitSyncWithOutput(Origin, "rev-parse", name);

        public Task<AgentRunResult> MergeAsync() => Runner.ExecuteAsync(Id.ToString(), BoardId, Ws, Ct);

        public async Task<long> AttemptAsync(StepView step, string? commit, string? baseSha, bool accept = true)
        {
            var a = await Steps.StartAttemptAsync(step.Id, baseSha, Ct);
            var attemptRef = commit is null ? null : $"refs/aiboard/attempts/{Id}/{step.Label}/1";
            if (commit is not null) await Steps.RecordAttemptCommitAsync(a, commit, attemptRef!, Ct);
            await Steps.RecordAttemptResultAsync(a, commit, attemptRef, "done", null, [], 0, 0, 0, Ct);
            await Steps.PresentAsync(a, Ct);
            if (accept) Assert.True(await Steps.AcceptAsync(a, "owner", auto: false, Ct));
            return a;
        }

        public async Task<IReadOnlyList<StepView>> StepsAsync() => await Steps.GetStepsAsync(Id, includeStale: false, Ct);
    }

    private async Task<Fx?> TryCreateAsync(int stepCount, string maxRetries = "3")
    {
        try
        {
            _ds ??= NpgsqlDataSource.Create(TestDb.ConnectionString);
            await using var probe = _ds.CreateCommand("SELECT 1 FROM task_step LIMIT 1");
            await probe.ExecuteScalarAsync();
        }
        catch (Exception e)
        {
            TestDb.FailIfRequired(e);
            return null;
        }

        var project = "test-" + Guid.NewGuid().ToString("N")[..10];
        _projects.Add(project);
        var dbBoard = new DbTaskBoardClient(_ds, Options.Create(new DbBoardOptions { Project = project }), NullLogger<DbTaskBoardClient>.Instance);
        var steps = new PgStepStore(_ds);
        var cardId = await dbBoard.CreateCardAsync(new CreateCardRequest("Guarded merge", ""), Ct);
        var id = long.Parse(cardId);
        await steps.ProposeContractAsync(id,
            Enumerable.Range(1, stepCount).Select(i => new StepSpec($"Step {i}", ["shall work"], null, "", false)).ToList(), Ct);

        var root = Path.Combine(Path.GetTempPath(), "aiboard-mergeguard-" + Guid.NewGuid().ToString("N")[..8]);
        _dirs.Add(root);
        Directory.CreateDirectory(root);
        var origin = Path.Combine(root, "origin.git");
        var seed = Path.Combine(root, "seed");
        var ws = Path.Combine(root, "ws");
        RunGitSync(root, "init", "-q", "--bare", "--initial-branch=main", origin);
        RunGitSync(root, "clone", "-q", origin, seed);
        RunGitSync(seed, "config", "user.email", "test@test.com");
        RunGitSync(seed, "config", "user.name", "Test");
        File.WriteAllText(Path.Combine(seed, "README.md"), "initial");
        File.WriteAllText(Path.Combine(seed, ".gitignore"), ".aiboard/\n");
        RunGitSync(seed, "add", ".");
        RunGitSync(seed, "commit", "-q", "-m", "initial commit");
        RunGitSync(seed, "push", "-q", "origin", "main");
        RunGitSync(root, "clone", "-q", origin, ws);
        RunGitSync(ws, "config", "user.email", "test@test.com");
        RunGitSync(ws, "config", "user.name", "Test");
        var baseSha = RunGitSyncWithOutput(ws, "rev-parse", "HEAD");

        var board = Substitute.For<ITaskBoardClient>();
        board.GetBoardCardsAsync(BoardId, Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(Task.FromResult<IReadOnlyList<BoardCard>>([new BoardCard(cardId, "Guarded merge", "body", AcceptedCol)]));
        var events = new FakeCardEvents();
        var runner = new MergeRunner(board, new GitWorkspaceManager(NullLogger<GitWorkspaceManager>.Instance, Path.Combine(root, "worktrees")),
            MergeConfig(maxRetries), new AgentIdentity("Agent", "TestMachine"), Substitute.For<ICrossReferenceResolver>(),
            Substitute.For<IAgentExecutorResolver>(), NullLogger<MergeRunner>.Instance, cardEvents: events, stepStore: steps);
        return new Fx(steps, board, origin, ws, id, $"aiboard/{id}-guarded-merge", baseSha, runner, events);
    }

    private static async Task AssertErrorAsync(Fx fx, AgentRunResult result, string contains)
    {
        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        Assert.Contains(contains, result.ErrorDetail);
        await fx.Board.Received().MoveCardToColumnAsync(fx.Id.ToString(), ErrorCol, Arg.Any<CancellationToken>());
        await fx.Board.DidNotReceive().MoveCardToColumnAsync(fx.Id.ToString(), DoneCol, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TipIsTheLastAcceptedCommit_Merges_AndTheSecondParentIsThatCommit()
    {
        var fx = await TryCreateAsync(2);
        if (fx is null) return;
        fx.Begin();
        var c1 = fx.Commit("one.txt");
        var c2 = fx.Commit("two.txt");
        fx.PushBranch(c2);
        fx.End();
        var s = await fx.StepsAsync();
        await fx.AttemptAsync(s[0], c1, fx.BaseSha);
        await fx.AttemptAsync(s[1], c2, c1);

        var result = await fx.MergeAsync();

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal(c2, fx.OriginTip("main^2"));
        Assert.Contains("two.txt", RunGitSyncWithOutput(fx.Origin, "ls-tree", "--name-only", "main"));
    }

    [Fact]
    public async Task AFixRoundCommit_IsTheExpectedTip()
    {
        var fx = await TryCreateAsync(1);
        if (fx is null) return;
        fx.Begin();
        var c1 = fx.Commit("one.txt");
        var fix = fx.Commit("fix.txt");
        fx.PushBranch(fix);
        fx.End();
        await fx.AttemptAsync((await fx.StepsAsync())[0], c1, fx.BaseSha);
        await fx.Steps.AppendFixRoundAsync(fx.Id, [new StepSpec("Fix it", ["shall be fixed"], null, "", false)], Ct);
        var f1 = (await fx.StepsAsync()).Single(x => x.Label == "F-1");
        await fx.AttemptAsync(f1, fix, c1);

        var result = await fx.MergeAsync();

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal(fix, fx.OriginTip("main^2"));
    }

    [Fact]
    public async Task TipAheadWithAnUnacceptedForeignCommit_Refuses_AndMainIsUnchanged()
    {
        var fx = await TryCreateAsync(1);
        if (fx is null) return;
        fx.Begin();
        var c1 = fx.Commit("one.txt");
        fx.PushBranch(c1);
        var theirs = fx.Commit("theirs.txt"); // never recorded as an attempt
        fx.PushBranch(theirs);
        fx.End();
        await fx.AttemptAsync((await fx.StepsAsync())[0], c1, fx.BaseSha);
        var mainBefore = fx.OriginTip("main");

        var result = await fx.MergeAsync();

        await AssertErrorAsync(fx, result, "Not merged");
        Assert.Contains(c1[..12], result.ErrorDetail);
        Assert.Equal(mainBefore, fx.OriginTip("main"));
        Assert.Equal(theirs, fx.OriginTip(fx.Branch)); // a foreign tip is never overwritten
    }

    [Fact]
    public async Task StaleTipThatTheWorkerMade_IsPushedBackToTheAcceptedCommit_ThenMerges()
    {
        var fx = await TryCreateAsync(2);
        if (fx is null) return;
        fx.Begin();
        var c1 = fx.Commit("one.txt");
        var c2 = fx.Commit("two.txt");
        fx.PushBranch(c1); // the last step's push failed: origin stops at step 1
        fx.End();
        var s = await fx.StepsAsync();
        await fx.AttemptAsync(s[0], c1, fx.BaseSha);
        await fx.AttemptAsync(s[1], c2, c1); // accepted by hand although it never reached the branch
        RunGitSync(fx.Origin, "config", "receive.denyDeletes", "true"); // keep the branch so the repair can be seen

        var result = await fx.MergeAsync();

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal(c2, fx.OriginTip("main^2"));
        Assert.Equal(c2, fx.OriginTip(fx.Branch)); // the guard pushed the accepted commit back before merging
    }

    [Fact]
    public async Task APushThatLandsAfterTheGuard_IsNotDeleted_TheMergeStillCompletes()
    {
        var fx = await TryCreateAsync(1);
        if (fx is null) return;
        fx.Begin();
        var c1 = fx.Commit("one.txt");
        fx.PushBranch(c1);
        fx.End();
        await fx.AttemptAsync((await fx.StepsAsync())[0], c1, fx.BaseSha);
        var foreign = fx.PushForeignCommit("late.txt");
        // Once main is updated (after the guard passed), someone moves the card branch.
        fx.InstallHook("post-receive", $"git update-ref refs/heads/{fx.Branch} {foreign}");

        var result = await fx.MergeAsync();

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal(c1, fx.OriginTip("main^2"));
        Assert.Equal(foreign, fx.OriginTip(fx.Branch)); // the lease-pinned delete left the foreign push alone
    }

    [Fact]
    public async Task ARetryAfterTheBranchMovedToAForeignTip_IsRefused()
    {
        var fx = await TryCreateAsync(1);
        if (fx is null) return;
        fx.Begin();
        var c1 = fx.Commit("one.txt");
        fx.PushBranch(c1);
        fx.End();
        await fx.AttemptAsync((await fx.StepsAsync())[0], c1, fx.BaseSha);
        var foreign = fx.PushForeignCommit("late.txt");
        // The first push to main is rejected, and meanwhile the card branch moves to a foreign tip.
        fx.InstallHook("pre-receive",
            "if [ ! -f \"$GIT_DIR/hook-ran\" ]; then touch \"$GIT_DIR/hook-ran\"; "
            + "unset GIT_QUARANTINE_PATH GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES; " // ref updates are forbidden in quarantine
            + $"git update-ref refs/heads/{fx.Branch} {foreign}; exit 1; fi\nexit 0");
        var mainBefore = fx.OriginTip("main");

        var result = await fx.MergeAsync();

        await AssertErrorAsync(fx, result, "Not merged");
        Assert.Equal(mainBefore, fx.OriginTip("main"));
    }

    [Fact]
    public async Task ABranchDeletedByAnotherClone_IsNotMerged_EvenWithAStaleTrackingRef()
    {
        var fx = await TryCreateAsync(1);
        if (fx is null) return;
        fx.Begin();
        var c1 = fx.Commit("one.txt");
        fx.PushBranch(c1);
        fx.End();
        await fx.AttemptAsync((await fx.StepsAsync())[0], c1, fx.BaseSha);
        var other = Path.Combine(Path.GetDirectoryName(fx.Ws)!, "other");
        RunGitSync(Path.GetDirectoryName(fx.Ws)!, "clone", "-q", fx.Origin, other);
        RunGitSync(other, "push", "-q", "origin", "--delete", fx.Branch);
        Assert.Equal(c1, RunGitSyncWithOutput(fx.Ws, "rev-parse", $"refs/remotes/origin/{fx.Branch}")); // stale, as a fetch does not prune
        var mainBefore = fx.OriginTip("main");

        var result = await fx.MergeAsync();

        await AssertErrorAsync(fx, result, "does not exist");
        Assert.Equal(mainBefore, fx.OriginTip("main"));
    }

    [Fact]
    public async Task AForeignTipAdoptedAsABase_MeansTheChainIsBroken_AndMergeRefuses()
    {
        var fx = await TryCreateAsync(2);
        if (fx is null) return;
        // Step 1 produced A; step 2 started from a foreign tip X (not from A) and committed B on top of it.
        RunGitSync(fx.Ws, "checkout", "-q", "-b", "step-one", fx.BaseSha);
        var a = fx.Commit("a.txt");
        fx.End();
        fx.Begin();
        RunGitSync(fx.Ws, "reset", "-q", "--hard", fx.BaseSha);
        var x = fx.Commit("x.txt");
        var b = fx.Commit("b.txt");
        fx.PushBranch(b);
        fx.End();
        var s = await fx.StepsAsync();
        await fx.AttemptAsync(s[0], a, fx.BaseSha);
        await fx.AttemptAsync(s[1], b, x);
        var mainBefore = fx.OriginTip("main");

        var result = await fx.MergeAsync();

        await AssertErrorAsync(fx, result, "Step 2");
        Assert.Equal(mainBefore, fx.OriginTip("main"));
    }

    [Fact]
    public async Task ACardWhoseStepsAreAllStale_FailsClosed()
    {
        var fx = await TryCreateAsync(1);
        if (fx is null) return;
        fx.Begin();
        var c1 = fx.Commit("one.txt");
        fx.PushBranch(c1);
        fx.End();
        await fx.AttemptAsync((await fx.StepsAsync())[0], c1, fx.BaseSha);
        await using (var cmd = _ds!.CreateCommand("UPDATE task_step SET stale = TRUE WHERE card_id = $1"))
        {
            cmd.Parameters.AddWithValue(fx.Id);
            await cmd.ExecuteNonQueryAsync();
        }
        var mainBefore = fx.OriginTip("main");

        var result = await fx.MergeAsync();

        await AssertErrorAsync(fx, result, "steps are out of date");
        Assert.Equal(mainBefore, fx.OriginTip("main"));
    }

    private static async Task GoneBranchAsync(Fx fx)
    {
        RunGitSync(fx.Ws, "push", "-q", "origin", "--delete", fx.Branch);
        RunGitSync(fx.Ws, "branch", "-q", "-D", fx.Branch);
        RunGitSync(fx.Ws, "fetch", "-q", "--prune", "origin");
        await Task.CompletedTask;
    }

    private static void PlantReceipt(Fx fx, string mergedSha, string expectedSha) =>
        fx.Events.With(new TaskBoard.Board.Events.CardEvent(fx.Id.ToString(), TaskBoard.Board.Events.CardEventKind.Run, "receipt",
            Data: new Dictionary<string, string>
            {
                ["merge_receipt"] = "true", ["merged_sha"] = mergedSha, ["expected_sha"] = expectedSha,
            }));

    [Fact]
    public async Task AReceiptForAnOlderTip_IsNotReused_ButOneForTheCurrentTipIs()
    {
        var fx = await TryCreateAsync(1);
        if (fx is null) return;
        fx.Begin();
        var c1 = fx.Commit("one.txt");
        fx.PushBranch(c1);
        fx.End();
        await fx.AttemptAsync((await fx.StepsAsync())[0], c1, fx.BaseSha);
        await GoneBranchAsync(fx);
        var oldMain = fx.OriginTip("main");
        var merged = fx.MergeIntoMain(c1); // a real merge of the accepted tip, on the default branch
        PlantReceipt(fx, merged, new string('b', 40)); // an earlier round's tip

        var stale = await fx.MergeAsync();
        Assert.Equal(AgentOutcome.ERROR, stale.Outcome);

        PlantReceipt(fx, oldMain, c1); // right tip, but that commit does not contain it
        Assert.Equal(AgentOutcome.ERROR, (await fx.MergeAsync()).Outcome);

        PlantReceipt(fx, merged, c1);
        var current = await fx.MergeAsync();
        Assert.Equal(AgentOutcome.COMPLETE, current.Outcome);
    }

    [Fact]
    public async Task AnAcceptedCommitWithAnUnrecordedCommitBeneathIt_IsRefused()
    {
        var fx = await TryCreateAsync(1);
        if (fx is null) return;
        fx.Begin();
        fx.Commit("intervening.txt"); // between the recorded start and the accepted commit
        var c1 = fx.Commit("one.txt");
        fx.PushBranch(c1);
        fx.End();
        await fx.AttemptAsync((await fx.StepsAsync())[0], c1, fx.BaseSha);
        var mainBefore = fx.OriginTip("main");

        var result = await fx.MergeAsync();

        await AssertErrorAsync(fx, result, "does not sit directly on its recorded start");
        Assert.Equal(mainBefore, fx.OriginTip("main"));
    }

    [Fact]
    public async Task TheAcceptedAttemptMustHaveStartedFromThePreviousTip_NotOnlyTheFirstAttempt()
    {
        var fx = await TryCreateAsync(2);
        if (fx is null) return;
        fx.Begin();
        var c1 = fx.Commit("one.txt");
        var c2 = fx.Commit("two.txt");
        fx.PushBranch(c2);
        fx.End();
        var s = await fx.StepsAsync();
        await fx.AttemptAsync(s[0], c1, fx.BaseSha);
        var first = await fx.AttemptAsync(s[1], null, c1, accept: false);
        Assert.True(await fx.Steps.RejectAsync(first, "owner", "again", Ct));
        await fx.AttemptAsync(s[1], c2, fx.BaseSha); // the accepted attempt started somewhere else
        var mainBefore = fx.OriginTip("main");

        var result = await fx.MergeAsync();

        await AssertErrorAsync(fx, result, "Step 2");
        Assert.Equal(mainBefore, fx.OriginTip("main"));
    }

    private static void SetUpConcurrentMerge(Fx fx, string workSha, string extraHookCommands = "")
    {
        // Someone else merges the work into main at the moment our push is rejected.
        var merged = fx.MergeIntoMain(workSha, push: false);
        RunGitSync(fx.Ws, "push", "-q", "origin", $"{merged}:refs/heads/precomputed");
        fx.InstallHook("pre-receive",
            "if [ ! -f \"$GIT_DIR/hook-ran\" ]; then touch \"$GIT_DIR/hook-ran\"; "
            + "unset GIT_QUARANTINE_PATH GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES; "
            + $"git update-ref refs/heads/main {merged}; {extraHookCommands} exit 1; fi\nexit 0");
    }

    [Fact]
    public async Task AConcurrentMergeAfterTheLastPushRejection_FinishesAsComplete_ForAStepCard()
    {
        var fx = await TryCreateAsync(1, maxRetries: "1");
        if (fx is null) return;
        fx.Begin();
        var c1 = fx.Commit("one.txt");
        fx.PushBranch(c1);
        fx.End();
        await fx.AttemptAsync((await fx.StepsAsync())[0], c1, fx.BaseSha);
        SetUpConcurrentMerge(fx, c1);

        var result = await fx.MergeAsync();

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        await fx.Board.DidNotReceive().MoveCardToColumnAsync(fx.Id.ToString(), ErrorCol, Arg.Any<CancellationToken>());
        Assert.Single(fx.Events.Added, e => e.Data?.GetValueOrDefault("merge_receipt") == "true");
    }

    [Fact]
    public async Task AConcurrentMergeAfterTheLastPushRejection_FinishesAsComplete_ForAClassicCard()
    {
        var fx = await TryCreateAsync(1, maxRetries: "1");
        if (fx is null) return;
        await using (var cmd = _ds!.CreateCommand("DELETE FROM task_step WHERE card_id = $1"))
        {
            cmd.Parameters.AddWithValue(fx.Id);
            await cmd.ExecuteNonQueryAsync();
        }
        fx.Begin();
        var c1 = fx.Commit("one.txt");
        fx.PushBranch(c1);
        fx.End();
        SetUpConcurrentMerge(fx, c1);

        var result = await fx.MergeAsync();

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
    }

    [Fact]
    public async Task AGitLookupFailureOnARetry_IsARefusal_NotSwallowedByTheRetryHandler()
    {
        var fx = await TryCreateAsync(1); // three attempts allowed
        if (fx is null) return;
        fx.Begin();
        var c1 = fx.Commit("one.txt");
        fx.PushBranch(c1);
        fx.End();
        await fx.AttemptAsync((await fx.StepsAsync())[0], c1, fx.BaseSha);
        var other = fx.MergeIntoMain(c1, push: false);
        RunGitSync(fx.Ws, "push", "-q", "origin", $"{other}:refs/heads/precomputed");
        var wsPath = fx.Ws.Replace('\\', '/');
        // The first push to main is rejected, and origin becomes unreadable for the retry.
        fx.InstallHook("pre-receive",
            "if [ ! -f \"$GIT_DIR/hook-ran\" ]; then touch \"$GIT_DIR/hook-ran\"; "
            + $"unset GIT_DIR GIT_QUARANTINE_PATH GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES; git -C \"{wsPath}\" remote set-url origin \"{wsPath}/does-not-exist\"; exit 1; fi\nexit 0");

        var result = await fx.MergeAsync();

        await AssertErrorAsync(fx, result, "Not merged. Git could not read");
    }

    [Fact]
    public async Task AlreadyMerged_WritesTheReceiptBeforeTheBranchIsDeleted()
    {
        var fx = await TryCreateAsync(1);
        if (fx is null) return;
        fx.Begin();
        fx.End();
        fx.PushBranch(fx.BaseSha); // the branch is at the starting commit: nothing changed, nothing to merge
        await fx.AttemptAsync((await fx.StepsAsync())[0], null, fx.BaseSha);

        var result = await fx.MergeAsync();

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        var receipt = Assert.Single(fx.Events.Added, e => e.Data?.GetValueOrDefault("merge_receipt") == "true");
        Assert.Equal(fx.BaseSha, receipt.Data!["merged_sha"]);
        Assert.Equal(fx.BaseSha, receipt.Data["expected_sha"]);
        Assert.Equal("", RunGitSyncWithOutput(fx.Origin, "branch", "--list", fx.Branch)); // then the branch went
    }

    [Fact]
    public async Task AStepThatIsNotAcceptedYet_Refuses()
    {
        var fx = await TryCreateAsync(2);
        if (fx is null) return;
        fx.Begin();
        var c1 = fx.Commit("one.txt");
        fx.PushBranch(c1);
        fx.End();
        await fx.AttemptAsync((await fx.StepsAsync())[0], c1, fx.BaseSha);
        var mainBefore = fx.OriginTip("main");

        var result = await fx.MergeAsync();

        await AssertErrorAsync(fx, result, "Step 2 is not accepted yet");
        Assert.Equal(mainBefore, fx.OriginTip("main"));
    }

    [Fact]
    public async Task ANoChangeAttemptAfterAPushedRejectedOne_MergesTheBase_NotTheRejectedWork()
    {
        var fx = await TryCreateAsync(1);
        if (fx is null) return;
        fx.Begin();
        var rejected = fx.Commit("rejected.txt");
        fx.PushBranch(rejected);
        fx.End();
        var step = (await fx.StepsAsync())[0];
        var first = await fx.AttemptAsync(step, rejected, fx.BaseSha, accept: false);
        Assert.True(await fx.Steps.RejectAsync(first, "owner", "no", Ct));
        fx.PushBranch(fx.BaseSha); // the no-change attempt pushes HEAD (= base) over the rejected commit
        await fx.AttemptAsync(step, null, fx.BaseSha);
        var expectation = await fx.Steps.GetMergeExpectationAsync(fx.Id, Ct);
        Assert.Equal(fx.BaseSha, expectation.ExpectedSha);
        var mainBefore = fx.OriginTip("main");

        var result = await fx.MergeAsync();

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal(mainBefore, fx.OriginTip("main"));
        Assert.DoesNotContain("rejected.txt", RunGitSyncWithOutput(fx.Origin, "ls-tree", "--name-only", "main"));
    }

    [Fact]
    public async Task ACardWithoutSteps_MergesAsBefore()
    {
        var fx = await TryCreateAsync(1);
        if (fx is null) return;
        await using (var cmd = _ds!.CreateCommand("DELETE FROM task_step WHERE card_id = $1"))
        {
            cmd.Parameters.AddWithValue(fx.Id);
            await cmd.ExecuteNonQueryAsync();
        }
        fx.Begin();
        var c1 = fx.Commit("one.txt");
        fx.PushBranch(c1);
        fx.End();

        var result = await fx.MergeAsync();

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal(c1, fx.OriginTip("main^2"));
    }

    [Fact]
    public async Task Expectation_IgnoresStaleSteps_AndNullCommits_AndTakesTheHighestSeq()
    {
        var fx = await TryCreateAsync(3);
        if (fx is null) return;
        var s = await fx.StepsAsync();
        await fx.AttemptAsync(s[0], "c1" + new string('0', 38), fx.BaseSha);
        await fx.AttemptAsync(s[1], null, "c1" + new string('0', 38)); // changed nothing
        var third = "c3" + new string('0', 38);
        await fx.AttemptAsync(s[2], third, "c1" + new string('0', 38));

        var all = await fx.Steps.GetMergeExpectationAsync(fx.Id, Ct);
        Assert.True(all.HasLiveSteps);
        Assert.Null(all.Problem);
        Assert.Null(all.UnacceptedLabel);
        Assert.Equal(third, all.ExpectedSha);

        await using (var cmd = _ds!.CreateCommand("UPDATE task_step SET stale = TRUE WHERE step_id = $1"))
        {
            cmd.Parameters.AddWithValue(s[2].Id);
            await cmd.ExecuteNonQueryAsync();
        }
        var withoutThird = await fx.Steps.GetMergeExpectationAsync(fx.Id, Ct);
        Assert.Equal("c1" + new string('0', 38), withoutThird.ExpectedSha); // stale ignored; step 2 has no commit
        Assert.Contains(third, withoutThird.OwnedShas); // but its commit still counts as the worker's
    }

    [Fact]
    public async Task RecordAttemptCommit_SavesOnARunningAttempt_AndThrowsOnARequeuedOne()
    {
        var fx = await TryCreateAsync(1);
        if (fx is null) return;
        var step = (await fx.StepsAsync())[0];
        var attempt = await fx.Steps.StartAttemptAsync(step.Id, fx.BaseSha, Ct);

        await fx.Steps.RecordAttemptCommitAsync(attempt, "abc123", "refs/aiboard/attempts/x/1/1", Ct);
        Assert.Equal("abc123", (await fx.StepsAsync())[0].Attempts.Single().CommitSha);

        await fx.Steps.RequeueAsync(attempt, "stopped", Ct);
        Assert.Equal("abc123", (await fx.StepsAsync())[0].Attempts.Single().CommitSha); // a requeued attempt keeps its commit
        await Assert.ThrowsAsync<InvalidOperationException>(() => fx.Steps.RecordAttemptCommitAsync(attempt, "def456", "refs/x", Ct));
    }

    private static WorkflowConfig MergeConfig(string maxRetries = "3") => new(
        States: new Dictionary<string, WorkflowState>
        {
            [AcceptedCol] = new("Accepted", null, "system_merge", null,
                new Dictionary<string, TransitionTarget>
                {
                    ["COMPLETE"] = TransitionTarget.ForColumn(DoneCol),
                    ["ERROR"] = TransitionTarget.ForColumn(ErrorCol),
                },
                ProviderParams: new Dictionary<string, string> { ["maxRetries"] = maxRetries },
                PipelineOrder: 4),
            [DoneCol] = new("Done", null, "terminal", null, new Dictionary<string, TransitionTarget>()),
            [ErrorCol] = new("Error", null, "holding", null, new Dictionary<string, TransitionTarget>()),
        },
        Roles: new Dictionary<string, WorkflowRole>());

    private static void TryDelete(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal); // git object files are read-only
            Directory.Delete(dir, recursive: true);
        }
        catch { /* temp dir; best effort */ }
    }
}
