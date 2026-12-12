using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Processing.Steps;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// P3-5 slice 3: step checks can run read-only git. Real Docker + the real sandbox image
/// (returns early when either is missing, unless AIBOARD_TEST_REQUIRE_DOCKER=1).
/// </summary>
public class StepCheckGitTests : IDisposable
{
    private const string Image = "aiboard-agent-sandbox:latest";
    private readonly string _repo = Path.Combine(Path.GetTempPath(), "aiboard-chkgit-" + Guid.NewGuid().ToString("N")[..10]);

    public StepCheckGitTests()
    {
        Directory.CreateDirectory(_repo);
        TestGitHelper.RunGitSync(_repo, "init");
        // A host that converts line endings on checkout must not make the check see a dirty tree (C12).
        TestGitHelper.RunGitSync(_repo, "config", "core.autocrlf", "true");
        File.WriteAllBytes(Path.Combine(_repo, "a.txt"), "one\ntwo\n"u8.ToArray());
        TestGitHelper.RunGitSync(_repo, "add", "-A");
        TestGitHelper.RunGitSync(_repo, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-m", "check-subject");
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

    private static bool DockerReady()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("docker", ["image", "inspect", Image])
            { RedirectStandardOutput = true, RedirectStandardError = true })!;
            p.WaitForExit(30_000);
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    private bool Skip()
    {
        if (DockerReady()) return false;
        if (Environment.GetEnvironmentVariable("AIBOARD_TEST_REQUIRE_DOCKER") == "1")
            throw new InvalidOperationException($"AIBOARD_TEST_REQUIRE_DOCKER=1 but Docker or {Image} is not available.");
        return true;
    }

    private StepCheckRunner Runner() =>
        new(new StepLoopOptions { CheckImage = Image }, new ProjectKey("chkgit"), NullLogger<StepCheckRunner>.Instance);

    [Fact]
    public async Task Check_CanReadGit_AndTheTreeIsClean()
    {
        if (Skip()) return;
        var sha = TestGitHelper.RunGitSyncWithOutput(_repo, "rev-parse", "HEAD");

        var result = await Runner().RunAsync(_repo, sha,
            "git rev-parse HEAD && git status --porcelain && git log -1 --format=%s" +
            // The repo has core.autocrlf=true: without the LF override the checkout would hold CRs.
            " && ! grep -q \"$(printf '\\r')\" a.txt", "t1", CancellationToken.None);

        Assert.True(result.Status == "pass", $"{result.Status}: {result.Output}");
        // sha, then (empty porcelain), then the subject: exactly two lines.
        var lines = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal([sha, "check-subject"], lines);
    }

    [Fact]
    public async Task Check_CannotWriteGit()
    {
        if (Skip()) return;
        var sha = TestGitHelper.RunGitSyncWithOutput(_repo, "rev-parse", "HEAD");

        var result = await Runner().RunAsync(_repo, sha,
            "git -c user.name=x -c user.email=x@x commit --allow-empty -m nope", "t2", CancellationToken.None);

        Assert.Equal("fail", result.Status);
        Assert.Contains("read-only file system", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(sha, TestGitHelper.RunGitSyncWithOutput(_repo, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task BuildAsync_RefusesAWorktreeWhoseGitfileIsUnreadable()
    {
        // BuildAsync refuses a worktree whose .git file isn't a gitfile; RunAsync turns that into a "error" result.
        var dir = Path.Combine(Path.GetTempPath(), "aiboard-nogit-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => DockerCheckMounts.BuildAsync(dir, NullLogger.Instance, CancellationToken.None));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
