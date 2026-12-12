using Microsoft.Extensions.Configuration;

namespace TaskBoard.Worker.Configuration;

/// <summary>
/// Guards the repository-tracked config file <c>cwd/.aiboard/appsettings.json</c>.
/// A target repo's agents can edit that file, so it may set only a short allowlist of
/// keys. Everything else (Docker limits, gateways, database, executor) must come from
/// the worker's own config or the untracked <c>.aiboard/appsettings.user.json</c>.
/// </summary>
public static class ConfigLayerGuard
{
    /// <summary>Keys the tracked file may set (case-insensitive, ':' paths).</summary>
    public static readonly IReadOnlyList<string> AllowedKeys = new[]
    {
        "DbBoard:Project",
        "DbBoard:ProjectName",
        "PollIntervalSeconds",
        "GitTimeoutSeconds",
    };

    /// <summary>
    /// Returns one message per refused key in <paramref name="trackedFilePath"/>.
    /// Empty when the file is missing or sets only allowed keys. Values are never read into messages.
    /// </summary>
    public static IReadOnlyList<string> Check(string trackedFilePath)
    {
        if (!File.Exists(trackedFilePath))
            return Array.Empty<string>();

        IConfigurationRoot root;
        try
        {
            root = new ConfigurationBuilder()
                .AddJsonFile(trackedFilePath, optional: false, reloadOnChange: false)
                .Build();
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException)
        {
            return new[] { $"{trackedFilePath} is not valid JSON: {ex.Message}" };
        }

        var problems = new List<string>();
        foreach (var key in LeafKeys(root))
        {
            if (AllowedKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
                continue;
            problems.Add(
                $"{trackedFilePath} sets '{key}'. A repository's tracked config may set only " +
                $"{string.Join(", ", AllowedKeys)}. Move this setting to .aiboard/appsettings.user.json " +
                "(untracked) or the worker's own appsettings.");
        }
        return problems;
    }

    /// <summary>
    /// Applies the same allowlist to <c>.aiboard/appsettings.user.json</c> when git tracks it or does not
    /// ignore it (an agent's commit or a clone could then carry it). Ignored and untracked = the owner's
    /// private file, unguarded. Not a git repository = unguarded. A git repository whose state git cannot
    /// report fails closed.
    /// </summary>
    /// <param name="gitExecutable">Test seam: the git program to run.</param>
    public static IReadOnlyList<string> CheckUserFile(string userFilePath, string cwd, string gitExecutable = "git")
    {
        if (!File.Exists(userFilePath))
            return Array.Empty<string>();
        if (!IsInsideGitRepo(cwd))
            return Array.Empty<string>();

        var tracked = RunGit(gitExecutable, cwd, "ls-files", "--error-unmatch", "--", userFilePath);
        if (tracked is null)
            return new[] { FailClosed(userFilePath) };
        if (tracked == 0)
            return Check(userFilePath);
        if (tracked != 1)
            return new[] { FailClosed(userFilePath) };

        var ignored = RunGit(gitExecutable, cwd, "check-ignore", "-q", "--", userFilePath);
        return ignored switch
        {
            0 => Array.Empty<string>(),
            1 => Check(userFilePath),
            _ => new[] { FailClosed(userFilePath) },
        };
    }

    private static string FailClosed(string path) =>
        $"{path} exists in a git repository and git could not say whether it is tracked or ignored, " +
        "so its settings were not loaded. Fix git (or add the file to .gitignore) and run again.";

    private static bool IsInsideGitRepo(string dir)
    {
        for (var d = new DirectoryInfo(dir); d is not null; d = d.Parent)
        {
            var dotGit = Path.Combine(d.FullName, ".git");
            if (Directory.Exists(dotGit) || File.Exists(dotGit))
                return true;
        }
        return false;
    }

    /// <summary>Exit code of a git command, or null when it could not run or did not finish.</summary>
    private static int? RunGit(string gitExecutable, string cwd, params string[] args)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(gitExecutable)
            {
                WorkingDirectory = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return null;
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(30_000))
            {
                try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return null;
            }
            Task.WaitAll(outTask, errTask);
            return p.ExitCode;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    private static IEnumerable<string> LeafKeys(IConfiguration section)
    {
        foreach (var child in section.GetChildren())
        {
            var hasChildren = child.GetChildren().Any();
            if (hasChildren)
            {
                foreach (var leaf in LeafKeys(child))
                    yield return leaf;
            }
            else
            {
                yield return child.Path;
            }
        }
    }
}
