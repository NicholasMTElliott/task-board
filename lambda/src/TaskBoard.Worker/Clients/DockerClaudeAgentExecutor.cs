using System.Text;
using Microsoft.Extensions.Options;

namespace TaskBoard.Worker.Clients;

/// <summary>
/// Executes the Claude CLI inside a Docker container via <c>docker run</c>.
/// Reuses <see cref="AgentOutputParser"/> for NDJSON stream parsing and
/// <see cref="CliRateLimitDetector.IsClaudeRateLimited"/> for rate-limit detection.
/// </summary>
public sealed class DockerClaudeAgentExecutor(
    IOptions<DockerClaudeAgentOptions> options,
    ProjectKey project,
    ILogger<DockerClaudeAgentExecutor> logger,
    DockerClaudeMountBuilder? mountBuilder = null,
    ProcessRunnerDelegate? processRunner = null,
    IEgressCheck? egressCheck = null,
    IOptions<ModelGatewayOptions>? gatewayOptions = null,
    ToolGatewayClient? toolGateway = null,
    INetworkSlots? networkSlots = null,
    bool? allowUnleased = null) : IAgentExecutor
{
    /// <summary>The slot source (a wiring test checks the container injects one).</summary>
    internal INetworkSlots? Slots => networkSlots;

    private readonly DockerClaudeAgentOptions _options = options.Value;
    private readonly ModelGatewayOptions _gateway = gatewayOptions?.Value ?? new ModelGatewayOptions();
    private readonly ProcessRunnerDelegate _runProcess = processRunner ?? ProcessRunner.RunProcessAsync;

    private const string DockerExecutable = "docker";

    /// <summary>Gateway-unavailable runs in a row per card; the next one after this many becomes an ordinary error.</summary>
    internal const int MaxConsecutiveGatewayRetries = 3;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> GatewayRetries = new();
    internal static void ResetGatewayRetries() => GatewayRetries.Clear();

    // Claude CLI is installed at this path inside the aiboard-sandbox image.
    private const string ContainerClaudeExecutable = "claude";

    // Grace period passed to `docker stop -t` (seconds before SIGKILL is sent).
    internal const int StopGracePeriodSeconds = 30;

    // ProcessRunner timeout for the `docker stop` command itself — must exceed
    // StopGracePeriodSeconds so the docker CLI has time to complete its grace period.
    internal const int StopCommandTimeoutSeconds = StopGracePeriodSeconds + 5;

    // ProcessRunner timeout for the `docker rm -f` fallback command.
    internal const int RemoveCommandTimeoutSeconds = 10;

    public async Task<AgentResult> ExecuteAsync(
        AgentExecutionContext context, CancellationToken cancellationToken)
    {
        // The internal network and the egress proxy must be in place before any container starts (the card stays
        // in its column when they are not: EgressUnavailableException).
        if (egressCheck is not null)
        {
            await egressCheck.EnsureAsync(needsLlmNet: false, cancellationToken);
            // Claude reaches Anthropic only through the model gateway (P3-b): it must be up before the container starts.
            await egressCheck.EnsureModelGatewayAsync(cancellationToken);
            // Web tools (P3-3): the tool gateway, the reader and SearXNG must be up too.
            if (context.Tools is not null) await egressCheck.EnsureToolGatewayAsync(cancellationToken);
        }
        if (context.Tools is not null && toolGateway is null)
            throw new InvalidOperationException("A step with web tools needs the tool gateway client; refusing to start the agent without one.");

        // One slot network per container (P3-6): leased here, released after the container is gone on every path, because the
        // lease is disposed after RunAsync returns or throws (its timeout and cancel paths remove the container first).
        await using var slot = await NetworkSlotLeasing.AcquireAsync(networkSlots, allowUnleased, cancellationToken);
        return await RunAsync(context, slot?.Network ?? AgentRunProfile.UnleasedNetwork, cancellationToken);
    }

    private async Task<AgentResult> RunAsync(AgentExecutionContext context, string network, CancellationToken cancellationToken)
    {
        var containerName = BuildContainerName(context.TargetCardId);
        // An isolated workspace (the folder of an untrusted step, P3-3) has no repository: mounts and environment shrink to match.
        var noRepo = Processing.GitWorkspaceManager.IsUntrustedWorktree(context.WorkspacePath);

        logger.LogInformation(
            "Launching Docker agent for card {CardId} in {Workspace}, " +
            "model={Model}, image={Image}, container={Container}",
            context.TargetCardId, context.WorkspacePath,
            context.Model, _options.ImageName, containerName);

        // Sign-in is always a signed run token for the model gateway; the container never holds a Claude login or the
        // real token (P3-b, D24). The key is read on every run, so a rotated key needs no restart. A missing or broken
        // key throws ModelGatewayUnavailableException (the card stays in its column).
        SweepOnce();
        var key = ModelGatewayKey.Load(_gateway.KeyFile);
        var run = new RunCredential(
            RunTokenIssuer.Issue(key, containerName, context.TargetCardId, project.Id,
                TimeSpan.FromSeconds(Math.Max(0, _options.TimeoutSeconds))),
            _gateway.Url);
        logger.LogDebug("Claude auth for card {CardId}: run token for {Gateway}", context.TargetCardId, run.GatewayUrl);

        // Fail closed: never run an agent without its mounts and its run token. Any build failure propagates.
        if (mountBuilder is null)
            throw new InvalidOperationException(
                "The Claude executor needs a mount builder (workspace mounts and the run token env file); refusing to launch the agent without one.");
        // The tool token (a second credential in the same env file) exists only for a step with web tools. Prepared before the
        // container starts: the seed list reaches the gateway out of band and the token names this container.
        ToolCredential? toolCredential = null;
        if (context.Tools is { } toolRun)
        {
            toolCredential = await toolGateway!.PrepareAsync(
                toolRun, containerName, TimeSpan.FromSeconds(Math.Max(0, _options.TimeoutSeconds)), cancellationToken, modelToken: run.Value);
            toolRun.Credential = toolCredential;
        }

        var mountContext = await mountBuilder.BuildAsync(
            context.WorkspacePath, _options, cancellationToken, run, toolCredential, noRepo);
        if (mountContext.EnvFiles.Count == 0)
        {
            await mountContext.DisposeAsync();
            throw new InvalidOperationException(
                "The Claude run needs an env file for its run token; refusing to launch the agent without one.");
        }

        try
        {
            // Translate task file path to container-side path when a workspace is mounted
            var taskFilePath = Processing.TaskFileManager.GetTaskFilePath(
                context.WorkspacePath, context.TargetCardId, context.TargetCardTitle);
            var containerTaskFilePath = mountContext?.TranslatePath(taskFilePath) ?? taskFilePath;

            // Mirror task-file translation for the comments file: PromptBuilder
            // embeds context.CommentsFilePath verbatim into the user prompt, but
            // the host path is meaningless inside a Linux container — without
            // translation the agent tries to read a Windows path like
            // C:\…\.aiboard\tasks\…-comments.md, fails, falls back to glob, and
            // burns the timeout window.
            var promptContext = (mountContext is not null && context.CommentsFilePath is not null)
                ? context with { CommentsFilePath = mountContext.TranslatePath(context.CommentsFilePath) }
                : context;
            var userPrompt = PromptBuilder.BuildUserPrompt(promptContext, containerTaskFilePath);

            // Translate system prompt file path: mount host directory into container
            var (hostPromptDir, containerPromptPath) = TranslateSystemPromptPath(
                context.SystemPromptFilePath);

            var claudeArgs = BuildClaudeArgumentList(context, containerPromptPath);
            var dockerArgs = BuildDockerArgumentList(
                containerName, hostPromptDir, claudeArgs, mountContext,
                noRepo, noRepo ? context.SystemPromptFilePath : null, withTools: context.Tools is not null, network: network);

            if (mountContext is not null && !noRepo)
            {
                await DockerPerformanceVolumeManager.EnsureAsync(
                    _options, context.WorkspacePath, _runProcess, logger, cancellationToken);
            }

            logger.LogDebug("Docker command: {Executable} {Args}",
                DockerExecutable, ProcessRunner.FormatArgsForLogging(dockerArgs));

            int exitCode;
            string stdout, stderr;
            try
            {
                (exitCode, stdout, stderr) = await _runProcess(
                    DockerExecutable, dockerArgs, context.WorkspacePath,
                    _options.TimeoutSeconds, cancellationToken,
                    stdinData: userPrompt,
                    envVarsToRemove: new[] { "CLAUDECODE" },
                    agentName: $"Docker agent ({containerName})",
                    inactivityTimeoutSeconds: _options.InactivityTimeoutSeconds);
            }
            catch (TimeoutException ex)
            {
                await StopAndRemoveContainerAsync(containerName);
                AgentOutputParser.LogReproductionInfo(
                    logger, "Docker/Claude", DockerExecutable, dockerArgs,
                    userPrompt, context.WorkspacePath);
                if (RedactedCopy(ex) is { } redacted) throw redacted;
                throw;
            }
            catch (OperationCanceledException)
            {
                await StopAndRemoveContainerAsync(containerName);
                throw;
            }
            catch (Exception ex)
            {
                AgentOutputParser.LogReproductionInfo(
                    logger, "Docker/Claude", DockerExecutable, dockerArgs,
                    userPrompt, context.WorkspacePath);
                if (RedactedCopy(ex) is { } redacted) throw redacted;
                throw;
            }

            // Nothing past this point may see the token: parsing, logging, results and exception
            // messages all work on the redacted text.
            stdout = SecretRedactor.Redact(stdout);
            stderr = SecretRedactor.Redact(stderr);

            // The gateway's own errors (error type aiboard_gateway). 401, 429, 502, 503: the gateway or the owner's
            // setup is not ready, so the card stays and is retried. 403: the gateway refused what the agent sent (a
            // field, a tool type, a beta): an in-band ERROR naming it, never a role fallback.
            if (!IsDockerExitCode(exitCode) && (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
                && ModelGatewayErrors.DetectInOutput(stdout, stderr) is { } gatewayError)
            {
                logger.LogWarning("Model gateway answered {Status} for card {CardId}: {Message}",
                    gatewayError.Status, context.TargetCardId, gatewayError.Message);
                if (gatewayError.Unavailable)
                {
                    // Retry later, but not forever: after MaxConsecutiveGatewayRetries in a row the ordinary error path takes over.
                    var attempts = GatewayRetries.AddOrUpdate(context.TargetCardId, 1, (_, n) => n + 1);
                    if (attempts > MaxConsecutiveGatewayRetries)
                    {
                        GatewayRetries.TryRemove(context.TargetCardId, out _);
                        throw new InvalidOperationException(
                            $"The model gateway failed {attempts - 1} runs of this card in a row ({gatewayError.Status}: {gatewayError.Message}). " +
                            "Giving up so the card goes to Error; fix the gateway (pwsh scripts/egress-proxy.ps1 status) and move it back.");
                    }
                    throw new ModelGatewayUnavailableException(
                        $"The model gateway could not serve the run ({gatewayError.Status}: {gatewayError.Message}). " +
                        "Check that it is healthy and that ~/.aiboard/claude.env is valid: pwsh scripts/egress-proxy.ps1 status; reconfigure.");
                }
                GatewayRetries.TryRemove(context.TargetCardId, out _);
                return new AgentResult(AgentOutcome.ERROR,
                    $"The model gateway refused the request ({gatewayError.Status}): {gatewayError.Message}. " +
                    "A new Claude CLI field or tool may need the gateway allowlist extended (docs/DockerSandbox.md, \"Model gateway\").");
            }
            GatewayRetries.TryRemove(context.TargetCardId, out _); // a run with no gateway error ends the streak

            if (exitCode != 0)
            {
                // Check for rate limiting from Claude CLI stderr before classifying as Docker error
                if (!IsDockerExitCode(exitCode) && CliRateLimitDetector.IsClaudeRateLimited(stderr))
                {
                    var snippet = stderr[..Math.Min(500, stderr.Length)].Trim();
                    logger.LogWarning(
                        "Docker/Claude rate limited for card {CardId}. Exit code {ExitCode}. Stderr: {Stderr}",
                        context.TargetCardId, exitCode, snippet);
                    throw new RateLimitException(
                        $"Docker/Claude rate limited (exit code {exitCode}). Stderr: {snippet}",
                        RateLimitSource.AgentCli,
                        signal: CliRateLimitDetector.TextSignal(TaskBoard.Board.Quota.QuotaFamily.Claude, stderr));
                }

                // Stream-json mode emits the machine-readable rate-limit signal in stdout
                // (a `rate_limit_event` NDJSON line), not stderr. Without this branch the
                // 5-hour-window-rejected / out-of-credits shape gets misclassified as
                // AGENT_ERROR and the card moves to Problems instead of being held.
                if (!IsDockerExitCode(exitCode) && CliRateLimitDetector.IsClaudeRateLimitedStdout(stdout))
                {
                    logger.LogWarning(
                        "Docker/Claude rate limited for card {CardId} via stdout rate_limit_event. Exit code {ExitCode}.",
                        context.TargetCardId, exitCode);
                    throw new RateLimitException(
                        $"Docker/Claude rate limited (exit code {exitCode}, rate_limit_event in stdout).",
                        RateLimitSource.AgentCli,
                        signal: CliRateLimitDetector.ClaudeEventSignal(stdout));
                }

                logger.LogError(
                    "Docker agent exited with code {ExitCode}. Stderr: {Stderr}. Stdout: {Stdout}",
                    exitCode, stderr, stdout[..Math.Min(500, stdout.Length)]);

                AgentOutputParser.LogReproductionInfo(
                    logger, "Docker/Claude", DockerExecutable, dockerArgs,
                    userPrompt, context.WorkspacePath);

                var stderrSnippet = stderr[..Math.Min(1000, stderr.Length)].Trim();
                var stdoutSnippet = stdout[..Math.Min(500, stdout.Length)].Trim();

                var exitSource = IsDockerExitCode(exitCode) ? "Docker" : "Claude CLI";
                var detail = new StringBuilder($"{exitSource} exited with code {exitCode}.");
                if (!string.IsNullOrEmpty(stderrSnippet))
                    detail.Append($"\nStderr: {stderrSnippet}");
                if (!string.IsNullOrEmpty(stdoutSnippet))
                    detail.Append($"\nStdout: {stdoutSnippet}");
                if (exitCode == 137)
                    detail.Append(AgentRunProfile.KilledHint(_options, DockerClaudeAgentOptions.SectionName));

                // Docker daemon-level and shell-level failures (125/126/127/137)
                // are infrastructure problems.
                if (IsDockerExitCode(exitCode))
                    throw new CliInfrastructureException(detail.ToString());

                throw new InvalidOperationException(detail.ToString());
            }

            if (string.IsNullOrWhiteSpace(stdout))
            {
                if (CliRateLimitDetector.IsClaudeRateLimited(stderr))
                {
                    var snippet = stderr[..Math.Min(500, stderr.Length)].Trim();
                    logger.LogWarning(
                        "Docker/Claude rate limited for card {CardId} (exit code 0, empty output). Stderr: {Stderr}",
                        context.TargetCardId, snippet);
                    throw new RateLimitException(
                        $"Docker/Claude rate limited (exit code 0, empty output). Stderr: {snippet}",
                        RateLimitSource.AgentCli,
                        signal: CliRateLimitDetector.TextSignal(TaskBoard.Board.Quota.QuotaFamily.Claude, stderr));
                }

                logger.LogError("Docker agent returned empty output. Stderr: {Stderr}", stderr);
                AgentOutputParser.LogReproductionInfo(
                    logger, "Docker/Claude", DockerExecutable, dockerArgs,
                    userPrompt, context.WorkspacePath);
                throw new InvalidOperationException(
                    $"Docker/Claude returned empty output. Stderr: {stderr[..Math.Min(500, stderr.Length)].Trim()}");
            }

            logger.LogDebug("Docker agent raw stdout ({Length} chars):\n{Stdout}",
                stdout.Length, stdout[..Math.Min(10000, stdout.Length)]);

            var (resultJson, conversationLog) = AgentOutputParser.ParseStreamOutput(stdout, logger);
            // Parsing decodes JSON escapes, which can restore a token the literal pass could not see.
            conversationLog = conversationLog is null ? null : SecretRedactor.Redact(conversationLog);

            if (!string.IsNullOrEmpty(conversationLog))
            {
                logger.LogInformation("Docker agent conversation ({Length} chars):\n{Log}",
                    conversationLog.Length, conversationLog[..Math.Min(5000, conversationLog.Length)]);
            }

            var result = resultJson is not null
                ? AgentOutputParser.ParseResult(resultJson)
                : AgentOutputParser.ParseResult(stdout);

            var resultWithLog = SecretRedactor.Redact(result with { ConversationLog = conversationLog });
            logger.LogInformation(
                "Docker agent complete, outcome={Outcome}, detail={Detail}, questions={QuestionCount}",
                resultWithLog.Outcome, resultWithLog.Detail ?? "(none)", resultWithLog.Questions?.Count ?? 0);
            return resultWithLog;
        }
        finally
        {
            if (mountContext is not null)
                await mountContext.DisposeAsync();

            // After the container is gone (on every path, a timeout or a cancel too): collect what the gateway logged for it.
            // The caller ingests it; nothing here can change the run's own outcome.
            if (context.Tools is { } collected && toolGateway is not null)
            {
                try { collected.AddExport(await toolGateway.ExportAsync(containerName, CancellationToken.None)); }
                catch (ToolLogUnavailableException ex) { collected.ExportFailure = ex.Message; } // the runner fails the run on it
            }
        }
    }

    // Crash leftovers in the run-secrets directory are swept once per process, before the first token-mode run.
    // Only directories older than a run can last (the hard timeout) plus an hour are removed, so a live run's
    // env file, possibly another worker's, is never deleted.
    private static int _swept;

    private void SweepOnce()
    {
        if (Interlocked.Exchange(ref _swept, 1) != 0) return;
        ClaudeTokenFile.SweepRunSecrets(
            TimeSpan.FromSeconds(Math.Max(0, _options.TimeoutSeconds)) + TimeSpan.FromHours(1),
            _options.RunSecretsRoot);
    }

    /// <summary>
    /// Returns a copy of <paramref name="ex"/> with registered secrets removed from its message, or null
    /// when the message holds none (the caller then rethrows the original). The copy drops the inner
    /// exception, which could carry the same text.
    /// </summary>
    internal static Exception? RedactedCopy(Exception ex)
    {
        if (!SecretRedactor.HasSecrets) return null;
        var message = SecretRedactor.Redact(ex.Message);
        if (string.Equals(message, ex.Message, StringComparison.Ordinal)) return null;
        return ex switch
        {
            InactivityTimeoutException i => new InactivityTimeoutException(message, i.InactivitySeconds),
            TimeoutException => new TimeoutException(message),
            _ => new InvalidOperationException(message),
        };
    }

    /// <summary>
    /// Best-effort container cleanup: issues <c>docker stop -t {StopGracePeriodSeconds}</c>
    /// and, if that fails, falls back to <c>docker rm -f</c>. Uses
    /// <see cref="CancellationToken.None"/> because the caller's token may already be
    /// cancelled. Never throws — failures are logged as warnings.
    /// </summary>
    internal async Task StopAndRemoveContainerAsync(string containerName)
    {
        logger.LogWarning(
            "Issuing explicit docker stop for container {ContainerName} after timeout/cancellation",
            containerName);
        try
        {
            int stopExitCode;
            try
            {
                (stopExitCode, _, _) = await _runProcess(
                    DockerExecutable,
                    ["stop", "-t", StopGracePeriodSeconds.ToString(), containerName],
                    Path.GetTempPath(),
                    StopCommandTimeoutSeconds,
                    CancellationToken.None,
                    agentName: $"docker stop {containerName}");
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "docker stop for container {ContainerName} threw an exception; proceeding to docker rm -f",
                    containerName);
                stopExitCode = -1;
            }

            if (stopExitCode == 0)
            {
                // Container stopped cleanly; --rm will remove it automatically on exit.
                logger.LogWarning(
                    "Container {ContainerName} stopped successfully", containerName);
                return;
            }

            logger.LogWarning(
                "docker stop for container {ContainerName} exited {ExitCode}; issuing docker rm -f",
                containerName, stopExitCode);

            int rmExitCode;
            try
            {
                (rmExitCode, _, _) = await _runProcess(
                    DockerExecutable,
                    ["rm", "-f", containerName],
                    Path.GetTempPath(),
                    RemoveCommandTimeoutSeconds,
                    CancellationToken.None,
                    agentName: $"docker rm -f {containerName}");
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "docker rm -f for container {ContainerName} threw an exception; container may be orphaned",
                    containerName);
                return;
            }

            if (rmExitCode == 0)
                logger.LogWarning("Container {ContainerName} removed via docker rm -f", containerName);
            else
                logger.LogWarning(
                    "docker rm -f for container {ContainerName} exited {ExitCode}; container may be orphaned",
                    containerName, rmExitCode);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Unexpected error during cleanup for container {ContainerName}; container may be orphaned",
                containerName);
        }
    }

    /// <summary>
    /// Returns true for exit codes produced by the Docker daemon itself (not Claude CLI):
    /// <list type="bullet">
    ///   <item>125 — Docker daemon error (cannot create/start container)</item>
    ///   <item>126 — Container command cannot be invoked (permission denied)</item>
    ///   <item>127 — Container command not found (claude not in image)</item>
    ///   <item>137 — Container killed (OOM, SIGKILL, or timeout kill)</item>
    /// </list>
    /// </summary>
    internal static bool IsDockerExitCode(int exitCode) =>
        exitCode is 125 or 126 or 127 or 137;

    /// <summary>
    /// Translates the host-side system prompt file path into a container-side path
    /// by mapping its parent directory to <see cref="DockerClaudeAgentOptions.PromptMountPoint"/>.
    /// </summary>
    internal (string HostPromptDir, string ContainerPromptPath) TranslateSystemPromptPath(
        string hostFilePath)
    {
        var hostDir = Path.GetDirectoryName(hostFilePath) ?? "";
        var fileName = Path.GetFileName(hostFilePath);
        var mountPoint = _options.PromptMountPoint.TrimEnd('/');
        var containerPath = $"{mountPoint}/{fileName}";
        return (hostDir, containerPath);
    }

    /// <summary>
    /// Generates a unique container name from the card ID and a random suffix.
    /// </summary>
    internal string BuildContainerName(string cardId)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        return $"{_options.ContainerNamePrefix}-{project.ShortHash}-{cardId}-{suffix}";
    }

    /// <summary>
    /// Builds the full argument list for <c>docker run</c>, including volume mounts,
    /// image name, and the Claude CLI invocation.
    /// </summary>
    /// <param name="containerName">Generated container name.</param>
    /// <param name="hostPromptDir">Host directory containing system prompt files (mounted read-only).</param>
    /// <param name="claudeArgs">Claude CLI arguments.</param>
    /// <param name="mountContext">
    /// Optional workspace mount context from <see cref="DockerClaudeMountBuilder"/>.
    /// When provided, adds workspace/git/.git-override/credential mounts, env vars, and <c>-w /workspace</c>.
    /// </param>
    internal string[] BuildDockerArgumentList(
        string containerName,
        string hostPromptDir,
        string[] claudeArgs,
        DockerMountContext? mountContext = null,
        bool noRepo = false,
        string? hostPromptFile = null,
        bool withTools = false,
        string? network = null)
    {
        var args = new List<string>
        {
            "run",
            "--rm",    // Remove container automatically on exit
            "--init",  // Use tini as PID 1 — forwards signals to children and reaps
                       // zombies. Without this, agent-spawned processes (e.g. test
                       // runners, GUI subprocesses) can outlive the CLI exit and
                       // hold open file handles on bind-mounted worktree files,
                       // blocking host-side cleanup. Reported on Windows Docker
                       // Desktop with Codex+Godot in v0.0.16.
            "-i",      // Attach stdin (required for prompt passthrough)
            "--name", containerName,
        };

        // Hardened profile (internal network + proxy, caps dropped, read-only root, tmpfs, limits): AgentRunProfile.
        args.AddRange(AgentRunProfile.Build(_options, AgentKind.Claude, network ?? AgentRunProfile.UnleasedNetwork, withTools));

        // Container user (empty = image default)
        if (!string.IsNullOrWhiteSpace(_options.ContainerUser))
        {
            args.Add("--user");
            args.Add(_options.ContainerUser);
        }

        AgentRunProfile.ValidateAdditionalMounts(_options);

        // Workspace, git, and credential mounts from DockerClaudeMountBuilder
        if (mountContext is not null)
        {
            foreach (var mount in mountContext.Mounts)
            {
                args.Add("-v");
                var spec = $"{mount.HostPath}:{mount.ContainerPath}";
                if (mount.ReadOnly) spec += ":ro";
                args.Add(spec);
            }

            // No dependency-cache overlays in an isolated workspace: it has no project.
            if (!noRepo)
            {
                foreach (var mount in DockerPerformanceVolumeManager.BuildVolumeMounts(_options, mountContext))
                {
                    args.Add("-v");
                    args.Add($"{mount.HostPath}:{mount.ContainerPath}");
                }
            }

            // Environment variables (e.g., GIT_OPTIONAL_LOCKS=0)
            foreach (var (key, value) in mountContext.EnvironmentVariables)
            {
                args.Add("-e");
                args.Add($"{key}={value}");
            }

            // Secret env files (the Claude setup token). Docker reads the file itself, so the
            // value is never on the command line.
            foreach (var envFile in mountContext.EnvFiles)
            {
                args.Add("--env-file");
                args.Add(envFile);
            }

            // Set container working directory to the mounted worktree
            args.Add("-w");
            args.Add(DockerMountBuilderBase.WorkspaceMountPoint);
        }

        // Mount the system prompt directory read-only. An isolated workspace gets the one prompt file of its role, not the folder.
        if (noRepo && !string.IsNullOrEmpty(hostPromptFile))
        {
            args.Add("-v");
            args.Add($"{DockerMountBuilderBase.NormalizeHostPath(hostPromptFile)}:{_options.PromptMountPoint.TrimEnd('/')}/{Path.GetFileName(hostPromptFile)}:ro");
        }
        else if (!string.IsNullOrEmpty(hostPromptDir))
        {
            args.Add("-v");
            args.Add($"{hostPromptDir}:{_options.PromptMountPoint}:ro");
        }

        // Additional configured mounts (operator-supplied extras): never in an isolated workspace.
        if (!noRepo)
        {
            foreach (var (label, mount) in _options.AdditionalMounts)
            {
                AddVolumeMount(args, $"additional mount '{label}'", mount);
            }
        }

        // Image to run
        args.Add(_options.ImageName);

        // Claude CLI executable inside the container
        args.Add(ContainerClaudeExecutable);

        // Claude CLI arguments (include model, schema, system prompt, etc.)
        args.AddRange(claudeArgs);

        return args.ToArray();
    }

    private void AddVolumeMount(List<string> args, string label, DockerMount mount)
    {
        if (string.IsNullOrEmpty(mount.HostPath) || string.IsNullOrEmpty(mount.ContainerPath))
        {
            logger.LogWarning(
                "Skipping incomplete {Label}: HostPath or ContainerPath is empty",
                label);
            return;
        }

        args.Add("-v");
        var spec = $"{mount.HostPath}:{mount.ContainerPath}";
        if (mount.ReadOnly) spec += ":ro";
        args.Add(spec);
    }

    /// <summary>The settings every Claude run gets, as the CLI's inline <c>--settings</c> JSON.</summary>
    internal const string ClaudeSettingsJson = "{\"hasCompletedOnboarding\":true}";

    /// <summary>
    /// Builds the Claude CLI argument list using the container-side system prompt path.
    /// Budget comes from <see cref="DockerClaudeAgentOptions"/>.
    /// </summary>
    internal string[] BuildClaudeArgumentList(
        AgentExecutionContext context,
        string containerSystemPromptPath)
    {
        var budget = context.ProviderParams?.TryGetValue("maxBudget", out var mb) == true
            && decimal.TryParse(mb, System.Globalization.CultureInfo.InvariantCulture, out var parsedBudget)
            ? parsedBudget
            : _options.MaxBudgetUsd;

        var args = new List<string>
        {
            "--verbose",
            "--output-format", "stream-json",
            "--max-budget-usd", budget.ToString("F2"),
            // Onboarding is done (no prompt); inline JSON, so no settings file is mounted into ~/.claude (that is a tmpfs).
            "--settings", ClaudeSettingsJson,
        };

        // Pass --model only when set. Cross-provider candidates may leave Model
        // null so the role's default doesn't leak into a different provider.
        if (!string.IsNullOrWhiteSpace(context.Model))
        {
            args.AddRange(["--model", context.Model]);
        }

        // Explicit built-in tool list, never "*" (P3-2, D18).
        ClaudeToolFlags.Add(args, context);

        var schema = context.SchemaOverride ?? AgentSchemas.OutcomeSchema;
        args.AddRange([
            "--no-session-persistence",
            "--json-schema", AgentOutputParser.MinifyJson(schema),
            "--append-system-prompt-file", containerSystemPromptPath,
        ]);

        if (context.ProviderParams?.TryGetValue("effort", out var effort) == true)
            args.AddRange(["--effort", effort]);

        // Print mode: prompt delivered via stdin
        args.Add("--print");

        return args.ToArray();
    }
}
