using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>
/// Covers the defensive diagnostics of <see cref="DockerCodexAgentExecutor"/>: loud failure when
/// stdout has no <c>structured_output</c>, the agent_message fallback, stdout-over-exit recovery,
/// stderr hint detection, and effective-policy logging via <c>BuildCodexArgumentList</c>.
/// Ported from the host Codex executor's diagnostics tests when that executor was removed (P3-1b).
/// </summary>
public class DockerCodexAgentExecutorDiagnosticsTests
{
    private static AgentExecutionContext CreateContext(string workspacePath, string systemPromptFile) =>
        new(
            TargetCardId: "42",
            TargetCardTitle: "Test",
            WorkspacePath: workspacePath,
            TaskPrompt: "do a thing",
            SystemPromptFilePath: systemPromptFile,
            Model: "gpt-5.4-mini");

    private static (string Workspace, string SystemPromptFile) NewWorkspace()
    {
        var dir = Path.Combine(Path.GetTempPath(),
            "docker-codex-diag-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var promptFile = Path.Combine(dir, "system.md");
        File.WriteAllText(promptFile, "# System\nTest.");
        return (dir, promptFile);
    }

    private static void CleanupWorkspace(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch { }
    }

    private static DockerCodexAgentExecutor CreateExecutor(
        ProcessRunnerDelegate? runner = null,
        ILogger<DockerCodexAgentExecutor>? logger = null,
        DockerCodexAgentOptions? options = null) =>
        new(
            Options.Create(options ?? new DockerCodexAgentOptions { TimeoutSeconds = 30 }),
            Helpers.TestProject.Key,
            logger ?? NullLogger<DockerCodexAgentExecutor>.Instance,
            mountBuilder: null,
            processRunner: runner);

    private static ProcessRunnerDelegate Returns(int exitCode, string stdout, string stderr) =>
        (exe, args, wd, t, ct, stdin, remove, name, _) => Task.FromResult((exitCode, stdout, stderr));

    private static async Task<AgentResult> RunAsync(int exitCode, string stdout, string stderr = "")
    {
        var (workspace, promptFile) = NewWorkspace();
        try
        {
            return await CreateExecutor(Returns(exitCode, stdout, stderr))
                .ExecuteAsync(CreateContext(workspace, promptFile), CancellationToken.None);
        }
        finally { CleanupWorkspace(workspace); }
    }

    private static async Task<TException> RunThrowsAsync<TException>(
        int exitCode, string stdout, string stderr = "") where TException : Exception
    {
        var (workspace, promptFile) = NewWorkspace();
        try
        {
            return await Assert.ThrowsAsync<TException>(() => CreateExecutor(Returns(exitCode, stdout, stderr))
                .ExecuteAsync(CreateContext(workspace, promptFile), CancellationToken.None));
        }
        finally { CleanupWorkspace(workspace); }
    }

    // ── Loud failure: no structured_output in NDJSON stream ───────────────────

    [Fact]
    public async Task ExecuteAsync_NdjsonWithoutStructuredOutput_ThrowsWithDiagnostic()
    {
        // The common Codex misbehaviour: thread.started plus item.completed events, never a structured outcome.
        var stdout = string.Join('\n',
            """{"type":"thread.started","thread_id":"t-1"}""",
            """{"type":"item.completed","item":{"type":"output_text","text":"Thinking..."}}""",
            """{"type":"item.completed","item":{"type":"output_text","text":"Still thinking."}}""");

        var ex = await RunThrowsAsync<InvalidOperationException>(0, stdout);

        Assert.Contains("no structured_output", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("diagnostic", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_SingleDocumentJsonWithStructuredOutput_Accepted()
    {
        // Some Codex versions emit a single JSON doc instead of NDJSON. Accepted only with structured_output.
        var result = await RunAsync(0, """{"structured_output":{"outcome":"COMPLETE","detail":"ok"}}""");

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal("ok", result.Detail);
    }

    [Fact]
    public async Task ExecuteAsync_RawTextWithCompleteKeyword_ThrowsInsteadOfGuessing()
    {
        // Keyword scanning would silently classify this as COMPLETE. That is the silent success we prevent.
        await RunThrowsAsync<InvalidOperationException>(
            0, "Everything looks COMPLETE here, but this is not structured output.");
    }

    // ── Stdout-over-exit precedence ──────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_NonZeroExitWithParseableStdout_ReturnsParsedResult()
    {
        // Clean structured output but a non-zero exit (a transient network blip in a side request):
        // the parseable stdout wins over the exit code.
        var stdout = string.Join('\n',
            """{"type":"thread.started","thread_id":"t-1"}""",
            """{"type":"item.completed","item":{"type":"agent_message","text":"{\"outcome\":\"COMPLETE\",\"detail\":\"All tests passed.\"}"}}""");
        var stderr = "WARN: Provider request timed out on telemetry channel; main response succeeded.";

        var result = await RunAsync(1, stdout, stderr);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal("All tests passed.", result.Detail);
    }

    [Theory]
    [InlineData(125)]
    [InlineData(126)]
    [InlineData(127)]
    [InlineData(137)]
    public async Task ExecuteAsync_InfrastructureExitCodeWithParseableStdout_StillThrows(int exitCode)
    {
        // Docker daemon and shell-level exit codes bypass the recovery: the output is untrustworthy.
        var stdout = """{"type":"item.completed","item":{"type":"agent_message","text":"{\"outcome\":\"COMPLETE\",\"detail\":\"ok\"}"}}""";

        await RunThrowsAsync<CliInfrastructureException>(exitCode, stdout, "command not found");
    }

    [Fact]
    public async Task ExecuteAsync_NonZeroExitWithUnparseableStdout_ThrowsAsBefore()
    {
        // No recoverable outcome: the recovery must not swallow the failure.
        await RunThrowsAsync<InvalidOperationException>(1, "garbled output not a valid event stream", "fatal error");
    }

    // ── Codex CLI 0.125.0+ agent_message fallback ────────────────────────────

    [Fact]
    public async Task ExecuteAsync_AgentMessageFallback_ParsesLastAgentMessageText()
    {
        // 0.125.0+ no longer emits a top-level structured_output event: the outcome JSON is the text
        // of the final agent_message item.
        var outcomeJson = """{"outcome":"COMPLETE","detail":"All checks passed."}""";
        var stdout = string.Join('\n',
            """{"type":"thread.started","thread_id":"t-1"}""",
            """{"type":"item.completed","item":{"type":"reasoning","text":"Inspecting workspace"}}""",
            """{"type":"item.completed","item":{"type":"agent_message","text":""" +
            System.Text.Json.JsonSerializer.Serialize(outcomeJson) + "}}",
            """{"type":"turn.completed","usage":{"input_tokens":42}}""");

        var result = await RunAsync(0, stdout);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal("All checks passed.", result.Detail);
    }

    [Fact]
    public async Task ExecuteAsync_AgentMessageFallback_LastWinsOverEarlier()
    {
        var earlyJson = """{"outcome":"NEEDS_INFO","detail":"Wait, what?"}""";
        var finalJson = """{"outcome":"COMPLETE","detail":"Got it."}""";
        var stdout = string.Join('\n',
            """{"type":"thread.started","thread_id":"t-1"}""",
            """{"type":"item.completed","item":{"type":"agent_message","text":""" +
            System.Text.Json.JsonSerializer.Serialize(earlyJson) + "}}",
            """{"type":"item.completed","item":{"type":"agent_message","text":""" +
            System.Text.Json.JsonSerializer.Serialize(finalJson) + "}}");

        var result = await RunAsync(0, stdout);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal("Got it.", result.Detail);
    }

    [Fact]
    public async Task ExecuteAsync_LegacyStructuredOutputEvent_StillTakesPrecedence()
    {
        var stdout = string.Join('\n',
            """{"type":"thread.started","thread_id":"t-1"}""",
            """{"type":"result","structured_output":{"outcome":"COMPLETE","detail":"legacy wins"}}""",
            """{"type":"item.completed","item":{"type":"agent_message","text":"{\"outcome\":\"ERROR\",\"detail\":\"new path\"}"}}""");

        var result = await RunAsync(0, stdout);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal("legacy wins", result.Detail);
    }

    [Fact]
    public async Task ExecuteAsync_AgentMessageWithMalformedJson_ThrowsLoudly()
    {
        var stdout = string.Join('\n',
            """{"type":"thread.started","thread_id":"t-1"}""",
            """{"type":"item.completed","item":{"type":"agent_message","text":"This is just markdown prose, no JSON."}}""");

        var ex = await RunThrowsAsync<InvalidOperationException>(0, stdout);

        Assert.Contains("no structured_output", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_AgentMessageWithFencedJson_ParsesCorrectly()
    {
        var fencedText = "```json\n{\"outcome\":\"COMPLETE\",\"detail\":\"ok\"}\n```";
        var stdout = string.Join('\n',
            """{"type":"thread.started","thread_id":"t-1"}""",
            """{"type":"item.completed","item":{"type":"agent_message","text":""" +
            System.Text.Json.JsonSerializer.Serialize(fencedText) + "}}");

        var result = await RunAsync(0, stdout);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal("ok", result.Detail);
    }

    // ── Stderr hint detection surfaces in the thrown exception ────────────────

    [Theory]
    [InlineData("OPENAI_API_KEY is not set", "Auth")]
    [InlineData("Error: invalid_api_key: The API key provided is invalid.", "Auth")]
    [InlineData("HTTP 401 Unauthorized from api.openai.com", "Auth")]
    [InlineData("model_not_found: 'o1-preview'", "Model")]
    [InlineData("error: unrecognized subcommand 'exec'", "VersionDrift")]
    [InlineData("error: unexpected argument '--output-schema'", "VersionDrift")]
    [InlineData("sandbox policy prevents writes to /etc", "Sandbox")]
    [InlineData("Failed to connect to api.openai.com", "Network")]
    public async Task ExecuteAsync_StderrMatchesKnownSignature_HintIncludedInException(
        string stderr, string expectedCategory)
    {
        var ex = await RunThrowsAsync<InvalidOperationException>(1, "", stderr);

        Assert.Contains("[Hint]", ex.Message);
        Assert.Contains(expectedCategory, ex.Message);
    }

    [Fact]
    public async Task ExecuteAsync_ExceptionIncludesStderrBeyond500Chars()
    {
        // The stderr cap in exception messages is 4000 chars, so the real signal is not lost.
        var longStderr = new string('a', 600) + "REAL_ERROR_MARKER" + new string('b', 1000);

        var ex = await RunThrowsAsync<InvalidOperationException>(1, "", longStderr);

        Assert.Contains("REAL_ERROR_MARKER", ex.Message);
    }

    // ── Effective-policy logging ──────────────────────────────────────────────

    private static AgentExecutionContext PolicyContext(IReadOnlyDictionary<string, string>? providerParams = null) =>
        new(
            TargetCardId: "1", TargetCardTitle: "T",
            WorkspacePath: "/tmp", TaskPrompt: "p",
            SystemPromptFilePath: "/tmp/s.md", Model: "gpt-5.4-mini",
            ProviderParams: providerParams);

    [Fact]
    public void BuildCodexArgumentList_LogsEffectivePolicyAtInfo()
    {
        var logger = new CapturingLogger<DockerCodexAgentExecutor>();
        var executor = CreateExecutor(logger: logger, options: new DockerCodexAgentOptions
        {
            Yolo = false, FullAuto = true, Sandbox = "workspace-write",
        });

        executor.BuildCodexArgumentList(PolicyContext(), "/tmp/schema.json");

        Assert.Contains(logger.Messages,
            m => m.Contains("Codex effective policy", StringComparison.OrdinalIgnoreCase)
                 && m.Contains("fullAuto=True", StringComparison.OrdinalIgnoreCase)
                 && m.Contains("sandbox=workspace-write", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BuildCodexArgumentList_LogsProviderParamsOverrideSource()
    {
        var logger = new CapturingLogger<DockerCodexAgentExecutor>();
        var executor = CreateExecutor(logger: logger, options: new DockerCodexAgentOptions
        {
            Yolo = false, FullAuto = true,
        });

        executor.BuildCodexArgumentList(
            PolicyContext(new Dictionary<string, string> { ["sandbox"] = "danger-full-access" }),
            "/tmp/schema.json");

        Assert.Contains(logger.Messages,
            m => m.Contains("sandbox=danger-full-access (providerParams)", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BuildCodexArgumentList_LogsFullAutoAsSandboxSource()
    {
        var logger = new CapturingLogger<DockerCodexAgentExecutor>();
        var executor = CreateExecutor(logger: logger, options: new DockerCodexAgentOptions
        {
            Yolo = false, FullAuto = true,
        });

        executor.BuildCodexArgumentList(PolicyContext(), "/tmp/schema.json");

        Assert.Contains(logger.Messages,
            m => m.Contains("sandbox=workspace-write (fullAuto/config)", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BuildCodexArgumentList_YoloWithConflictingFlags_WarnsAboutIneffectiveFlags()
    {
        var logger = new CapturingLogger<DockerCodexAgentExecutor>();
        var executor = CreateExecutor(logger: logger, options: new DockerCodexAgentOptions
        {
            Yolo = true, FullAuto = true, Sandbox = "workspace-write",
        });

        executor.BuildCodexArgumentList(PolicyContext(), "/tmp/schema.json");

        Assert.Contains(logger.Messages,
            m => m.Contains("yolo is enabled", StringComparison.OrdinalIgnoreCase)
                 && m.Contains("have no effect", StringComparison.OrdinalIgnoreCase));
    }

    // ── Minimal capturing logger for Info/Warning assertions ──────────────────

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = new();

        IDisposable? ILogger.BeginScope<TState>(TState state) => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
        }
    }
}
