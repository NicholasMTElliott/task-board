using Microsoft.Extensions.Logging.Abstractions;
using TaskBoard.Worker.Processing;
using static TaskBoard.Worker.Tests.Helpers.TestGitHelper;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// Candidate fan-out creates several worktrees in one repository at once. Concurrent <c>git worktree add</c>
/// calls race on <c>.git/worktrees/*</c> ("failed to read .git/worktrees/N/commondir"), about once in a hundred
/// five-way rounds on Linux. <see cref="GitWorkspaceManager"/> serializes <c>git worktree</c> calls per repository.
/// Set <c>AIBOARD_TEST_WORKTREE_ROUNDS</c> to raise the round count when hunting the race.
/// </summary>
public class GitWorkspaceManagerWorktreeRaceTests : IDisposable
{
    private readonly string _repoRoot;
    private readonly GitWorkspaceManager _git = new(NullLogger<GitWorkspaceManager>.Instance);

    public GitWorkspaceManagerWorktreeRaceTests()
    {
        _repoRoot = Path.Combine(Path.GetTempPath(), "wt-race-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_repoRoot);
        InitGitRepo(_repoRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_repoRoot, recursive: true); } catch { }
        try { Directory.Delete(_repoRoot + "-worktrees", recursive: true); } catch { }
    }

    [Fact]
    public async Task GateKey_MainCheckoutAndLinkedWorktree_ResolveToTheSameGate()
    {
        var linked = await _git.CreateWorktreeAsync(_repoRoot, "aiboard/gate-key", CancellationToken.None);

        var mainKey = await GitWorkspaceManager.ResolveGateKeyAsync(_repoRoot, CancellationToken.None);
        var linkedKey = await GitWorkspaceManager.ResolveGateKeyAsync(linked, CancellationToken.None);

        Assert.NotEqual(Path.GetFullPath(_repoRoot), Path.GetFullPath(linked));
        Assert.Equal(mainKey, linkedKey);
        Assert.EndsWith(".git", mainKey);
    }

    [Theory]
    [InlineData("fatal: failed to read .git/worktrees/r10-3/commondir: Success", true)]
    [InlineData("git worktree add x failed (exit 128): Preparing worktree\nfatal: failed to read .git/worktrees/c0/commondir: No such file or directory", true)]
    [InlineData("fatal: 'x' is already checked out", false)]
    [InlineData("fatal: failed to read .git/config", false)]
    [InlineData(null, false)]
    public void IsWorktreeRaceError_ClassifiesOnlyTheCommondirRace(string? message, bool expected)
        => Assert.Equal(expected, GitWorkspaceManager.IsWorktreeRaceError(message));

    [Fact]
    public async Task PrepareRetry_AfterAFailedAddB_ReusesTheBranchItLeftBehind()
    {
        var path = Path.Combine(_repoRoot + "-worktrees", "retry-1");
        Directory.CreateDirectory(path); // half-made directory from the failed attempt
        await GitWorkspaceManager.RunGitAsync(_repoRoot, ["branch", "left-behind"], CancellationToken.None);

        var args = await GitWorkspaceManager.PrepareRetryAsync(
            _repoRoot, ["worktree", "add", path, "-b", "left-behind", "HEAD"], CancellationToken.None);

        Assert.Equal(["worktree", "add", path, "left-behind"], args);
        Assert.False(Directory.Exists(path));
        await GitWorkspaceManager.RunWorktreeGitAsync(_repoRoot, args, CancellationToken.None);
        Assert.True(Directory.Exists(path));
    }

    [Fact]
    public async Task PrepareRetry_BranchNotCreated_KeepsTheOriginalArguments()
    {
        string[] original = ["worktree", "add", Path.Combine(_repoRoot + "-worktrees", "retry-2"), "-b", "never-made", "HEAD"];
        var args = await GitWorkspaceManager.PrepareRetryAsync(_repoRoot, original, CancellationToken.None);
        Assert.Equal(original, args);
    }

    [Fact]
    public async Task ParallelCandidateWorktreeCreation_NeverFails()
    {
        var rounds = int.TryParse(Environment.GetEnvironmentVariable("AIBOARD_TEST_WORKTREE_ROUNDS"), out var n) ? n : 10;
        var start = (await GitWorkspaceManager.RunGitAsync(_repoRoot, ["rev-parse", "--abbrev-ref", "HEAD"], CancellationToken.None)).Stdout.Trim();

        for (var round = 0; round < rounds; round++)
        {
            var created = await Task.WhenAll(Enumerable.Range(0, 5).Select(i =>
                _git.CreateWorktreeFromStartPointAsync(_repoRoot, $"aiboard-cand/r{round}-{i}", start, CancellationToken.None)));
            Assert.All(created, p => Assert.True(Directory.Exists(p)));
        }
    }
}
