using Microsoft.Extensions.Logging.Abstractions;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Processing.Steps;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests.Processing;

public class StepCheckRunnerTests
{
    /// <summary>M2: the check container's flags, mounts and git env, without Docker.</summary>
    [Fact]
    public async Task BuildArgs_PinsIsolationFlagsMountsAndGitEnvironment()
    {
        var repo = Path.Combine(Path.GetTempPath(), "aiboard-chkargs-" + Guid.NewGuid().ToString("N")[..10]);
        var checkout = repo + "-wt";
        Directory.CreateDirectory(repo);
        try
        {
            TestGitHelper.InitGitRepo(repo);
            var sha = TestGitHelper.RunGitSyncWithOutput(repo, "rev-parse", "HEAD");
            TestGitHelper.RunGitSync(repo, StepCheckRunner.WorktreeAddArgs(checkout, sha));

            var set = await DockerCheckMounts.BuildAsync(checkout, NullLogger.Instance, CancellationToken.None);
            try
            {
                var options = new StepLoopOptions { CheckImage = "img:1", CheckMemory = "3g", CheckCpus = "1.5" };
                var args = StepCheckRunner.BuildArgs(options, "aiboard-chk-x", set, "echo hi");

                string ValueAfter(string flag) => args[Array.IndexOf(args, flag) + 1];
                Assert.Equal("none", ValueAfter("--network"));
                Assert.Equal("ALL", ValueAfter("--cap-drop"));
                Assert.Equal("no-new-privileges", ValueAfter("--security-opt"));
                Assert.Equal("512", ValueAfter("--pids-limit"));
                Assert.Equal("3g", ValueAfter("--memory"));
                Assert.Equal("1.5", ValueAfter("--cpus"));
                Assert.Equal("/workspace", ValueAfter("-w"));
                Assert.Equal("sh", ValueAfter("--entrypoint"));
                Assert.Equal(["img:1", "-lc", "echo hi"], args[^3..]);

                var volumes = Enumerable.Range(0, args.Length - 1).Where(i => args[i] == "-v").Select(i => args[i + 1]).ToList();
                Assert.Equal(3, volumes.Count);
                Assert.Contains(volumes, v => v.EndsWith(":/workspace") && v.StartsWith(checkout.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));
                Assert.Contains(volumes, v => v.EndsWith(":/repo/.git:ro"));
                Assert.Contains(volumes, v => v.EndsWith(":/workspace/.git:ro"));

                var env = Enumerable.Range(0, args.Length - 1).Where(i => args[i] == "-e").Select(i => args[i + 1]).ToList();
                Assert.Equal(
                    ["GIT_CONFIG_COUNT=1", "GIT_CONFIG_KEY_0=safe.directory", "GIT_CONFIG_VALUE_0=/workspace", "GIT_OPTIONAL_LOCKS=0"],
                    env.OrderBy(e => e, StringComparer.Ordinal).ToList());
            }
            finally
            {
                foreach (var f in set.TempFiles) File.Delete(f);
            }
        }
        finally
        {
            try { TestGitHelper.RunGitSync(repo, "worktree", "remove", "--force", checkout); } catch { /* best effort */ }
            try { Directory.Delete(repo, recursive: true); } catch { /* best effort */ }
            try { Directory.Delete(checkout, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void BuildArgs_LabelsTheCheckContainerWithTheWorker_OnlyWhenTheProcessHasOne()
    {
        var set = new CheckMountSet([], new Dictionary<string, string>(), []);
        Assert.DoesNotContain("--label", StepCheckRunner.BuildArgs(new StepLoopOptions(), "c", set, "true"));
        var id = Guid.NewGuid();
        TaskBoard.Worker.Clients.AgentRunProfile.WorkerId = id;
        try
        {
            var args = StepCheckRunner.BuildArgs(new StepLoopOptions(), "c", set, "true");
            Assert.Equal($"aiboard.worker={id}", args[Array.IndexOf(args, "--label") + 1]);
            Assert.True(Array.IndexOf(args, "--label") < Array.IndexOf(args, "--network")); // before the image and command
        }
        finally { TaskBoard.Worker.Clients.AgentRunProfile.WorkerId = null; }
    }

    [Fact]
    public void BuildArgs_OmitsBlankLimits()
    {
        var args = StepCheckRunner.BuildArgs(
            new StepLoopOptions { CheckMemory = null, CheckCpus = " " },
            "c", new CheckMountSet([], new Dictionary<string, string>(), []), "true");
        Assert.DoesNotContain("--memory", args);
        Assert.DoesNotContain("--cpus", args);
    }

    [Fact]
    public void WorktreeAddArgs_ForceLfAndAbsoluteGitdirPaths()
    {
        var args = StepCheckRunner.WorktreeAddArgs("/c", "abc");
        Assert.Equal(["-c", "core.autocrlf=false", "-c", "core.eol=lf", "-c", "worktree.useRelativePaths=false",
            "worktree", "add", "--detach", "/c", "abc"], args);
    }

    [Fact]
    public void TailBuffer_KeepsOnlyTheEnd()
    {
        var buffer = new StepCheckRunner.TailBuffer(100);
        for (var i = 0; i < 10_000; i++) buffer.AppendLine($"line {i}");
        var text = buffer.ToString();
        Assert.True(text.Length <= 101, $"kept {text.Length} chars");
        Assert.StartsWith("…", text);
        Assert.EndsWith("line 9999\n", text);
    }

    [Fact]
    public async Task RunBounded_NoisyProcess_KeepsATailOnly()
    {
        // ~5 MB of output; only the last OutputTailChars survive.
        var (exe, args) = OperatingSystem.IsWindows()
            ? ("powershell", new[] { "-NoProfile", "-Command", "1..100000 | ForEach-Object { 'x' * 50 }; 'the end'" })
            : ("sh", new[] { "-c", "i=0; while [ $i -lt 100000 ]; do echo xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx; i=$((i+1)); done; echo the end" });
        var (exit, stdout, _) = await StepCheckRunner.RunBoundedAsync(exe, args, Path.GetTempPath(), 120, CancellationToken.None);
        Assert.Equal(0, exit);
        Assert.True(stdout.Length <= StepCheckRunner.OutputTailChars + 1, $"kept {stdout.Length} chars");
        Assert.Contains("the end", stdout);
    }

    [Fact]
    public async Task RunBounded_Timeout_Throws()
    {
        var (exe, args) = OperatingSystem.IsWindows()
            ? ("powershell", new[] { "-NoProfile", "-Command", "Start-Sleep -Seconds 30" })
            : ("sh", new[] { "-c", "sleep 30" });
        await Assert.ThrowsAsync<TimeoutException>(() => StepCheckRunner.RunBoundedAsync(exe, args, Path.GetTempPath(), 1, CancellationToken.None));
    }
}
