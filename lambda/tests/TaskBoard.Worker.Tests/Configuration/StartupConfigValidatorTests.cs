using Microsoft.Extensions.Configuration;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Configuration;

namespace TaskBoard.Worker.Tests.Configuration;

public class StartupConfigValidatorTests
{
    private static IConfiguration Build(params (string Key, string? Value)[] pairs) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(pairs.ToDictionary(p => p.Key, p => p.Value))
            .Build();

    private static IConfiguration BuildValid(params (string Key, string? Value)[] extra) =>
        Build([("DbBoard:Project", "p"), ("Database:ConnectionString", "Host=x"), .. extra]);

    // ── Harness:Auth (P3-2, D19) ────────────────────────────────────────────

    [Fact]
    public void HarnessAuth_BadValue_IsAnError_KnownValuesAreNot()
    {
        var bad = StartupConfigValidator.Validate(BuildValid(("Harness:Auth", "oauth")));
        Assert.Single(bad, f => f.Severity == StartupConfigValidator.Severity.Error && f.Key == "Harness:Auth");
        foreach (var ok in new[] { "subscription", "apiKey", "APIKEY", "" })
            Assert.DoesNotContain(StartupConfigValidator.Validate(BuildValid(("Harness:Auth", ok))), f => f.Key == "Harness:Auth");
    }

    [Theory]
    [InlineData("docker-claude-cli", "claude-cli")]
    [InlineData("docker-codex", "docker-codex")]
    [InlineData("docker-claude-qwen", "docker-claude-qwen,docker-codex")]
    public void ApiKey_InDockerMode_WithASubscriptionProvider_IsRefused_NamingThem(string mode, string providers)
    {
        var problem = StartupConfigValidator.HarnessAuthProblem(BuildValid(("Harness:Auth", "apiKey")), mode, providers.Split(','));
        Assert.NotNull(problem);
        Assert.Contains("D19", problem);
        Assert.Contains(providers.Split(',').First(p => p != "docker-claude-qwen"), problem);
        Assert.DoesNotContain("docker-claude-qwen", problem);
    }

    [Fact]
    public void ApiKey_WithOnlyQwenOrStub_Starts_AndStubModeAlwaysStarts()
    {
        var apiKey = BuildValid(("Harness:Auth", "apiKey"));
        Assert.Null(StartupConfigValidator.HarnessAuthProblem(apiKey, "docker-claude-qwen", ["docker-claude-qwen"]));
        Assert.Null(StartupConfigValidator.HarnessAuthProblem(apiKey, "docker-claude-qwen", ["docker-claude-qwen", "stub"]));
        Assert.Null(StartupConfigValidator.HarnessAuthProblem(apiKey, "stub", ["claude-cli", "docker-codex"]));
    }

    [Fact]
    public void Subscription_IsNeverRefusedHere()
    {
        Assert.Null(StartupConfigValidator.HarnessAuthProblem(BuildValid(), "docker-claude-cli", ["claude-cli", "docker-codex"]));
        Assert.Null(StartupConfigValidator.HarnessAuthProblem(BuildValid(("Harness:Auth", "subscription")), "docker-codex", ["docker-codex"]));
    }

    // ── Error: BoardProvider other than db ──────────────────────────────────

    [Theory]
    [InlineData("github")]
    [InlineData("trello")]
    [InlineData("stub")]
    [InlineData("live")]
    [InlineData("jira")]
    public void NonDbBoardProvider_ProducesError(string provider)
    {
        var findings = StartupConfigValidator.Validate(BuildValid(("BoardProvider", provider)));

        var error = Assert.Single(findings, f =>
            f.Severity == StartupConfigValidator.Severity.Error && f.Key == "BoardProvider");
        Assert.Contains(provider, error.Message);
        Assert.Contains("db", error.Message);
    }

    [Theory]
    [InlineData("db")]
    [InlineData(" DB ")]
    [InlineData("")]
    public void DbOrEmptyBoardProvider_NoBoardProviderError(string provider)
    {
        var findings = StartupConfigValidator.Validate(BuildValid(("BoardProvider", provider)));

        Assert.DoesNotContain(findings, f => f.Key == "BoardProvider");
    }

    // ── Error: DbBoard / Database incomplete ────────────────────────────────

