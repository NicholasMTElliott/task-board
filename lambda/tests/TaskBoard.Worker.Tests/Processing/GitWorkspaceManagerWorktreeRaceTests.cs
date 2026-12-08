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
