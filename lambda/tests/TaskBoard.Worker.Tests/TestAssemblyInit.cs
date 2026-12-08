using System.Runtime.CompilerServices;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests;

/// <summary>
/// Runs once when the test assembly loads. Points the default Claude token file at a path that never
/// exists, so no test ever reads the owner's real <c>%USERPROFILE%\.aiboard\claude.env</c>.
/// Tests that need token mode set <see cref="DockerClaudeAgentOptions.TokenFile"/> to a fixture file.
/// </summary>
internal static class TestAssemblyInit
{
#pragma warning disable CA2255 // The ModuleInitializer attribute should not be used in libraries
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Init()
    {
        ClaudeTokenFile.DefaultPathOverride = Path.Combine(
            Path.GetTempPath(), "aiboard-tests-no-token-" + Guid.NewGuid().ToString("N"), "claude.env");
    }
}
