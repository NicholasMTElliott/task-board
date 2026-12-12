using System.Runtime.CompilerServices;
using TaskBoard.RunTokens;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests;

/// <summary>
/// Runs once when the test assembly loads. Points the Claude token file and the model-gateway key file at fixtures in a
/// private temp folder, so no test ever reads the owner's real <c>%USERPROFILE%\.aiboard\claude.env</c> or
/// <c>model-gw.key</c> (P3-b). A test that needs a missing or broken file changes the seam and restores it.
/// </summary>
internal static class TestAssemblyInit
{
    internal static string FixtureDir { get; private set; } = "";

#pragma warning disable CA2255 // The ModuleInitializer attribute should not be used in libraries
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Init()
    {
        FixtureDir = Path.Combine(Path.GetTempPath(), "aiboard-tests-secrets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(FixtureDir);

        var tokenFile = Path.Combine(FixtureDir, "claude.env");
        File.WriteAllText(tokenFile, "CLAUDE_CODE_OAUTH_TOKEN=test-fixture-token-" + Guid.NewGuid().ToString("N") + "\n");
        var keyFile = Path.Combine(FixtureDir, "model-gw.key");
        File.WriteAllText(keyFile, RunTokenKeyFile.Generate());

        var toolsKeyFile = Path.Combine(FixtureDir, "tools.key");
        File.WriteAllText(toolsKeyFile, RunTokenKeyFile.Generate());

        ClaudeTokenFile.DefaultPathOverride = tokenFile;
        ModelGatewayKey.DefaultPathOverride = keyFile;
        ToolsKey.DefaultPathOverride = toolsKeyFile;

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(FixtureDir, recursive: true); } catch { /* best effort */ }
        };
    }
}