    [Fact]
    public void NothingConfigured_ListsBothRequiredKeys()
    {
        var findings = StartupConfigValidator.Validate(Build());

        var error = Assert.Single(findings, f =>
            f.Severity == StartupConfigValidator.Severity.Error && f.Key == "DbBoard");
        Assert.Contains("DbBoard:Project", error.Message);
        Assert.Contains("Database:ConnectionString", error.Message);
    }

    [Fact]
    public void MissingProjectOnly_NamesOnlyProject()
    {
        var findings = StartupConfigValidator.Validate(Build(("Database:ConnectionString", "Host=x")));

        var error = Assert.Single(findings, f => f.Key == "DbBoard");
        Assert.Contains("DbBoard:Project", error.Message);
        Assert.StartsWith("Required configuration is missing: DbBoard:Project.", error.Message);
    }

    [Fact]
    public void BothKeysSet_NoErrors()
    {
        var findings = StartupConfigValidator.Validate(BuildValid());

        Assert.Empty(findings);
    }

    // ── Error: unknown AgentExecutor ────────────────────────────────────────

    [Fact]
    public void UnknownAgentExecutor_ProducesError()
    {
        var findings = StartupConfigValidator.Validate(Build(
            ("AgentExecutor", "codexx")));

        Assert.Contains(findings, f =>
            f.Severity == StartupConfigValidator.Severity.Error && f.Key == "AgentExecutor");
    }

    [Theory]
    [InlineData("stub")]
    [InlineData("docker-claude-cli")]
    [InlineData("docker-codex")]
    [InlineData("docker-claude-qwen")]
    [InlineData(" Docker-Codex ")]
    public void KnownAgentExecutorValues_DoNotWarn(string executor)
    {
        var findings = StartupConfigValidator.Validate(Build(
            ("AgentExecutor", executor)));

        Assert.DoesNotContain(findings, f => f.Key == "AgentExecutor");
    }

    [Fact]
    public void AgentExecutorClaudeCli_WarnsToChangeTheValue_NotAnError()
    {
        var findings = StartupConfigValidator.Validate(Build(("AgentExecutor", "claude-cli")));

        var warning = Assert.Single(findings, f => f.Key == "AgentExecutor");
        Assert.Equal(StartupConfigValidator.Severity.Warning, warning.Severity);
        Assert.Contains("docker-claude-cli", warning.Message);
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("CODEX")]
    public void AgentExecutorCodex_IsRefused_WithTheRemovalMessage(string executor)
    {
        var findings = StartupConfigValidator.Validate(Build(("AgentExecutor", executor)));

        var error = Assert.Single(findings, f => f.Key == "AgentExecutor");
        Assert.Equal(StartupConfigValidator.Severity.Error, error.Severity);
        Assert.Equal("The host `codex` executor was removed (P3-1b). Use `docker-codex`.", error.Message);
    }

    // ── Unsafe: removed in P3-1b ─────────────────────────────────────────────

