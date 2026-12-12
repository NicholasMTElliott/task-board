using Microsoft.Extensions.Configuration;
using TaskBoard.RunTokens;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Configuration;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>Worker side of the model gateway (P3-b): the key loader, the run token, error recognition, startup rules.</summary>
public class ModelGatewayWorkerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gwworker-" + Guid.NewGuid().ToString("N"));

    public ModelGatewayWorkerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(
            new[] { ("DbBoard:Project", "p"), ("Database:ConnectionString", "Host=x") }.Concat(values)
                .Select(v => new KeyValuePair<string, string?>(v.Item1, v.Item2))).Build();

    // ── the key ──

    [Fact]
    public void Key_Load_ReturnsTheKey_AndRegistersItForRedaction()
    {
        var text = RunTokenKeyFile.Generate();
        var path = Path.Combine(_dir, "k");
        File.WriteAllText(path, text);

        var key = ModelGatewayKey.Load(path);

        Assert.Equal(32, key.Length);
        Assert.Equal("a [REDACTED] b", SecretRedactor.Redact($"a {text} b"));
    }

    [Fact]
    public void Key_Load_BrokenFile_NamesThePathAndFix_NotContent()
    {
        var path = Path.Combine(_dir, "k");
        File.WriteAllText(path, "zzz-not-a-key-zzz");

        var ex = Assert.Throws<ModelGatewayUnavailableException>(() => ModelGatewayKey.Load(path));

        Assert.Contains(path, ex.Message);
        Assert.Contains("egress-proxy.ps1 up", ex.Message);
        Assert.DoesNotContain("zzz-not-a-key-zzz", ex.Message);
    }

    [Fact]
    public void Key_DefaultPath_IsTheSeam_ThenTheVariable_ThenTheOwnerFolder()
    {
        var seam = ModelGatewayKey.DefaultPathOverride;
        var before = Environment.GetEnvironmentVariable(ModelGatewayKey.PathVariable);
        try
        {
            Assert.Equal(seam, ModelGatewayKey.DefaultPath());
            ModelGatewayKey.DefaultPathOverride = null;
            Environment.SetEnvironmentVariable(ModelGatewayKey.PathVariable, Path.Combine(_dir, "moved.key"));
            Assert.Equal(Path.Combine(_dir, "moved.key"), ModelGatewayKey.DefaultPath());
            Environment.SetEnvironmentVariable(ModelGatewayKey.PathVariable, null);
            Assert.EndsWith(Path.Combine(".aiboard", "model-gw.key"), ModelGatewayKey.DefaultPath());
        }
        finally
        {
            ModelGatewayKey.DefaultPathOverride = seam;
            Environment.SetEnvironmentVariable(ModelGatewayKey.PathVariable, before);
        }
    }

    // ── the run token ──

    [Fact]
    public void RunTokenIssuer_ExpiresWithTheRunPlusTenMinutes_AndIsRegisteredForRedaction()
    {
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var now = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        var clock = new FixedClock(now);

        var token = RunTokenIssuer.Issue(key, "aiboard-run-x-9-abcd", "9", "demo", TimeSpan.FromMinutes(20), clock);

        var verdict = RunToken.Verify(key, token, RunClaims.ModelAudience, now);
        Assert.True(verdict.Ok, verdict.Reason);
        Assert.Equal(now.AddMinutes(30), verdict.Claims!.Exp);
        Assert.Equal(9, verdict.Claims.Card);
        Assert.False(RunToken.Verify(key, token, RunClaims.ModelAudience, now.AddMinutes(31)).Ok);
        Assert.Equal("see [REDACTED]", SecretRedactor.Redact($"see {token}"));
    }

    [Fact]
    public void RunTokenIssuer_NonNumericCardId_IsZero_NotAnException()
    {
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var token = RunTokenIssuer.Issue(key, "r", "PROJ-7", "demo", TimeSpan.FromMinutes(1));
        Assert.Equal(0, RunToken.Verify(key, token, RunClaims.ModelAudience, DateTimeOffset.UtcNow).Claims!.Card);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // ── the gateway's own errors ──

    [Theory]
    [InlineData("API Error: 401 {\"type\":\"error\",\"error\":{\"type\":\"aiboard_gateway\",\"message\":\"unauthorized: expired\"}}", 401, true)]
    [InlineData("API Error: 503 {\"type\":\"error\",\"error\":{\"type\":\"aiboard_gateway\",\"message\":\"x\"}}", 503, true)]
    [InlineData("API Error: 502 {\"type\":\"error\",\"error\":{\"type\":\"aiboard_gateway\",\"message\":\"x\"}}", 502, true)]
    [InlineData("API Error: 429 {\"type\":\"error\",\"error\":{\"type\":\"aiboard_gateway\",\"message\":\"too many requests in flight\"}}", 429, true)]
    [InlineData("API Error: 403 {\"type\":\"error\",\"error\":{\"type\":\"aiboard_gateway\",\"message\":\"top-level field 'x' is not allowed\"}}", 403, false)]
    [InlineData("API Error: 404 {\"type\":\"error\",\"error\":{\"type\":\"aiboard_gateway\",\"message\":\"not found\"}}", 404, false)]
    public void Detect_ReadsTheStatusAndMessage(string text, int status, bool unavailable)
    {
        var hit = ModelGatewayErrors.Detect(text);

        Assert.NotNull(hit);
        Assert.Equal(status, hit!.Value.Status);
        Assert.Equal(unavailable, hit.Value.Unavailable);
    }

    [Theory]
    [InlineData("unauthorized: bad-signature", 401)]
    [InlineData("the model gateway has no usable Claude token or signing key", 503)]
    [InlineData("the upstream request failed (X)", 502)]
    [InlineData("too many requests in flight", 429)]
    [InlineData("tool type 'web_search_20250305' is not allowed; only custom tools pass", 403)]
    public void Detect_WithoutAStatus_MapsTheMessage(string message, int status)
    {
        var text = "{\"type\":\"error\",\"error\":{\"type\":\"aiboard_gateway\",\"message\":\"" + message + "\"}}";
        Assert.Equal(status, ModelGatewayErrors.Detect(text)!.Value.Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("API Error: 500 {\"type\":\"error\",\"error\":{\"type\":\"api_error\",\"message\":\"boom\"}}")]
    [InlineData("the word aiboard_gateway in prose is not an error object")]
    public void Detect_IgnoresEverythingElse_ExceptAProseMentionMapsToUnreadable(string? text)
    {
        var hit = ModelGatewayErrors.Detect(text);
        if (text is null or "" || !text.Contains("aiboard_gateway")) Assert.Null(hit);
        else Assert.Equal(502, hit!.Value.Status); // marker seen but no readable object: treated as unavailable, retried
    }

    // ── only the CLI's own error surfaces count (M2) ──

    private const string Obj = "{\\\"type\\\":\\\"error\\\",\\\"error\\\":{\\\"type\\\":\\\"aiboard_gateway\\\",\\\"message\\\":\\\"unauthorized: expired\\\"}}";

    [Fact]
    public void DetectInOutput_ResultEventWithIsError_Counts()
    {
        var stdout = "{\"type\":\"result\",\"is_error\":true,\"result\":\"API Error: 401 " + Obj + "\"}";
        Assert.Equal(401, ModelGatewayErrors.DetectInOutput(stdout, "")!.Value.Status);
    }

    [Fact]
    public void DetectInOutput_ApiErrorMessageEvent_Counts()
    {
        var stdout = "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"API Error: 503 " + Obj + "\"}]},\"is_api_error_message\":true}";
        Assert.Equal(503, ModelGatewayErrors.DetectInOutput(stdout, "")!.Value.Status);
    }

    [Fact]
    public void DetectInOutput_Stderr_Counts()
    {
        var plain = "API Error: 502 {\"type\":\"error\",\"error\":{\"type\":\"aiboard_gateway\",\"message\":\"x\"}}";
        Assert.Equal(502, ModelGatewayErrors.DetectInOutput("", plain)!.Value.Status);
    }

    [Theory]
    [InlineData("user")]        // a tool result: whatever a Bash command printed
    [InlineData("assistant")]   // the model's own text
    [InlineData("system")]
    public void DetectInOutput_AgentControlledEvents_AreIgnored(string type)
    {
        var content = type == "user"
            ? "[{\"type\":\"tool_result\",\"tool_use_id\":\"t\",\"content\":\"" + Obj + "\"}]"
            : "[{\"type\":\"text\",\"text\":\"" + Obj + "\"}]";
        var stdout = "{\"type\":\"" + type + "\",\"message\":{\"content\":" + content + "}}";
        Assert.Null(ModelGatewayErrors.DetectInOutput(stdout, ""));
    }

    [Fact]
    public void DetectInOutput_ResultEventThatIsNotAnError_IsIgnored()
    {
        var stdout = "{\"type\":\"result\",\"is_error\":false,\"result\":\"I printed " + Obj + "\"}";
        Assert.Null(ModelGatewayErrors.DetectInOutput(stdout, ""));
    }

    [Fact]
    public void DetectInOutput_AUserEventCannotImpersonateTheFlag()
    {
        var stdout = "{\"type\":\"user\",\"is_api_error_message\":true,\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"" + Obj + "\"}]}}";
        Assert.Null(ModelGatewayErrors.DetectInOutput(stdout, ""));
    }

    // ── run tokens do not pile up in the redactor (L2) ──

    [Fact]
    public void RollingWindow_ForgetsTheOldest_KeepsTheNewest()
    {
        var set = new SecretRedactor.RollingWindowSet(3);
        Assert.Empty(set.Add("a"));
        Assert.Empty(set.Add("b"));
        Assert.Empty(set.Add("c"));
        Assert.Equal(["a"], set.Add("d"));
        Assert.Equal(["b"], set.Add("d"));
        Assert.Equal(["c"], set.Add("e"));
        Assert.Empty(set.Add("f")); // the older "d" falls out, but a second "d" is still inside: not forgotten
    }

    [Fact]
    public void RunTokens_AreRegisteredRolling_AndRedactedWhileInTheWindow()
    {
        var token = "aiboard1.rolling-" + Guid.NewGuid().ToString("N") + ".sig";
        SecretRedactor.RegisterRolling(token);
        Assert.Equal("x [REDACTED] y", SecretRedactor.Redact($"x {token} y"));
        Assert.Equal(256, SecretRedactor.RollingWindow);
    }

    // ── startup rules ──

    [Theory]
    [InlineData(new[] { "claude-cli" }, true)]
    [InlineData(new[] { "docker-claude-cli" }, true)]
    [InlineData(new[] { "docker-codex", "Docker-Claude-CLI" }, true)]
    [InlineData(new[] { "docker-codex" }, false)]
    [InlineData(new[] { "docker-claude-qwen" }, false)]
    [InlineData(new[] { "docker-codex", "docker-claude-qwen", "stub" }, false)]
    public void UsesClaude_OnlyForClaudeProviders(string[] providers, bool expected) =>
        Assert.Equal(expected, ModelGatewayStartup.UsesClaude(providers));

    [Theory]
    [InlineData("DockerAgents:Claude:TokenFile", "x")]
    [InlineData("DockerAgents:Claude:TokenFile", "")]
    [InlineData("DockerAgents:Claude:CredentialPath", "/home/u/.claude")]
    [InlineData("DockerAgents:Claude:CredentialMountPoint", "/x")]
    public void RemovedClaudeCredentialOption_IsAnError_NamingTheVariableAndD24(string key, string value)
    {
        var findings = StartupConfigValidator.Validate(Config((key, value)));

        var error = Assert.Single(findings, f => f.Severity == StartupConfigValidator.Severity.Error && f.Key == key);
        Assert.Contains("P3-b", error.Message);
        Assert.Contains("AIBOARD_CLAUDE_TOKEN_FILE", error.Message);
    }

    [Fact]
    public void ModelGatewayUrl_MustBeTheComposeAddress()
    {
        Assert.DoesNotContain(StartupConfigValidator.Validate(Config(("ModelGateway:Url", "http://model-gw:8080"))), f => f.Key == "ModelGateway:Url");
        var bad = StartupConfigValidator.Validate(Config(("ModelGateway:Url", "https://api.anthropic.com")));
        var error = Assert.Single(bad, f => f.Key == "ModelGateway:Url");
        Assert.Equal(StartupConfigValidator.Severity.Error, error.Severity);
        Assert.Contains("http://model-gw:8080", error.Message);
    }

    [Fact]
    public void ModelGatewayKeyFile_IsNotASetting()
    {
        var findings = StartupConfigValidator.Validate(Config(("ModelGateway:KeyFile", "/tmp/k")));
        var error = Assert.Single(findings, f => f.Key == "ModelGateway:KeyFile");
        Assert.Contains("AIBOARD_MODEL_GW_KEY_FILE", error.Message);
    }

    [Fact]
    public void ToolGateway_AddressAndContainerAreFixed_AndTheKeyFileIsNotASetting()
    {
        Assert.DoesNotContain(StartupConfigValidator.Validate(Config(("ToolGateway:Url", "http://tool-gw:8080"))), f => f.Key.StartsWith("ToolGateway"));
        var url = Assert.Single(StartupConfigValidator.Validate(Config(("ToolGateway:Url", "http://evil.example.com"))), f => f.Key == "ToolGateway:Url");
        Assert.Equal(StartupConfigValidator.Severity.Error, url.Severity);
        Assert.Contains("http://tool-gw:8080", url.Message);
        Assert.Single(StartupConfigValidator.Validate(Config(("ToolGateway:Container", "other"))), f => f.Key == "ToolGateway:Container");
        var key = Assert.Single(StartupConfigValidator.Validate(Config(("ToolGateway:KeyFile", "/tmp/k"))), f => f.Key == "ToolGateway:KeyFile");
        Assert.Contains("AIBOARD_TOOLS_KEY_FILE", key.Message);
    }

    [Fact]
    public void ValidConfig_HasNoGatewayFindings()
    {
        Assert.DoesNotContain(StartupConfigValidator.Validate(Config()), f => f.Key.StartsWith("ModelGateway") || f.Key.Contains("TokenFile"));
    }

    [Fact]
    public void ClaudeStartupCheck_ReadsTheDefaultTokenAndKey_AndRefusesAMissingOne()
    {
        // The Program.cs check is: ClaudeTokenFile.Load(DefaultPath()) then ModelGatewayKey.Load(). Both are AgentEnvironmentUnavailable.
        var tokenSeam = ClaudeTokenFile.DefaultPathOverride;
        var keySeam = ModelGatewayKey.DefaultPathOverride;
        try
        {
            ClaudeTokenFile.Load(ClaudeTokenFile.DefaultPath());
            ModelGatewayKey.Load();

            ClaudeTokenFile.DefaultPathOverride = Path.Combine(_dir, "absent.env");
            Assert.IsAssignableFrom<AgentEnvironmentUnavailableException>(
                Assert.Throws<ClaudeTokenUnavailableException>(() => ClaudeTokenFile.Load(ClaudeTokenFile.DefaultPath())));

            ModelGatewayKey.DefaultPathOverride = Path.Combine(_dir, "absent.key");
            Assert.IsAssignableFrom<AgentEnvironmentUnavailableException>(
                Assert.Throws<ModelGatewayUnavailableException>(() => ModelGatewayKey.Load()));
        }
        finally
        {
            ClaudeTokenFile.DefaultPathOverride = tokenSeam;
            ModelGatewayKey.DefaultPathOverride = keySeam;
        }
    }

    // ── the default interface method keeps old fakes valid ──

    private sealed class OldStyleCheck : IEgressCheck
    {
        public Task EnsureAsync(bool needsLlmNet, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public async Task IEgressCheck_FakesWithoutAGatewayMethod_PassTheGatewayCheck() =>
        await ((IEgressCheck)new OldStyleCheck()).EnsureModelGatewayAsync(CancellationToken.None);
}
