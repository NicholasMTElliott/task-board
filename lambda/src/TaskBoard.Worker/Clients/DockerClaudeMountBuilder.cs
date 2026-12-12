namespace TaskBoard.Worker.Clients;

/// <summary>
/// What a Claude run gets in place of a login: the signed per-run token and the model gateway address. Goes to the
/// container through an env file; never an argument, never an entry in <see cref="DockerMountContext.EnvironmentVariables"/>.
/// </summary>
public sealed record RunCredential(string Value, string GatewayUrl)
{
    // A record prints its members; never let the value reach a log through ToString.
    public override string ToString() => $"RunCredential(gateway {GatewayUrl})";
}

/// <summary>
/// Builds Docker volume mounts for running the Claude CLI inside a container. Extends
/// <see cref="DockerMountBuilderBase"/> with the Claude config directory.
/// </summary>
/// <remarks>
/// Produces up to four bind mounts per run (the first three come from the base class):
/// <list type="number">
///   <item>Worktree (RW).</item>
///   <item>Base <c>.git</c> directory (RO).</item>
///   <item><c>.git</c> file override (RO).</item>
///   <item>A throwaway synthetic <c>~/.claude</c> (<c>settings.json</c> with onboarding done, no credentials file). The
///         CLI writes <c>session-env/</c> there at runtime, so it is RW. No content of the host's <c>~/.claude</c> or
///         <c>~/.claude.json</c> is ever copied or mounted (P3-b, D24).</item>
/// </list>
/// When a <see cref="RunCredential"/> is given, a per-run env file holds <c>CLAUDE_CODE_OAUTH_TOKEN=&lt;run token&gt;</c> and
/// <c>ANTHROPIC_BASE_URL=&lt;gateway&gt;</c>; docker reads it with <c>--env-file</c>.
/// </remarks>
public sealed class DockerClaudeMountBuilder(ILogger<DockerClaudeMountBuilder> logger)
    : DockerMountBuilderBase
{
    /// <summary>Container path of the synthetic Claude config directory (the <c>agent</c> user's home in the sandbox image).</summary>
    public const string ClaudeConfigMountPoint = "/home/agent/.claude";

    /// <summary>Builds the mounts and environment variables for one Claude run.</summary>
    public async Task<DockerMountContext> BuildAsync(
        string worktreePath,
        DockerClaudeAgentOptions options,
        CancellationToken cancellationToken = default,
        RunCredential? run = null,
        ToolCredential? tools = null,
        bool noRepo = false)
    {
        var mounts = new List<DockerMount>();
        var tempFiles = new List<string>();
        var tempDirs = new List<string>();
        var envFiles = new List<string>();
        var pathMap = new List<(string HostPrefix, string ContainerPrefix)>();

        try
        {
            if (noRepo)
            {
                // An isolated workspace (a plain folder, P3-3): the folder and nothing else. No .git, no override, no git environment.
                AddWorkspaceOnlyMount(worktreePath, mounts, pathMap);
            }
            else
            {
                await AddWorkspaceAndGitMountsAsync(
                    worktreePath, mounts, tempFiles, pathMap, logger, cancellationToken);
            }

            var configDir = await SyntheticClaudeConfig.StageAsync(
                "aiboard-claude-config", new { hasCompletedOnboarding = true }, credentialsJson: null, tempDirs, cancellationToken);
            mounts.Add(new DockerMount
            {
                HostPath = NormalizeHostPath(configDir),
                ContainerPath = ClaudeConfigMountPoint,
                // RW: the CLI writes session-env/ at runtime. The directory is throwaway.
                ReadOnly = false,
            });

            if (run is not null)
                await AddRunEnvFileAsync(options, run, tools, tempDirs, envFiles, cancellationToken);
        }
        catch
        {
            // Never leave a staged secret behind when the build fails half way.
            await new DockerMountContext(mounts, new Dictionary<string, string>(), pathMap, tempFiles, tempDirs, envFiles)
                .DisposeAsync();
            throw;
        }

        var envVars = new Dictionary<string, string>
        {
            // Docker --user does not reliably update HOME. Keep Claude pointed at the config mount's home directory.
            ["HOME"] = ParentOfConfigMount(ClaudeConfigMountPoint),
        };
        if (!noRepo)
        {
            // Prevents git from acquiring index locks on read-only operations.
            // Required because the base .git directory is mounted read-only.
            envVars["GIT_OPTIONAL_LOCKS"] = "0";
            AddGitEnvironment(envVars);
        }

        return new DockerMountContext(mounts, envVars, pathMap, tempFiles, tempDirs, envFiles);
    }

    /// <summary>
    /// Writes the per-run env file (two LF lines) into its own directory under the run-secrets root. The directory is
    /// registered for cleanup the moment it exists, before anything is written into it.
    /// </summary>
    private async Task AddRunEnvFileAsync(
        DockerClaudeAgentOptions options,
        RunCredential run,
        ToolCredential? tools,
        List<string> tempDirs,
        List<string> envFiles,
        CancellationToken cancellationToken)
    {
        var secretsDir = Path.Combine(options.RunSecretsRoot ?? ClaudeTokenFile.RunSecretsRoot(), Guid.NewGuid().ToString("N"));
        tempDirs.Add(secretsDir);
        Directory.CreateDirectory(secretsDir);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(secretsDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var envFile = Path.Combine(secretsDir, "claude.env");
        var streamOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using (var stream = new FileStream(envFile, streamOptions))
        {
            // The tool token (P3-3) sits in the same file: one line, set only for a step with web tools.
            var toolLine = tools is null ? "" : $"AIBOARD_TOOL_TOKEN={tools.Token}\n";
            var bytes = ProcessRunner.Utf8NoBom.GetBytes(
                $"{ClaudeTokenFile.KeyName}={run.Value}\nANTHROPIC_BASE_URL={run.GatewayUrl}\n{toolLine}");
            await stream.WriteAsync(bytes, cancellationToken);
        }
        envFiles.Add(envFile);

        logger.LogDebug("Claude auth: signed run token and model gateway address via env file (no Claude login in the container)");
    }

    internal static string ParentOfConfigMount(string configMountPoint)
    {
        var trimmed = configMountPoint.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash <= 0 ? "/" : trimmed[..slash];
    }
}
