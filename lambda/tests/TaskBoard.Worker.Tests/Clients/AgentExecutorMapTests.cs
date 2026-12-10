using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>
/// The two executor modes (P3-1b): stub, and Docker. No host type is ever mapped.
/// </summary>
public class AgentExecutorMapTests
{
    private static readonly string[] DockerModes = ["docker-claude-cli", "docker-codex", "docker-claude-qwen"];

    // ── NormalizeMode ────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, "stub")]
    [InlineData("", "stub")]
    [InlineData("  ", "stub")]
    [InlineData("stub", "stub")]
    [InlineData("STUB", "stub")]
    [InlineData("docker-codex", "docker-codex")]
    [InlineData(" Docker-Claude-Qwen ", "docker-claude-qwen")]
    [InlineData("claude-cli", "docker-claude-cli")]
    [InlineData("Claude-CLI", "docker-claude-cli")]
    public void NormalizeMode_UnsetIsStub_ClaudeCliMeansDockerClaude(string? raw, string expected)
        => Assert.Equal(expected, AgentExecutorMap.NormalizeMode(raw));

    // ── Stub mode ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Stub_MapsEveryKnownProviderToTheStub_WithOrWithoutDocker(bool dockerAvailable)
    {
        var map = AgentExecutorMap.Build("stub", dockerAvailable);

        Assert.NotEmpty(map);
        Assert.All(map.Values, t => Assert.Equal(typeof(StubAgentExecutor), t));
        foreach (var provider in new[] { "stub", "claude-cli", "docker-claude-cli", "docker-codex", "docker-claude-qwen" })
            Assert.Equal(typeof(StubAgentExecutor), map[provider]);
        Assert.False(map.ContainsKey("codex"));
    }

    // ── Docker modes ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData("docker-claude-cli")]
    [InlineData("docker-codex")]
    [InlineData("docker-claude-qwen")]
    public void DockerMode_RegistersAllThreeDockerExecutors_AndAliasesClaudeCli(string mode)
    {
        var map = AgentExecutorMap.Build(mode, dockerAvailable: true);

        Assert.Equal(typeof(DockerClaudeAgentExecutor), map["claude-cli"]);
        Assert.Equal(typeof(DockerClaudeAgentExecutor), map["docker-claude-cli"]);
        Assert.Equal(typeof(DockerCodexAgentExecutor), map["docker-codex"]);
        Assert.Equal(typeof(DockerClaudeQwenAgentExecutor), map["docker-claude-qwen"]);
    }

    [Theory]
    [InlineData("docker-claude-cli")]
    [InlineData("docker-codex")]
    [InlineData("docker-claude-qwen")]
    public void DockerMode_NeverMapsAHostExecutor_OrACodexKey(string mode)
    {
        var map = AgentExecutorMap.Build(mode, dockerAvailable: true);

        Assert.False(map.ContainsKey("codex"));
        Assert.False(map.ContainsKey("stub"));
        Assert.All(map.Values, t => Assert.StartsWith("Docker", t.Name));
        Assert.Equal(
            ["DockerClaudeAgentExecutor", "DockerClaudeQwenAgentExecutor", "DockerCodexAgentExecutor"],
            map.Values.Select(t => t.Name).Distinct().Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("docker-claude-cli")]
    [InlineData("docker-codex")]
    [InlineData("docker-claude-qwen")]
    public void DockerMode_WithoutDocker_FailsFast_NamingTheMode(string mode)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => AgentExecutorMap.Build(mode, dockerAvailable: false));

        Assert.Contains($"AgentExecutor={mode}", ex.Message);
        Assert.Contains("Docker is not available", ex.Message);
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("claude-cli")]
    [InlineData("auto")]
    [InlineData("")]
    public void Build_NotAModeName_Throws_NeverGuessesAHostExecutor(string mode)
        => Assert.Throws<ArgumentException>(() => AgentExecutorMap.Build(mode, dockerAvailable: true));

    [Fact]
    public void DockerModes_AreExactlyTheThreeAcceptedDockerValues()
    {
        Assert.Equal(DockerModes.Order(StringComparer.Ordinal), AgentExecutorMap.DockerModes.Order(StringComparer.Ordinal));
        Assert.All(DockerModes, m => Assert.True(AgentExecutorMap.IsDockerMode(m)));
        Assert.False(AgentExecutorMap.IsDockerMode("stub"));
        Assert.False(AgentExecutorMap.IsDockerMode("codex"));
    }

    // ── Referenced-provider check ────────────────────────────────────────────

    [Fact]
    public void MissingProviders_ListsEveryProviderTheMapLacks_SortedAndDistinct()
    {
        var map = AgentExecutorMap.Build("docker-codex", dockerAvailable: true);

        var missing = AgentExecutorMap.MissingProviders(
            ["claude-cli", "docker-codex", "stub", "zeta", "Stub", "alpha", "ALPHA"], map);

        Assert.Equal(["alpha", "stub", "zeta"], missing);
    }

    [Fact]
    public void MissingProviders_DefaultClaudeCliRoles_AreCovered_InEveryDockerMode()
    {
        foreach (var mode in DockerModes)
        {
            var map = AgentExecutorMap.Build(mode, dockerAvailable: true);

            Assert.Empty(AgentExecutorMap.MissingProviders(["claude-cli"], map));
        }
    }

    [Fact]
    public void MissingProviders_HostCodex_IsMissingInEveryMode()
    {
        foreach (var mode in new[] { "stub", "docker-claude-cli", "docker-codex", "docker-claude-qwen" })
        {
            var map = AgentExecutorMap.Build(mode, dockerAvailable: true);

            Assert.Equal(["codex"], AgentExecutorMap.MissingProviders(["codex", "claude-cli"], map));
        }
    }
}
