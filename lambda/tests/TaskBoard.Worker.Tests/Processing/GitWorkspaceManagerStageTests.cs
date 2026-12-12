using Microsoft.Extensions.Logging.Abstractions;
using TaskBoard.Worker.Processing;
using static TaskBoard.Worker.Tests.Helpers.TestGitHelper;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// P3-5 PR A (H1a): a worker commit never stages anything under <c>.aiboard/</c>, and a tracked file there that
/// an agent changed is restored first. The repo here does NOT ignore <c>.aiboard/</c> (a target repo may not).
/// </summary>
public class GitWorkspaceManagerStageTests : IDisposable
{
    private readonly string _repo = Path.Combine(Path.GetTempPath(), "aiboard-stage-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly GitWorkspaceManager _git = new(NullLogger<GitWorkspaceManager>.Instance);

    public GitWorkspaceManagerStageTests()
    {
        Directory.CreateDirectory(Path.Combine(_repo, ".aiboard"));
        RunGitSync(_repo, "init");
        RunGitSync(_repo, "config", "user.email", "t@t");
        RunGitSync(_repo, "config", "user.name", "t");
        File.WriteAllText(Path.Combine(_repo, "src.txt"), "one\n");
        File.WriteAllText(Path.Combine(_repo, ".aiboard", "workflow.json"), "{\"a\":1}\n");
        File.WriteAllText(Path.Combine(_repo, ".aiboard", "appsettings.json"), "{\"PollIntervalSeconds\":5}\n");
        RunGitSync(_repo, "add", "-A");
        RunGitSync(_repo, "commit", "-m", "initial");
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_repo, recursive: true);
        }
        catch { /* best effort */ }
    }

    private string Files(string rev) => RunGitSyncWithOutput(_repo, "ls-tree", "-r", "--name-only", rev);

    [Fact]
    public async Task Commit_NeverStagesAnUntrackedFileUnderAiboard()
    {
        File.WriteAllText(Path.Combine(_repo, ".aiboard", "appsettings.user.json"), "{\"Database\":{\"ConnectionString\":\"x\"}}");
        File.WriteAllText(Path.Combine(_repo, "src.txt"), "two\n");
        File.WriteAllText(Path.Combine(_repo, "new.txt"), "n\n");

        await _git.CommitAsync(_repo, "work", CancellationToken.None);

        var files = Files("HEAD").Split('\n');
        Assert.Contains("new.txt", files);
        Assert.DoesNotContain(".aiboard/appsettings.user.json", files);
        Assert.Equal("two", RunGitSyncWithOutput(_repo, "show", "HEAD:src.txt"));
    }

    [Fact]
    public async Task Commit_RestoresATrackedAiboardFileTheAgentChanged()
    {
        File.WriteAllText(Path.Combine(_repo, ".aiboard", "appsettings.json"), "{\"DockerAgents\":{\"X\":1}}\n");
        File.Delete(Path.Combine(_repo, ".aiboard", "workflow.json"));
        File.WriteAllText(Path.Combine(_repo, "src.txt"), "two\n");

        await _git.CommitAsync(_repo, "work", CancellationToken.None);

        Assert.Equal("{\"PollIntervalSeconds\":5}", RunGitSyncWithOutput(_repo, "show", "HEAD:.aiboard/appsettings.json"));
        Assert.Equal("{\"a\":1}", RunGitSyncWithOutput(_repo, "show", "HEAD:.aiboard/workflow.json"));
        // Restored on disk too, and the work itself was committed.
        Assert.Equal("{\"a\":1}", File.ReadAllText(Path.Combine(_repo, ".aiboard", "workflow.json")).Trim());
        Assert.Equal("two", RunGitSyncWithOutput(_repo, "show", "HEAD:src.txt"));
        Assert.Equal("", RunGitSyncWithOutput(_repo, "status", "--porcelain"));
    }

    [Fact]
    public async Task Commit_OnlyAiboardChanges_MakesNoCommit()
    {
        var before = RunGitSyncWithOutput(_repo, "rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(_repo, ".aiboard", "workflow.json"), "{\"evil\":true}\n");
        File.WriteAllText(Path.Combine(_repo, ".aiboard", "appsettings.user.json"), "{}");

        await _git.CommitAsync(_repo, "work", CancellationToken.None);

        Assert.Equal(before, RunGitSyncWithOutput(_repo, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task StageWork_ReportsTheRestoredPaths()
    {
        File.WriteAllText(Path.Combine(_repo, ".aiboard", "workflow.json"), "{\"evil\":true}\n");
        var restored = await GitWorkspaceManager.StageWorkAsync(
            _repo, NullLogger.Instance, CancellationToken.None);
        Assert.Equal([".aiboard/workflow.json"], restored);
    }

    /// <summary>A merge conflict inside .aiboard/ can still be resolved and committed.</summary>
    [Fact]
    public async Task StageWork_ConflictedAiboardFile_StillCommitsTheResolution()
    {
        RunGitSync(_repo, "checkout", "-b", "side");
        File.WriteAllText(Path.Combine(_repo, ".aiboard", "workflow.json"), "{\"side\":1}\n");
        RunGitSync(_repo, "commit", "-am", "side");
        RunGitSync(_repo, "checkout", "-");
        File.WriteAllText(Path.Combine(_repo, ".aiboard", "workflow.json"), "{\"main\":1}\n");
        RunGitSync(_repo, "commit", "-am", "main");
        try { RunGitSync(_repo, "merge", "--no-commit", "side"); } catch (InvalidOperationException) { /* conflict expected */ }
        File.WriteAllText(Path.Combine(_repo, ".aiboard", "workflow.json"), "{\"resolved\":1}\n");

        await GitWorkspaceManager.StageWorkAsync(_repo, NullLogger.Instance, CancellationToken.None);
        await _git.CommitPreparedMergeAsync(_repo, "merge", CancellationToken.None);

        Assert.Equal("{\"resolved\":1}", RunGitSyncWithOutput(_repo, "show", "HEAD:.aiboard/workflow.json"));
    }
}
