using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests;

public class ProcessRunnerTests
{
    // ──────────────────────────────────────────────────────────────────────────
    // FormatArgsForLogging
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void FormatArgsForLogging_EmptyArray_ReturnsEmptyString()
    {
        var result = ProcessRunner.FormatArgsForLogging([]);
        Assert.Equal("", result);
    }

    [Fact]
    public void FormatArgsForLogging_SingleArg_ReturnsArgAsIs()
    {
        var result = ProcessRunner.FormatArgsForLogging(["--print"]);
        Assert.Equal("--print", result);
    }

    [Fact]
    public void FormatArgsForLogging_MultipleArgs_JoinedWithSpaces()
    {
        var result = ProcessRunner.FormatArgsForLogging(["--model", "claude-sonnet-4-6", "--print"]);
        Assert.Equal("--model claude-sonnet-4-6 --print", result);
    }

    [Fact]
    public void FormatArgsForLogging_ArgWithSpaces_IsQuoted()
    {
        var result = ProcessRunner.FormatArgsForLogging(["exec", "do the task"]);
        Assert.Equal("exec \"do the task\"", result);
    }

    [Fact]
    public void FormatArgsForLogging_VeryLongArg_IsTruncated()
    {
        var longArg = new string('x', 3000);
        var result = ProcessRunner.FormatArgsForLogging([longArg]);

        Assert.True(result.Length < longArg.Length, "Long arg should be truncated");
        Assert.Contains("...[truncated]", result);
    }

    [Fact]
    public void FormatArgsForLogging_ArgExactly2000Chars_IsNotTruncated()
    {
        var arg = new string('a', 2000);
        var result = ProcessRunner.FormatArgsForLogging([arg]);

        Assert.DoesNotContain("...[truncated]", result);
        Assert.Equal(2000, result.Length);
    }

    [Fact]
    public void FormatArgsForLogging_ArgWith2001Chars_IsTruncated()
    {
        var arg = new string('a', 2001);
        var result = ProcessRunner.FormatArgsForLogging([arg]);

        Assert.Contains("...[truncated]", result);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Stdin handling (every Docker executor pipes its prompt through stdin)
    // ──────────────────────────────────────────────────────────────────────────

    [Fact(Timeout = 30_000)]
    public async Task RunProcessAsync_LargeStdin_CompletesWithoutDeadlock()
    {
        // The child fills the OS pipe buffer with stdout before it reads stdin.
        // If output reading starts only after the stdin write, this deadlocks.
        var largeStdin = new string('A', 100_000);
        var script = "Write-Output ([string]::new('X', 65536)); $input | Out-Null; Write-Output 'DONE'";

        var (exitCode, stdout, _) = await ProcessRunner.RunProcessAsync(
            "pwsh", ["-NoProfile", "-Command", script], Path.GetTempPath(),
            timeoutSeconds: 25, CancellationToken.None, stdinData: largeStdin);

        Assert.Equal(0, exitCode);
        Assert.Contains("DONE", stdout);
    }

    [Fact(Timeout = 30_000)]
    public async Task RunProcessAsync_ProcessExitsBeforeStdinWrite_DoesNotHangAndReportsExit()
    {
        // The child exits at once without reading stdin; the 200 KB write hits a closed pipe.
        // The runner must return or throw a descriptive error, never hang.
        var largeStdin = new string('A', 200_000);
        var script = "Write-Error 'deliberate-error'; exit 1";

        try
        {
            var (exitCode, _, stderr) = await ProcessRunner.RunProcessAsync(
                "pwsh", ["-NoProfile", "-Command", script], Path.GetTempPath(),
                timeoutSeconds: 25, CancellationToken.None, stdinData: largeStdin);

            Assert.Equal(1, exitCode);
            Assert.Contains("deliberate-error", stderr);
        }
        catch (InvalidOperationException ex)
        {
            Assert.Contains("exit code 1", ex.Message);
            Assert.IsAssignableFrom<IOException>(ex.InnerException);
        }
    }
}
