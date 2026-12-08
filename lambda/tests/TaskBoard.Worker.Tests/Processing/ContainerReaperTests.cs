using Microsoft.Extensions.Logging.Abstractions;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Processing;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// The reaper stops the containers a dead worker left for one card. Tests use a fake process runner:
/// nothing here ever runs a real docker command.
/// </summary>
public class ContainerReaperTests
{
    private static readonly string Hash = TestProject.Key.ShortHash; // 9f86d081
    private static readonly string[] Prefixes = ["aiboard-run", "aiboard-cdx", "aiboard-cq", "aiboard-oc"];

    private static readonly System.Text.RegularExpressions.Regex Card12 =
        DockerContainerReaper.NamePattern(Prefixes.Append("aiboard-chk").Append("aiboard"), Hash, "12");

    [Theory]
    [InlineData("aiboard-run-9f86d081-12-1a2b3c4d")]   // DockerClaude
    [InlineData("aiboard-cdx-9f86d081-12-1a2b3c4d")]   // DockerCodex
    [InlineData("aiboard-cq-9f86d081-12-1a2b3c4d")]    // DockerClaudeQwen
    [InlineData("aiboard-oc-9f86d081-12-1a2b3c4d")]    // DockerOpenCode
    [InlineData("aiboard-oc-struct-9f86d081-12-1a2b3c4d")] // OpenCode structurer
    [InlineData("aiboard-chk-9f86d081-12-1-2-deadbeef")]   // step check: {card}-{label}-{n}
    [InlineData("aiboard-9f86d081-12")]                // session container
    public void Matches_ThisCardsContainers(string name) => Assert.Matches(Card12, name);

    [Theory]
    [InlineData("aiboard-run-9f86d081-123-1a2b3c4d")]  // card 123 shares the prefix "12"
    [InlineData("aiboard-9f86d081-123")]
    [InlineData("aiboard-chk-9f86d081-123-1-1-deadbeef")]
    [InlineData("aiboard-run-9f86d081-1-1a2b3c4d")]
    [InlineData("aiboard-run-ffffffff-12-1a2b3c4d")]   // another project
    [InlineData("aiboard-ffffffff-12")]
    [InlineData("aiboard-postgres")]
    [InlineData("aiboard-grafana")]
    [InlineData("other-run-9f86d081-12-1a2b3c4d")]
    public void DoesNotMatch_OtherCardsProjectsOrSupportContainers(string name) => Assert.DoesNotMatch(Card12, name);

    private static readonly DateTime ClaimedAt = new(2026, 12, 8, 15, 0, 0, DateTimeKind.Utc);

    private sealed record Fake(string Id, string Name, string Created);

    /// <summary>A fake docker that applies <c>--filter name=</c> (substring) like the real CLI and prints the requested format.</summary>
    private sealed class FakeDocker(params Fake[] containers)
    {
        public List<string[]> Calls { get; } = [];
        public ProcessRunnerDelegate Runner => (exe, args, cwd, timeout, ct, stdin, env, name, inactivity) =>
        {
            Calls.Add([exe, .. args]);
            if (args[0] != "ps") return Task.FromResult((0, "", ""));
            var filter = args.SkipWhile(a => a != "--filter").Skip(1).FirstOrDefault();
            var rows = containers.Where(c => filter is null || c.Name.Contains(filter["name=".Length..], StringComparison.Ordinal));
            return Task.FromResult((0, string.Join("\n", rows.Select(c => $"{c.Id}\t{c.Name}\t{c.Created}")) + "\n", ""));
        };
        public IEnumerable<string> Removed => Calls.Where(c => c[1] == "rm").Select(c => c[3]);
    }

    // 14:00 UTC, expressed in a -0500 zone: 09:00 -0500 EST.
    private const string Before = "2026-12-08 09:00:00 -0500 EST";
    private const string After = "2026-12-08 10:30:00 -0500 EST";   // 15:30 UTC

    [Fact]
    public async Task RemovesEachMatchById_AndNothingElse()
    {
        var docker = new FakeDocker(
            new("p1", "aiboard-postgres", Before), new("a1", "aiboard-run-9f86d081-12-aaaaaaaa", Before),
            new("b1", "aiboard-run-9f86d081-123-bbbbbbbb", Before), new("c1", "aiboard-chk-9f86d081-12-1-1-cccccccc", Before),
            new("s1", "aiboard-9f86d081-12", Before), new("g1", "aiboard-grafana", Before));
        var reaper = new DockerContainerReaper(TestProject.Key, Prefixes, NullLogger<DockerContainerReaper>.Instance, docker.Runner);

        await reaper.StopCardContainersAsync("12", ClaimedAt, CancellationToken.None);

        Assert.Equal(new[] { "a1", "c1", "s1" }, docker.Removed.ToArray());
    }

