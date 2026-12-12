using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskBoard.RunTokens;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>
/// The Docker Claude executor and the model gateway (P3-b): the container gets a signed run token and the gateway
/// address, never a login or the real token; argv shape, redaction, per-run key, fail closed, gateway errors.
/// A fake process runner stands in for docker.
/// </summary>
public class DockerClaudeAgentExecutorTokenTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tokexec-" + Guid.NewGuid().ToString("N"));
    private readonly string _workspace;
    private readonly CapturingLogger<DockerClaudeAgentExecutor> _log = new();

    public DockerClaudeAgentExecutorTokenTests()
    {
        _workspace = Path.Combine(_dir, "ws");
        Directory.CreateDirectory(_workspace);
        File.WriteAllText(Path.Combine(_workspace, "system.md"), "# System");
        DockerClaudeAgentExecutor.ResetGatewayRetries();
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private AgentExecutionContext Context() => new(
        TargetCardId: "42", TargetCardTitle: "Test", WorkspacePath: _workspace, TaskPrompt: "do the thing",
        SystemPromptFilePath: Path.Combine(_workspace, "system.md"), Model: "claude-sonnet-4-6");

    private DockerClaudeAgentExecutor Executor(
        ProcessRunnerDelegate runner, ModelGatewayOptions? gateway = null, IEgressCheck? egress = null, int timeoutSeconds = 30) =>
        new(Options.Create(new DockerClaudeAgentOptions
            {
                ImageName = "aiboard-test:latest",
                TimeoutSeconds = timeoutSeconds,
                RunSecretsRoot = SecretsRoot, // private: never the real %LOCALAPPDATA% staging root
            }),
            Helpers.TestProject.Key, _log,
            new DockerClaudeMountBuilder(NullLogger<DockerClaudeMountBuilder>.Instance), runner, egress,
            Options.Create(gateway ?? new ModelGatewayOptions()));

    private static string CompleteStdout(string detail) =>
        "{\"type\":\"result\",\"structured_output\":{\"outcome\":\"COMPLETE\",\"detail\":\"" + detail + "\"}}";

    private static ProcessRunnerDelegate Fixed(int exit, string stdout, string stderr, Action<string[]>? onArgs = null) =>
        (exe, args, wd, timeout, ct, stdin, remove, name, inactivity) =>
        {
            onArgs?.Invoke(args);
            return Task.FromResult((exit, stdout, stderr));
        };

    private static string EnvFileOf(string[] args) => args[Array.IndexOf(args, "--env-file") + 1];

    /// <summary>The run token the executor issued, read from the env file docker would read.</summary>
    private static string RunTokenOf(string[] args) =>
        File.ReadAllLines(EnvFileOf(args)).First(l => l.StartsWith("CLAUDE_CODE_OAUTH_TOKEN=", StringComparison.Ordinal))[24..];

    /// <summary>A runner whose answer depends on the run token of that run (the token is unknown in advance).</summary>
    private static ProcessRunnerDelegate WithToken(Func<string, (int Exit, string Stdout, string Stderr)> reply, Action<string[], string>? seen = null) =>
        (exe, args, wd, timeout, ct, stdin, remove, name, inactivity) =>
        {
            if (args[0] != "run") return Task.FromResult((0, "", ""));
            var token = RunTokenOf(args);
            seen?.Invoke(args, token);
            return Task.FromResult(reply(token));
        };

    private static ProcessRunnerDelegate ThrowingWithToken(Func<string, Exception> make) =>
        (exe, args, wd, timeout, ct, stdin, remove, name, inactivity) =>
            args[0] == "run" ? throw make(RunTokenOf(args)) : Task.FromResult((0, "", ""));

    private static byte[] CurrentKey() => RunTokenKeyFile.Read(ModelGatewayKey.DefaultPath());

    // ── what the container gets ──

    [Fact]
    public async Task Run_PassesAnEnvFileWithASignedRunToken_AndTheGatewayAddress()
    {
        string[]? captured = null;
        string? envFileContent = null;
        var executor = Executor(Fixed(0, CompleteStdout("ok"), "", args =>
        {
            captured = args;
            envFileContent = File.ReadAllText(EnvFileOf(args)); // docker reads it while the run is live
        }));

        var result = await executor.ExecuteAsync(Context(), CancellationToken.None);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        var flag = Array.IndexOf(captured!, "--env-file");
        Assert.True(flag >= 0, "argv has --env-file");
        Assert.True(flag < Array.IndexOf(captured!, "aiboard-test:latest"), "--env-file comes before the image");
        var lines = envFileContent!.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.StartsWith("CLAUDE_CODE_OAUTH_TOKEN=aiboard1.", lines[0]);
        Assert.Equal("ANTHROPIC_BASE_URL=http://model-gw:8080", lines[1]);
    }

    [Fact]
    public async Task RunToken_IsSignedForTheModelGateway_AndNamesTheRun()
    {
        string[]? captured = null;
        string? token = null;
        var executor = Executor(WithToken(_ => (0, CompleteStdout("ok"), ""), (args, t) => { captured = args; token = t; }), timeoutSeconds: 600);
        var before = DateTimeOffset.UtcNow;

        await executor.ExecuteAsync(Context(), CancellationToken.None);

        var verdict = RunToken.Verify(CurrentKey(), token, RunClaims.ModelAudience, DateTimeOffset.UtcNow);
        Assert.True(verdict.Ok, verdict.Reason);
        var claims = verdict.Claims!;
        Assert.Equal("claude", claims.Provider);
        Assert.Equal(42, claims.Card);
        Assert.Equal(Helpers.TestProject.Key.Id, claims.Project);
        Assert.Equal(captured![Array.IndexOf(captured, "--name") + 1], claims.Run);
        // Expires with the run: the hard timeout plus ten minutes.
        Assert.InRange(claims.Exp, before.AddSeconds(600 + 590), DateTimeOffset.UtcNow.AddSeconds(600 + 610));
        // Useless at the tool gateway.
        Assert.Equal(RunToken.WrongAudience, RunToken.Verify(CurrentKey(), token, RunClaims.ToolsAudience, DateTimeOffset.UtcNow).Reason);
    }

    [Fact]
    public async Task Run_NeverTheTokenOnTheCommandLine_NorInLogs()
    {
        string[]? captured = null;
        string? token = null;
        var executor = Executor(WithToken(_ => (0, CompleteStdout("ok"), ""), (args, t) => { captured = args; token = t; }));

        await executor.ExecuteAsync(Context(), CancellationToken.None);

        Assert.DoesNotContain(captured!, a => a.Contains(token!));
        Assert.DoesNotContain(captured!, a => a.StartsWith("ANTHROPIC_BASE_URL", StringComparison.Ordinal));
        Assert.False(_log.Contains(token!), "no log line holds the run token");
    }

    [Fact]
    public async Task Run_NoHostCredentialMounts_NoRealToken()
    {
        string[]? captured = null;
        string? envFileContent = null;
        var executor = Executor(Fixed(0, CompleteStdout("ok"), "", a =>
        {
            captured = a;
            envFileContent = File.ReadAllText(EnvFileOf(a));
        }));

        await executor.ExecuteAsync(Context(), CancellationToken.None);

        Assert.DoesNotContain(captured!, a => a.Contains(".claude.json"));
        Assert.DoesNotContain(captured!, a => a.Contains(TestAssemblyInit.FixtureDir));
        // The real token file is read at startup only; its value is in no argument and not in the env file.
        var realToken = File.ReadAllText(ClaudeTokenFile.DefaultPath()).Split('=', 2)[1].Trim();
        Assert.DoesNotContain(captured!, a => a.Contains(realToken));
        Assert.DoesNotContain(realToken, envFileContent!);
    }

    [Fact]
    public async Task Run_EnvFileIsDeletedAfterTheRun()
    {
        string? envFile = null;
        var executor = Executor(Fixed(0, CompleteStdout("ok"), "", args => envFile = EnvFileOf(args)));

        await executor.ExecuteAsync(Context(), CancellationToken.None);

        Assert.NotNull(envFile);
        Assert.False(File.Exists(envFile));
    }

    [Fact]
    public async Task Run_HasNoDockerSocketAndNoHostMountsBeyondTheWorkspaceAndPrompts()
    {
        string[]? captured = null;
        var executor = Executor(Fixed(0, CompleteStdout("ok"), "", a => captured = a));

        await executor.ExecuteAsync(Context(), CancellationToken.None);

        Assert.DoesNotContain(captured!, a => a.Contains("docker.sock"));
        Assert.DoesNotContain(captured!, a => a.Contains(".aiboard") && a.Contains(":/"));
    }

    // ── redaction of the run token ──

    [Fact]
    public async Task Run_TokenInStdoutAndStderr_IsRedactedInResultAndLogs()
    {
        string? token = null;
        var executor = Executor(WithToken(t =>
        {
            token = t;
            var stdout =
                "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"my token is " + t + "\"}]}}\n" +
                "{\"type\":\"result\",\"structured_output\":{\"outcome\":\"NEEDS_INFO\",\"detail\":\"found " + t + "\"," +
                "\"questions\":[{\"question\":\"Is " + t + " ok?\"}]}}";
            return (0, stdout, "warning " + t);
        }));

        var result = await executor.ExecuteAsync(Context(), CancellationToken.None);

        Assert.Contains("[REDACTED]", result.Detail);
        Assert.DoesNotContain(token!, result.Detail);
        Assert.DoesNotContain(token!, result.ConversationLog ?? "");
        Assert.NotNull(result.Questions);
        Assert.All(result.Questions!, q => Assert.DoesNotContain(token!, q.Question));
        Assert.Contains(result.Questions!, q => q.Question.Contains("[REDACTED]"));
        Assert.False(_log.Contains(token!), "no captured log line holds the token");
    }

    [Fact]
    public async Task Run_NonZeroExit_ThrownMessageIsRedacted()
    {
        string? token = null;
        var executor = Executor(WithToken(t => { token = t; return (1, "out " + t, "err " + t); }));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => executor.ExecuteAsync(Context(), CancellationToken.None));

        Assert.DoesNotContain(token!, ex.Message);
        Assert.Contains("[REDACTED]", ex.Message);
        Assert.False(_log.Contains(token!), "no captured log line holds the token");
    }

    [Fact]
    public async Task Run_RateLimitedStderrWithToken_MessageIsRedacted()
    {
        string? token = null;
        var executor = Executor(WithToken(t => { token = t; return (1, "", "rate limit hit for " + t); }));

        var ex = await Assert.ThrowsAsync<RateLimitException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));

        Assert.DoesNotContain(token!, ex.Message);
    }

    [Fact]
    public async Task Run_TimeoutWithTokenInPartialStderr_MessageIsRedacted()
    {
        string? token = null;
        var executor = Executor(ThrowingWithToken(t =>
        {
            token = t;
            return new TimeoutException("Docker agent timed out after 30s. Partial stderr: leaked " + t);
        }));

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));

        Assert.DoesNotContain(token!, ex.Message);
        Assert.Contains("[REDACTED]", ex.Message);
        Assert.False(_log.Contains(token!), "no captured log line holds the token");
    }

    [Fact]
    public async Task Run_InactivityTimeoutWithToken_KeepsTheTypeAndRedacts()
    {
        string? token = null;
        var executor = Executor(ThrowingWithToken(t =>
        {
            token = t;
            return new InactivityTimeoutException("no output; partial stderr " + t, 7);
        }));

        var ex = await Assert.ThrowsAsync<InactivityTimeoutException>(
            () => executor.ExecuteAsync(Context(), CancellationToken.None));

        Assert.DoesNotContain(token!, ex.Message);
        Assert.Equal(7, ex.InactivitySeconds);
    }

    [Fact]
    public async Task Run_JsonUnicodeEscapeHidingTheToken_IsRedactedAfterParsing()
    {
        // One character of the token written as a JSON escape: the literal pass on stdout cannot see it,
        // parsing restores it, and the decoded-text pass must remove it.
        string? token = null;
        var executor = Executor(WithToken(t =>
        {
            token = t;
            var hidden = "\\u0061" + t[1..]; // 'a' as a
            var stdout =
                "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"log " + hidden + "\"}]}}\n" +
                "{\"type\":\"result\",\"structured_output\":{\"outcome\":\"NEEDS_INFO\",\"detail\":\"found " + hidden + "\"," +
                "\"questions\":[{\"question\":\"ok " + hidden + "?\",\"options\":[{\"label\":\"" + hidden + "\"," +
                "\"description\":\"d " + hidden + "\"}]}]," +
                "\"section_update\":{\"strategy\":\"replace\",\"content\":\"c " + hidden + "\"}}}";
            return (0, stdout, "");
        }));

        var result = await executor.ExecuteAsync(Context(), CancellationToken.None);

        Assert.DoesNotContain(token!, result.Detail);
        Assert.DoesNotContain(token!, result.ConversationLog ?? "");
        Assert.All(result.Questions!, q =>
        {
            Assert.DoesNotContain(token!, q.Question);
            Assert.All(q.Options ?? [], o =>
            {
                Assert.DoesNotContain(token!, o.Label);
                Assert.DoesNotContain(token!, o.Description ?? "");
            });
        });
        Assert.DoesNotContain(token!, result.Section?.Content ?? "");
        Assert.DoesNotContain(token!, result.SectionUpdateJson ?? "");
        Assert.False(_log.Contains(token!), "no captured log line holds the token");
    }

    // ── the key: per run, fail closed ──

    private string WriteKey(string name, string? content = null)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content ?? RunTokenKeyFile.Generate());
        return path;
    }

    [Fact]
    public async Task Key_RotatedBetweenRuns_IsPickedUpWithoutARestart()
    {
        var keyPath = WriteKey("rot.key");
        var gateway = new ModelGatewayOptions { KeyFile = keyPath };
        var tokens = new List<string>();
        var executor = Executor(WithToken(_ => (0, CompleteStdout("ok"), ""), (_, t) => tokens.Add(t)), gateway);

        await executor.ExecuteAsync(Context(), CancellationToken.None);
        var firstKey = RunTokenKeyFile.Read(keyPath);
        File.WriteAllText(keyPath, RunTokenKeyFile.Generate());
        var secondKey = RunTokenKeyFile.Read(keyPath);
        await executor.ExecuteAsync(Context(), CancellationToken.None);

        Assert.True(RunToken.Verify(firstKey, tokens[0], RunClaims.ModelAudience, DateTimeOffset.UtcNow).Ok);
        Assert.False(RunToken.Verify(firstKey, tokens[1], RunClaims.ModelAudience, DateTimeOffset.UtcNow).Ok);
        Assert.True(RunToken.Verify(secondKey, tokens[1], RunClaims.ModelAudience, DateTimeOffset.UtcNow).Ok);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("short")]
    [InlineData("newline")]
    [InlineData("directory")]
    public async Task Key_Unusable_Throws_NamingThePath_AndDockerNeverStarts(string kind)
    {
        var path = kind switch
        {
            "missing" => Path.Combine(_dir, "nope.key"),
            "short" => WriteKey("short.key", "abc"),
            "newline" => WriteKey("nl.key", RunTokenKeyFile.Generate() + "\n"),
            _ => Directory.CreateDirectory(Path.Combine(_dir, "a-dir")).FullName,
        };
        var calls = 0;
        var executor = Executor(Fixed(0, CompleteStdout("ok"), "", _ => calls++), new ModelGatewayOptions { KeyFile = path });

        var ex = await Assert.ThrowsAsync<ModelGatewayUnavailableException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));

        Assert.Contains(path, ex.Message);
        Assert.IsAssignableFrom<AgentEnvironmentUnavailableException>(ex);
        Assert.Equal(0, calls);
    }

    // A worktree whose .git file needs a temp file, plus an already-cancelled token, makes the mount build throw.
    private void MakeMountBuildFail() =>
        File.WriteAllText(Path.Combine(_workspace, ".git"), "gitdir: /repo/.git/worktrees/x\n");

    [Fact]
    public async Task FailClosed_MountBuildFailure_Throws_AndDockerNeverStarts()
    {
        MakeMountBuildFail();
        var calls = 0;
        var executor = Executor(Fixed(0, CompleteStdout("ok"), "", _ => calls++));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.ExecuteAsync(Context(), cts.Token));

        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task FailClosed_FailedBuild_LeavesNoSecretsDirectoryBehind()
    {
        MakeMountBuildFail();
        var before = SecretsDirs();
        var executor = Executor(Fixed(0, CompleteStdout("ok"), ""));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.ExecuteAsync(Context(), cts.Token));

        Assert.Equal(before, SecretsDirs());
    }

    private string SecretsRoot => Path.Combine(_dir, "run-secrets");

    private int SecretsDirs() =>
        Directory.Exists(SecretsRoot) ? Directory.GetDirectories(SecretsRoot).Length : 0;

    [Fact]
    public async Task WithoutAMountBuilder_Throws_NeverLaunchesWithoutMounts()
    {
        var calls = 0;
        var executor = new DockerClaudeAgentExecutor(
            Options.Create(new DockerClaudeAgentOptions { ImageName = "x:latest", TimeoutSeconds = 30, RunSecretsRoot = SecretsRoot }),
            Helpers.TestProject.Key, _log, null, Fixed(0, CompleteStdout("ok"), "", _ => calls++));

        await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));

        Assert.Equal(0, calls);
    }

    // ── the gateway must be up ──

    private sealed class GatewayDown : IEgressCheck
    {
        public Task EnsureAsync(bool needsLlmNet, CancellationToken ct) => Task.CompletedTask;
        public Task EnsureModelGatewayAsync(CancellationToken ct) => throw new EgressUnavailableException("the model gateway is not running");
    }

    [Fact]
    public async Task GatewayCheckFailure_StopsTheRun_BeforeDockerStarts()
    {
        var calls = 0;
        var executor = Executor(Fixed(0, CompleteStdout("ok"), "", _ => calls++), egress: new GatewayDown());

        await Assert.ThrowsAsync<EgressUnavailableException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));

        Assert.Equal(0, calls);
    }

    // ── the gateway's own errors ──

    private const string Gw401 = "API Error: 401 {\"type\":\"error\",\"error\":{\"type\":\"aiboard_gateway\",\"message\":\"unauthorized: expired\"}}";
    private const string Gw503 = "API Error: 503 {\"type\":\"error\",\"error\":{\"type\":\"aiboard_gateway\",\"message\":\"the model gateway has no usable Claude token or signing key\"}}";
    private const string Gw502 = "API Error: 502 {\"type\":\"error\",\"error\":{\"type\":\"aiboard_gateway\",\"message\":\"the upstream request failed (HttpRequestException)\"}}";
    private const string Gw403 = "API Error: 403 {\"type\":\"error\",\"error\":{\"type\":\"aiboard_gateway\",\"message\":\"top-level field 'mcp_servers' is not allowed\"}}";

    [Theory]
    [InlineData(Gw401)]
    [InlineData(Gw503)]
    [InlineData(Gw502)]
    public async Task GatewayUnavailable_401_502_503_StayInTheColumn_AsAnEnvironmentProblem(string stderr)
    {
        var executor = Executor(Fixed(1, "", stderr));

        var ex = await Assert.ThrowsAsync<ModelGatewayUnavailableException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));

        Assert.IsAssignableFrom<AgentEnvironmentUnavailableException>(ex);
        Assert.Contains("egress-proxy.ps1", ex.Message);
    }

    [Fact]
    public async Task GatewayErrorInsideStreamJson_WithEscapedQuotes_IsRecognised()
    {
        var stdout = "{\"type\":\"result\",\"is_error\":true,\"result\":\"" + Gw401.Replace("\"", "\\\"") + "\"}";
        var executor = Executor(Fixed(1, stdout, ""));

        await Assert.ThrowsAsync<ModelGatewayUnavailableException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));
    }

    [Fact]
    public async Task GatewayRefusal_403_IsAnInBandError_NamingTheField()
    {
        var executor = Executor(Fixed(1, "", Gw403));

        var result = await executor.ExecuteAsync(Context(), CancellationToken.None);

        Assert.Equal(AgentOutcome.ERROR, result.Outcome);
        Assert.Contains("mcp_servers", result.Detail);
    }

    [Fact]
    public async Task GatewayMessageWithoutAStatus_IsMappedFromItsText()
    {
        var bare = "{\"type\":\"error\",\"error\":{\"type\":\"aiboard_gateway\",\"message\":\"unauthorized: bad-signature\"}}";
        var executor = Executor(Fixed(1, "", bare));

        await Assert.ThrowsAsync<ModelGatewayUnavailableException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));
    }

    [Fact]
    public async Task AgentEchoingTheMarker_InAToolResultOrAssistantText_IsNotAGatewayError()
    {
        // An agent can print anything, including this repo's own source: only the CLI's own error surfaces count.
        var echo = Gw401.Replace("\"", "\\\"");
        var stdout =
            "{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"t\",\"content\":\"" + echo + "\"}]}}\n" +
            "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"" + echo + "\"}]}}\n" +
            "{\"type\":\"result\",\"is_error\":false,\"result\":\"" + echo + "\"}";
        var executor = Executor(Fixed(1, stdout, "plain failure"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));

        Assert.IsNotType<ModelGatewayUnavailableException>(ex);
    }

    [Fact]
    public async Task CliApiErrorMessageEvent_IsAGatewayError()
    {
        var stdout = "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"Failed to authenticate. " +
                     Gw401.Replace("\"", "\\\"") + "\"}]},\"is_api_error_message\":true,\"api_error_status\":401}";
        var executor = Executor(Fixed(1, stdout, ""));

        await Assert.ThrowsAsync<ModelGatewayUnavailableException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));
    }

    [Fact]
    public async Task GatewayUnavailable_ThreeInARow_ThenTheOrdinaryErrorPath()
    {
        var executor = Executor(Fixed(1, "", Gw503));
        for (var i = 0; i < DockerClaudeAgentExecutor.MaxConsecutiveGatewayRetries; i++)
            await Assert.ThrowsAsync<ModelGatewayUnavailableException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));

        Assert.IsNotType<ModelGatewayUnavailableException>(ex);
        Assert.IsNotAssignableFrom<AgentEnvironmentUnavailableException>(ex);
        Assert.Contains("in a row", ex.Message);
        // The streak starts over after giving up.
        await Assert.ThrowsAsync<ModelGatewayUnavailableException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));
    }

    [Fact]
    public async Task AGoodRun_EndsTheStreak()
    {
        var bad = Executor(Fixed(1, "", Gw503));
        var good = Executor(Fixed(0, CompleteStdout("ok"), ""));
        for (var i = 0; i < 2; i++)
            await Assert.ThrowsAsync<ModelGatewayUnavailableException>(() => bad.ExecuteAsync(Context(), CancellationToken.None));
        await good.ExecuteAsync(Context(), CancellationToken.None);

        // Three more are all still "retry later": the streak began again.
        for (var i = 0; i < DockerClaudeAgentExecutor.MaxConsecutiveGatewayRetries; i++)
            await Assert.ThrowsAsync<ModelGatewayUnavailableException>(() => bad.ExecuteAsync(Context(), CancellationToken.None));
    }

    [Fact]
    public async Task OrdinaryFailures_AreNotMistakenForGatewayErrors()
    {
        var executor = Executor(Fixed(1, "", "API Error: 500 {\"type\":\"error\",\"error\":{\"type\":\"api_error\",\"message\":\"x\"}}"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));

        Assert.IsNotType<ModelGatewayUnavailableException>(ex);
    }

    // ── a real child process: the timeout message carries partial stderr ──

    [Fact]
    public async Task RealChildProcess_PartialStderrWithSecret_TimeoutMessageIsRedacted()
    {
        // The real ProcessRunner, a harmless child (pwsh) that writes a registered secret to stderr and then
        // sleeps past a short timeout. The timeout message carries the partial stderr.
        var pwsh = FindOnPath(OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh");
        if (pwsh is null) return; // no PowerShell on this machine: nothing to run
        var secret = "run-secret-" + Guid.NewGuid().ToString("N");
        SecretRedactor.Register(secret);
        var script = $"[Console]::Error.WriteLine('partial {secret}'); [Console]::Error.Flush(); Start-Sleep -Seconds 60";

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => ProcessRunner.RunProcessAsync(
            pwsh, ["-NoProfile", "-NonInteractive", "-Command", script], _dir, timeoutSeconds: 8,
            CancellationToken.None, agentName: "test child"));

        Assert.DoesNotContain(secret, ex.Message);
        Assert.Contains("[REDACTED]", ex.Message);
    }

    private static string? FindOnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => { try { return Path.Combine(d, exe); } catch { return ""; } })
            .FirstOrDefault(File.Exists);

    // ── P3-6: every executor runs on the slot it leased, and refuses to run without a slot source ──

    private sealed class FakeSlots(string network) : INetworkSlots
    {
        public int Leased, Released;
        private readonly string _network = network;
        public Task<INetworkSlotLease> LeaseAsync(CancellationToken ct)
        {
            Leased++;
            return Task.FromResult<INetworkSlotLease>(new Lease(this));
        }

        private sealed class Lease(FakeSlots owner) : INetworkSlotLease
        {
            public string Network => owner._network;
            public ValueTask DisposeAsync() { owner.Released++; return ValueTask.CompletedTask; }
        }
    }

    public enum Kind { Claude, Qwen, Codex }

    /// <summary>One executor of the kind, a recording runner, and the slot source / refusal setting under test.</summary>
    private Task<(string[]? Run, int Calls)> RunAsync(Kind kind, INetworkSlots? slots, bool? allowUnleased)
    {
        string[]? run = null;
        var calls = 0;
        var runner = Fixed(0, kind == Kind.Codex ? "{\"type\":\"turn.completed\",\"structured_output\":{\"outcome\":\"COMPLETE\",\"detail\":\"ok\"}}" : CompleteStdout("ok"), "",
            a => { calls++; if (a.Length > 0 && a[0] == "run") run = a; });
        IAgentExecutor executor = kind switch
        {
            Kind.Claude => new DockerClaudeAgentExecutor(
                Options.Create(new DockerClaudeAgentOptions { ImageName = "aiboard-test:latest", TimeoutSeconds = 30, RunSecretsRoot = SecretsRoot }),
                Helpers.TestProject.Key, _log, new DockerClaudeMountBuilder(NullLogger<DockerClaudeMountBuilder>.Instance), runner, null,
                Options.Create(new ModelGatewayOptions()), null, slots, allowUnleased),
            Kind.Qwen => new DockerClaudeQwenAgentExecutor(
                Options.Create(new DockerClaudeQwenAgentOptions { ImageName = "aiboard-cq-test:latest", TimeoutSeconds = 30 }),
                Helpers.TestProject.Key, NullLogger<DockerClaudeQwenAgentExecutor>.Instance,
                new DockerClaudeQwenMountBuilder(NullLogger<DockerClaudeQwenMountBuilder>.Instance), runner, null, slots, allowUnleased),
            _ => new DockerCodexAgentExecutor(
                Options.Create(new DockerCodexAgentOptions { TimeoutSeconds = 30 }),
                Helpers.TestProject.Key, NullLogger<DockerCodexAgentExecutor>.Instance, null, runner, null, slots, allowUnleased),
        };
        return Task.Run(async () =>
        {
            try { await executor.ExecuteAsync(Context(), CancellationToken.None); }
            catch (InvalidOperationException) when (slots is null && allowUnleased == false) { /* the refusal under test */ }
            return (run, calls);
        });
    }

    [Theory]
    [InlineData(Kind.Claude)]
    [InlineData(Kind.Qwen)]
    [InlineData(Kind.Codex)]
    public async Task EveryExecutor_RunsOnTheLeasedSlot_NeverTheSharedNetwork_AndReleasesAfterwards(Kind kind)
    {
        var slots = new FakeSlots("aiboard-slot-09");

        var (run, _) = await RunAsync(kind, slots, allowUnleased: false);

        Assert.NotNull(run);
        var network = run![Array.IndexOf(run, "--network") + 1];
        Assert.Equal("aiboard-slot-09", network);
        Assert.NotEqual(AgentRunProfile.AgentsNetwork, network);
        Assert.Single(run, "--network");
        Assert.Equal(1, slots.Leased);
        Assert.Equal(1, slots.Released);
    }

    [Theory]
    [InlineData(Kind.Claude)]
    [InlineData(Kind.Qwen)]
    [InlineData(Kind.Codex)]
    public async Task EveryExecutor_WithoutASlotSource_RefusesToRun_AndStartsNothing(Kind kind)
    {
        var (run, calls) = await RunAsync(kind, null, allowUnleased: false);

        Assert.Null(run);
        Assert.Equal(0, calls);
    }

    // ── the other Claude-family executor is untouched ──

    [Fact]
    public async Task QwenExecutor_NeverGetsAnEnvFile()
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
        Assert.DoesNotContain(captured!, a => a.Contains("model-gw"));
    }

    [Fact]
    public async Task QwenMountBuilder_StillWritesDummyCredentials()
    {
        // The shared config helper must leave the Qwen behaviour as it was.
        var builder = new DockerClaudeQwenMountBuilder(NullLogger<DockerClaudeQwenMountBuilder>.Instance);
        await using var ctx = await builder.BuildAsync(_workspace, new DockerClaudeQwenAgentOptions());

        var config = ctx.Mounts.Single(m => m.ContainerPath == DockerClaudeQwenMountBuilder.ClaudeConfigMountPoint + "/settings.json");
        var hostDir = Path.GetDirectoryName(config.HostPath.Replace('/', Path.DirectorySeparatorChar))!;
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
