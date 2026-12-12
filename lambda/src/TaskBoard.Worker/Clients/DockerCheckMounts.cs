using Microsoft.Extensions.Logging;

namespace TaskBoard.Worker.Clients;

/// <summary>What a step-check container needs to run git: mounts, env, and the temp files to delete afterwards.</summary>
public sealed record CheckMountSet(
    IReadOnlyList<DockerMount> Mounts,
    IReadOnlyDictionary<string, string> Environment,
    IReadOnlyList<string> TempFiles);

/// <summary>
/// Mounts for a server-side step check (P3-5): the same worktree + read-only base <c>.git</c> + <c>.git</c>
/// override + git env the agent containers get, and nothing else (no credentials, prompts or extra mounts).
/// </summary>
public sealed class DockerCheckMounts : DockerMountBuilderBase
{
    /// <summary>
    /// Builds the mount set for <paramref name="worktreePath"/>. Throws <see cref="InvalidOperationException"/>
    /// when the worktree's gitfile cannot be parsed (the caller reports a check error).
    /// </summary>
    public static async Task<CheckMountSet> BuildAsync(string worktreePath, ILogger logger, CancellationToken ct)
    {
        if (ReadWorktreeGitdirPath(worktreePath) is not { } gitdir
            || GetBaseGitPath(gitdir) is null
            || GetWorktreeName(gitdir) is null)
        {
            throw new InvalidOperationException("The check worktree's .git file could not be read, so git cannot run in the check.");
        }

        var mounts = new List<DockerMount>();
        var temp = new List<string>();
        var pathMap = new List<(string HostPrefix, string ContainerPrefix)>();
        try
        {
            await AddWorkspaceAndGitMountsAsync(worktreePath, mounts, temp, pathMap, logger, ct);
        }
        catch
        {
            foreach (var f in temp)
                try { File.Delete(f); } catch { /* best effort */ }
            throw;
        }

        var env = new Dictionary<string, string>();
        AddGitEnvironment(env);
        return new CheckMountSet(mounts, env, temp);
    }
}
