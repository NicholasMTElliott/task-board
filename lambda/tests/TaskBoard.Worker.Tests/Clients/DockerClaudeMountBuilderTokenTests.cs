using Microsoft.Extensions.Logging.Abstractions;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>
/// Token mode of <see cref="DockerClaudeMountBuilder"/>: the setup token reaches the container through
/// an env file, and no host credentials are mounted.
/// </summary>
public class DockerClaudeMountBuilderTokenTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tokmount-" + Guid.NewGuid().ToString("N"));
    private readonly string _token = "sk-test-" + Guid.NewGuid().ToString("N");
    private readonly string _worktree;
    private readonly string _hostClaudeDir;
    private readonly DockerClaudeMountBuilder _builder = new(NullLogger<DockerClaudeMountBuilder>.Instance);

    public DockerClaudeMountBuilderTokenTests()
    {
        _worktree = Path.Combine(_dir, "worktree");
        _hostClaudeDir = Path.Combine(_dir, "host-claude");
        Directory.CreateDirectory(_worktree);
        Directory.CreateDirectory(_hostClaudeDir);
        // A fake host login that must NOT reach the container in token mode.
        File.WriteAllText(Path.Combine(_hostClaudeDir, "credentials.json"), "{\"host\":\"fake-host-login\"}");
        File.WriteAllText(Path.Combine(_dir, ".claude.json"), "{\"host\":\"fake-host-config\"}");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string TokenFile()
    {
        var path = Path.Combine(_dir, "claude.env");
        File.WriteAllText(path, $"CLAUDE_CODE_OAUTH_TOKEN={_token}\n");
        return path;
    }

    // A private staging root: no test touches the real %LOCALAPPDATA%\aiboard\run-secrets.
    private string SecretsRoot => Path.Combine(_dir, "run-secrets");

    private DockerClaudeAgentOptions Options(string? tokenFile) =>
        new() { CredentialPath = _hostClaudeDir, TokenFile = tokenFile, RunSecretsRoot = SecretsRoot };

    [Fact]
    public async Task TokenMode_BuildFailsAfterSecretStagingStarted_LeavesNoDirectoryBehind()
    {
        // The worktree has no .git file, so the workspace mounts succeed. The cancelled token then makes the
        // env file write fail AFTER the secrets directory exists.
        var tokenFile = TokenFile();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _builder.BuildAsync(_worktree, Options(tokenFile), cts.Token));

        Assert.True(!Directory.Exists(SecretsRoot) || Directory.GetDirectories(SecretsRoot).Length == 0,
            "the half-staged secrets directory was removed");
    }

    [Fact]
    public async Task SyntheticConfig_WriteCancelled_DirectoryIsAlreadyRegisteredForCleanup()
    {
        var tempDirs = new List<string>();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SyntheticClaudeConfig.StageAsync(
            "aiboard-test-cfg", new { hasCompletedOnboarding = true }, null, tempDirs, cts.Token));

        var dir = Assert.Single(tempDirs); // registered before the write failed, so the context's dispose removes it
        try { Assert.True(Directory.Exists(dir)); }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task PassedInAuth_IsUsedWithoutAnotherLookup()
    {
        // The options point at a file that no longer exists, but the executor already decided: use that decision.
        var tokenFile = TokenFile();
        var auth = ClaudeTokenFile.Resolve(Options(tokenFile));
        File.Delete(tokenFile);

        await using var ctx = await _builder.BuildAsync(_worktree, Options(tokenFile), CancellationToken.None, auth);

        Assert.Single(ctx.EnvFiles);
        Assert.DoesNotContain(ctx.Mounts, m => m.HostPath.Contains("host-claude"));
    }

    [Fact]
    public async Task PassedInHostLogin_IsNotOverriddenByAFileThatAppearedLater()
    {
        var tokenFile = TokenFile();
        await using var ctx = await _builder.BuildAsync(
            _worktree, Options(tokenFile), CancellationToken.None, ClaudeAuth.HostLogin);

        Assert.Empty(ctx.EnvFiles);
    }

    [Fact]
    public async Task TokenMode_WritesOneEnvFileWithExactlyOneLfLine()
    {
        await using var ctx = await _builder.BuildAsync(_worktree, Options(TokenFile()));

        var envFile = Assert.Single(ctx.EnvFiles);
        Assert.Equal($"CLAUDE_CODE_OAUTH_TOKEN={_token}\n", File.ReadAllText(envFile));
        Assert.Equal(0, File.ReadAllBytes(envFile).Count(b => b == (byte)'\r'));
    }

    [Fact]
    public async Task TokenMode_TokenNeverInEnvironmentVariablesOrMounts()
    {
        await using var ctx = await _builder.BuildAsync(_worktree, Options(TokenFile()));

        Assert.DoesNotContain(ctx.EnvironmentVariables, kv => kv.Key.Contains("TOKEN") || kv.Value.Contains(_token));
        Assert.DoesNotContain(ctx.Mounts, m => m.HostPath.Contains(_token) || m.ContainerPath.Contains(_token));
    }

    [Fact]
    public async Task TokenMode_NoHostClaudeDirOrClaudeJsonMounted()
    {
        await using var ctx = await _builder.BuildAsync(_worktree, Options(TokenFile()));

        Assert.DoesNotContain(ctx.Mounts, m => m.HostPath.Contains("host-claude"));
        Assert.DoesNotContain(ctx.Mounts, m => m.ContainerPath.EndsWith(".claude.json"));
        // The one config mount is a synthetic staged dir at the credential mount point.
        var config = Assert.Single(ctx.Mounts, m => m.ContainerPath == DockerClaudeMountBuilder.DefaultCredentialMountPoint);
        Assert.False(config.ReadOnly);
    }

    [Fact]
    public async Task TokenMode_SyntheticConfigDirHasOnboardingAndNoCredentialsFile()
    {
        await using var ctx = await _builder.BuildAsync(_worktree, Options(TokenFile()));

        var config = ctx.Mounts.Single(m => m.ContainerPath == DockerClaudeMountBuilder.DefaultCredentialMountPoint);
        var hostDir = config.HostPath.Replace('/', Path.DirectorySeparatorChar);
        Assert.True(File.Exists(Path.Combine(hostDir, "settings.json")));
        Assert.Contains("hasCompletedOnboarding", File.ReadAllText(Path.Combine(hostDir, "settings.json")));
        Assert.False(File.Exists(Path.Combine(hostDir, "credentials.json")));
        Assert.DoesNotContain(Directory.EnumerateFiles(hostDir, "*", SearchOption.AllDirectories),
            f => File.ReadAllText(f).Contains(_token) || File.ReadAllText(f).Contains("fake-host-login"));
    }

    [Fact]
    public async Task TokenMode_DisposeDeletesTheEnvFileAndItsDirectory()
    {
        var ctx = await _builder.BuildAsync(_worktree, Options(TokenFile()));
        var envFile = Assert.Single(ctx.EnvFiles);
        var secretsDir = Path.GetDirectoryName(envFile)!;
        Assert.True(File.Exists(envFile));

        await ctx.DisposeAsync();

        Assert.False(File.Exists(envFile));
        Assert.False(Directory.Exists(secretsDir));
    }

    [Fact]
    public async Task TokenMode_HomeStillPointsAtTheCredentialMountParent()
    {
        await using var ctx = await _builder.BuildAsync(_worktree, Options(TokenFile()));
        Assert.Equal("/home/agent", ctx.EnvironmentVariables["HOME"]);
    }

    [Theory]
    [InlineData(null)]       // default path: the test assembly points it at a file that does not exist
    [InlineData("")]         // off
    public async Task NoTokenFile_OrOff_KeepsTheHostLoginCopy(string? tokenFile)
    {
        await using var ctx = await _builder.BuildAsync(_worktree, Options(tokenFile));

        Assert.Empty(ctx.EnvFiles);
        var config = Assert.Single(ctx.Mounts, m => m.ContainerPath == DockerClaudeMountBuilder.DefaultCredentialMountPoint);
        var hostDir = config.HostPath.Replace('/', Path.DirectorySeparatorChar);
        Assert.True(File.Exists(Path.Combine(hostDir, "credentials.json")), "the staged copy of the host login");
        Assert.Contains(ctx.Mounts, m => m.ContainerPath.EndsWith(".claude.json"));
    }

    [Fact]
    public async Task EmptyTokenFileSetting_EvenWhenAFileExists_UsesHostLogin()
    {
        TokenFile();
        await using var ctx = await _builder.BuildAsync(_worktree, Options(""));
        Assert.Empty(ctx.EnvFiles);
    }

    [Fact]
    public async Task BrokenTokenFile_ThrowsAndStagesNothing()
    {
        var bad = Path.Combine(_dir, "bad.env");
        File.WriteAllText(bad, $"CLAUDE_CODE_OAUTH_TOKEN={_token}\nANTHROPIC_API_KEY=x\n");

        var ex = await Assert.ThrowsAsync<ClaudeTokenUnavailableException>(
            () => _builder.BuildAsync(_worktree, Options(bad)));

        Assert.Contains(bad, ex.Message);
        Assert.DoesNotContain(_token, ex.Message);
    }
}
