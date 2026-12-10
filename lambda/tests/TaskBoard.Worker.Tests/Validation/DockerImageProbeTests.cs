using Microsoft.Extensions.Options;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Validation;

namespace TaskBoard.Worker.Tests.Validation;

/// <summary>
/// Which providers the probe checks an image for. The check itself runs `docker image inspect`;
/// these tests only look at which provider keys come back, so they pass with or without the image.
/// </summary>
public class DockerImageProbeTests
{
    private static DockerImageProbe Probe(string claudeImage = "aiboard-claude-probe-test:none") =>
        new(Options.Create(new DockerClaudeAgentOptions { ImageName = claudeImage }),
            Options.Create(new DockerClaudeQwenAgentOptions()),
            Options.Create(new DockerCodexAgentOptions()));

    private static IReadOnlySet<string> Set(params string[] keys) =>
        new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public async Task ClaudeCli_IsProbedWithTheClaudeImage_BecauseItIsTheDockerClaudeExecutor()
    {
        var checks = await Probe("aiboard-claude-probe-test:none").CheckAsync(Set("claude-cli"), CancellationToken.None);

        var check = Assert.Single(checks);
        Assert.Equal("claude-cli", check.ProviderKey);
        Assert.Equal("aiboard-claude-probe-test:none", check.ImageName);
    }

    [Fact]
    public async Task Stub_IsNotProbed()
    {
        var checks = await Probe().CheckAsync(Set("stub"), CancellationToken.None);

        Assert.Empty(checks);
    }

    [Fact]
    public async Task HostCodex_IsNotProbed_ItNoLongerExists()
    {
        var checks = await Probe().CheckAsync(Set("codex"), CancellationToken.None);

        Assert.Empty(checks);
    }

    [Fact]
    public async Task EveryDockerProvider_AndTheAlias_GetOneCheckEach()
    {
        var checks = await Probe().CheckAsync(
            Set("claude-cli", "docker-claude-cli", "docker-codex", "docker-claude-qwen", "stub"),
            CancellationToken.None);

        Assert.Equal(
            ["claude-cli", "docker-claude-cli", "docker-claude-qwen", "docker-codex"],
            checks.Select(c => c.ProviderKey).Order(StringComparer.Ordinal));
    }
}
