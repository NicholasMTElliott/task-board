using TaskBoard.Worker.Configuration;

namespace TaskBoard.Worker.Clients;

/// <summary>
/// Which executor type runs each provider name. Two modes exist (P3-1b):
/// <c>stub</c> (unset or <c>stub</c>) runs every provider with the stub agent; every other
/// accepted <c>AgentExecutor</c> value is Docker mode, which needs Docker and registers all
/// three Docker executors. No mode starts an agent CLI on the host.
/// </summary>
public static class AgentExecutorMap
{
    public const string StubMode = "stub";

    /// <summary>The Docker modes: the accepted <c>AgentExecutor</c> values other than <c>stub</c>.</summary>
    public static readonly IReadOnlyList<string> DockerModes =
        ["docker-claude-cli", "docker-codex", "docker-claude-qwen"];

    /// <summary>
    /// Lower-cased mode for a raw <c>AgentExecutor</c> value: unset or blank is <c>stub</c>, and the old
    /// <c>claude-cli</c> value means <c>docker-claude-cli</c> (the validator warns about it).
    /// </summary>
    public static string NormalizeMode(string? raw)
    {
        var mode = raw?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(mode)) return StubMode;
        return mode == "claude-cli" ? "docker-claude-cli" : mode;
    }

    public static bool IsDockerMode(string mode) =>
        DockerModes.Contains(mode, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Provider name to executor type for <paramref name="mode"/> (already normalised).
    /// Stub mode maps every known provider to <see cref="StubAgentExecutor"/>. Docker mode maps
    /// <c>docker-claude-cli</c> and its alias <c>claude-cli</c> to the Docker Claude executor, and
    /// <c>docker-codex</c> / <c>docker-claude-qwen</c> to theirs.
    /// </summary>
    /// <exception cref="InvalidOperationException">Docker mode and Docker is not available.</exception>
    /// <exception cref="ArgumentException">The mode is not one of the two modes.</exception>
    public static IReadOnlyDictionary<string, Type> Build(string mode, bool dockerAvailable)
    {
        var map = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);

        if (string.Equals(mode, StubMode, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var provider in StartupConfigValidator.KnownProviders)
                map[provider] = typeof(StubAgentExecutor);
            return map;
        }

        if (!IsDockerMode(mode))
            throw new ArgumentException($"AgentExecutor mode '{mode}' is not 'stub' or a Docker mode ({string.Join(", ", DockerModes)}).", nameof(mode));

        if (!dockerAvailable)
        {
            throw new InvalidOperationException(
                $"AgentExecutor={mode} is configured but Docker is not available. " +
                "Ensure the Docker CLI is installed and the Docker daemon is running ('docker info' must succeed), " +
                "and that the sandbox images are built (scripts/build-sandbox.ps1, scripts/build-codex-sandbox.ps1).");
        }

        map["docker-claude-cli"] = typeof(DockerClaudeAgentExecutor);
        map["claude-cli"] = typeof(DockerClaudeAgentExecutor);
        map["docker-codex"] = typeof(DockerCodexAgentExecutor);
        map["docker-claude-qwen"] = typeof(DockerClaudeQwenAgentExecutor);
        return map;
    }

    /// <summary>
    /// Providers the workflow names that have no executor in <paramref name="map"/>, sorted.
    /// A non-empty result is a startup error: those cards would otherwise fail one by one.
    /// </summary>
    public static IReadOnlyList<string> MissingProviders(
        IEnumerable<string> referencedProviders, IReadOnlyDictionary<string, Type> map) =>
        referencedProviders
            .Where(p => !map.ContainsKey(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
