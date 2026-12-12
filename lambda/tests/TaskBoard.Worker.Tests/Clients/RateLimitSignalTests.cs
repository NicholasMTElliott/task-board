using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>P4-3 slice 1: the parser and the signals each throw site attaches.</summary>
public class RateLimitSignalTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    private static string Event(string status, string extra = "") =>
        "{\"type\":\"rate_limit_event\",\"rate_limit_info\":{\"status\":\"" + status + "\"" + extra + "}}";

    // ── ParseRateLimit ───────────────────────────────────────────────────────

    [Fact]
    public void Parse_RejectedWithSecondsReset_KeepsResetAndType()
    {
        var at = Now.AddHours(3);
        var p = AgentOutputParser.ParseRateLimit(
            Event("rejected", $",\"resetsAt\":{at.ToUnixTimeSeconds()},\"rateLimitType\":\"five_hour\""), Now);
        Assert.NotNull(p);
        Assert.Equal("rejected", p!.Status);
        Assert.Equal(at, p.ResetsAt);
        Assert.Equal("five_hour", p.LimitType);
    }

    [Fact]
    public void Parse_MillisecondReset_IsRead()
    {
        var at = Now.AddHours(1);
        var p = AgentOutputParser.ParseRateLimit(Event("rejected", $",\"resetsAt\":{at.ToUnixTimeMilliseconds()}"), Now);
        Assert.Equal(at, p!.ResetsAt);
    }

    [Theory]
    [InlineData(",\"resetsAt\":1")]                       // far past
    [InlineData(",\"resetsAt\":\"1800000000\"")]          // a string
    [InlineData(",\"resetsAt\":-5")]
    [InlineData(",\"resetsAt\":99999999999999")]          // absurd
    [InlineData(",\"resetsAt\":null")]
    [InlineData(",\"resetsAt\":1.5e300")]
    public void Parse_BadReset_IsNull(string extra)
    {
        var p = AgentOutputParser.ParseRateLimit(Event("rejected", extra), Now);
        Assert.NotNull(p);
        Assert.Null(p!.ResetsAt);
    }

    [Fact]
    public void Parse_ResetInThePastOrBeyondEightDays_IsNull()
    {
        Assert.Null(AgentOutputParser.ParseRateLimit(
            Event("rejected", $",\"resetsAt\":{Now.AddMinutes(-1).ToUnixTimeSeconds()}"), Now)!.ResetsAt);
        Assert.Null(AgentOutputParser.ParseRateLimit(
            Event("rejected", $",\"resetsAt\":{Now.AddDays(9).ToUnixTimeSeconds()}"), Now)!.ResetsAt);
        Assert.NotNull(AgentOutputParser.ParseRateLimit(
            Event("rejected", $",\"resetsAt\":{Now.AddDays(7).ToUnixTimeSeconds()}"), Now)!.ResetsAt);
    }

    [Theory]
    [InlineData("\"five_hour\"", "five_hour")]
    [InlineData("\"seven_day_opus\"", "seven_day_opus")]
    [InlineData("\"Five Hour\"", null)]
    [InlineData("\"a\\u0007b\"", null)]
    [InlineData("\"" + "abcdefghijklmnopqrstuvwxyz0123456789" + "\"", null)] // > 32
    [InlineData("5", null)]
    public void Parse_LimitType_IsValidated(string json, string? expected)
    {
        var p = AgentOutputParser.ParseRateLimit(Event("rejected", $",\"rateLimitType\":{json}"), Now);
        Assert.Equal(expected, p!.LimitType);
    }

    [Fact]
    public void Parse_AllowedAndMalformedAndProse_AreIgnored()
    {
        Assert.Null(AgentOutputParser.ParseRateLimit(Event("allowed"), Now));
        Assert.Null(AgentOutputParser.ParseRateLimit("not json\n{broken", Now));
        Assert.Null(AgentOutputParser.ParseRateLimit(
            """{"type":"assistant","message":{"content":[{"type":"text","text":"the rate limit is high"}]}}""", Now));
        Assert.Null(AgentOutputParser.ParseRateLimit("", Now));
    }

    [Fact]
    public void Parse_FirstRejectedWins_LaterEventOnlyFillsReset()
    {
        var at = Now.AddHours(2);
        var stdout = Event("rejected", ",\"rateLimitType\":\"five_hour\"") + "\n"
                   + Event("rejected", $",\"resetsAt\":{at.ToUnixTimeSeconds()},\"rateLimitType\":\"other\"");
        var p = AgentOutputParser.ParseRateLimit("garbage\n" + stdout, Now);
        Assert.Equal("five_hour", p!.LimitType);
        Assert.Equal(at, p.ResetsAt);
    }

    [Fact]
    public void Parse_OtherStatus_IsReturnedButIsNotQuota()
    {
        var p = AgentOutputParser.ParseRateLimit(Event("allowed_warning"), Now);
        Assert.Equal("allowed_warning", p!.Status);
        Assert.Null(CliRateLimitDetector.ClaudeEventSignal(Event("allowed_warning")));
        Assert.NotNull(CliRateLimitDetector.ClaudeEventSignal(Event("rejected")));
        Assert.True(AgentOutputParser.HasRejectedRateLimitEvent(Event("allowed_warning"))); // unchanged
    }

    // ── Text ─────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("You've hit your usage limit. Try again at 5pm.")]
    [InlineData("5-hour limit reached")]
    [InlineData("insufficient_quota")]
    [InlineData("Weekly limit used up")]
    public void UsageLimitText_MakesASignal(string text)
        => Assert.NotNull(CliRateLimitDetector.TextSignal("claude", text));

    [Theory]
    [InlineData("rate limit reached for 500K tokens per minute")]
    [InlineData("server is overloaded; please try later")]
    [InlineData("HTTP 429: Too Many Requests")]
    [InlineData("")]
    public void BurstAndOverloadText_MakesNoSignal(string text)
        => Assert.Null(CliRateLimitDetector.TextSignal("claude", text));

    // ── The throw sites ──────────────────────────────────────────────────────

    private static (DockerClaudeAgentExecutor Executor, AgentExecutionContext Context, string Dir) Claude(
        int exit, string stdout, string stderr)
    {
        var dir = Path.Combine(Path.GetTempPath(), "rl-sig-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var prompt = Path.Combine(dir, "system.md");
        File.WriteAllText(prompt, "# S");
        var executor = new DockerClaudeAgentExecutor(
            Options.Create(new DockerClaudeAgentOptions
            {
                ImageName = "aiboard-test:latest", TimeoutSeconds = 30, MaxBudgetUsd = 1m,
                RunSecretsRoot = Path.Combine(TestAssemblyInit.FixtureDir, "run-secrets"),
            }),
            Helpers.TestProject.Key,
            NullLogger<DockerClaudeAgentExecutor>.Instance,
            mountBuilder: new DockerClaudeMountBuilder(NullLogger<DockerClaudeMountBuilder>.Instance),
            processRunner: (exe, args, wd, t, ct, stdin, remove, name, _) => Task.FromResult((exit, stdout, stderr)));
        return (executor, new AgentExecutionContext("42", "T", dir, "go", prompt, "claude-sonnet-4-6"), dir);
    }

    private static async Task<RateLimitException> ClaudeThrows(int exit, string stdout, string stderr)
    {
        var (executor, ctx, dir) = Claude(exit, stdout, stderr);
        try { return await Assert.ThrowsAsync<RateLimitException>(() => executor.ExecuteAsync(ctx, CancellationToken.None)); }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task Claude_RejectedEvent_CarriesFamilyTypeAndEvidence()
    {
        var at = DateTimeOffset.UtcNow.AddHours(2);
        var ex = await ClaudeThrows(1,
            Event("rejected", $",\"resetsAt\":{at.ToUnixTimeSeconds()},\"rateLimitType\":\"five_hour\""), "");
        Assert.Equal("claude", ex.Signal!.Family);
        Assert.Equal("five_hour", ex.Signal.LimitType);
        Assert.Equal(at.ToUnixTimeSeconds(), ex.Signal.ResetsAt!.Value.ToUnixTimeSeconds());
        Assert.Equal(ex.Signal.ResetsAt, ex.ResetAt);
        Assert.Contains("rate_limit_event", ex.Signal.Evidence);
    }

    [Fact]
    public async Task Claude_RejectedEventWithoutReset_StillASignal()
    {
        var ex = await ClaudeThrows(1, Event("rejected"), "");
        Assert.NotNull(ex.Signal);
        Assert.Null(ex.Signal!.ResetsAt);
    }

    [Fact]
    public async Task Claude_OtherStatusEvent_ThrowsWithoutSignal()
    {
        var ex = await ClaudeThrows(1, Event("throttled"), "");
        Assert.Null(ex.Signal);
    }

    [Fact]
    public async Task Claude_UsageLimitStderr_IsASignal_OverloadedAndPlainRateLimitAreNot()
    {
        Assert.NotNull((await ClaudeThrows(1, "", "Claude usage limit reached")).Signal);
        Assert.Null((await ClaudeThrows(1, "", "API Error: overloaded")).Signal);
        Assert.Null((await ClaudeThrows(1, "", "rate limit exceeded")).Signal);
        Assert.NotNull((await ClaudeThrows(0, "", "usage limit")).Signal); // exit 0, empty output
        Assert.Null((await ClaudeThrows(0, "", "overloaded")).Signal);
    }

    [Fact]
    public async Task Claude_DockerExitCode_IsNotRateLimitAtAll()
    {
        var (executor, ctx, dir) = Claude(125, Event("rejected"), "usage limit");
        try { await Assert.ThrowsAsync<CliInfrastructureException>(() => executor.ExecuteAsync(ctx, CancellationToken.None)); }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task Claude_GatewayError_IsNeverQuota()
    {
        // The gateway's own 429 (error type aiboard_gateway) is an environment problem, never a usage window.
        var (executor, ctx, dir) = Claude(1,
            """{"type":"result","is_error":true,"result":"API Error: 429 {\"type\":\"error\",\"error\":{\"type\":\"aiboard_gateway\",\"message\":\"busy\"}}"}""",
            "usage limit");
        try
        {
            var ex = await Record.ExceptionAsync(() => executor.ExecuteAsync(ctx, CancellationToken.None));
            Assert.IsNotType<RateLimitException>(ex);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    private static async Task<RateLimitException> CodexThrows(int exit, string stderr)
    {
        var dir = Path.Combine(Path.GetTempPath(), "rl-cdx-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var prompt = Path.Combine(dir, "system.md");
        File.WriteAllText(prompt, "# S");
        var executor = new DockerCodexAgentExecutor(
            Options.Create(new DockerCodexAgentOptions { TimeoutSeconds = 30 }),
            Helpers.TestProject.Key,
            NullLogger<DockerCodexAgentExecutor>.Instance,
            mountBuilder: null,
            processRunner: (exe, args, wd, t, ct, stdin, remove, name, _) => Task.FromResult((exit, "", stderr)));
        try
        {
            return await Assert.ThrowsAsync<RateLimitException>(() => executor.ExecuteAsync(
                new AgentExecutionContext("42", "T", dir, "go", prompt, "gpt-5.4-mini"), CancellationToken.None));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task Codex_UsageLimitIsASignal_BurstLimitIsNot()
    {
        var quota = await CodexThrows(1, "You've hit your usage limit.");
        Assert.Equal("codex", quota.Signal!.Family);
        Assert.Null(quota.Signal.ResetsAt);
        Assert.Null((await CodexThrows(1, "429 Too Many Requests")).Signal);
        Assert.Null((await CodexThrows(0, "rate limit exceeded")).Signal);
        Assert.NotNull((await CodexThrows(0, "insufficient_quota")).Signal);
    }
}
