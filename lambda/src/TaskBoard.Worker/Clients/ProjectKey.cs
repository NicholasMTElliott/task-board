using System.Security.Cryptography;
using System.Text;
using TaskBoard.Board;

namespace TaskBoard.Worker.Clients;

/// <summary>
/// The project this worker process runs against: <c>board_project.project_id</c>.
/// Every run-data row and metrics query is keyed by <see cref="Id"/>.
/// </summary>
public sealed class ProjectKey
{
    public ProjectKey(string id)
    {
        if (!ProjectSlug.IsValid(id))
            throw new ArgumentException($"Project id '{id}' is not a valid project slug (lowercase letters, digits, dashes).", nameof(id));
        Id = id;
        ShortHash = ComputeShortHash(id);
        LegacyHash = ComputeShortHash("db:" + id);
    }

    /// <summary>The project id (slug).</summary>
    public string Id { get; }

    /// <summary>
    /// 8 lowercase hex chars of SHA-256(<see cref="Id"/>). Only used in Docker container names,
    /// so the orphan reaper can tell one project's containers from another's
    /// (a dash-separated slug alone would be ambiguous: "demo" vs "e2e-demo").
    /// </summary>
    public string ShortHash { get; }

    /// <summary>
    /// The hash containers were named with before the project key replaced the old identifier:
    /// 8 hex of SHA-256("db:{Id}"). Lets the reaper stop containers a pre-upgrade worker started.
    /// </summary>
    public string LegacyHash { get; }

    /// <summary>Resolves the key from <c>DbBoard:Project</c>. Throws when missing or invalid so startup fails fast.</summary>
    public static ProjectKey FromOptions(DbBoardOptions? options)
    {
        var id = options?.Project;
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidOperationException(
                "Project key cannot be resolved: required config key 'DbBoard:Project' is missing or empty. " +
                "Set it in appsettings.json, .aiboard/appsettings.json, an env var, or a CLI flag.");
        if (!ProjectSlug.IsValid(id))
            throw new InvalidOperationException(
                $"Project key cannot be resolved: 'DbBoard:Project' value '{id}' is not a valid project id " +
                "(lowercase letters, digits and dashes; must not start with a dash; at most 63 characters).");
        return new ProjectKey(id);
    }

    public override string ToString() => Id;

    private static string ComputeShortHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        var sb = new StringBuilder(8);
        for (var i = 0; i < 4; i++)
            sb.Append(bytes[i].ToString("x2"));
        return sb.ToString();
    }
}
