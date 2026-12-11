using TaskBoard.RunTokens;

namespace TaskBoard.Worker.Clients;

/// <summary>
/// The Claude setup-token file (<c>%USERPROFILE%\.aiboard\claude.env</c>, or the path in <c>AIBOARD_CLAUDE_TOKEN_FILE</c>).
/// Since P3-b (D24) only the model gateway uses its content: agents get a signed run token instead. The worker still
/// checks the file at startup, so the owner gets a clear error early, and registers its value with
/// <see cref="SecretRedactor"/> so nothing the worker writes can hold it. See docs/DockerSandbox.md, "Model gateway".
/// </summary>
/// <remarks>
/// The format is strict (<see cref="ClaudeEnvFile"/>, shared with the gateway). A file that does not match is refused,
/// and the error names the path and the broken rule, never any file content.
/// </remarks>
internal static class ClaudeTokenFile
{
    internal const string KeyName = ClaudeEnvFile.KeyName;
    internal const string PathVariable = "AIBOARD_CLAUDE_TOKEN_FILE";

    /// <summary>
    /// Test seam: when set, replaces the default token file path. A test assembly sets it once at
    /// load so no test ever touches the owner's real file.
    /// </summary>
    internal static string? DefaultPathOverride { get; set; }

    /// <summary>The token file: the test seam, else <c>AIBOARD_CLAUDE_TOKEN_FILE</c>, else <c>{UserProfile}/.aiboard/claude.env</c>.</summary>
    internal static string DefaultPath()
    {
        if (DefaultPathOverride is not null) return DefaultPathOverride;
        var fromEnvironment = Environment.GetEnvironmentVariable(PathVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment)) return fromEnvironment;
        return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aiboard", "claude.env");
    }

    /// <summary>Directory for per-run env files: <c>%LOCALAPPDATA%\aiboard\run-secrets</c>.</summary>
    internal static string RunSecretsRoot() =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "aiboard", "run-secrets");

    /// <summary>
    /// Parses the file and registers the token with <see cref="SecretRedactor"/>.
    /// Throws <see cref="ClaudeTokenUnavailableException"/> (path + rule, no content) when it is unusable or missing.
    /// </summary>
    internal static string Load(string path)
    {
        string value;
        try { value = ClaudeEnvFile.Read(path); }
        catch (OwnerFileException ex)
        {
            throw new ClaudeTokenUnavailableException(
                $"Claude token file '{path}' cannot be used: {ex.Rule}. See docs/DockerSandbox.md, \"Model gateway\".");
        }
        SecretRedactor.Register(value);
        return value;
    }

    /// <summary>Deletes crash leftovers: run-secrets subdirectories older than <paramref name="maxAge"/>. Best effort.</summary>
    internal static void SweepRunSecrets(TimeSpan maxAge, string? root = null)
    {
        var cutoff = DateTime.UtcNow - maxAge;
        try
        {
            root ??= RunSecretsRoot();
            if (!Directory.Exists(root)) return;
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                try
                {
                    if (Directory.GetCreationTimeUtc(dir) < cutoff)
                        Directory.Delete(dir, recursive: true);
                }
                catch
                {
                    // Best effort: a locked directory is retried by the next sweep.
                }
            }
        }
        catch
        {
            // Best effort.
        }
    }
}
