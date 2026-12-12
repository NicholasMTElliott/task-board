using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>Unit tests of the slot lease (P3-6): lock files on a temp folder, docker scripted.</summary>
public sealed class NetworkSlotsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aiboard-slots-" + Guid.NewGuid().ToString("N")[..8]);
    private static readonly string[] Names = ["t-slot-01", "t-slot-02", "t-slot-03"];
    private static readonly string Own = $"aiboard-run-{Helpers.TestProject.Key.ShortHash}-7-abcd1234";

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort */ } }

    /// <summary>Scripted docker: what each slot network reports (the part after "true false"), and every call made.</summary>
    private sealed class FakeDocker
    {
        public Dictionary<string, string> Slots { get; } = Names.ToDictionary(n => n, _ => "true false aiboard-egress-proxy aiboard-model-gw aiboard-tool-gw");
        public List<string[]> Calls { get; } = [];
        public int RemoveExit { get; set; }

        public Task<(int, string, string)> Run(string exe, string[] args, string cwd, int timeout, CancellationToken ct,
            string? stdin = null, IReadOnlyCollection<string>? remove = null, string agentName = "agent", int? inactivity = null)
        {
            lock (Calls) Calls.Add(args);
            if (args[0] == "network" && args[1] == "inspect")
                return Task.FromResult(Slots.TryGetValue(args[2], out var o) ? (0, o + "\n", "") : (1, "", "Error: No such network: " + args[2]));
            if (args[0] == "rm") return Task.FromResult((RemoveExit, "", RemoveExit == 0 ? "" : "cannot remove"));
            return Task.FromResult((1, "", "unexpected"));
        }
    }

    private NetworkSlots Slots(FakeDocker docker, int waitSeconds = 0, string[]? names = null) =>
        new(Helpers.TestProject.Key, ["aiboard-run", "aiboard-cdx", "aiboard-cq"],
            new NetworkSlotOptions
            {
                WaitSeconds = waitSeconds, RetryDelay = TimeSpan.FromMilliseconds(20),
                SlotNames = names ?? Names, LockDirectory = _dir,
            },
            docker.Run, NullLogger<NetworkSlots>.Instance);

    [Fact]
    public void DefaultSlotNames_AreSixteenAiboardSlots()
    {
        var names = NetworkSlots.DefaultSlotNames();
        Assert.Equal(16, names.Count);
        Assert.Equal("aiboard-slot-01", names[0]);
        Assert.Equal("aiboard-slot-16", names[15]);
    }

    [Fact]
    public async Task Lease_ReturnsAFreeSlot_AndTwoLeasesNeverShareOne()
    {
        var slots = Slots(new FakeDocker());

        await using var a = await slots.LeaseAsync(CancellationToken.None);
        await using var b = await slots.LeaseAsync(CancellationToken.None);
        await using var c = await slots.LeaseAsync(CancellationToken.None);

        Assert.Equal(3, new[] { a.Network, b.Network, c.Network }.Distinct().Count());
        Assert.All(new[] { a.Network, b.Network, c.Network }, n => Assert.Contains(n, Names));
    }

    [Fact]
    public async Task AllSlotsBusy_ThrowsUnavailable_AfterTheWait()
    {
        var slots = Slots(new FakeDocker());
        await using var a = await slots.LeaseAsync(CancellationToken.None);
        await using var b = await slots.LeaseAsync(CancellationToken.None);
        await using var c = await slots.LeaseAsync(CancellationToken.None);

        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() => slots.LeaseAsync(CancellationToken.None));
        Assert.Contains("all 3 agent slot networks", ex.Message);
    }

    [Fact]
    public async Task BusyWorker_WaitsUntilASlotIsReleased()
    {
        var slots = Slots(new FakeDocker(), waitSeconds: 10, names: ["t-slot-01"]);
        var first = await slots.LeaseAsync(CancellationToken.None);

        var waiting = slots.LeaseAsync(CancellationToken.None);
        await Task.Delay(150);
        Assert.False(waiting.IsCompleted);

        await first.DisposeAsync();
        await using var second = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("t-slot-01", second.Network);
    }

    [Fact]
    public async Task Release_FreesTheLock_SoTheSlotCanBeLeasedAgain()
    {
        var slots = Slots(new FakeDocker(), names: ["t-slot-01"]);
        var first = await slots.LeaseAsync(CancellationToken.None);
        await first.DisposeAsync();
        await first.DisposeAsync(); // idempotent

        await using var again = await slots.LeaseAsync(CancellationToken.None);
        Assert.Equal("t-slot-01", again.Network);
    }

    [Fact]
    public async Task TwoInstances_ShareTheLocks_LikeTwoWorkers()
    {
        var one = Slots(new FakeDocker());
        var two = Slots(new FakeDocker());

        var leases = new List<INetworkSlotLease>();
        for (var i = 0; i < 3; i++) leases.Add(await (i % 2 == 0 ? one : two).LeaseAsync(CancellationToken.None));

        Assert.Equal(3, leases.Select(l => l.Network).Distinct().Count());
        await Assert.ThrowsAsync<EgressUnavailableException>(() => one.LeaseAsync(CancellationToken.None));
        foreach (var l in leases) await l.DisposeAsync();
    }

    [Fact]
    public async Task ParallelLeases_FromTwoInstances_NeverShareASlot()
    {
        var names = Enumerable.Range(1, 8).Select(i => $"t-slot-{i:00}").ToArray();
        var docker = new FakeDocker();
        docker.Slots.Clear();
        foreach (var n in names) docker.Slots[n] = "true false aiboard-egress-proxy";
        var one = Slots(docker, names: names);
        var two = Slots(docker, names: names);

        var leases = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => (i % 2 == 0 ? one : two).LeaseAsync(CancellationToken.None)));

        Assert.Equal(8, leases.Select(l => l.Network).Distinct().Count());
        foreach (var l in leases) await l.DisposeAsync();
    }

    [Fact]
    public async Task LeftoverContainerOfThisProject_IsRemoved_AndTheSlotUsed()
    {
        var docker = new FakeDocker();
        docker.Slots["t-slot-01"] = $"true false aiboard-egress-proxy {Own}";
        var slots = Slots(docker, names: ["t-slot-01"]);

        await using var lease = await slots.LeaseAsync(CancellationToken.None);

        Assert.Equal("t-slot-01", lease.Network);
        Assert.Contains(docker.Calls, c => c[0] == "rm" && c[1] == "-f" && c[2] == Own);
    }

    [Fact]
    public async Task LeftoverThatCannotBeRemoved_MakesTheSlotUnusable()
    {
        var docker = new FakeDocker { RemoveExit = 1 };
        docker.Slots["t-slot-01"] = $"true false {Own}";

        await Assert.ThrowsAsync<EgressUnavailableException>(() => Slots(docker, names: ["t-slot-01"]).LeaseAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("aiboard-run-deadbeef-7-abcd1234")]   // another project's agent
    [InlineData("some-other-container")]
    [InlineData("aiboard-postgres")]
    public async Task ForeignContainer_SkipsTheSlot_AndIsNeverRemoved(string foreign)
    {
        var docker = new FakeDocker();
        docker.Slots["t-slot-01"] = $"true false aiboard-egress-proxy {foreign}";
        var slots = Slots(docker, names: ["t-slot-01", "t-slot-02"]);

        await using var lease = await slots.LeaseAsync(CancellationToken.None);

        Assert.Equal("t-slot-02", lease.Network);
        Assert.DoesNotContain(docker.Calls, c => c[0] == "rm");
    }

    [Theory]
    [InlineData("false false")]
    [InlineData("false true")]
    [InlineData("true true")]
    [InlineData("")]
    public async Task SlotNotInternalOrWithIpv6_Throws_NamingTheFix(string inspect)
    {
        var docker = new FakeDocker();
        docker.Slots["t-slot-01"] = inspect;

        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() => Slots(docker, names: ["t-slot-01"]).LeaseAsync(CancellationToken.None));
        Assert.Contains("pwsh scripts/egress-proxy.ps1 up", ex.Message);
    }

    [Fact]
    public async Task MissingSlotNetwork_Throws_NamingTheFix()
    {
        var ex = await Assert.ThrowsAsync<EgressUnavailableException>(() =>
            Slots(new FakeDocker(), names: ["t-slot-99"]).LeaseAsync(CancellationToken.None));
        Assert.Contains("t-slot-99", ex.Message);
        Assert.Contains("pwsh scripts/egress-proxy.ps1 up", ex.Message);
    }

    [Fact]
    public async Task DockerFailure_BecomesUnavailable_NotARawException()
    {
        var slots = new NetworkSlots(Helpers.TestProject.Key, ["aiboard-run"],
            new NetworkSlotOptions { WaitSeconds = 0, SlotNames = ["t-slot-01"], LockDirectory = _dir },
            (_, _, _, _, _, _, _, _, _) => throw new System.ComponentModel.Win32Exception("docker not found"),
            NullLogger<NetworkSlots>.Instance);

        await Assert.ThrowsAsync<EgressUnavailableException>(() => slots.LeaseAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Cancellation_WhileWaiting_Propagates()
    {
        var slots = Slots(new FakeDocker(), waitSeconds: 30, names: ["t-slot-01"]);
        await using var held = await slots.LeaseAsync(CancellationToken.None);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slots.LeaseAsync(cts.Token));
    }

    // ── executors: the lease is held until the container is removed, then released ──

    private static AgentExecutionContext Context() => new(
        TargetCardId: "42", TargetCardTitle: "T", WorkspacePath: Path.GetTempPath(),
        TaskPrompt: "do it", SystemPromptFilePath: "/app/prompts/codex.md", Model: "gpt-5.4-mini");

    [Fact]
    public async Task CodexExecutor_RunsOnTheLeasedSlot_AndReleasesItAfterTheTimeoutCleanup()
    {
        var docker = new FakeDocker();
        var slots = Slots(docker, names: ["t-slot-01"]);
        string? runNetwork = null;
        bool? lockedDuringStop = null;
        var lockPath = Path.Combine(_dir, "01.lock");

        Task<(int, string, string)> Runner(string exe, string[] args, string cwd, int t, CancellationToken ct,
            string? stdin = null, IReadOnlyCollection<string>? remove = null, string agentName = "agent", int? inactivity = null)
        {
            if (args[0] == "run")
            {
                runNetwork = args[Array.IndexOf(args, "--network") + 1];
                throw new TimeoutException("too slow");
            }
            if (args[0] == "stop")
            {
                try { using var probe = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None); lockedDuringStop = false; }
                catch (IOException) { lockedDuringStop = true; }
                return Task.FromResult((0, "", ""));
            }
            return docker.Run(exe, args, cwd, t, ct, stdin, remove, agentName, inactivity);
        }

        var executor = new DockerCodexAgentExecutor(
            Options.Create(new DockerCodexAgentOptions { ContainerNamePrefix = "aiboard-cdx" }),
            Helpers.TestProject.Key, NullLogger<DockerCodexAgentExecutor>.Instance,
            processRunner: Runner, networkSlots: slots);

        await Assert.ThrowsAsync<TimeoutException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));

        Assert.Equal("t-slot-01", runNetwork);
        Assert.True(lockedDuringStop, "the slot must still be leased while the container is stopped");
        using var after = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None); // free now
    }

    [Fact]
    public async Task Executor_WithNoFreeSlot_ThrowsUnavailable_AndNeverStartsAContainer()
    {
        var docker = new FakeDocker();
        var slots = Slots(docker, names: ["t-slot-01"]);
        await using var held = await slots.LeaseAsync(CancellationToken.None);
        var ran = false;

        var executor = new DockerCodexAgentExecutor(
            Options.Create(new DockerCodexAgentOptions { ContainerNamePrefix = "aiboard-cdx" }),
            Helpers.TestProject.Key, NullLogger<DockerCodexAgentExecutor>.Instance,
            processRunner: (_, args, _, _, _, _, _, _, _) => { ran |= args[0] == "run"; return Task.FromResult((0, "", "")); },
            networkSlots: slots);

        await Assert.ThrowsAsync<EgressUnavailableException>(() => executor.ExecuteAsync(Context(), CancellationToken.None));
        Assert.False(ran);
    }

    [Fact]
    public void Profile_UsesTheGivenNetwork_AndFallsBackToAgentsOnlyWithoutOne()
    {
        var o = new DockerCodexAgentOptions();
        var leased = AgentRunProfile.Build(o, AgentKind.Codex, network: "aiboard-slot-05");
        var plain = AgentRunProfile.Build(o, AgentKind.Codex);

        Assert.Equal("aiboard-slot-05", leased[Array.IndexOf(leased.ToArray(), "--network") + 1]);
        Assert.Equal(AgentRunProfile.AgentsNetwork, plain[Array.IndexOf(plain.ToArray(), "--network") + 1]);
    }
}
