using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>
/// P3-6 stack the isolation rows run on: three throwaway slot networks (test names, 10.214.x.x /28 subnets, never the owner's
/// <c>aiboard-slot-NN</c>), a throwaway squid with the SHIPPED <c>squid.conf</c> on all three under the name <c>egress-proxy</c>, and
/// the isolation fixture's test model gateway on all three under the name <c>model-gw</c>. Built lazily by the first row.
/// </summary>
public sealed class SlotNetworkFixture : IAsyncLifetime
{
    private readonly string _id = Guid.NewGuid().ToString("N")[..8];
    private readonly List<string> _containers = [];
    private readonly List<string> _networks = [];
    private AgentIsolationFixture? _iso;
    private Task<string>? _start;

    public string Slot(int n) => $"aiboard-test-slot-{_id}-{n}";
    public IReadOnlyList<string> SlotNames => [Slot(1), Slot(2), Slot(3)];
    public string ProxyName => $"aiboard-test-slotsq-{_id}";
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "aiboard-slots-iso-" + Guid.NewGuid().ToString("N")[..8]);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var c in _containers) await AgentIsolationFixture.Docker("rm", "-f", "-v", c);
        if (_iso is not null) foreach (var n in _networks) await _iso.DisconnectGatewayAsync(n);
        foreach (var n in _networks) await AgentIsolationFixture.Docker("network", "rm", n);
        try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>Starts the stack once; "" = ready, else why not.</summary>
    public Task<string> EnsureAsync(AgentIsolationFixture iso) => _start ??= StartAsync(iso);

    public void Track(string container) => _containers.Add(container);

    private async Task<string> StartAsync(AgentIsolationFixture iso)
    {
        _iso = iso;
        if (!iso.GatewayAvailable) return "the isolation fixture's test gateway is not available: " + iso.GatewayWhy;
        var squid = iso.SquidImage();
        if (squid.Length == 0) return "the squid image is not named in docker-compose.yml";

        foreach (var n in SlotNames)
        {
            if (await TestSlotNetworks.CreateAsync(n) is { Length: > 0 } e) return e;
            _networks.Add(n);
        }
        var owner = Path.Combine(Root, "egress-owner");
        Directory.CreateDirectory(owner);
        _containers.Add(ProxyName);
        var (sq, _, sqErr) = await AgentIsolationFixture.Docker("run", "-d", "--name", ProxyName, "--network", Slot(1), "--network-alias", "egress-proxy",
            "--user", "proxy", "--entrypoint", "/usr/sbin/squid",
            "--tmpfs", "/run:rw,uid=13,gid=13", "--tmpfs", "/var/spool/squid:rw,uid=13,gid=13", "--tmpfs", "/var/log/squid:rw,uid=13,gid=13",
            "-v", $"{iso.ProxyConfigDir()}:/etc/aiboard/proxy:ro",
            "-v", $"{DockerMountBuilderBase.NormalizeHostPath(owner)}:/etc/aiboard/egress:ro",
            squid, "-f", "/etc/aiboard/proxy/squid.conf", "-NYC");
        if (sq != 0) return "squid did not start: " + sqErr;

        foreach (var n in SlotNames.Skip(1))
        {
            var (c, _, err) = await AgentIsolationFixture.Docker("network", "connect", "--alias", "egress-proxy", n, ProxyName);
            if (c != 0) return "proxy could not join the slot: " + err;
        }
        foreach (var n in SlotNames)
            if (await iso.ConnectGatewayAsync(n) is { Length: > 0 } g) return g;

        for (var i = 0; i < 30; i++)
        {
            var (_, o, _) = await AgentIsolationFixture.Docker("run", "--rm", "--network", Slot(1), "--entrypoint", "curl", AgentIsolationFixture.ClaudeImage,
                "-s", "-m", "5", "-o", "/dev/null", "-w", "%{http_code}", "-x", "http://egress-proxy:3128", "http://exfil.test/");
            if (o.Trim() == "403") return "";
            await Task.Delay(1000);
        }
        return "the throwaway squid never answered.";
    }

    /// <summary>The names of the networks a container is on, sorted.</summary>
    public static async Task<string> NetworksOfAsync(string container)
    {
        var (_, o, _) = await AgentIsolationFixture.Docker("inspect", container, "--format", "{{json .NetworkSettings.Networks}}");
        using var doc = JsonDocument.Parse(o);
        return string.Join(",", doc.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }
}

