using System.Text.RegularExpressions;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Processing;

/// <summary>Stops the Docker containers an earlier worker left running for a card.</summary>
public interface IContainerReaper
{
    /// <summary>
    /// Removes the card's containers that were created BEFORE <paramref name="claimedAtUtc"/> (the new holder's
    /// claim time), so a late or stale reaper can never remove a container its successor started.
    /// Best effort: never throws; failures are logged.
    /// </summary>
    Task StopCardContainersAsync(string cardId, DateTime claimedAtUtc, CancellationToken ct);
}

/// <summary>
/// After a takeover (the previous holder's lease ran out) the old worker's containers may still be running
/// against the card's worktree. This removes them: agent runs (<c>{prefix}-{hash}-{card}-…</c> for each
/// configured <c>ContainerNamePrefix</c>), the OpenCode structurer (<c>{prefix}-struct-…</c>), step checks
/// (<c>aiboard-chk-…</c>) and the session container (<c>aiboard-{hash}-{card}</c>). Operator support
/// containers (<c>aiboard-postgres</c>, <c>aiboard-grafana</c>) never match. Only containers created before
/// the new holder's claim are removed, by container id.
/// Containers named with the pre-upgrade hash (<see cref="ProjectKey.LegacyHash"/>) are matched too.
/// Limits: this Docker host only; host (<c>--unsafe</c>) executors leave CLI processes it cannot stop; two
/// databases on one host that share a project slug and card id share container names.
/// </summary>
public sealed class DockerContainerReaper(
    ProjectKey project,
    IEnumerable<string> containerNamePrefixes,
    ILogger<DockerContainerReaper> logger,
    ProcessRunnerDelegate? processRunner = null) : IContainerReaper
{
    public const string CheckPrefix = "aiboard-chk";
    public const string SessionPrefix = "aiboard";

    private readonly ProcessRunnerDelegate _run = processRunner ?? ProcessRunner.RunProcessAsync;
    private readonly string[] _prefixes = containerNamePrefixes
        .Append(CheckPrefix).Append(SessionPrefix)
        .Select(p => p.Trim().TrimEnd('-'))
        .Where(p => p.Length > 0)
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    /// <summary>The pattern a container name must match to belong to this project and card.</summary>
    internal static Regex NamePattern(IEnumerable<string> prefixes, string projectHash, string cardId) =>
        NamePattern(prefixes, [projectHash], cardId);

    /// <summary>Same, accepting any of several project hashes (current and pre-upgrade).</summary>
    internal static Regex NamePattern(IEnumerable<string> prefixes, IEnumerable<string> projectHashes, string cardId) =>
        new($"^(?:{string.Join("|", prefixes.Select(Regex.Escape))})(?:-struct)?-(?:{string.Join("|", projectHashes.Distinct().Select(Regex.Escape))})-{Regex.Escape(cardId)}(?:-|$)",
            RegexOptions.CultureInvariant);

    /// <summary>One listed container: immutable id, name, creation time (null when the time could not be read).</summary>
    internal sealed record Listed(string Id, string Name, DateTimeOffset? CreatedAt);

    /// <summary>Parses <c>docker ps --format "{{.ID}}\t{{.Names}}\t{{.CreatedAt}}"</c> lines and keeps those whose name matches.</summary>
    internal static IReadOnlyList<Listed> MatchingContainers(string dockerPsOutput, Regex pattern)
    {
        var list = new List<Listed>();
        foreach (var line in dockerPsOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('\t');
            if (parts.Length < 2) continue;
            var name = parts[1].Trim();
            if (parts[0].Trim().Length == 0 || !pattern.IsMatch(name)) continue;
            list.Add(new Listed(parts[0].Trim(), name, parts.Length > 2 ? ParseCreatedAt(parts[2]) : null));
        }
        return list;
    }

    /// <summary>Docker prints <c>2026-12-08 10:30:00 -0500 EST</c>: local time, numeric offset, zone name.</summary>
    internal static DateTimeOffset? ParseCreatedAt(string text)
    {
        var t = text.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (t.Length < 3) return null;
        if (!DateTime.TryParseExact($"{t[0]} {t[1]}", "yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var local)) return null;
        var off = t[2];
        if (off.Length != 5 || (off[0] != '+' && off[0] != '-')
            || !int.TryParse(off.AsSpan(1, 2), out var hh) || !int.TryParse(off.AsSpan(3, 2), out var mm)) return null;
        var span = new TimeSpan(hh, mm, 0);
        return new DateTimeOffset(local, off[0] == '-' ? -span : span);
    }

    public async Task StopCardContainersAsync(string cardId, DateTime claimedAtUtc, CancellationToken ct)
    {
        try
        {
            var pattern = NamePattern(_prefixes, [project.ShortHash, project.LegacyHash], cardId);
            // No name filter: Docker's name filter would hide any configured prefix it does not match; the regex decides.
            var (code, stdout, stderr) = await _run("docker",
                ["ps", "-a", "--no-trunc", "--format", "{{.ID}}\t{{.Names}}\t{{.CreatedAt}}"],
                Directory.GetCurrentDirectory(), 30, ct);
            if (code != 0)
            {
                logger.LogWarning("Could not list containers for card {CardId}: {Error}", cardId, stderr.Trim());
                return;
            }
            var claimedAt = new DateTimeOffset(DateTime.SpecifyKind(claimedAtUtc, DateTimeKind.Utc));
            foreach (var c in MatchingContainers(stdout, pattern))
            {
                if (c.CreatedAt is not { } created)
                {
                    logger.LogWarning("Card {CardId}: container {Container} has no readable creation time; leaving it", cardId, c.Name);
                    continue;
                }
                if (created >= claimedAt)
                {
                    logger.LogInformation("Card {CardId}: container {Container} was created after this claim; leaving it", cardId, c.Name);
                    continue;
                }
                var name = c.Name;
                var (rc, _, err) = await _run("docker", ["rm", "-f", c.Id], Directory.GetCurrentDirectory(), 60, ct);
                if (rc == 0) logger.LogWarning("Card {CardId}: removed container {Container} left by a stopped worker", cardId, name);
                else logger.LogWarning("Card {CardId}: could not remove container {Container}: {Error}", cardId, name, err.Trim());
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not stop the containers of card {CardId}", cardId);
        }
    }
}
