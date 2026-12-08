using TaskBoard.Worker.Processing.Steps;

namespace TaskBoard.Worker.Tests.Processing;

public class StepCheckRunnerTests
{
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
