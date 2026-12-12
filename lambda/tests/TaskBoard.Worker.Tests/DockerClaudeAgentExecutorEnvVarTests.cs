using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests;

/// <summary>
/// Tests that <see cref="DockerClaudeAgentExecutor.BuildDockerArgumentList"/> emits
/// <c>-e KEY=VALUE</c> for every environment variable in the supplied
/// <see cref="DockerMountContext"/>. Gaps in this path leak through to the
/// container and quietly break features that depend on env injection
/// (e.g. <c>GIT_OPTIONAL_LOCKS=0</c>). The run profile's own variables (proxy settings) are
/// always present; these tests look only at the ones that come from the mount context.
/// </summary>
public class DockerClaudeAgentExecutorEnvVarTests
{
    private static DockerClaudeAgentExecutor CreateExecutor() =>
        new(
            Options.Create(new DockerClaudeAgentOptions { ImageName = "test:latest" }),
            Helpers.TestProject.Key,
            NullLogger<DockerClaudeAgentExecutor>.Instance);

    private static DockerMountContext MakeMountContext(
        IReadOnlyDictionary<string, string> envVars)
    {
        return new DockerMountContext(
            mounts: Array.Empty<DockerMount>(),
            environmentVariables: envVars,
            pathMap: Array.Empty<(string, string)>(),
            tempFiles: new List<string>(),
            tempDirs: new List<string>());
    }

    /// <summary>The <c>-e</c> values that do not come from the run profile.</summary>
    private static List<string> MountEnv(string[] args)
    {
        var profileEnv = AgentRunProfile.Build(new DockerClaudeAgentOptions(), AgentKind.Claude, AgentRunProfile.UnleasedNetwork)
            .Select((a, i) => (a, i))
            .Where(x => x.a == "-e")
            .Select(x => AgentRunProfile.Build(new DockerClaudeAgentOptions(), AgentKind.Claude, AgentRunProfile.UnleasedNetwork)[x.i + 1])
            .ToHashSet();
        return args
            .Select((a, i) => (arg: a, idx: i))
            .Where(x => x.arg == "-e")
            .Select(x => args[x.idx + 1])
            .Where(v => !profileEnv.Contains(v))
            .ToList();
    }

    [Fact]
    public void BuildDockerArgumentList_MountContextEnvVar_EmitsDashE()
    {
        var executor = CreateExecutor();
        var ctx = MakeMountContext(new Dictionary<string, string>
        {
            ["GIT_OPTIONAL_LOCKS"] = "0",
        });

        var args = executor.BuildDockerArgumentList(
            "container1", "/host/prompts", ["--print"], ctx);

        Assert.Equal(new[] { "GIT_OPTIONAL_LOCKS=0" }, MountEnv(args));
    }

    [Fact]
    public void BuildDockerArgumentList_MultipleEnvVars_EmitsEachWithDashE()
    {
        var executor = CreateExecutor();
        var ctx = MakeMountContext(new Dictionary<string, string>
        {
            ["GIT_OPTIONAL_LOCKS"] = "0",
            ["LOG_LEVEL"] = "debug",
        });

        var args = executor.BuildDockerArgumentList(
            "container1", "/host/prompts", ["--print"], ctx);

        var envPairs = MountEnv(args);

        Assert.Equal(2, envPairs.Count);
        Assert.Contains("GIT_OPTIONAL_LOCKS=0", envPairs);
        Assert.Contains("LOG_LEVEL=debug", envPairs);
    }

    [Fact]
    public void BuildDockerArgumentList_EmptyEnvVars_OnlyTheProfileEnv()
    {
        var executor = CreateExecutor();
        var ctx = MakeMountContext(new Dictionary<string, string>());

        var args = executor.BuildDockerArgumentList(
            "container1", "/host/prompts", ["--print"], ctx);

        Assert.Empty(MountEnv(args));
        Assert.Contains("HTTPS_PROXY=http://egress-proxy:3128", args);
    }

    [Fact]
    public void BuildDockerArgumentList_NoMountContext_OnlyTheProfileEnv()
    {
        // Without a mount context, no mount env vars are emitted; the profile's proxy settings still are.
        var executor = CreateExecutor();

        var args = executor.BuildDockerArgumentList(
            "container1", "/host/prompts", ["--print"]);

        Assert.Empty(MountEnv(args));
        Assert.Contains("HTTPS_PROXY=http://egress-proxy:3128", args);
    }

    [Fact]
    public void BuildDockerArgumentList_EnvVarWithSpecialChars_PreservedLiterally()
    {
        // Values may contain '=', spaces, or other characters. The builder must
        // pass the VALUE portion verbatim — docker handles it from there.
        var executor = CreateExecutor();
        var ctx = MakeMountContext(new Dictionary<string, string>
        {
            ["KEY"] = "v=alue with spaces",
        });

        var args = executor.BuildDockerArgumentList(
            "container1", "/host/prompts", ["--print"], ctx);

        Assert.Equal(new[] { "KEY=v=alue with spaces" }, MountEnv(args));
    }
}
