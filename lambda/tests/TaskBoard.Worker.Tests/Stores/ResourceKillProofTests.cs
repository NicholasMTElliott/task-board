using System.Diagnostics;
using Npgsql;
using TaskBoard.Board.Resources;
using TaskBoard.Worker.Tests.Helpers;
using Xunit.Abstractions;

namespace TaskBoard.Worker.Tests.Stores;

/// <summary>
/// P4-4 slice 4 exit rows, with a real second process (<c>TaskBoard.ResourceHolder</c>) on the scratch database: a holder that is
/// killed (<c>Kill(entireProcessTree)</c>) frees its slot when its lease runs out, and a process killed while it WAITS for a lease
/// leaves no row. No container, no GPU and no other stack is involved.
/// </summary>
public class ResourceKillProofTests(ITestOutputHelper output)
{
    private static readonly TimeSpan HolderTtl = TimeSpan.FromSeconds(3);

    private static Process StartHolder(ResourceStoreTests.Fixture f, string names, (long Id, string Token) card, int renewMs, string host = "host-a")
    {
        // Run it from its own build folder, so its own dependency list matches its own files:
        // .../tests/TaskBoard.Worker.Tests/bin/{config}/{tfm}/  ->  .../tests/TaskBoard.ResourceHolder/bin/{config}/{tfm}/
        var tfm = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var config = tfm.Parent!;
        var tests = config.Parent!.Parent!.Parent!;
        var dll = Path.Combine(tests.FullName, "TaskBoard.ResourceHolder", "bin", config.Name, tfm.Name, "TaskBoard.ResourceHolder.dll");
        Assert.True(File.Exists(dll), "TaskBoard.ResourceHolder.dll was not built: " + dll);
        var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(dll);
        psi.Environment["HOLDER_CONN"] = TestDb.ConnectionString;
        psi.Environment["HOLDER_PROJECT"] = f.Project;
        psi.Environment["HOLDER_CARD"] = card.Id.ToString();
        psi.Environment["HOLDER_TOKEN"] = card.Token;
        psi.Environment["HOLDER_HOST"] = host;
        psi.Environment["HOLDER_NAMES"] = names;
        psi.Environment["HOLDER_TTL_MS"] = ((int)HolderTtl.TotalMilliseconds).ToString();
        psi.Environment["HOLDER_RENEW_MS"] = renewMs.ToString();
        return Process.Start(psi)!;
    }

    private static async Task<string> WaitForLineAsync(Process p, string prefix, TimeSpan limit)
    {
        using var cts = new CancellationTokenSource(limit);
        while (true)
        {
            var line = await p.StandardOutput.ReadLineAsync(cts.Token) ?? throw new InvalidOperationException(
                "The holder exited: " + await p.StandardError.ReadToEndAsync());
            if (line.StartsWith(prefix, StringComparison.Ordinal)) return line;
        }
    }

    [Fact]
    public async Task AKilledHolder_FreesItsSlotAtExpiry_AndTheNextWorkerTakesIt()
    {
        await using var f = await ResourceStoreTests.Fixture.TryCreateAsync();
        if (f is null) return;
        var name = await f.ResourceAsync("global", 1);
        var holderCard = await f.CardAsync();
        var nextCard = await f.CardAsync();
        using var holder = StartHolder(f, name, holderCard, renewMs: 500);
        try
        {
            await WaitForLineAsync(holder, "ACQUIRED", TimeSpan.FromSeconds(60));

            // Alive and renewing: the slot stays taken well past one lease length.
            await Task.Delay(HolderTtl + TimeSpan.FromSeconds(1));
            Assert.False((await f.Store.TryAcquireAsync([name], f.Owner(nextCard), TimeSpan.FromMinutes(1), default)).Acquired);

            // Kill it. Its lease is still live until the last renewal's TTL runs out.
            var killedAt = Stopwatch.StartNew();
            holder.Kill(entireProcessTree: true);
            await holder.WaitForExitAsync();

            AcquireResult? taken = null;
            while (killedAt.Elapsed < HolderTtl + TimeSpan.FromSeconds(5))
            {
                var attempt = await f.Store.TryAcquireAsync([name], f.Owner(nextCard), TimeSpan.FromMinutes(1), default);
                if (attempt.Acquired) { taken = attempt; break; }
                await Task.Delay(100);
            }
            output.WriteLine($"slot taken {killedAt.Elapsed.TotalMilliseconds:F0} ms after the kill (TTL {HolderTtl.TotalMilliseconds:F0} ms)");

            Assert.NotNull(taken);
            Assert.True(killedAt.Elapsed <= HolderTtl + TimeSpan.FromSeconds(1), "the lease must run out at its TTL, not later");
            Assert.Equal(1, (await f.Store.PeekAsync([name], "host-a", default)).Single().Held); // the new holder only
        }
        finally
        {
            if (!holder.HasExited) holder.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task AProcessKilledWhileItWaits_LeavesNoRow()
    {
        await using var f = await ResourceStoreTests.Fixture.TryCreateAsync();
        if (f is null) return;
        var name = await f.ResourceAsync("global", 1);
        var other = await f.CardAsync();
        var waiterCard = await f.CardAsync();
        var held = await f.Store.TryAcquireAsync([name], f.Owner(other), TimeSpan.FromMinutes(5), default);
        Assert.True(held.Acquired);

        using var waiter = StartHolder(f, name, waiterCard, renewMs: 500);
        try
        {
            await WaitForLineAsync(waiter, "WAITING", TimeSpan.FromSeconds(60));
            await Task.Delay(1500); // it has been retrying the whole time

            waiter.Kill(entireProcessTree: true);
            await waiter.WaitForExitAsync();

            Assert.Equal(0, await f.Count("SELECT count(*) FROM resource_lease WHERE claim_token = $1", waiterCard.Token));
            Assert.Equal(1, await f.Count("SELECT count(*) FROM resource_lease WHERE resource_name = $1", name)); // only the real holder
        }
        finally
        {
            if (!waiter.HasExited) waiter.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task AWaiterThatIsNotKilled_TakesTheSlotTheMomentTheHolderLetsGo()
    {
        await using var f = await ResourceStoreTests.Fixture.TryCreateAsync();
        if (f is null) return;
        var name = await f.ResourceAsync("global", 1);
        var other = await f.CardAsync();
        var waiterCard = await f.CardAsync();
        var held = await f.Store.TryAcquireAsync([name], f.Owner(other), TimeSpan.FromMinutes(5), default);

        using var waiter = StartHolder(f, name, waiterCard, renewMs: 500);
        try
        {
            await WaitForLineAsync(waiter, "WAITING", TimeSpan.FromSeconds(60));
            await f.Store.ReleaseAsync(held.LeaseIds, default);

            await WaitForLineAsync(waiter, "ACQUIRED", TimeSpan.FromSeconds(15));
            Assert.Equal(1, await f.Count("SELECT count(*) FROM resource_lease WHERE claim_token = $1", waiterCard.Token));
        }
        finally
        {
            if (!waiter.HasExited) waiter.Kill(entireProcessTree: true);
        }
    }
}
