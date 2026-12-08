namespace TaskBoard.Worker.Processing;

/// <summary>
/// Agents write <c>.aiboard/</c> scratch files that the worker later reads (contract, fixes, results,
/// evidence) and overwrites (task files, comments, step spec). A symbolic link or junction planted
/// there would make the worker read or overwrite a file outside the worktree with its own
/// permissions. <see cref="ScrubAiboard"/> removes every link under <c>.aiboard/</c> without following
/// it. Call it whenever no agent is running and before the worker touches <c>.aiboard/</c>: at run
/// start and right after each agent invocation.
/// </summary>
public static class WorktreeLinks
{
    public const string ScratchDir = ".aiboard";

    /// <summary>Removes links under <c>{worktree}/.aiboard</c> (and the folder itself if it is a link). Returns the removed paths.</summary>
    public static IReadOnlyList<string> ScrubAiboard(string worktree, ILogger? logger = null)
    {
        var removed = new List<string>();
        var root = Path.Combine(worktree, ScratchDir);
        if (IsLink(root))
        {
            DeleteLink(root);
            removed.Add(ScratchDir);
        }
        else if (Directory.Exists(root))
        {
            Scrub(root, worktree, removed);
        }
        // A link's name is agent-chosen text: keep a registered secret out of the log and the returned list.
        for (var i = 0; i < removed.Count; i++)
            removed[i] = Clients.SecretRedactor.Redact(removed[i]);
        foreach (var path in removed)
            logger?.LogWarning("Removed a link the agent left at {Path}; links under .aiboard/ are not allowed", path);
        return removed;
    }

    private static void Scrub(string dir, string worktree, List<string> removed)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
        {
            if (IsLink(entry))
            {
                DeleteLink(entry);
                removed.Add(Path.GetRelativePath(worktree, entry).Replace('\\', '/'));
            }
            else if (Directory.Exists(entry))
            {
                Scrub(entry, worktree, removed);
            }
        }
    }

    /// <summary>True when <paramref name="path"/> exists and is a symbolic link, junction, or other reparse point. Never follows it.</summary>
    public static bool IsLink(string path)
    {
        try
        {
            if (new FileInfo(path).LinkTarget is not null) return true; // also dangling links and junctions
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; // does not follow the link
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when any part of <paramref name="fullPath"/> below <paramref name="root"/> (the root itself is
    /// trusted) is a link, or the path is not under the root at all.
    /// </summary>
    public static bool HasLinkBelow(string root, string fullPath)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rel = Path.GetRelativePath(rootFull, Path.GetFullPath(fullPath));
        if (rel == ".") return false;
        if (Path.IsPathRooted(rel) || rel == ".." || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return true;
        var current = rootFull;
        foreach (var part in rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (IsLink(current)) return true;
            if (!File.Exists(current) && !Directory.Exists(current)) return false; // nothing further exists
        }
        return false;
    }

    /// <summary>Deletes the link itself, never its target.</summary>
    private static void DeleteLink(string path)
    {
        try { File.Delete(path); } // file links; on Unix also directory symlinks
        catch (UnauthorizedAccessException) { Directory.Delete(path, recursive: false); } // Windows directory symlink or junction
        catch (IOException) { Directory.Delete(path, recursive: false); }
        if (IsLink(path)) Directory.Delete(path, recursive: false);
    }
}
