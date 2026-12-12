using Microsoft.Extensions.Logging.Abstractions;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>
/// The run credential of <see cref="DockerClaudeMountBuilder"/> (P3-b): the signed run token and the gateway address
/// reach the container through an env file, and no host credentials are mounted.
/// </summary>
public class DockerClaudeMountBuilderTokenTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tokmount-" + Guid.NewGuid().ToString("N"));
    private readonly string _value = "aiboard1.test-" + Guid.NewGuid().ToString("N") + ".sig";
    private readonly string _worktree;
    private readonly DockerClaudeMountBuilder _builder = new(NullLogger<DockerClaudeMountBuilder>.Instance);

    public DockerClaudeMountBuilderTokenTests()
    {
        _worktree = Path.Combine(_dir, "worktree");
        Directory.CreateDirectory(_worktree);
        // A fake host login that must NEVER reach the container.
        Directory.CreateDirectory(Path.Combine(_dir, "host-claude"));
        File.WriteAllText(Path.Combine(_dir, "host-claude", "credentials.json"), "{\"host\":\"fake-host-login\"}");
        File.WriteAllText(Path.Combine(_dir, ".claude.json"), "{\"host\":\"fake-host-config\"}");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // A private staging root: no test touches the real %LOCALAPPDATA%\aiboard\run-secrets.
    private string SecretsRoot => Path.Combine(_dir, "run-secrets");

    private DockerClaudeAgentOptions Options() => new() { RunSecretsRoot = SecretsRoot };

    private RunCredential Run() => new(_value, "http://model-gw:8080");

    [Fact]
    public async Task BuildFailsAfterSecretStagingStarted_LeavesNoDirectoryBehind()
    {
        // The worktree has no .git file, so the workspace mounts succeed. The cancelled token then makes a later write
        // fail; whatever was staged must be gone.
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _builder.BuildAsync(_worktree, Options(), cts.Token, Run()));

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
    public async Task Run_WritesOneEnvFileWithTheRunTokenAndTheGatewayAddress()
    {
        await using var ctx = await _builder.BuildAsync(_worktree, Options(), CancellationToken.None, Run());

        var envFile = Assert.Single(ctx.EnvFiles);
        Assert.Equal($"CLAUDE_CODE_OAUTH_TOKEN={_value}\nANTHROPIC_BASE_URL=http://model-gw:8080\n", File.ReadAllText(envFile));
        Assert.Equal(0, File.ReadAllBytes(envFile).Count(b => b == (byte)'\r'));
    }

    [Fact]
    public async Task Run_ValueNeverInEnvironmentVariablesOrMounts()
    {
        await using var ctx = await _builder.BuildAsync(_worktree, Options(), CancellationToken.None, Run());

        Assert.DoesNotContain(ctx.EnvironmentVariables, kv => kv.Key.Contains("TOKEN") || kv.Value.Contains(_value));
        Assert.DoesNotContain(ctx.Mounts, m => m.HostPath.Contains(_value) || m.ContainerPath.Contains(_value));
    }

    [Fact]
    public async Task Run_NoHostClaudeDirOrClaudeJsonMounted()
    {
        await using var ctx = await _builder.BuildAsync(_worktree, Options(), CancellationToken.None, Run());

        Assert.DoesNotContain(ctx.Mounts, m => m.HostPath.Contains("host-claude"));
        Assert.DoesNotContain(ctx.Mounts, m => m.ContainerPath.EndsWith(".claude.json"));
        // No config mount at all: ~/.claude is a tmpfs of the profile (a host folder there fails with EACCES on Linux).
        Assert.DoesNotContain(ctx.Mounts, m => m.ContainerPath.StartsWith(DockerClaudeMountBuilder.ClaudeConfigMountPoint, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Run_NoConfigFileHoldsTheTokenOrAHostLogin_AndOnboardingIsAnInlineSetting()
    {
        await using var ctx = await _builder.BuildAsync(_worktree, Options(), CancellationToken.None, Run());

        // Nothing but the workspace mounts (and no staged claude config folder) carries a credential file.
        Assert.DoesNotContain(ctx.Mounts, m => m.HostPath.Contains("aiboard-claude-config-"));
        Assert.Contains("hasCompletedOnboarding", DockerClaudeAgentExecutor.ClaudeSettingsJson);
        using var settings = System.Text.Json.JsonDocument.Parse(DockerClaudeAgentExecutor.ClaudeSettingsJson);
        Assert.True(settings.RootElement.GetProperty("hasCompletedOnboarding").GetBoolean());
        Assert.DoesNotContain(_value, DockerClaudeAgentExecutor.ClaudeSettingsJson);
    }

    [Fact]
    public async Task Run_DisposeDeletesTheEnvFileAndItsDirectory()
    {
        var ctx = await _builder.BuildAsync(_worktree, Options(), CancellationToken.None, Run());
        var envFile = Assert.Single(ctx.EnvFiles);
        var secretsDir = Path.GetDirectoryName(envFile)!;
        Assert.True(File.Exists(envFile));

        await ctx.DisposeAsync();

        Assert.False(File.Exists(envFile));
        Assert.False(Directory.Exists(secretsDir));
    }

    [Fact]
    public async Task Run_HomePointsAtTheConfigMountParent()
    {
        await using var ctx = await _builder.BuildAsync(_worktree, Options(), CancellationToken.None, Run());
        Assert.Equal("/home/agent", ctx.EnvironmentVariables["HOME"]);
    }

    [Fact]
    public void RunCredential_ToStringNeverPrintsTheValue()
    {
        Assert.DoesNotContain(_value, Run().ToString());
        Assert.Contains("model-gw", Run().ToString());
    }
}