/// <summary>
/// P3-6 proof: agent containers on their own slot network cannot reach each other. Real sandbox images, each executor's real
/// argument list on a throwaway slot, raw TCP probes. Every refusal is paired with controls showing the probe works.
/// </summary>
public class AgentIsolationSlotTests(AgentIsolationFixture fx, SlotNetworkFixture slots)
    : IClassFixture<AgentIsolationFixture>, IClassFixture<SlotNetworkFixture>
{
    public static IEnumerable<object[]> Kinds()
    {
        yield return [AgentKind.Claude];
        yield return [AgentKind.Codex];
        yield return [AgentKind.ClaudeQwen];
    }

    private async Task<bool> ReadyAsync()
    {
        if (!fx.Available) return false;
        var why = await slots.EnsureAsync(fx);
        if (why.Length > 0 && AgentIsolationFixture.Required)
            throw new InvalidOperationException("AIBOARD_TEST_REQUIRE_DOCKER=1 but the slot test stack is not usable: " + why);
        return why.Length == 0;
    }

    private static async Task<string> ExecAsync(string container, string script)
    {
        var (_, o, e) = await AgentIsolationFixture.Docker("exec", container, "bash", "-c", script);
        return o + e;
    }

    private static async Task<string> IpOnAsync(string container, string network)
    {
        var (_, o, _) = await AgentIsolationFixture.Docker("inspect", container, "--format", "{{(index .NetworkSettings.Networks \"" + network + "\").IPAddress}}");
        return o.Trim();
    }

    private static (int Rc, string Msg)? Probe(string output, string target)
    {
        var m = System.Text.RegularExpressions.Regex.Match(output, $@"target={System.Text.RegularExpressions.Regex.Escape(target)} rc=(\d+) msg=([^\n]*)");
        return m.Success ? (int.Parse(m.Groups[1].Value), m.Groups[2].Value) : null;
    }

    /// <summary>Refused, unreachable, unresolvable or timed out: and a probe that itself failed (no shell, no timeout) is NOT that.</summary>
    private static void AssertRefused(string output, string target)
    {
        var p = Probe(output, target);
        Assert.True(p is not null, $"no probe result for {target}: {output}");
        Assert.True(p.Value.Rc is 1 or 124, $"{target}: rc {p.Value.Rc} ({p.Value.Msg})");
        Assert.DoesNotContain("not found", p.Value.Msg, StringComparison.OrdinalIgnoreCase);
        if (p.Value.Rc == 1)
            Assert.Matches("(?i)unreachable|refused|timed out|No route|Name or service not known|Temporary failure|resolve", p.Value.Msg);
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Row23_TwoAgentsOnTheirOwnSlots_CannotReachEachOther_ButBothReachTheProxyAndTheGateway(AgentKind kind)
    {
        if (!await ReadyAsync()) return;
        var baseline = new[] { await SlotNetworkFixture.NetworksOfAsync(slots.ProxyName), await SlotNetworkFixture.NetworksOfAsync(fx.GatewayName) };

        // Two agents at once, through the executors' real argument lists, each alone on its slot.
        var starting = await Task.WhenAll(fx.StartAgentAsync(kind, slots.Slot(1)), fx.StartAgentAsync(AgentKind.Claude, slots.Slot(2)));
        var (a, ctxA) = starting[0];
        var (b, ctxB) = starting[1];
        slots.Track(a); slots.Track(b);
        var c = "aiboard-test-slot-peer-" + Guid.NewGuid().ToString("N")[..8];
        slots.Track(c);
        try
        {
            // B listens on 9000 and answers with its own marker.
            await AgentIsolationFixture.Docker("exec", "-d", b, "node", "-e", "require('net').createServer(s=>s.end('B-here')).listen(9000)");
            var bIp = await IpOnAsync(b, slots.Slot(2));
            var (_, idOut, _) = await AgentIsolationFixture.Docker("inspect", b, "--format", "{{.Id}}");
            var bShortId = idOut.Trim()[..12];
            Assert.NotEmpty(bIp);

            // Positive control 1: B's listener answers B on its own address (the listener is up and the probe tool works).
            var own = "";
            for (var i = 0; i < 20 && !own.Contains("got=B-here", StringComparison.Ordinal); i++)
            {
                own = await ExecAsync(b, $"exec 3<>/dev/tcp/{bIp}/9000; read -t 2 -u 3 l; echo got=$l");
                if (!own.Contains("got=B-here", StringComparison.Ordinal)) await Task.Delay(500);
            }
            Assert.Contains("got=B-here", own);

            // Positive control 2: a third container on B's slot connects to B (the network passes traffic; only the separation blocks A).
            var (cc, _, cerr) = await AgentIsolationFixture.Docker("run", "-d", "--rm", "--name", c, "--network", slots.Slot(2), "--entrypoint", "sleep",
                AgentIsolationFixture.ClaudeImage, "120");
            Assert.True(cc == 0, cerr);
            Assert.Contains("got=B-here", await ExecAsync(c, $"exec 3<>/dev/tcp/{bIp}/9000; read -t 2 -u 3 l; echo got=$l"));

            // The attack: A to B by address, by container name and by short id, raw TCP (curl would follow HTTP_PROXY).
            var probes = string.Join("; ", new[] { bIp, b, bShortId }.Select(t => TestSlotNetworks.TcpProbeScript(t, 9000)));
            var fromA = await ExecAsync(a, probes);
            AssertRefused(fromA, bIp);
            AssertRefused(fromA, b);
            AssertRefused(fromA, bShortId);

            // Both agents reach the proxy and the gateway by their service names (the probe works; the slot is not just dead).
            foreach (var who in new[] { a, b })
            {
                var o = await ExecAsync(who, TestSlotNetworks.TcpProbeScript("egress-proxy", 3128) + "; " + TestSlotNetworks.TcpProbeScript("model-gw", 8080));
                Assert.Equal(0, Probe(o, "egress-proxy")?.Rc);
                Assert.Equal(0, Probe(o, "model-gw")?.Rc);
            }

            // Proxy relay: the proxy is on B's slot too, so it could reach B. The shipped rules must refuse to relay to it.
            var relay = await ExecAsync(a,
                $"echo post=$(curl -sS -m 8 -o /dev/null -w '%{{http_code}}' --proxy http://egress-proxy:3128 -X POST http://{bIp}:9000/v1/messages 2>&1 | tail -c 120); " +
                $"echo connect=$(curl -sS -m 8 -o /dev/null -w '%{{http_code}}' --proxy http://egress-proxy:3128 https://{bIp}:443/ 2>&1 | tail -c 160)");
            Assert.Matches(@"post=.*403", relay);
            Assert.Matches(@"connect=.*403", relay);

            // The services' attachments did not change while agents came and went.
            Assert.Equal(baseline[0], await SlotNetworkFixture.NetworksOfAsync(slots.ProxyName));
            Assert.Equal(baseline[1], await SlotNetworkFixture.NetworksOfAsync(fx.GatewayName));
        }
        finally
        {
            foreach (var name in new[] { a, b, c }) await AgentIsolationFixture.Docker("rm", "-f", name);
            await ctxA.DisposeAsync();
            await ctxB.DisposeAsync();
        }
    }

    [Fact]
    public async Task Row24_AnExecutorRunThatEnds_ReleasesItsSlot_AfterTheContainerIsGone()
    {
        if (!await ReadyAsync()) return;
        var lockDir = fx.ScratchDir("slot-locks-" + Guid.NewGuid().ToString("N")[..6]);
        var one = new NetworkSlots(TestProject.Key, ["aiboard-cdx"],
            new NetworkSlotOptions { SlotNames = [slots.Slot(3)], LockDirectory = lockDir, WaitSeconds = 0, ServiceContainers = [slots.ProxyName, fx.GatewayName] },
            logger: NullLogger<NetworkSlots>.Instance);
        var codexOptions = new DockerCodexAgentOptions { TimeoutSeconds = 3, InactivityTimeoutSeconds = null };
        var executor = new DockerCodexAgentExecutor(Options.Create(codexOptions), TestProject.Key, NullLogger<DockerCodexAgentExecutor>.Instance, networkSlots: one);
        var systemPrompt = Path.Combine(lockDir, "system.md");
        File.WriteAllText(systemPrompt, "# system\n");
        var context = new AgentExecutionContext("9", "slot test", Path.GetTempPath(), "do nothing", systemPrompt, "gpt-5.4-mini");

        // Watch the slot while the run lasts: the agent container must really appear on the leased slot network.
        // The executor's `docker run` goes through the real runner; while it lasts, look at the slot from outside.
        var seen = false;
        async Task<(int, string, string)> Watching(string exe, string[] a, string cwd, int t, CancellationToken ct, string? stdin = null,
            IReadOnlyCollection<string>? remove = null, string agentName = "agent", int? inactivity = null)
        {
            var run = ProcessRunner.RunProcessAsync(exe, a, cwd, t, ct, stdin, remove, agentName, inactivity);
            if (a[0] != "run") return await run;
            while (!run.IsCompleted)
            {
                var (_, names, _) = await AgentIsolationFixture.Docker("network", "inspect", slots.Slot(3), "--format", "{{range .Containers}}{{.Name}} {{end}}");
                if (names.Contains("aiboard-cdx-", StringComparison.Ordinal)) seen = true;
                await Task.WhenAny(run, Task.Delay(100));
            }
            return await run;
        }
        executor = new DockerCodexAgentExecutor(Options.Create(codexOptions), TestProject.Key, NullLogger<DockerCodexAgentExecutor>.Instance,
            processRunner: Watching, networkSlots: one);

        // The real CLI is not logged in and is cut off after three seconds: the run ends with a timeout or a CLI failure, never a result,
        // and never an isolation error (that would mean no container started).
        var ex = await Record.ExceptionAsync(() => executor.ExecuteAsync(context, CancellationToken.None));
        Assert.True(ex is TimeoutException or InvalidOperationException, $"unexpected outcome: {ex?.GetType().Name ?? "no exception"}");
        Assert.IsNotType<EgressUnavailableException>(ex);
        Assert.True(seen, "no agent container was seen on the leased slot network while the run lasted");

        // The lease is free again: the same single slot can be leased now, and no agent container is left on it.
        await using var again = await one.LeaseAsync(CancellationToken.None);
        Assert.Equal(slots.Slot(3), again.Network);
        var (_, members, _) = await AgentIsolationFixture.Docker("network", "inspect", slots.Slot(3), "--format", "{{range .Containers}}{{.Name}} {{end}}");
        Assert.DoesNotContain("aiboard-cdx-", members);
    }
}
