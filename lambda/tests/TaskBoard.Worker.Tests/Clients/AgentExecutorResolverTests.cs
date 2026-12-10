using NSubstitute;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Clients;

public class AgentExecutorResolverTests
{
    [Fact]
    public void Resolve_KnownProvider_ReturnsCorrectExecutor()
    {
        var executorA = Substitute.For<IAgentExecutor>();
        var executorB = Substitute.For<IAgentExecutor>();
        var resolver = new AgentExecutorResolver(new Dictionary<string, IAgentExecutor>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude-cli"] = executorA,
            ["docker-codex"] = executorB,
        });

        Assert.Same(executorA, resolver.Resolve("claude-cli"));
        Assert.Same(executorB, resolver.Resolve("docker-codex"));
    }

    [Fact]
    public void Resolve_UnknownProvider_ThrowsWithAvailableProviders()
    {
        var executor = Substitute.For<IAgentExecutor>();
        var resolver = new AgentExecutorResolver(new Dictionary<string, IAgentExecutor>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude-cli"] = executor,
        });

        var ex = Assert.Throws<InvalidOperationException>(() => resolver.Resolve("unknown"));
        Assert.Contains("unknown", ex.Message);
        Assert.Contains("claude-cli", ex.Message);
    }

    [Fact]
    public void Resolve_CaseInsensitive_ReturnsExecutor()
    {
        var executor = Substitute.For<IAgentExecutor>();
        var resolver = new AgentExecutorResolver(new Dictionary<string, IAgentExecutor>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude-cli"] = executor,
        });

        Assert.Same(executor, resolver.Resolve("Claude-CLI"));
        Assert.Same(executor, resolver.Resolve("CLAUDE-CLI"));
    }

    [Fact]
    public void ForSingleExecutor_AllKnownKeys_ReturnSameExecutor()
    {
        var executor = Substitute.For<IAgentExecutor>();
        var resolver = AgentExecutorResolver.ForSingleExecutor(executor);

        Assert.Same(executor, resolver.Resolve("claude-cli"));
        Assert.Same(executor, resolver.Resolve("docker-codex"));
        Assert.Same(executor, resolver.Resolve("stub"));
    }

    [Fact]
    public void AvailableProviders_ReturnsRegisteredKeys()
    {
        var executorA = Substitute.For<IAgentExecutor>();
        var executorB = Substitute.For<IAgentExecutor>();
        var resolver = new AgentExecutorResolver(new Dictionary<string, IAgentExecutor>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude-cli"] = executorA,
            ["docker-codex"] = executorB,
        });

        Assert.Contains("claude-cli", resolver.AvailableProviders);
        Assert.Contains("docker-codex", resolver.AvailableProviders);
        Assert.Equal(2, resolver.AvailableProviders.Count);
    }

    [Fact]
    public void AvailableProviders_CaseInsensitive_ContainsKeys()
    {
        var executor = Substitute.For<IAgentExecutor>();
        var resolver = new AgentExecutorResolver(new Dictionary<string, IAgentExecutor>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude-cli"] = executor,
        });

        Assert.Contains("CLAUDE-CLI", resolver.AvailableProviders);
        Assert.Contains("Claude-Cli", resolver.AvailableProviders);
    }

    [Fact]
    public void ForSingleExecutor_AvailableProviders_ContainsAllKnownKeys()
    {
        var executor = Substitute.For<IAgentExecutor>();
        var resolver = AgentExecutorResolver.ForSingleExecutor(executor);

        Assert.Contains("claude-cli", resolver.AvailableProviders);
        Assert.Contains("docker-codex", resolver.AvailableProviders);
        Assert.Contains("stub", resolver.AvailableProviders);
        Assert.Contains("docker-claude-cli", resolver.AvailableProviders);
    }

    [Fact]
    public void ForSingleExecutor_DockerClaudeCliKey_ReturnsSameExecutor()
    {
        var executor = Substitute.For<IAgentExecutor>();
        var resolver = AgentExecutorResolver.ForSingleExecutor(executor);

        Assert.Same(executor, resolver.Resolve("docker-claude-cli"));
    }

    [Fact]
    public void Resolve_DockerClaudeCliKey_ReturnsDockerExecutor()
    {
        var claudeExecutor = Substitute.For<IAgentExecutor>();
        var dockerExecutor = Substitute.For<IAgentExecutor>();
        var resolver = new AgentExecutorResolver(new Dictionary<string, IAgentExecutor>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude-cli"] = claudeExecutor,
            ["docker-claude-cli"] = dockerExecutor,
        });

        Assert.Same(dockerExecutor, resolver.Resolve("docker-claude-cli"));
        Assert.Same(claudeExecutor, resolver.Resolve("claude-cli"));
    }

    [Fact]
    public void Resolve_DockerModeOverridesClaude_BothKeysReturnDockerExecutor()
    {
        // In docker-claude-cli mode, both "claude-cli" and "docker-claude-cli" point to Docker
        var dockerExecutor = Substitute.For<IAgentExecutor>();
        var resolver = new AgentExecutorResolver(new Dictionary<string, IAgentExecutor>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude-cli"] = dockerExecutor,
            ["docker-claude-cli"] = dockerExecutor,
        });

        Assert.Same(dockerExecutor, resolver.Resolve("claude-cli"));
        Assert.Same(dockerExecutor, resolver.Resolve("docker-claude-cli"));
    }
}
