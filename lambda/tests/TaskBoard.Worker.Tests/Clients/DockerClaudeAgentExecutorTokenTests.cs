using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>
/// The Docker Claude executor in token mode: argv shape, redaction, per-run validation, fail closed.
/// A fake process runner stands in for docker. Each test has its own unique fake token.
/// </summary>
public class DockerClaudeAgentExecutorTokenTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tokexec-" + Guid.NewGuid().ToString("N"));
    private readonly string _token = "sk-test-" + Guid.NewGuid().ToString("N");
    private readonly string _workspace;
    private readonly string _tokenFile;
    private readonly CapturingLogger<DockerClaudeAgentExecutor> _log = new();

    public DockerClaudeAgentExecutorTokenTests()
    {
        _workspace = Path.Combine(_dir, "ws");
        Directory.CreateDirectory(_workspace);
        _tokenFile = Path.Combine(_dir, "claude.env");
        File.WriteAllText(_tokenFile, $"CLAUDE_CODE_OAUTH_TOKEN={_token}\n");
        File.WriteAllText(Path.Combine(_workspace, "system.md"), "# System");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private AgentExecutionContext Context() => new(
        TargetCardId: "42", TargetCardTitle: "Test", WorkspacePath: _workspace, TaskPrompt: "do the thing",
        SystemPromptFilePath: Path.Combine(_workspace, "system.md"), Model: "claude-sonnet-4-6");

    private DockerClaudeAgentExecutor Executor(ProcessRunnerDelegate runner) =>
        new(Options.Create(new DockerClaudeAgentOptions
            {
                ImageName = "aiboard-test:latest",
                TimeoutSeconds = 30,
                TokenFile = _tokenFile,
                CredentialPath = Path.Combine(_dir, "no-host-claude"),
                RunSecretsRoot = SecretsRoot, // private: never the real %LOCALAPPDATA% staging root
            }),
            Helpers.TestProject.Key, _log,
            new DockerClaudeMountBuilder(NullLogger<DockerClaudeMountBuilder>.Instance), runner);

    private static string CompleteStdout(string detail) =>
        "{\"type\":\"result\",\"structured_output\":{\"outcome\":\"COMPLETE\",\"detail\":\"" + detail + "\"}}";

    private static ProcessRunnerDelegate Fixed(int exit, string stdout, string stderr, Action<string[]>? onArgs = null) =>
        (exe, args, wd, timeout, ct, stdin, remove, name, inactivity) =>
        {
            onArgs?.Invoke(args);
            return Task.FromResult((exit, stdout, stderr));
        };

    [Fact]
    public async Task Run_PassesAnEnvFileAndNeverTheTokenOnTheCommandLine()
    {
        string[]? captured = null;
        string? envFileContent = null;
        var executor = Executor(Fixed(0, CompleteStdout("ok"), "", args =>
        {
            captured = args;
            var i = Array.IndexOf(args, "--env-file");
            if (i >= 0) envFileContent = File.ReadAllText(args[i + 1]); // docker reads it while the run is live
        }));

        var result = await executor.ExecuteAsync(Context(), CancellationToken.None);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.NotNull(captured);
        var flag = Array.IndexOf(captured!, "--env-file");
        Assert.True(flag >= 0, "argv has --env-file");
        Assert.True(flag < Array.IndexOf(captured!, "aiboard-test:latest"), "--env-file comes before the image");
        Assert.DoesNotContain(captured!, a => a.Contains(_token));
        Assert.Equal($"CLAUDE_CODE_OAUTH_TOKEN={_token}\n", envFileContent);
        Assert.False(_log.Contains(_token), "no log line holds the token");
    }

    [Fact]
    public async Task Run_NoHostCredentialMounts()
    {
        string[]? captured = null;
        var executor = Executor(Fixed(0, CompleteStdout("ok"), "", a => captured = a));

        await executor.ExecuteAsync(Context(), CancellationToken.None);

        Assert.DoesNotContain(captured!, a => a.Contains(".claude.json"));
        Assert.DoesNotContain(captured!, a => a.Contains("no-host-claude"));
    }

    [Fact]
    public async Task Run_EnvFileIsDeletedAfterTheRun()
    {
        string? envFile = null;
        var executor = Executor(Fixed(0, CompleteStdout("ok"), "", args =>
        {
            envFile = args[Array.IndexOf(args, "--env-file") + 1];
        }));

        await executor.ExecuteAsync(Context(), CancellationToken.None);

        Assert.NotNull(envFile);
        Assert.False(File.Exists(envFile));
    }

    [Fact]
    public async Task Run_TokenInStdoutAndStderr_IsRedactedInResultAndLogs()
    {
        var stdout =
            "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"my token is " + _token + "\"}]}}\n" +
            "{\"type\":\"result\",\"structured_output\":{\"outcome\":\"NEEDS_INFO\",\"detail\":\"found " + _token + "\"," +
            "\"questions\":[{\"question\":\"Is " + _token + " ok?\"}]}}";
        var executor = Executor(Fixed(0, stdout, "warning " + _token));

        var result = await executor.ExecuteAsync(Context(), CancellationToken.None);

        Assert.Contains("[REDACTED]", result.Detail);
        Assert.DoesNotContain(_token, result.Detail);
        Assert.DoesNotContain(_token, result.ConversationLog ?? "");
        Assert.NotNull(result.Questions);
        Assert.All(result.Questions!, q => Assert.DoesNotContain(_token, q.Question));
        Assert.Contains(result.Questions!, q => q.Question.Contains("[REDACTED]"));
        Assert.False(_log.Contains(_token), "no captured log line holds the token");
    }

    [Fact]
    public async Task Run_NonZeroExit_ThrownMessageIsRedacted()
    {
        var executor = Executor(Fixed(1, "out " + _token, "err " + _token));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => executor.ExecuteAsync(Context(), CancellationToken.None));

        Assert.DoesNotContain(_token, ex.Message);
        Assert.Contains("[REDACTED]", ex.Message);
        Assert.False(_log.Contains(_token), "no captured log line holds the token");
    }

    [Fact]
    public async Task Run_RateLimitedStderrWithToken_MessageIsRedacted()
    {
        var executor = Executor(Fixed(1, "", "rate limit hit for " + _token));

        var ex = await Assert.ThrowsAsync<RateLimitException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));

        Assert.DoesNotContain(_token, ex.Message);
    }

    [Fact]
    public async Task Run_TimeoutWithTokenInPartialStderr_MessageIsRedacted()
    {
        // Only the agent run times out; the follow-up docker stop / rm calls (also through this fake) succeed.
        ProcessRunnerDelegate runner = (_, args, _, _, _, _, _, _, _) =>
            args[0] == "run"
                ? throw new TimeoutException("Docker agent timed out after 30s. Partial stderr: leaked " + _token)
                : Task.FromResult((0, "", ""));
        var executor = Executor(runner);

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));

        Assert.DoesNotContain(_token, ex.Message);
        Assert.Contains("[REDACTED]", ex.Message);
        Assert.False(_log.Contains(_token), "no captured log line holds the token");
    }

    [Fact]
    public async Task Run_InactivityTimeoutWithToken_KeepsTheTypeAndRedacts()
    {
        ProcessRunnerDelegate runner = (_, args, _, _, _, _, _, _, _) =>
            args[0] == "run"
                ? throw new InactivityTimeoutException("no output; partial stderr " + _token, 7)
                : Task.FromResult((0, "", ""));
        var executor = Executor(runner);

        var ex = await Assert.ThrowsAsync<InactivityTimeoutException>(
            () => executor.ExecuteAsync(Context(), CancellationToken.None));

        Assert.DoesNotContain(_token, ex.Message);
        Assert.Equal(7, ex.InactivitySeconds);
    }

    [Fact]
    public async Task PerRunValidation_BreakingTheFileBetweenRuns_SecondRunThrowsNamingThePath()
    {
        var calls = 0;
        var executor = Executor(Fixed(0, CompleteStdout("ok"), "", _ => calls++));

        await executor.ExecuteAsync(Context(), CancellationToken.None);
        File.WriteAllText(_tokenFile, $"CLAUDE_CODE_OAUTH_TOKEN={_token}\nANTHROPIC_API_KEY=whatever\n");

        var ex = await Assert.ThrowsAsync<ClaudeTokenUnavailableException>(
            () => executor.ExecuteAsync(Context(), CancellationToken.None));

        Assert.Contains(_tokenFile, ex.Message);
        Assert.DoesNotContain(_token, ex.Message);
        Assert.Equal(1, calls); // docker never started for the second run
    }

    [Fact]
    public async Task PerRunValidation_RotatedTokenIsPickedUpWithoutARestart()
    {
        var seen = new List<string>();
        var executor = Executor(Fixed(0, CompleteStdout("ok"), "", args =>
            seen.Add(File.ReadAllText(args[Array.IndexOf(args, "--env-file") + 1]))));

        await executor.ExecuteAsync(Context(), CancellationToken.None);
        var rotated = "sk-test-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(_tokenFile, $"CLAUDE_CODE_OAUTH_TOKEN={rotated}\n");
        await executor.ExecuteAsync(Context(), CancellationToken.None);

        Assert.Equal($"CLAUDE_CODE_OAUTH_TOKEN={_token}\n", seen[0]);
        Assert.Equal($"CLAUDE_CODE_OAUTH_TOKEN={rotated}\n", seen[1]);
    }

    // A worktree whose .git file needs a temp file, plus an already-cancelled token, makes the mount build
    // throw. In host-login mode that is a warning followed by "no mounts"; in token mode it must stop the run.
    private void MakeMountBuildFail() =>
        File.WriteAllText(Path.Combine(_workspace, ".git"), "gitdir: /repo/.git/worktrees/x\n");

    [Fact]
    public async Task FailClosed_MountBuildFailureInTokenMode_Throws_AndDockerNeverStarts()
    {
        MakeMountBuildFail();
        var calls = 0;
        var executor = Executor(Fixed(0, CompleteStdout("ok"), "", _ => calls++));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => executor.ExecuteAsync(Context(), cts.Token));

        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task FailClosed_FailedTokenModeBuild_LeavesNoSecretsDirectoryBehind()
    {
        MakeMountBuildFail();
        var before = SecretsDirs();
        var executor = Executor(Fixed(0, CompleteStdout("ok"), ""));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => executor.ExecuteAsync(Context(), cts.Token));

        Assert.Equal(before, SecretsDirs());
    }

    private string SecretsRoot => Path.Combine(_dir, "run-secrets");

    private int SecretsDirs() =>
        Directory.Exists(SecretsRoot) ? Directory.GetDirectories(SecretsRoot).Length : 0;

    [Fact]
    public async Task Run_JsonUnicodeEscapeHidingTheToken_IsRedactedAfterParsing()
    {
        // One character of the token written as a JSON escape: the literal pass on stdout cannot see it,
        // parsing restores it, and the decoded-text pass must remove it.
        var hidden = "\\u0073" + _token[1..]; // 's' as s
        var stdout =
            "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"log " + hidden + "\"}]}}\n" +
            "{\"type\":\"result\",\"structured_output\":{\"outcome\":\"NEEDS_INFO\",\"detail\":\"found " + hidden + "\"," +
            "\"questions\":[{\"question\":\"ok " + hidden + "?\",\"options\":[{\"label\":\"" + hidden + "\"," +
            "\"description\":\"d " + hidden + "\"}]}]," +
            "\"section_update\":{\"strategy\":\"replace\",\"content\":\"c " + hidden + "\"}}}";
        var executor = Executor(Fixed(0, stdout, ""));

        var result = await executor.ExecuteAsync(Context(), CancellationToken.None);

        Assert.DoesNotContain(_token, result.Detail);
        Assert.DoesNotContain(_token, result.ConversationLog ?? "");
        Assert.All(result.Questions!, q =>
        {
            Assert.DoesNotContain(_token, q.Question);
            Assert.All(q.Options ?? [], o =>
            {
                Assert.DoesNotContain(_token, o.Label);
                Assert.DoesNotContain(_token, o.Description ?? "");
            });
        });
        Assert.DoesNotContain(_token, result.Section?.Content ?? "");
        Assert.DoesNotContain(_token, result.SectionUpdateJson ?? "");
        Assert.False(_log.Contains(_token), "no captured log line holds the token");
    }

    [Fact]
    public async Task TokenMode_WithoutAMountBuilder_Throws_NeverLaunchesWithoutMounts()
    {
        var calls = 0;
        var executor = new DockerClaudeAgentExecutor(
            Options.Create(new DockerClaudeAgentOptions { ImageName = "x:latest", TimeoutSeconds = 30, TokenFile = _tokenFile, RunSecretsRoot = SecretsRoot }),
            Helpers.TestProject.Key, _log, null, Fixed(0, CompleteStdout("ok"), "", _ => calls++));

        await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));

        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task TokenFileThatIsADirectory_Throws_NotHostLogin()
    {
        var dir = Path.Combine(_dir, "token-is-a-dir");
        Directory.CreateDirectory(dir);
        var calls = 0;
        var executor = new DockerClaudeAgentExecutor(
            Options.Create(new DockerClaudeAgentOptions { ImageName = "x:latest", TimeoutSeconds = 30, TokenFile = dir, RunSecretsRoot = SecretsRoot }),
            Helpers.TestProject.Key, _log,
            new DockerClaudeMountBuilder(NullLogger<DockerClaudeMountBuilder>.Instance),
            Fixed(0, CompleteStdout("ok"), "", _ => calls++));

        await Assert.ThrowsAsync<ClaudeTokenUnavailableException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));

        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task RealChildProcess_PartialStderrWithToken_TimeoutMessageIsRedacted()
    {
        // The real ProcessRunner, a harmless child (pwsh) that writes the fake token to stderr and then
        // sleeps past a short timeout. The timeout message carries the partial stderr.
        var pwsh = FindOnPath(OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh");
        if (pwsh is null) return; // no PowerShell on this machine: nothing to run
        SecretRedactor.Register(_token);
        var script = $"[Console]::Error.WriteLine('partial {_token}'); [Console]::Error.Flush(); Start-Sleep -Seconds 60";

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => ProcessRunner.RunProcessAsync(
            pwsh, ["-NoProfile", "-NonInteractive", "-Command", script], _dir, timeoutSeconds: 8,
            CancellationToken.None, agentName: "test child"));

        Assert.DoesNotContain(_token, ex.Message);
        Assert.Contains("[REDACTED]", ex.Message);
    }

    private static string? FindOnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => { try { return Path.Combine(d, exe); } catch { return ""; } })
            .FirstOrDefault(File.Exists);

    [Fact]
    public async Task HostLoginMode_MountBuildFailure_StillProceedsWithoutMounts()
    {
        MakeMountBuildFail();
        var calls = 0;
        var executor = new DockerClaudeAgentExecutor(
            Options.Create(new DockerClaudeAgentOptions { ImageName = "aiboard-test:latest", TimeoutSeconds = 30, TokenFile = "" }),
            Helpers.TestProject.Key, _log,
            new DockerClaudeMountBuilder(NullLogger<DockerClaudeMountBuilder>.Instance),
            Fixed(0, CompleteStdout("ok"), "", _ => calls++));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await executor.ExecuteAsync(Context(), cts.Token);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task QwenExecutor_NeverGetsAnEnvFile_EvenWhenATokenFileExists()
    {
        var previous = ClaudeTokenFile.DefaultPathOverride;
        ClaudeTokenFile.DefaultPathOverride = _tokenFile;
        try
        {
            string[]? captured = null;
            var qwen = new DockerClaudeQwenAgentExecutor(
                Options.Create(new DockerClaudeQwenAgentOptions { ImageName = "aiboard-cq-test:latest", TimeoutSeconds = 30 }),
                Helpers.TestProject.Key,
                NullLogger<DockerClaudeQwenAgentExecutor>.Instance,
                new DockerClaudeQwenMountBuilder(NullLogger<DockerClaudeQwenMountBuilder>.Instance),
                Fixed(0, CompleteStdout("ok"), "", a => captured = a));

            await qwen.ExecuteAsync(Context(), CancellationToken.None);

            Assert.NotNull(captured);
            Assert.DoesNotContain("--env-file", captured!);
            Assert.DoesNotContain(captured!, a => a.Contains(_token));
        }
        finally
        {
            ClaudeTokenFile.DefaultPathOverride = previous;
        }
    }

    [Fact]
    public async Task QwenMountBuilder_StillWritesDummyCredentials()
    {
        // The shared config helper must leave the Qwen behaviour as it was.
        var builder = new DockerClaudeQwenMountBuilder(NullLogger<DockerClaudeQwenMountBuilder>.Instance);
        await using var ctx = await builder.BuildAsync(_workspace, new DockerClaudeQwenAgentOptions());

        var config = ctx.Mounts.Single(m => m.ContainerPath == DockerClaudeQwenMountBuilder.ClaudeConfigMountPoint);
        var hostDir = config.HostPath.Replace('/', Path.DirectorySeparatorChar);
        Assert.True(File.Exists(Path.Combine(hostDir, "settings.json")));
        Assert.True(File.Exists(Path.Combine(hostDir, "credentials.json")));
        Assert.Contains("hasCompletedOnboarding", File.ReadAllText(Path.Combine(hostDir, "settings.json")));
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<string> _lines = [];
        public bool Contains(string text) { lock (_lines) return _lines.Any(l => l.Contains(text)); }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var line = formatter(state, exception) + (exception is null ? "" : "\n" + exception);
            lock (_lines) _lines.Add(line);
        }
    }
}
