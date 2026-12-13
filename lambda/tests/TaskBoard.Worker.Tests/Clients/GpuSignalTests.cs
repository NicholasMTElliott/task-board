using Microsoft.Extensions.Logging.Abstractions;
using TaskBoard.Board.Claims;
using TaskBoard.Board.Resources;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>
/// P4-4 slice 4: the GPU's outside-use signal. Canned CSV, a fake reader and a temp hold file only: nothing here runs the vendor
/// tool, touches the owner's hold file, or reaches anything outside the test.
/// </summary>
public class GpuSignalTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aiboard-gpu-" + Guid.NewGuid().ToString("N")[..8]);
    private string HoldPath => Path.Combine(_dir, "gpu-hold");

    public GpuSignalTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private sealed class FakeReader(params GpuSample?[] samples) : IGpuUsageReader
    {
        private int _i;
        public int Reads;
        public GpuSample? Constant { get; set; }

        public Task<GpuSample?> ReadAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Reads);
            if (Constant is not null) return Task.FromResult<GpuSample?>(Constant);
            var s = samples.Length == 0 ? null : samples[Math.Min(_i++, samples.Length - 1)];
            return Task.FromResult(s);
        }
    }

    private static GpuSample S(int util) => new(util, 1000, 24000);

    private GpuSignalPublisher Publisher(FakeResourceStore store, IGpuUsageReader reader, TimeSpan? grace = null) =>
        new(store, reader, new GpuSignalOptions
        {
            HoldFilePath = HoldPath,
            SampleInterval = TimeSpan.Zero,
            CacheFor = TimeSpan.Zero,
            GraceAfterOwnLease = grace ?? TimeSpan.FromSeconds(10),
        }, "host-a", "w", NullLogger<GpuSignalPublisher>.Instance);

    // ── CSV ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Csv_ParsesOneLine()
    {
        var s = GpuCsv.Parse("37, 2048, 24576\n");
        Assert.Equal(new GpuSample(37, 2048, 24576), s);
        Assert.Equal(22528, s!.MemoryFreeMiB);
    }

    [Fact]
    public void Csv_SeveralGpus_TakesTheBusiest()
    {
        Assert.Equal(80, GpuCsv.Parse("10, 100, 8000\n80, 7000, 8000\n5, 0, 8000")!.UtilizationPercent);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("N/A, N/A, N/A")]
    [InlineData("12, 100")]
    [InlineData("12, 100, 8000, 4")]
    [InlineData("101, 100, 8000")]
    [InlineData("-1, 100, 8000")]
    [InlineData("12, 9000, 8000")]
    [InlineData("12, 100, 0")]
    [InlineData("12, abc, 8000")]
    [InlineData("NVIDIA-SMI has failed because it couldn't communicate with the NVIDIA driver.")]
    public void Csv_AnythingUnexpected_IsUnknown_NotBusy(string output) => Assert.Null(GpuCsv.Parse(output));

    [Fact]
    public void Csv_NullIsUnknown() => Assert.Null(GpuCsv.Parse(null));

    // ── Hold file ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void HoldFile_Absent_IsNotHeld() => Assert.Null(GpuHoldFile.Read(HoldPath));

    [Fact]
    public void HoldFile_Present_GivesItsFirstLine()
    {
        File.WriteAllText(HoldPath, "rendering the trailer\nsecond line is ignored\n");
        Assert.Equal("rendering the trailer", GpuHoldFile.Read(HoldPath));
    }

    [Fact]
    public void HoldFile_EmptyFile_IsHeldWithNoReason()
    {
        File.WriteAllText(HoldPath, "");
        Assert.Equal("", GpuHoldFile.Read(HoldPath));
    }

    [Fact]
    public void HoldFile_ALongFirstLine_IsCutAt80()
    {
        File.WriteAllText(HoldPath, new string('x', 500));
        Assert.Equal(GpuHoldFile.MaxReasonLength, GpuHoldFile.Read(HoldPath)!.Length);
    }

    [Fact]
    public void HoldFile_ControlCharacters_AreStripped()
    {
        File.WriteAllText(HoldPath, "game\u001b[31m night\u0007\u0000 on\r\n");
        var reason = GpuHoldFile.Read(HoldPath)!;
        Assert.DoesNotContain(reason, char.IsControl);
        Assert.Contains("game", reason);
        Assert.Contains("night", reason);
    }

    [Fact]
    public void HoldFile_ABinaryFile_StillCountsAsHeld()
    {
        File.WriteAllBytes(HoldPath, [0xFF, 0xFE, 0x00, 0x01, 0x02]);
        Assert.NotNull(GpuHoldFile.Read(HoldPath));
    }

    [Fact]
    public void HoldFile_AFolderAtThePath_CountsAsHeld()
    {
        Directory.CreateDirectory(HoldPath);
        Assert.Equal("", GpuHoldFile.Read(HoldPath));
    }

    // ── The rule ────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Rule_IsTheMeanAgainstTheThreshold()
    {
        Assert.True(GpuBusyRule.IsBusy([S(90), S(90), S(90)], 25, false, false));
        Assert.True(GpuBusyRule.IsBusy([S(10), S(90), S(10)], 25, false, false)); // mean 36.7: a mixed reading still counts
        Assert.False(GpuBusyRule.IsBusy([S(10), S(10), S(20)], 25, false, false)); // mean 13.3
        Assert.True(GpuBusyRule.IsBusy([S(25)], 25, false, false)); // at the threshold
        Assert.False(GpuBusyRule.IsBusy([S(24)], 25, false, false));
    }

    [Fact]
    public void Rule_OurOwnLoad_IsNotOutsideUse()
    {
        Assert.False(GpuBusyRule.IsBusy([S(95), S(95)], 25, ownLeaseLive: true, false));
        Assert.False(GpuBusyRule.IsBusy([S(95), S(95)], 25, false, inGraceAfterOwnLease: true));
        Assert.False(GpuBusyRule.IsBusy([], 25, false, false)); // no reading is not busy
    }

    // ── The publisher ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Publisher_BusyUtilization_MarksBothGatedResources_OnTheHostKey()
    {
        var store = new FakeResourceStore();
        var p = Publisher(store, new FakeReader { Constant = S(80) });

        await p.RefreshAsync(default);

        Assert.Equal("gpu-utilization", store.Published[ResourceKeys.For("gpu", "host", "host-a")].Reason);
        Assert.Equal("gpu-utilization", store.Published[ResourceKeys.For("local-llm", "host", "host-a")].Reason);
        Assert.Equal(TimeSpan.FromSeconds(30), store.Published[ResourceKeys.For("gpu", "host", "host-a")].For);
    }

    [Fact]
    public async Task Publisher_QuietGpu_PublishesNothing()
    {
        var store = new FakeResourceStore();
        await Publisher(store, new FakeReader { Constant = S(3) }).RefreshAsync(default);
        Assert.Empty(store.Published);
        Assert.Empty(store.ExternalLog);
    }

    [Fact]
    public async Task Publisher_WritesOnlyOnChange_AndClearsWhenQuiet()
    {
        var store = new FakeResourceStore();
        var reader = new FakeReader { Constant = S(80) };
        var p = Publisher(store, reader);

        await p.RefreshAsync(default);
        await p.RefreshAsync(default);
        await p.RefreshAsync(default);
        Assert.Equal(2, store.ExternalLog.Count(l => l.StartsWith("set:"))); // one write per key, not per refresh

        reader.Constant = S(1);
        await p.RefreshAsync(default);
        Assert.Equal(2, store.ExternalLog.Count(l => l.StartsWith("clear:")));
        Assert.Empty(store.Published);

        await p.RefreshAsync(default); // already quiet: no further writes
        Assert.Equal(2, store.ExternalLog.Count(l => l.StartsWith("clear:")));
    }

    [Fact]
    public async Task Publisher_RewritesALiveMark_WhenLittleIsLeft()
    {
        var store = new FakeResourceStore();
        var reader = new FakeReader { Constant = S(80) };
        var p = new GpuSignalPublisher(store, reader, new GpuSignalOptions
        {
            HoldFilePath = HoldPath, SampleInterval = TimeSpan.Zero, CacheFor = TimeSpan.Zero,
            PublishFor = TimeSpan.FromMilliseconds(300), RepublishWhenLeft = TimeSpan.FromMilliseconds(200),
        }, "host-a", "w", NullLogger<GpuSignalPublisher>.Instance);

        await p.RefreshAsync(default);
        await Task.Delay(150); // 150 ms in: less than 200 ms of the 300 ms left
        await p.RefreshAsync(default);

        Assert.Equal(4, store.ExternalLog.Count(l => l.StartsWith("set:"))); // both keys, twice
    }

    [Fact]
    public async Task Publisher_HoldFile_Marks_WithItsReason_AndNeverRunsTheReader()
    {
        File.WriteAllText(HoldPath, "playing a game");
        var store = new FakeResourceStore();
        var reader = new FakeReader { Constant = S(1) };

        await Publisher(store, reader).RefreshAsync(default);

        Assert.Equal("hold-file", store.Published[ResourceKeys.For("gpu", "host", "host-a")].Reason);
        Assert.Equal("playing a game", store.Published[ResourceKeys.For("gpu", "host", "host-a")].Detail);
        Assert.Equal(0, reader.Reads);
    }

    [Fact]
    public async Task Publisher_RemovingTheHoldFile_ClearsTheMark()
    {
        File.WriteAllText(HoldPath, "x");
        var store = new FakeResourceStore();
        var p = Publisher(store, new FakeReader { Constant = S(1) });
        await p.RefreshAsync(default);
        Assert.NotEmpty(store.Published);

        File.Delete(HoldPath);
        await p.RefreshAsync(default);

        Assert.Empty(store.Published);
    }

    [Fact]
    public async Task Publisher_UnknownReadings_AreNotBusy()
    {
        var store = new FakeResourceStore();
        var reader = new FakeReader(null, null, null);
        await Publisher(store, reader).RefreshAsync(default);
        Assert.Equal(3, reader.Reads);
        Assert.Empty(store.Published);
    }

    [Fact]
    public async Task Publisher_MixedSamples_UseTheMeanOfTheValidOnes()
    {
        var store = new FakeResourceStore();
        await Publisher(store, new FakeReader(S(90), null, S(70))).RefreshAsync(default); // mean 80
        Assert.NotEmpty(store.Published);
    }

    [Fact]
    public async Task Publisher_OurOwnLiveLease_IsNotOutsideUse()
    {
        var store = new FakeResourceStore().With("gpu", 1);
        await store.TryAcquireAsync(["gpu"], new LeaseOwner("p", 1, "t", null, "host-a"), TimeSpan.FromMinutes(1), default);

        await Publisher(store, new FakeReader { Constant = S(95) }).RefreshAsync(default);

        Assert.Empty(store.Published);
    }

    [Fact]
    public async Task Publisher_RightAfterOurLeaseEnded_UtilizationLagIsIgnored_ThenCounts()
    {
        var store = new FakeResourceStore();
        var p = Publisher(store, new FakeReader { Constant = S(95) }, grace: TimeSpan.FromMilliseconds(300));
        p.NoteOwnLeaseEnded();

        await p.RefreshAsync(default);
        Assert.Empty(store.Published); // the load is probably still ours winding down

        await Task.Delay(400);
        await p.RefreshAsync(default);
        Assert.NotEmpty(store.Published);
    }

    [Fact]
    public async Task Publisher_ReadsAtMostOncePerCacheWindow()
    {
        var store = new FakeResourceStore();
        var reader = new FakeReader { Constant = S(1) };
        var p = new GpuSignalPublisher(store, reader, new GpuSignalOptions
        {
            HoldFilePath = HoldPath, SampleInterval = TimeSpan.Zero, Samples = 1, CacheFor = TimeSpan.FromSeconds(30),
        }, "host-a", "w", NullLogger<GpuSignalPublisher>.Instance);

        await p.RefreshAsync(default);
        await p.RefreshAsync(default);
        await p.RefreshAsync(default);

        Assert.Equal(1, reader.Reads);
    }

    // ── With the decorator ──────────────────────────────────────────────────────────────────────────

    private static AgentExecutionContext Call(long card) => new(card.ToString(), "t", "ws", "p", "sys", null);

    private sealed class Rig
    {
        public FakeResourceStore Store { get; } = new();
        public ResourceLeaseContext Context { get; }

        public Rig(Func<FakeResourceStore, GpuSignalPublisher> makePublisher)
        {
            Store.With("gpu", 1);
            var timing = new ResourceLeaseTiming(TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5));
            Context = new ResourceLeaseContext(Store, new ResourceLeaseKeeper(Store, timing, NullLogger<ResourceLeaseKeeper>.Instance), timing,
                "proj", "host-a", TimeSpan.FromMilliseconds(200), () => null, NullLogger.Instance, makePublisher(Store), TimeSpan.FromMilliseconds(20));
        }
    }

    private sealed class Sleeper(TimeSpan delay, Func<Task>? during = null) : IAgentExecutor
    {
        public async Task<AgentResult> ExecuteAsync(AgentExecutionContext context, CancellationToken ct)
        {
            if (during is not null) await during();
            await Task.Delay(delay, ct);
            return new AgentResult(AgentOutcome.COMPLETE, "ok");
        }
    }

    [Fact]
    public async Task ALeaseOnTheGpu_WaitsWhileTheHoldFileExists_AndIsTakenWhenItGoes()
    {
        File.WriteAllText(HoldPath, "game");
        var reader = new FakeReader { Constant = S(1) };
        var rig = new Rig(s => Publisher(s, reader));
        var card = 8_100_001L;
        using var fence = ClaimFence.Enter(card, "tok");
        var exec = new ResourceLeasingExecutor(new Sleeper(TimeSpan.FromMilliseconds(10)), "gpu-provider", ["gpu"], rig.Context);

        var ex = await Assert.ThrowsAsync<ResourceBusyException>(() => exec.ExecuteAsync(Call(card), CancellationToken.None));
        Assert.Contains("outside the board", ex.Message);
        Assert.Equal(0, reader.Reads); // the hold file decided; the tool was not run

        File.Delete(HoldPath);
        var result = await exec.ExecuteAsync(Call(card), CancellationToken.None);
        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Empty(rig.Store.Published); // the mark was cleared
    }

    [Fact]
    public async Task ARunAlreadyHoldingALease_IsNotCancelled_WhenOutsideUseAppears()
    {
        var reader = new FakeReader { Constant = S(1) };
        var rig = new Rig(s => Publisher(s, reader));
        var card = 8_100_002L;
        using var fence = ClaimFence.Enter(card, "tok");
        var publisher = rig.Context.Gpu!;
        var exec = new ResourceLeasingExecutor(
            new Sleeper(TimeSpan.FromMilliseconds(500), async () =>
            {
                File.WriteAllText(HoldPath, "someone started a render");
                await publisher.RefreshAsync(default);
            }), "gpu-provider", ["gpu"], rig.Context);

        var result = await exec.ExecuteAsync(Call(card), CancellationToken.None);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome); // the new outside use gates new leases only
        Assert.Equal("hold-file", rig.Store.Published[ResourceKeys.For("gpu", "host", "host-a")].Reason);
        Assert.Equal(0, rig.Store.Live("gpu"));
    }

    [Fact]
    public async Task OtherResources_NeverTriggerTheGpuSignal()
    {
        var reader = new FakeReader { Constant = S(99) };
        var rig = new Rig(s => Publisher(s, reader));
        rig.Store.With("claude", 2);
        var card = 8_100_003L;
        using var fence = ClaimFence.Enter(card, "tok");

        await new ResourceLeasingExecutor(new Sleeper(TimeSpan.Zero), "claude", ["claude"], rig.Context)
            .ExecuteAsync(Call(card), CancellationToken.None);

        Assert.Equal(0, reader.Reads);
        Assert.Empty(rig.Store.Published);
    }
}
