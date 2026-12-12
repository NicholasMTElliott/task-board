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