    [Fact]
    public async Task ContainerCreatedAfterTheClaim_IsNeverRemoved()
    {
        var docker = new FakeDocker(
            new("old", "aiboard-run-9f86d081-12-aaaaaaaa", Before),
            new("new", "aiboard-run-9f86d081-12-bbbbbbbb", After),       // the successor's container
            new("odd", "aiboard-run-9f86d081-12-cccccccc", "garbage"));  // unreadable time: left alone
        var reaper = new DockerContainerReaper(TestProject.Key, Prefixes, NullLogger<DockerContainerReaper>.Instance, docker.Runner);

        await reaper.StopCardContainersAsync("12", ClaimedAt, CancellationToken.None);

        Assert.Equal(["old"], docker.Removed.ToArray());
    }

    [Fact]
    public async Task LegacyHashContainer_IsRemovedWhenCreatedBeforeTheClaim_ButNotAfter()
    {
        var legacy = TestProject.Key.LegacyHash;
        Assert.NotEqual(TestProject.Key.ShortHash, legacy);
        var docker = new FakeDocker(
            new("old", $"aiboard-run-{legacy}-12-aaaaaaaa", Before),
            new("sess", $"aiboard-{legacy}-12", Before),
            new("new", $"aiboard-run-{legacy}-12-bbbbbbbb", After));
        var reaper = new DockerContainerReaper(TestProject.Key, Prefixes, NullLogger<DockerContainerReaper>.Instance, docker.Runner);

        await reaper.StopCardContainersAsync("12", ClaimedAt, CancellationToken.None);

        Assert.Equal(["old", "sess"], docker.Removed.ToArray());
    }

    [Fact]
    public async Task AnotherProjectsLegacyHash_IsNotMatched()
    {
        var other = new ProjectKey("other");
        var docker = new FakeDocker(
            new("o1", $"aiboard-run-{other.LegacyHash}-12-aaaaaaaa", Before),
            new("o2", $"aiboard-run-{other.ShortHash}-12-aaaaaaaa", Before));
        var reaper = new DockerContainerReaper(TestProject.Key, Prefixes, NullLogger<DockerContainerReaper>.Instance, docker.Runner);

        await reaper.StopCardContainersAsync("12", ClaimedAt, CancellationToken.None);

        Assert.Empty(docker.Removed);
    }

    [Fact]
    public async Task UsesTheConfiguredPrefixes_EvenOnesDockerWouldNotFilterForAiboard()
    {
        var docker = new FakeDocker(
            new("x", "acme-agents-9f86d081-12-x", Before), new("y", "aiboard-run-9f86d081-12-y", Before));
        var reaper = new DockerContainerReaper(TestProject.Key, ["acme-agents"], NullLogger<DockerContainerReaper>.Instance, docker.Runner);

        await reaper.StopCardContainersAsync("12", ClaimedAt, CancellationToken.None);

        // aiboard-run is not configured here, so only the acme container goes; the listing never hides a configured prefix.
        Assert.Equal(["x"], docker.Removed.ToArray());
        Assert.DoesNotContain(docker.Calls, c => c.Contains("--filter"));
    }

    [Theory]
    [InlineData("2026-12-08 09:00:00 -0500 EST", 14)]
    [InlineData("2026-12-08 16:00:00 +0100 CET", 15)]
    public void ParseCreatedAt_ReadsDockerFormat(string text, int utcHour) =>
        Assert.Equal(new DateTimeOffset(2026, 12, 8, utcHour, 0, 0, TimeSpan.Zero), DockerContainerReaper.ParseCreatedAt(text));

    [Fact]
    public async Task ListFailure_IsLoggedNotThrown_AndNothingIsRemoved()
    {
        var calls = 0;
        var reaper = new DockerContainerReaper(TestProject.Key, Prefixes, NullLogger<DockerContainerReaper>.Instance,
            (exe, args, cwd, timeout, ct, stdin, env, name, inactivity) =>
            {
                calls++;
                return Task.FromResult((1, "", "Cannot connect to the Docker daemon"));
            });

        await reaper.StopCardContainersAsync("12", ClaimedAt, CancellationToken.None);

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task RunnerException_IsSwallowed_AndTheNextRemovalStillRuns()
    {
        var removed = new List<string>();
        var reaper = new DockerContainerReaper(TestProject.Key, Prefixes, NullLogger<DockerContainerReaper>.Instance,
            (exe, args, cwd, timeout, ct, stdin, env, name, inactivity) =>
            {
                if (args[0] == "ps")
                    return Task.FromResult((0, $"ida\taiboard-run-9f86d081-12-a\t{Before}\nidb\taiboard-run-9f86d081-12-b\t{Before}", ""));
                removed.Add(args[2]);
                return Task.FromResult(removed.Count == 1 ? (1, "", "No such container") : (0, "", ""));
            });

        await reaper.StopCardContainersAsync("12", ClaimedAt, CancellationToken.None);
        Assert.Equal(2, removed.Count);

        var throwing = new DockerContainerReaper(TestProject.Key, Prefixes, NullLogger<DockerContainerReaper>.Instance,
            (exe, args, cwd, timeout, ct, stdin, env, name, inactivity) => throw new InvalidOperationException("docker missing"));
        await throwing.StopCardContainersAsync("12", ClaimedAt, CancellationToken.None); // does not throw
    }
}
