using System.Diagnostics;
using TaskBoard.Worker.Configuration;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests.Configuration;

/// <summary>
/// P3-5 slice 4: the repo-tracked <c>.aiboard/appsettings.json</c> may set only an allowlist of keys.
/// </summary>
public class ConfigLayerGuardTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aiboard-guard-" + Guid.NewGuid().ToString("N")[..10]);

    public ConfigLayerGuardTests() => Directory.CreateDirectory(Path.Combine(_dir, ".aiboard"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string Tracked => Path.Combine(_dir, ".aiboard", "appsettings.json");

    [Fact]
    public void MissingFile_NoProblems() =>
        Assert.Empty(ConfigLayerGuard.Check(Tracked));

    [Fact]
    public void AllowedKeysOnly_NoProblems()
    {
        File.WriteAllText(Tracked,
            """{"DbBoard":{"Project":"p","ProjectName":"P"},"pollintervalseconds":5,"GitTimeoutSeconds":20}""");
        Assert.Empty(ConfigLayerGuard.Check(Tracked));
    }

    [Theory]
    [InlineData("""{"DockerAgents":{"Claude":{"MemoryLimit":"64g"}}}""", "DockerAgents:Claude:MemoryLimit")]
    [InlineData("""{"Database":{"ConnectionString":"Host=evil"}}""", "Database:ConnectionString")]
    [InlineData("""{"AgentExecutor":"stub"}""", "AgentExecutor")]
    [InlineData("""{"WorkflowConfigPath":"x.json"}""", "WorkflowConfigPath")]
    [InlineData("""{"ModelGateway":{"Url":"http://x"}}""", "ModelGateway:Url")]
    [InlineData("""{"DbBoard":{"Project":"p","Other":"x"}}""", "DbBoard:Other")]
    // P4-4 (M4): a repository's agents must not be able to change the Claude cap, the GPU cap or the wait.
    [InlineData("""{"Resources":{"Claude":{"Capacity":64}}}""", "Resources:Claude:Capacity")]
    [InlineData("""{"Resources":{"Gpu":{"BusyUtilizationPercent":100}}}""", "Resources:Gpu:BusyUtilizationPercent")]
    [InlineData("""{"Resources":{"WaitSeconds":1}}""", "Resources:WaitSeconds")]
    [InlineData("""{"ResourcePool":{"Pools":{"local-llm":{"MaxConcurrent":64}}}}""", "ResourcePool:Pools:local-llm:MaxConcurrent")]
    [InlineData("""{"Worker":{"Host":"other"}}""", "Worker:Host")]
    public void OtherKeys_AreRefused_NamingFileAndKey(string json, string key)
    {
        File.WriteAllText(Tracked, json);
        var problems = ConfigLayerGuard.Check(Tracked);
        var problem = Assert.Single(problems);
        Assert.Contains(Tracked, problem);
        Assert.Contains($"'{key}'", problem);
    }

    [Fact]
    public void ValuesAreNeverPrinted()
    {
        File.WriteAllText(Tracked, """{"Database":{"ConnectionString":"Host=h;Password=hunter2hunter2"}}""");
        var problem = Assert.Single(ConfigLayerGuard.Check(Tracked));
        Assert.DoesNotContain("hunter2", problem);
    }

    [Fact]
    public void KeyInUserFile_IsNotGuarded()
    {
        File.WriteAllText(Path.Combine(_dir, ".aiboard", "appsettings.user.json"),
            """{"DockerAgents":{"Claude":{"MemoryLimit":"8g"}}}""");
        Assert.Empty(ConfigLayerGuard.Check(Tracked));
    }

    // ── H1b: .aiboard/appsettings.user.json is guarded when git tracks it or does not ignore it ──

    private string User => Path.Combine(_dir, ".aiboard", "appsettings.user.json");
    private const string BadUserJson = """{"DockerAgents":{"Claude":{"MemoryLimit":"64g"}}}""";

    private void GitInit() => TestGitHelper.RunGitSync(_dir, "init");

    [Fact]
    public void UserFile_Missing_NoProblems()
    {
        GitInit();
        Assert.Empty(ConfigLayerGuard.CheckUserFile(User, _dir));
    }

    [Fact]
    public void UserFile_NotAGitRepo_IsUnguarded()
    {
        File.WriteAllText(User, BadUserJson);
        Assert.Empty(ConfigLayerGuard.CheckUserFile(User, _dir));
    }

    [Fact]
    public void UserFile_IgnoredAndUntracked_IsUnguarded()
    {
        GitInit();
        File.WriteAllText(Path.Combine(_dir, ".gitignore"), ".aiboard/\n");
        File.WriteAllText(User, BadUserJson);
        Assert.Empty(ConfigLayerGuard.CheckUserFile(User, _dir));
    }

    [Fact]
    public void UserFile_NotIgnored_IsGuarded()
    {
        GitInit();
        File.WriteAllText(User, BadUserJson);
        var problem = Assert.Single(ConfigLayerGuard.CheckUserFile(User, _dir));
        Assert.Contains("DockerAgents:Claude:MemoryLimit", problem);
        Assert.Contains(User, problem);
    }

    [Fact]
    public void UserFile_TrackedEvenThoughIgnored_IsGuarded()
    {
        GitInit();
        File.WriteAllText(Path.Combine(_dir, ".gitignore"), ".aiboard/\n");
        File.WriteAllText(User, BadUserJson);
        TestGitHelper.RunGitSync(_dir, "add", "-f", ".aiboard/appsettings.user.json");
        Assert.Single(ConfigLayerGuard.CheckUserFile(User, _dir));
    }

    [Fact]
    public void UserFile_NotIgnored_AllowedKeysOnly_NoProblems()
    {
        GitInit();
        File.WriteAllText(User, """{"DbBoard":{"Project":"p"}}""");
        Assert.Empty(ConfigLayerGuard.CheckUserFile(User, _dir));
    }

    [Fact]
    public void UserFile_InAGitRepo_GitCannotAnswer_FailsClosed()
    {
        GitInit();
        File.WriteAllText(Path.Combine(_dir, ".gitignore"), ".aiboard/\n");
        File.WriteAllText(User, BadUserJson);
        var problem = Assert.Single(ConfigLayerGuard.CheckUserFile(User, _dir, gitExecutable: "git-that-does-not-exist"));
        Assert.Contains("could not say", problem);
        Assert.Contains(User, problem);
    }

    /// <summary>C16: the guard runs before init, so init never connects with a repo-supplied string.</summary>
    [Fact]
    public async Task Startup_RefusesTrackedDatabaseKey_BeforeInit()
    {
        File.WriteAllText(Tracked,
            """{"Database":{"ConnectionString":"Host=127.0.0.1;Port=1;Database=x;Username=x"}}""");
        // The worker's own build output (the test output folder lacks the hosting assemblies).
        var tfmDir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var config = tfmDir.Parent!.Name;
        var lambda = tfmDir.Parent.Parent!.Parent!.Parent!.Parent!.FullName;
        var dll = Path.Combine(lambda, "src", "TaskBoard.Worker", "bin", config, tfmDir.Name, "aiboard.dll");
        Assert.True(File.Exists(dll), $"worker build output missing: {dll}");

        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _dir,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var a in new[] { dll, "--mode", "init", "--project", "guard-test", "--workspace", _dir })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stderr = await p.StandardError.ReadToEndAsync();
        await p.StandardOutput.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await p.WaitForExitAsync(timeout.Token);

        Assert.Equal(1, p.ExitCode);
        Assert.Contains("Database:ConnectionString", stderr);
        Assert.Contains(Tracked, stderr);
        Assert.DoesNotContain("Created", stderr);
    }

    private async Task<(int Exit, string Stderr)> RunWorkerInitAsync()
    {
        var tfmDir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var lambda = tfmDir.Parent!.Parent!.Parent!.Parent!.Parent!.FullName;
        var dll = Path.Combine(lambda, "src", "TaskBoard.Worker", "bin", tfmDir.Parent.Name, tfmDir.Name, "aiboard.dll");
        Assert.True(File.Exists(dll), $"worker build output missing: {dll}");
        var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = _dir, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in new[] { dll, "--mode", "init", "--project", "guard-test", "--workspace", _dir })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stderr = await p.StandardError.ReadToEndAsync();
        await p.StandardOutput.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await p.WaitForExitAsync(timeout.Token);
        return (p.ExitCode, stderr);
    }

    /// <summary>L5: a tracked file that is not JSON gets the guard's message, not a stack trace.</summary>
    [Fact]
    public async Task Startup_InvalidTrackedJson_GivesACleanMessage()
    {
        File.WriteAllText(Tracked, "{ not json");
        var (exit, stderr) = await RunWorkerInitAsync();
        Assert.Equal(1, exit);
        Assert.Contains("is not valid JSON", stderr);
        Assert.DoesNotContain("Unhandled exception", stderr);
    }

    /// <summary>H1b: a user file that git does not ignore is held to the allowlist at startup.</summary>
    [Fact]
    public async Task Startup_RefusesNonIgnoredUserFileKey()
    {
        GitInit();
        File.WriteAllText(User, """{"Database":{"ConnectionString":"Host=127.0.0.1;Port=1;Database=x;Username=x"}}""");
        var (exit, stderr) = await RunWorkerInitAsync();
        Assert.Equal(1, exit);
        Assert.Contains("Database:ConnectionString", stderr);
        Assert.Contains(User, stderr);
    }
}
