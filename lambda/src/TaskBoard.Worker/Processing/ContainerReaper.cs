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

    /// <summary>
    /// Startup sweep (P4-1a, W5): removes this project's agent and check containers on this Docker host whose card has no
    /// live claim. Best effort: never throws.
    /// </summary>
    Task SweepAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// After a takeover (the previous holder's lease ran out) the old worker's containers may still be running
/// against the card's worktree. This removes them: agent runs (<c>{prefix}-{hash}-{card}-…</c> for each
/// configured <c>ContainerNamePrefix</c>), step checks
/// (<c>aiboard-chk-…</c>) and the session container (<c>aiboard-{hash}-{card}</c>). Operator support
/// containers (<c>aiboard-postgres</c>, <c>aiboard-grafana</c>) never match. Only containers created before
/// the new holder's claim are removed, by container id.
/// Containers named with the pre-upgrade hash (<see cref="ProjectKey.LegacyHash"/>) are matched too.
/// Limits: this Docker host only; two
/// databases on one host that share a project slug and card id share container names.
/// </summary>
public sealed class DockerContainerReaper(
    ProjectKey project,
    IEnumerable<string> containerNamePrefixes,
    ILogger<DockerContainerReaper> logger,
    ProcessRunnerDelegate? processRunner = null,
    TaskBoard.Board.Claims.PgWorkers? registry = null) : IContainerReaper
{
    /// <summary>The container label every agent and check container carries (the worker process that started it).</summary>
    public const string WorkerLabel = "aiboard.worker";

    private int _dockerWarned;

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
    internal sealed record Listed(string Id, string Name, DateTimeOffset? CreatedAt, string? Worker = null);

    private const string ListFormat = "{{.ID}}\t{{.Names}}\t{{.CreatedAt}}\t{{.Label \"" + WorkerLabel + "\"}}";

    /// <summary>
    /// Parses <c>docker ps --format "{{.ID}}\t{{.Names}}\t{{.CreatedAt}}\t{{.Label "aiboard.worker"}}"</c> lines and keeps those whose
    /// name matches. The fourth column (the worker label) may be missing or empty.
    /// </summary>
    internal static IReadOnlyList<Listed> MatchingContainers(string dockerPsOutput, Regex pattern)
    {
        var list = new List<Listed>();
        foreach (var line in dockerPsOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.TrimEnd('\r').Split('\t');
            if (parts.Length < 2) continue;
            var name = parts[1].Trim();
            if (parts[0].Trim().Length == 0 || !pattern.IsMatch(name)) continue;
            var worker = parts.Length > 3 && parts[3].Trim() is { Length: > 0 } w ? w : null;
            list.Add(new Listed(parts[0].Trim(), name, parts.Length > 2 ? ParseCreatedAt(parts[2]) : null, worker));
        }
        return list;
    }

    /// <summary>Every agent, check and session container of THIS project, any card (the capture group is the card id).</summary>
    internal static Regex AnyCardPattern(IEnumerable<string> prefixes, IEnumerable<string> projectHashes) =>
        new($"^(?:{string.Join("|", prefixes.Select(Regex.Escape))})(?:-struct)?-(?:{string.Join("|", projectHashes.Distinct().Select(Regex.Escape))})-(?<card>[0-9]+)(?:-|$)",
            RegexOptions.CultureInvariant);

    /// <summary>The card id in a matching container name, or null.</summary>
    internal static long? CardIdOf(Regex anyCardPattern, string name) =>
        anyCardPattern.Match(name) is { Success: true } m && long.TryParse(m.Groups["card"].Value, out var id) ? id : null;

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
                ["ps", "-a", "--no-trunc", "--format", ListFormat],
                Directory.GetCurrentDirectory(), 30, ct);
            if (code != 0)
            {
                WarnListFailed($"card {cardId}", stderr);
                return;
            }
            var claimedAt = new DateTimeOffset(DateTime.SpecifyKind(claimedAtUtc, DateTimeKind.Utc));
            var matching = MatchingContainers(stdout, pattern);
            // Same rule as the startup sweep (M4): a container labelled with a worker id this database does not know belongs to
            // another database with the same project slug and card id (a scratch DB). It is left alone.
            // Known limit: a label naming a worker row that was DELETED from this database (rows go after Workers:KeepHours) cannot be
            // told from another database's id, since worker ids are random. Such a container (a worker dead for over a day whose
            // container is still running) is left for the orphan warning at startup and a manual `docker rm -f`.
            var known = await KnownLabelledWorkersAsync(matching, ct);
            foreach (var c in matching)
            {
                if (known is not null && Guid.TryParse(c.Worker, out var labelled) && !known.Contains(labelled))
                {
                    logger.LogInformation("Card {CardId}: container {Container} belongs to a worker this database does not know; leaving it", cardId, c.Name);
                    continue;
                }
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

    /// <summary>The labelled worker ids among these containers that have a row in this database; null when there is no registry to ask.</summary>
    private async Task<HashSet<Guid>?> KnownLabelledWorkersAsync(IReadOnlyList<Listed> containers, CancellationToken ct)
    {
        if (registry is null) return null;
        var labelled = containers.Select(x => Guid.TryParse(x.Worker, out var g) ? g : (Guid?)null).Where(g => g is not null).Select(g => g!.Value).Distinct().ToList();
        return labelled.Count == 0 ? new HashSet<Guid>() : await registry.KnownWorkersAsync(labelled, ct);
    }

    /// <summary>One warning per process when Docker cannot be listed (a host without Docker, or a stopped daemon); later ones are debug lines.</summary>
    private void WarnListFailed(string what, string stderr)
    {
        if (Interlocked.Exchange(ref _dockerWarned, 1) == 0)
            logger.LogWarning("Could not list Docker containers for {What}: {Error}. Containers left by a stopped worker are not removed here; further failures are not repeated.", what, stderr.Trim());
        else
            logger.LogDebug("Could not list Docker containers for {What}: {Error}", what, stderr.Trim());
    }

    /// <summary>
    /// The startup sweep (W5, B2): list this project's containers FIRST (H2: a container exists only after its claim, so a
    /// claim read afterwards is never older than a container it could explain), then read which cards have a live claim, and
    /// remove by id every container whose card has none. A live claim keeps its containers whoever holds it (W1: only the lease
    /// says who is alive). A container labelled with a worker id this database does not know is never touched (M4: another
    /// database with the same project slug, such as a scratch one, must not reap this board's containers).
    /// </summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        try
        {
            var any = AnyCardPattern(_prefixes, [project.ShortHash, project.LegacyHash]);
            var (code, stdout, stderr) = await _run("docker", ["ps", "-a", "--no-trunc", "--format", ListFormat],
                Directory.GetCurrentDirectory(), 30, ct);
            if (code != 0) { WarnListFailed("the startup sweep", stderr); return; }

            var found = MatchingContainers(stdout, any).Select(c => (Container: c, Card: CardIdOf(any, c.Name))).Where(x => x.Card is not null).ToList();
            if (found.Count == 0) return;
            if (registry is null)
            {
                logger.LogDebug("Startup sweep skipped: no registry to read claims from");
                return;
            }

            var labelled = found.Select(x => Guid.TryParse(x.Container.Worker, out var g) ? g : (Guid?)null).Where(g => g is not null).Select(g => g!.Value).Distinct().ToList();
            var known = labelled.Count == 0 ? new HashSet<Guid>() : await registry.KnownWorkersAsync(labelled, ct);
            var live = await registry.LiveClaimedCardsAsync(project.Id, found.Select(x => x.Card!.Value).Distinct().ToList(), ct);

            foreach (var (c, card) in found)
            {
                if (Guid.TryParse(c.Worker, out var w) && !known.Contains(w))
                {
                    logger.LogInformation("Container {Container} belongs to a worker this database does not know; leaving it", c.Name);
                    continue;
                }
                if (live.Contains(card!.Value)) continue; // a live claim keeps its containers
                var (rc, _, err) = await _run("docker", ["rm", "-f", c.Id], Directory.GetCurrentDirectory(), 60, ct);
                if (rc == 0) logger.LogWarning("Startup sweep: removed container {Container} of card {CardId}, which has no live claim", c.Name, card);
                else logger.LogWarning("Startup sweep: could not remove container {Container}: {Error}", c.Name, err.Trim());
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The startup container sweep failed");
        }
    }
}