    [Theory]
    [InlineData("true")]
    [InlineData("TRUE")]
    [InlineData("1")]
    [InlineData("yes")]
    public void UnsafeConfigKey_Truthy_IsAnError_NamingTheRemoval(string value)
    {
        var findings = StartupConfigValidator.Validate(Build(("Unsafe", value)));

        var error = Assert.Single(findings, f => f.Key == "Unsafe");
        Assert.Equal(StartupConfigValidator.Severity.Error, error.Severity);
        Assert.Contains("`--unsafe` was removed (P3-1b): host agents no longer exist. Agents run only in Docker.", error.Message);
        Assert.Contains("UNSAFE", error.Message);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("0")]
    [InlineData("no")]
    [InlineData("whatever")]
    public void UnsafeConfigKey_NotTruthy_IsAWarningToDeleteTheKey(string value)
    {
        var findings = StartupConfigValidator.Validate(Build(("Unsafe", value)));

        var warning = Assert.Single(findings, f => f.Key == "Unsafe");
        Assert.Equal(StartupConfigValidator.Severity.Warning, warning.Severity);
        Assert.Contains("Delete the key", warning.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void UnsafeConfigKey_Blank_NoFinding(string value)
    {
        var findings = StartupConfigValidator.Validate(Build(("Unsafe", value)));

        Assert.DoesNotContain(findings, f => f.Key == "Unsafe");
    }

    // ── ClaudeCli / CodexCli sections: removed in P3-1b ──────────────────────

    [Theory]
    [InlineData("ClaudeCli:TimeoutSeconds", "ClaudeCli", "DockerAgents:Claude")]
    [InlineData("ClaudeCli:ExecutablePath", "ClaudeCli", "DockerAgents:Claude")]
    [InlineData("CodexCli:TimeoutSeconds", "CodexCli", "DockerAgents:Codex")]
    [InlineData("CodexCli:MaxBudgetUsd", "CodexCli", "DockerAgents:Codex")]
    public void HostCliSection_AnyKey_IsAnError_NamingTheReplacement(string key, string section, string replacement)
    {
        var findings = StartupConfigValidator.Validate(Build((key, "1")));

        var error = Assert.Single(findings, f => f.Key == section);
        Assert.Equal(StartupConfigValidator.Severity.Error, error.Severity);
        Assert.Contains("P3-1b", error.Message);
        Assert.Contains(replacement, error.Message);
        Assert.Contains(key[(section.Length + 1)..], error.Message);
    }

    [Fact]
    public void HostCliSections_Absent_NoFinding()
    {
        var findings = StartupConfigValidator.Validate(BuildValid(("DockerAgents:Claude:MaxBudgetUsd", "5")));

        Assert.DoesNotContain(findings, f => f.Key is "ClaudeCli" or "CodexCli");
    }

    [Fact]
    public void KnownProviders_AreStubClaudeCliAndTheDockerOnes_NotCodex()
    {
        Assert.Equal(
            ["claude-cli", "docker-claude-cli", "docker-claude-qwen", "docker-codex", "stub"],
            StartupConfigValidator.KnownProviders.Order(StringComparer.Ordinal));
    }

    // ── Negative cases: things we chose not to flag ─────────────────────────


    [Fact]
    public void MissingWorktreeBasePath_IsNotFlagged()
    {
        var findings = StartupConfigValidator.Validate(BuildValid());

        Assert.DoesNotContain(findings, f => f.Key.Contains("Worktree"));
    }

    // ── LogAndMaybeExit semantics ───────────────────────────────────────────

    [Fact]
    public void LogAndMaybeExit_ReturnsTrue_WhenOnlyWarnings()
    {
        var findings = new[]
        {
            new StartupConfigValidator.Finding(
                StartupConfigValidator.Severity.Warning, "K", "msg"),
        };

        Assert.True(StartupConfigValidator.LogAndMaybeExit(
            findings, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
    }

    [Fact]
    public void LogAndMaybeExit_ReturnsFalse_WhenAnyError()
    {
        var findings = new[]
        {
            new StartupConfigValidator.Finding(
                StartupConfigValidator.Severity.Warning, "K1", "w"),
            new StartupConfigValidator.Finding(
                StartupConfigValidator.Severity.Error, "K2", "e"),
        };

        Assert.False(StartupConfigValidator.LogAndMaybeExit(
            findings, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
    }

    // ── Error 9: legacy Docker section is deprecated ─────────────────────────

    [Fact]
    public void LegacyDockerSection_Populated_ProducesError()
    {
        // known footgun: legacy Docker section ONLY binds to Claude executor.
        // An operator who sets Docker:ImageName expecting it to apply to all
        // Docker executors gets a silently-partial result. Force migration.
        var findings = StartupConfigValidator.Validate(Build(
            ("Docker:ImageName", "custom:1.0")));

        var error = Assert.Single(findings, f =>
            f.Severity == StartupConfigValidator.Severity.Error
            && f.Key == "Docker");
        Assert.Contains("deprecated", error.Message);
        // Hint must call out the per-executor split for ClaudeQwen.
        Assert.Contains("docker-claude-qwen", error.Message);
    }

    // ── Removed: docker-opencode (D16) ───────────────────────────────────────

    [Fact]
    public void RemovedDockerOpenCodeExecutor_ProducesMigrationError()
    {
        var findings = StartupConfigValidator.Validate(Build(
            ("AgentExecutor", "docker-opencode")));

        var error = Assert.Single(findings, f =>
            f.Severity == StartupConfigValidator.Severity.Error && f.Key == "AgentExecutor");
        Assert.Contains("`docker-opencode` was removed (D16). Use `docker-claude-qwen` for local Qwen.", error.Message);
    }

    [Fact]
    public void RemovedDockerOpenCodeSection_ProducesMigrationError()
    {
        var findings = StartupConfigValidator.Validate(Build(
            ("DockerAgents:OpenCode:TimeoutSeconds", "3600")));

        var error = Assert.Single(findings, f =>
            f.Severity == StartupConfigValidator.Severity.Error && f.Key == "DockerAgents:OpenCode");
        Assert.Contains("was removed (D16)", error.Message);
    }

    [Theory]
    [InlineData("""{ "DockerAgents": { "OpenCode": {} } }""")]
    [InlineData("""{ "DockerAgents": { "opencode": { "ImageName": "" } } }""")]
    public void RemovedDockerOpenCodeSection_EmptyOrBlank_StillProducesError(string json)
    {
        var config = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json)))
            .Build();

        var findings = StartupConfigValidator.Validate(config);

        Assert.Contains(findings, f =>
            f.Severity == StartupConfigValidator.Severity.Error && f.Key == "DockerAgents:OpenCode");
    }

    [Fact]
    public void RemovedDockerOpenCodeResourcePoolBinding_ProducesMigrationError()
    {
        var findings = StartupConfigValidator.Validate(Build(
            ("ResourcePool:Pools:local-llm:MaxConcurrent", "1"),
            ("ResourcePool:ProviderResources:docker-opencode:0", "local-llm")));

        var error = Assert.Single(findings, f =>
            f.Severity == StartupConfigValidator.Severity.Error
            && f.Key == "ResourcePool:ProviderResources:docker-opencode");
        Assert.Contains("was removed (D16)", error.Message);
        Assert.Contains("docker-claude-qwen", error.Message);
    }

    [Fact]
    public void LegacyDockerSection_AlsoErrors_WhenNewSectionIsAlsoSet()
    {
        // Regression guard: error must fire even when both sections exist,
        // so operators always clean up legacy config (no silent precedence).
        var findings = StartupConfigValidator.Validate(Build(
            ("Docker:ImageName", "legacy:1.0"),
            ("DockerAgents:Claude:ImageName", "new:1.0")));

        Assert.Contains(findings, f =>
            f.Severity == StartupConfigValidator.Severity.Error
            && f.Key == "Docker");
    }

    [Fact]
    public void LegacyDockerSection_Absent_NoFinding()
    {
        var findings = StartupConfigValidator.Validate(Build(
            ("DockerAgents:Claude:ImageName", "custom:1.0")));

        Assert.DoesNotContain(findings, f => f.Key == "Docker");
    }

    // ── Error 9c: ResourcePool binding on the removed host `codex` provider ──

    [Fact]
    public void RemovedCodexResourcePoolBinding_NamesDockerCodex()
    {
        var findings = StartupConfigValidator.Validate(Build(
            ("ResourcePool:Pools:local-llm:MaxConcurrent", "1"),
            ("ResourcePool:ProviderResources:codex:0", "local-llm")));

        var error = Assert.Single(findings, f => f.Key == "ResourcePool:ProviderResources:codex");
        Assert.Equal(StartupConfigValidator.Severity.Error, error.Severity);
        Assert.Contains("The host `codex` executor was removed (P3-1b)", error.Message);
        Assert.Contains("`docker-codex`", error.Message);
        Assert.DoesNotContain("docker-claude-qwen", error.Message);
    }

    [Fact]
    public void ResourcePoolBindings_OnBothRemovedProviders_GetOneFindingEachWithTheirOwnReplacement()
    {
        var findings = StartupConfigValidator.Validate(Build(
            ("ResourcePool:ProviderResources:codex:0", "a"),
            ("ResourcePool:ProviderResources:docker-opencode:0", "b"),
            ("ResourcePool:ProviderResources:docker-codex:0", "c")));

        Assert.Single(findings, f => f.Key == "ResourcePool:ProviderResources:codex"
                                      && f.Message.Contains("`docker-codex`"));
        Assert.Single(findings, f => f.Key == "ResourcePool:ProviderResources:docker-opencode"
                                      && f.Message.Contains("`docker-claude-qwen`"));
        // A valid provider is not an error (it only gets the deprecation warning of the alias).
        Assert.DoesNotContain(findings, f => f.Severity == StartupConfigValidator.Severity.Error && f.Key == "ResourcePool:ProviderResources:docker-codex");
    }

    // ── Error 11: Docker ContainerUser root is unsupported ──────────────────

    [Theory]
    [InlineData("DockerAgents:Claude:ContainerUser", "root")]
    [InlineData("DockerAgents:ClaudeQwen:ContainerUser", "0")]
    [InlineData("DockerAgents:Codex:ContainerUser", "0:0")]
    [InlineData("DockerAgents:Codex:ContainerUser", "ROOT")]
    [InlineData("DockerAgents:Codex:ContainerUser", "00")]
    [InlineData("DockerAgents:Claude:ContainerUser", "000:1000")]
    [InlineData("DockerAgents:Claude:ContainerUser", "root:agent")]
    [InlineData("DockerAgents:Claude:ContainerUser", "0:agent")]
    [InlineData("DockerAgents:Claude:ContainerUser", " 0 : 0 ")]
    [InlineData("DockerAgents:Claude:ContainerUser", "1000:0")]
    [InlineData("DockerAgents:Claude:ContainerUser", "+0")]
    public void DockerContainerUserRoot_ProducesError(string key, string value)
    {
        var findings = StartupConfigValidator.Validate(Build((key, value)));

        var error = Assert.Single(findings, f =>
            f.Severity == StartupConfigValidator.Severity.Error
            && f.Key == key);
        Assert.Contains("root", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ── Errors 13-15 (P3-1): removed options, limits, operator mounts ───────

    [Theory]
    [InlineData("DockerAgents:Claude:NetworkMode", "host")]
    [InlineData("DockerAgents:Claude:NetworkMode", "")]
    [InlineData("DockerAgents:ClaudeQwen:NetworkMode", "llm-net")]
    [InlineData("DockerAgents:Codex:MountHostDockerSocket", "true")]
    [InlineData("DockerAgents:Codex:MountHostDockerSocket", "false")]
    [InlineData("DockerAgents:Claude:HostDockerSocketPath", "/var/run/docker.sock")]
    [InlineData("DockerAgents:Claude:ContainerDockerSocketPath", "/var/run/docker.sock")]
    [InlineData("DockerAgents:ClaudeQwen:GroupAdd:0", "998")]
    public void RemovedIsolationOption_ProducesErrorNamingTheStage(string key, string value)
    {
        var findings = StartupConfigValidator.Validate(BuildValid((key, value)));

        var option = string.Join(":", key.Split(':').Take(3));
        var error = Assert.Single(findings, f =>
            f.Severity == StartupConfigValidator.Severity.Error && f.Key == option);
        Assert.Contains("removed in P3-1", error.Message);
        Assert.Contains("aiboard-slot-NN", error.Message);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("soon")]
    public void SlotWaitSeconds_MustBeAPositiveWholeNumber(string value)
    {
        var findings = StartupConfigValidator.Validate(BuildValid((NetworkSlotOptions.WaitSecondsKey, value)));

        Assert.Single(findings, f => f.Severity == StartupConfigValidator.Severity.Error && f.Key == NetworkSlotOptions.WaitSecondsKey);
    }

    [Fact]
    public void SlotWaitSeconds_AcceptsAPositiveNumber() =>
        Assert.DoesNotContain(StartupConfigValidator.Validate(BuildValid((NetworkSlotOptions.WaitSecondsKey, "30"))),
            f => f.Key == NetworkSlotOptions.WaitSecondsKey);

    [Theory]
    [InlineData("MemoryLimit", "")]
    [InlineData("MemoryLimit", "0")]
    [InlineData("MemoryLimit", "lots")]
    [InlineData("CpuLimit", "0")]
    [InlineData("CpuLimit", "")]
    [InlineData("PidsLimit", "0")]
    [InlineData("TmpSize", "0m")]
    [InlineData("HomeSize", "")]
    public void BlankOrZeroLimit_ProducesError(string name, string value)
    {
        var key = $"DockerAgents:Codex:{name}";
        var findings = StartupConfigValidator.Validate(BuildValid((key, value)));

        Assert.Contains(findings, f =>
            f.Severity == StartupConfigValidator.Severity.Error
            && f.Key == "DockerAgents:Codex"
            && f.Message.Contains(name));
    }

    [Fact]
    public void DefaultsAndSaneOverrides_ProduceNoIsolationFindings()
    {
        var findings = StartupConfigValidator.Validate(BuildValid(
            ("DockerAgents:Claude:MemoryLimit", "8g"),
            ("DockerAgents:Claude:CpuLimit", "1.5"),
            ("DockerAgents:Claude:PidsLimit", "2048"),
            ("DockerAgents:Claude:AdditionalMounts:ref:HostPath", "/srv/reference"),
            ("DockerAgents:Claude:AdditionalMounts:ref:ContainerPath", "/ref"),
            ("DockerAgents:Claude:AdditionalMounts:ref:ReadOnly", "true")));

        Assert.DoesNotContain(findings, f => f.Severity == StartupConfigValidator.Severity.Error);
    }

    [Theory]
    [InlineData("/srv/data", "/data", "false")]
    [InlineData("/var/run/docker.sock", "/x", "true")]
    [InlineData("/var/run", "/x", "true")]
    [InlineData("/run/user/1000", "/x", "true")]
    [InlineData("/", "/x", "true")]
    [InlineData("//./pipe/docker_engine", "/x", "true")]
    [InlineData("/srv/docker.sock.raw", "/x", "true")]
    [InlineData("/srv/data", "/var/run/docker.sock", "true")]
    public void UnsafeOperatorMount_ProducesError(string host, string container, string readOnly)
    {
        var findings = StartupConfigValidator.Validate(BuildValid(
            ("DockerAgents:Claude:AdditionalMounts:m:HostPath", host),
            ("DockerAgents:Claude:AdditionalMounts:m:ContainerPath", container),
            ("DockerAgents:Claude:AdditionalMounts:m:ReadOnly", readOnly)));

        Assert.Contains(findings, f =>
            f.Severity == StartupConfigValidator.Severity.Error
            && f.Key == "DockerAgents:Claude:AdditionalMounts:m");
    }

    [Theory]
    [InlineData("DockerAgents:Claude:ContainerUser", "agent")]
    [InlineData("DockerAgents:Codex:ContainerUser", "1000:1000")]
    public void DockerContainerUserNonRoot_NoFinding(string key, string value)
    {
        var findings = StartupConfigValidator.Validate(Build((key, value)));

        Assert.DoesNotContain(findings, f => f.Key == key);
    }

    // ── Error 12: Docker PerformanceVolumes paths are workspace-local ───────

    [Theory]
    [InlineData("DockerAgents:Claude:PerformanceVolumes:0", "../node_modules")]
    [InlineData("DockerAgents:Codex:PerformanceVolumes:0", "/absolute")]
    [InlineData("DockerAgents:Claude:PerformanceVolumes:0", ".git")]
    [InlineData("DockerAgents:ClaudeQwen:PerformanceVolumes:0", "C:/cache")]
    public void DockerPerformanceVolumesUnsafePath_ProducesError(string key, string value)
    {
        var findings = StartupConfigValidator.Validate(Build((key, value)));

        var error = Assert.Single(findings, f =>
            f.Severity == StartupConfigValidator.Severity.Error
            && f.Key == key);
        Assert.Contains("Invalid Docker performance volume path", error.Message);
    }

    [Fact]
    public void DockerPerformanceVolumesSafePaths_NoFinding()
    {
        var findings = StartupConfigValidator.Validate(Build(
            ("DockerAgents:Claude:PerformanceVolumes:0", "node_modules"),
            ("DockerAgents:Claude:PerformanceVolumes:1", ".pnpm-store")));

        Assert.DoesNotContain(findings, f => f.Key.StartsWith("DockerAgents:Claude:PerformanceVolumes"));
    }

    // ── Cross-cutting: legacy Docker config reproduction ────────────────────────────────

    [Fact]
    public void LegacyDockerConfig_LegacyDockerWithDockerAgents_FailsStartup()
    {
        // The exact legacy Docker setup that was the trigger for promoting these to errors:
        // legacy Docker.ImageName + DockerAgents:Claude/ClaudeQwen all set,
        // AgentExecutor=docker-claude-cli.
        // Pre-fix: one warning that scrolled away in polling startup.
        // Post-fix: blocking error with migration hint covering all three executors.
        var findings = StartupConfigValidator.Validate(Build(
            ("AgentExecutor", "docker-claude-cli"),
            ("Docker:ImageName", "aiboard-agent-sandbox:godot"),
            ("DockerAgents:Claude:TimeoutSeconds", "1800"),
            ("DockerAgents:ClaudeQwen:TimeoutSeconds", "3600")));

        Assert.False(StartupConfigValidator.LogAndMaybeExit(
            findings, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
        Assert.Contains(findings, f =>
            f.Severity == StartupConfigValidator.Severity.Error && f.Key == "Docker");
    }
}
