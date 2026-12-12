using System.Text.Json;

namespace TaskBoard.Worker.Clients;

/// <summary>
/// Stages a throwaway per-run <c>~/.claude</c> directory for a container: a <c>settings.json</c>
/// (onboarding already done) and, optionally, a <c>credentials.json</c>. Used by the Qwen builder (dummy credentials), which binds
/// the two FILES read-only into the agent's tmpfs <c>~/.claude</c> (never the folder: a host folder there fails for the agent's uid on
/// Linux). The Claude builder mounts no config; it passes <c>--settings</c> inline.
/// The caller adds the returned directory to the mount context's temp dirs.
/// </summary>
internal static class SyntheticClaudeConfig
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <param name="tempDirs">
    /// The mount context's cleanup list. The directory is added the moment it is created, before anything is
    /// written into it, so a failed or cancelled write cannot leave it behind.
    /// </param>
    internal static async Task<string> StageAsync(
        string dirPrefix, object settings, string? credentialsJson, List<string> tempDirs, CancellationToken ct)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"{dirPrefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        tempDirs.Add(dir);

        await File.WriteAllTextAsync(
            Path.Combine(dir, "settings.json"),
            JsonSerializer.Serialize(settings, Indented),
            ct);

        if (credentialsJson is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "credentials.json"), credentialsJson, ct);
        }

        return dir;
    }
}
