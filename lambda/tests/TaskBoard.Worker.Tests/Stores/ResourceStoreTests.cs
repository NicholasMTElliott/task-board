using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Npgsql;
using TaskBoard.Board.Claims;
using TaskBoard.Board.Resources;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests.Stores;

/// <summary>
/// P4-4 slice 1: the lease store on the real (scratch) database. Resource rows are global, so every test uses names of its own
/// ("t44-..."), its own project and its own cards, and asserts on its own rows only.
/// </summary>
public class ResourceStoreTests
{
    internal sealed class Fixture(NpgsqlDataSource ds) : IAsyncDisposable
    {
        public NpgsqlDataSource Ds { get; } = ds;
        public PgResourceStore Store { get; } = new(ds);
        public string Project { get; } = "p44t" + Guid.NewGuid().ToString("N")[..10];
        private readonly List<string> _names = [];

        public static async Task<Fixture?> TryCreateAsync()
        {
            var ds = await TestDb.TryOpenAsync();
            if (ds is null) return null;
            var f = new Fixture(ds);
            await TestDb.EnsureProjectAsync(ds, f.Project);
            return f;
        }

        public string Name(string suffix = "r")
        {
            var n = $"t44-{suffix}-{Guid.NewGuid():N}"[..28];
            _names.Add(n);
            return n;
        }

        public async Task<string> ResourceAsync(string scope, int capacity)
        {
            var name = Name();
            await Store.UpsertAsync([new ResourceDef(name, "custom", scope, capacity, [], true)], "test", default);
            return name;
        }

        public async Task<(long Id, string Token)> CardAsync(bool claimed = true)
        {
            await using var cmd = Ds.CreateCommand("INSERT INTO board_card (project_id, title, column_name) VALUES ($1, 'c', 'Ready for Design') RETURNING card_id");
            cmd.Parameters.AddWithValue(Project);
            var id = (long)(await cmd.ExecuteScalarAsync())!;
            var token = Guid.NewGuid().ToString("N");
            if (claimed)
            {
                await using var claim = Ds.CreateCommand("UPDATE board_card SET claim_token = $2, claim_expires_utc = now() + interval '10 minutes' WHERE card_id = $1");
                claim.Parameters.AddWithValue(id);
                claim.Parameters.AddWithValue(token);
                await claim.ExecuteNonQueryAsync();
            }
            return (id, token);
        }

        public LeaseOwner Owner((long Id, string Token) card, string host = "host-a", Guid? worker = null) =>
            new(Project, card.Id, card.Token, worker, host);

        public async Task<long> Count(string sql, params object[] args)
        {
            await using var cmd = Ds.CreateCommand(sql);
            foreach (var a in args) cmd.Parameters.AddWithValue(a);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }

        public async Task Exec(string sql, params object[] args)
        {
            await using var cmd = Ds.CreateCommand(sql);
            foreach (var a in args) cmd.Parameters.AddWithValue(a);
            await cmd.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                foreach (var n in _names)
                {
                    await Exec("DELETE FROM resource WHERE name = $1", n); // cascades its leases
                    await Exec("DELETE FROM resource_external WHERE resource_key = 'g|' || $1 OR resource_key LIKE 'h|%|' || $1 || '|%'", n);
                }
                await Exec("DELETE FROM worker WHERE project_id = $1", Project);
                await TestDb.DeleteProjectAsync(Ds, Project);
            }
            finally { await Ds.DisposeAsync(); }
        }
    }

    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task CapacityIsRespected_Under20RacingAcquirers_FromTwoStoreInstances()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        await using var second = NpgsqlDataSource.Create(TestDb.ConnectionString);
        var other = new PgResourceStore(second);
        var name = await f.ResourceAsync("global", 3);
        var card = await f.CardAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            Task.Run(() => (i % 2 == 0 ? f.Store : other).TryAcquireAsync([name], f.Owner(card), Ttl, default))));

        Assert.Equal(3, results.Count(r => r.Acquired));
        Assert.Equal(3, await f.Count("SELECT count(*) FROM resource_lease WHERE resource_name = $1", name));
        var blocked = results.First(r => !r.Acquired).Blocked!;
        Assert.Equal((name, 3, 3, false), (blocked.Resource, blocked.Held, blocked.Capacity, blocked.External));

        // Freed slots are taken again, never more than the cap.
        await f.Store.ReleaseAsync(results.Where(r => r.Acquired).SelectMany(r => r.Leases).ToList(), default);
        var again = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => f.Store.TryAcquireAsync([name], f.Owner(card), Ttl, default))));
        Assert.Equal(3, again.Count(r => r.Acquired));
    }

    [Fact]
    public async Task TwoResources_AreAllOrNothing_NoPartialRows()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var roomy = await f.ResourceAsync("global", 5);
        var tight = await f.ResourceAsync("global", 1);
        var card = await f.CardAsync();
        var held = await f.Store.TryAcquireAsync([tight], f.Owner(card), Ttl, default);
        Assert.True(held.Acquired);

        var result = await f.Store.TryAcquireAsync([roomy, tight], f.Owner(card), Ttl, default);

        Assert.False(result.Acquired);
        Assert.Equal(tight, result.Blocked!.Resource);
        Assert.Equal(0, await f.Count("SELECT count(*) FROM resource_lease WHERE resource_name = $1", roomy));
        Assert.Equal(1, await f.Count("SELECT count(*) FROM resource_lease WHERE resource_name = $1", tight));

        var both = await f.Store.TryAcquireAsync([roomy], f.Owner(card), Ttl, default);
        Assert.True(both.Acquired);
    }

    [Fact]
    public async Task TakingTwoResources_GivesTwoLeases_InTheOrderAsked()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var a = await f.ResourceAsync("global", 1);
        var b = await f.ResourceAsync("global", 1);
        var card = await f.CardAsync();

        var result = await f.Store.TryAcquireAsync([b, a], f.Owner(card), Ttl, default);

        Assert.Equal(2, result.LeaseIds.Count);
        Assert.Equal(b, await NameOf(f, result.LeaseIds[0]));
        Assert.Equal(a, await NameOf(f, result.LeaseIds[1]));
    }

    private static async Task<string> NameOf(Fixture f, Guid lease)
    {
        await using var cmd = f.Ds.CreateCommand("SELECT resource_name FROM resource_lease WHERE lease_id = $1");
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid, Value = lease });
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task AnExpiredLease_NoLongerCounts_AndRenewalNeverRevivesIt()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var name = await f.ResourceAsync("global", 1);
        var card = await f.CardAsync();
        var first = await f.Store.TryAcquireAsync([name], f.Owner(card), Ttl, default);
        Assert.False((await f.Store.TryAcquireAsync([name], f.Owner(card), Ttl, default)).Acquired);

        await f.Exec("UPDATE resource_lease SET expires_at_utc = now() - interval '1 second' WHERE lease_id = $1", first.LeaseIds[0]);

        Assert.Equal(0, (await f.Store.PeekAsync([name], "host-a", default)).Single().Held);
        Assert.Empty(await f.Store.RenewAsync(first.Leases, Ttl, default)); // gone for good
        Assert.Equal(0, (await f.Store.PeekAsync([name], "host-a", default)).Single().Held);
        Assert.True((await f.Store.TryAcquireAsync([name], f.Owner(card), Ttl, default)).Acquired);
    }

    [Fact]
    public async Task Renewal_BumpsOnlyLiveIds_AndReturnsThem()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var name = await f.ResourceAsync("global", 3);
        var card = await f.CardAsync();
        var ha = (await f.Store.TryAcquireAsync([name], f.Owner(card), TimeSpan.FromSeconds(30), default)).Leases[0];
        var hb = (await f.Store.TryAcquireAsync([name], f.Owner(card), TimeSpan.FromSeconds(30), default)).Leases[0];
        var (a, b) = (ha.Id, hb.Id);
        await f.Exec("UPDATE resource_lease SET expires_at_utc = now() - interval '1 second' WHERE lease_id = $1", b);

        var renewed = await f.Store.RenewAsync([ha, hb, new LeaseHandle(Guid.NewGuid(), "x")], TimeSpan.FromMinutes(10), default);

        Assert.Equal([a], renewed);
        Assert.Equal(1, await f.Count("SELECT count(*) FROM resource_lease WHERE lease_id = $1 AND expires_at_utc > now() + interval '9 minutes'", a));
        Assert.Empty(await f.Store.RenewAsync([], Ttl, default));
    }

    [Fact]
    public async Task Release_IsIdempotent()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var name = await f.ResourceAsync("global", 1);
        var card = await f.CardAsync();
        var lease = await f.Store.TryAcquireAsync([name], f.Owner(card), Ttl, default);

        await f.Store.ReleaseAsync(lease.Leases, default);
        await f.Store.ReleaseAsync(lease.Leases, default);
        await f.Store.ReleaseAsync([new LeaseHandle(Guid.NewGuid(), "x")], default);
        await f.Store.ReleaseAsync([], default);

        Assert.True((await f.Store.TryAcquireAsync([name], f.Owner(card), Ttl, default)).Acquired);
    }

    [Fact]
    public async Task AStaleOrMissingClaim_CannotTakeASlot()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var name = await f.ResourceAsync("global", 2);
        var live = await f.CardAsync();
        var unclaimed = await f.CardAsync(claimed: false);
        var expired = await f.CardAsync();
        await f.Exec("UPDATE board_card SET claim_expires_utc = now() - interval '1 second' WHERE card_id = $1", expired.Id);

        await Assert.ThrowsAsync<ClaimLostException>(() => f.Store.TryAcquireAsync([name], f.Owner(unclaimed), Ttl, default));
        await Assert.ThrowsAsync<ClaimLostException>(() => f.Store.TryAcquireAsync([name], f.Owner(expired), Ttl, default));
        await Assert.ThrowsAsync<ClaimLostException>(() => f.Store.TryAcquireAsync([name], f.Owner((live.Id, "someone-elses-token")), Ttl, default));
        await Assert.ThrowsAsync<ClaimLostException>(() => f.Store.TryAcquireAsync([name], f.Owner((long.MaxValue - 5, "x")), Ttl, default));

        Assert.Equal(0, await f.Count("SELECT count(*) FROM resource_lease WHERE resource_name = $1", name));
        Assert.True((await f.Store.TryAcquireAsync([name], f.Owner(live), Ttl, default)).Acquired);
    }

    [Fact]
    public async Task AnUnregisteredResource_IsAnError_NotASilentPass()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var card = await f.CardAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            f.Store.TryAcquireAsync(["t44-not-registered-" + Guid.NewGuid().ToString("N")], f.Owner(card), Ttl, default));

        Assert.Contains("not registered", ex.Message);
    }

    [Fact]
    public async Task HostScope_KeepsTwoHostsApart_AndOneHostTogether()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var gpu = await f.ResourceAsync("host", 1);
        var shared = await f.ResourceAsync("global", 1);
        var card = await f.CardAsync();

        Assert.True((await f.Store.TryAcquireAsync([gpu], f.Owner(card, "host-a"), Ttl, default)).Acquired);
        Assert.False((await f.Store.TryAcquireAsync([gpu], f.Owner(card, "host-a"), Ttl, default)).Acquired);
        Assert.True((await f.Store.TryAcquireAsync([gpu], f.Owner(card, "host-b"), Ttl, default)).Acquired);

        Assert.True((await f.Store.TryAcquireAsync([shared], f.Owner(card, "host-a"), Ttl, default)).Acquired);
        Assert.False((await f.Store.TryAcquireAsync([shared], f.Owner(card, "host-b"), Ttl, default)).Acquired); // global: every host counts

        var peekA = (await f.Store.PeekAsync([gpu, shared], "host-a", default)).ToDictionary(u => u.Name);
        var peekC = (await f.Store.PeekAsync([gpu, shared], "host-c", default)).ToDictionary(u => u.Name);
        Assert.Equal(1, peekA[gpu].Held);
        Assert.Equal(0, peekC[gpu].Held);
        Assert.Equal(1, peekC[shared].Held);
    }

    [Fact]
    public async Task DeletingAWorkerRow_FreesNothing()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var name = await f.ResourceAsync("global", 1);
        var card = await f.CardAsync();
        var worker = Guid.NewGuid();
        await using (var cmd = f.Ds.CreateCommand(
            "INSERT INTO worker (worker_id, project_id, display_name, host, os, mode, version, state) VALUES ($1, $2, 'w', 'h', 'os', 'polling', 'v', 'running')"))
        {
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid, Value = worker });
            cmd.Parameters.AddWithValue(f.Project);
            await cmd.ExecuteNonQueryAsync();
        }
        Assert.True((await f.Store.TryAcquireAsync([name], f.Owner(card, worker: worker), Ttl, default)).Acquired);

        await f.Exec("DELETE FROM worker WHERE project_id = $1", f.Project);

        Assert.Equal(1, (await f.Store.PeekAsync([name], "host-a", default)).Single().Held);
        Assert.False((await f.Store.TryAcquireAsync([name], f.Owner(card), Ttl, default)).Acquired);
    }

    [Fact]
    public async Task LockOrder_AcquireNeverWaitsBehindACardLockACardDeleteOrAProjectDelete()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var name = await f.ResourceAsync("global", 5);
        var card = await f.CardAsync();

        // 1. Another transaction holds the card row FOR UPDATE (a decision in flight).
        await using (var conn = await f.Ds.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await using (var lk = new NpgsqlCommand("SELECT 1 FROM board_card WHERE card_id = $1 FOR UPDATE", conn, tx))
            {
                lk.Parameters.AddWithValue(card.Id);
                await lk.ExecuteScalarAsync();
            }
            var r = await f.Store.TryAcquireAsync([name], f.Owner(card), Ttl, default).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(r.Acquired);
            await tx.RollbackAsync();
        }

        // 2. A card delete is in flight (uncommitted).
        await using (var conn = await f.Ds.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await using (var del = new NpgsqlCommand("DELETE FROM board_card WHERE card_id = $1", conn, tx))
            {
                del.Parameters.AddWithValue(card.Id);
                await del.ExecuteNonQueryAsync();
            }
            var r = await f.Store.TryAcquireAsync([name], f.Owner(card), Ttl, default).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(r.Acquired);
            await tx.RollbackAsync();
        }

        // 3. The whole project is being deleted (uncommitted).
        await using (var conn = await f.Ds.OpenConnectionAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await using (var del = new NpgsqlCommand("DELETE FROM board_card WHERE project_id = $1", conn, tx))
            {
                del.Parameters.AddWithValue(f.Project);
                await del.ExecuteNonQueryAsync();
            }
            await using (var del = new NpgsqlCommand("DELETE FROM board_project WHERE project_id = $1", conn, tx))
            {
                del.Parameters.AddWithValue(f.Project);
                await del.ExecuteNonQueryAsync();
            }
            var r = await f.Store.TryAcquireAsync([name], f.Owner(card), Ttl, default).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(r.Acquired); // reads the committed claim; the leases carry no foreign key to a card or a project
            await tx.RollbackAsync();
        }
    }

    [Fact]
    public async Task ADecision_IsNeverBlockedByAnAcquireHoldingTheResourceLock()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var name = await f.ResourceAsync("global", 5);
        var card = await f.CardAsync();

        await using var conn = await f.Ds.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var lk = new NpgsqlCommand("SELECT 1 FROM resource WHERE name = $1 FOR UPDATE", conn, tx))
        {
            lk.Parameters.AddWithValue(name);
            await lk.ExecuteScalarAsync(); // what an acquire holds for its few statements
        }

        await f.Exec("UPDATE board_card SET column_name = 'Designed' WHERE card_id = $1", card.Id).WaitAsync(TimeSpan.FromSeconds(5));
        await f.Store.RenewAsync([new LeaseHandle(Guid.NewGuid(), "x")], Ttl, default).WaitAsync(TimeSpan.FromSeconds(5)); // nor are renewals
        await tx.RollbackAsync();
    }

    [Fact]
    public async Task OutsideUse_BlocksOnlyItsOwnKey_AndClearsOrExpires()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var gpu = await f.ResourceAsync("host", 2);
        var card = await f.CardAsync();

        await f.Store.SetExternalAsync(ResourceKeys.For(gpu, "host", "host-a"), TimeSpan.FromMinutes(1), "hold-file", "rendering", "w1", default);

        var blocked = await f.Store.TryAcquireAsync([gpu], f.Owner(card, "host-a"), Ttl, default);
        Assert.False(blocked.Acquired);
        Assert.True(blocked.Blocked!.External);
        Assert.Equal("hold-file", blocked.Blocked.ExternalReason);
        Assert.Equal("rendering", blocked.Blocked.ExternalDetail);
        Assert.True((await f.Store.TryAcquireAsync([gpu], f.Owner(card, "host-b"), Ttl, default)).Acquired); // another host is free

        var peek = (await f.Store.PeekAsync([gpu], "host-a", default)).Single();
        Assert.True(peek.External);

        await f.Store.ClearExternalAsync(ResourceKeys.For(gpu, "host", "host-a"), default);
        Assert.True((await f.Store.TryAcquireAsync([gpu], f.Owner(card, "host-a"), Ttl, default)).Acquired);

        await f.Store.SetExternalAsync(ResourceKeys.For(gpu, "host", "host-c"), TimeSpan.FromMilliseconds(400), "gpu-utilization", null, "w1", default);
        Assert.False((await f.Store.TryAcquireAsync([gpu], f.Owner(card, "host-c"), Ttl, default)).Acquired);
        await Task.Delay(700);
        Assert.True((await f.Store.TryAcquireAsync([gpu], f.Owner(card, "host-c"), Ttl, default)).Acquired); // ran out by itself
    }

    [Fact]
    public async Task Upsert_ExplicitCapacityOverwrites_ADefaultOnlyCreates()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var name = f.Name();

        var created = (await f.Store.UpsertAsync([new ResourceDef(name, "custom", "global", 2, ["p1"], false)], "w1", default)).Single();
        Assert.False(created.CapacityChanged);
        Assert.Null(created.PreviousCapacity);

        // A default (not set by the owner) never overwrites.
        var def = (await f.Store.UpsertAsync([new ResourceDef(name, "custom", "global", 7, [], false)], "w2", default)).Single();
        Assert.False(def.CapacityChanged);
        Assert.Equal(2, await f.Count("SELECT capacity FROM resource WHERE name = $1", name));

        // An explicit value overwrites and says what it replaced.
        var changed = (await f.Store.UpsertAsync([new ResourceDef(name, "custom", "global", 4, ["p1", "p2"], true)], "w3", default)).Single();
        Assert.True(changed.CapacityChanged);
        Assert.Equal(2, changed.PreviousCapacity);
        Assert.Equal("w1", changed.PreviousWriter);
        Assert.Equal(4, await f.Count("SELECT capacity FROM resource WHERE name = $1", name));

        // The same explicit value again is not a change.
        Assert.False((await f.Store.UpsertAsync([new ResourceDef(name, "custom", "global", 4, [], true)], "w4", default)).Single().CapacityChanged);
    }

    [Fact]
    public async Task LoweringTheCapacity_DoesNotShrinkBelowLiveLeases_ItGatesNewOnes()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var name = await f.ResourceAsync("global", 3);
        var card = await f.CardAsync();
        for (var i = 0; i < 3; i++) Assert.True((await f.Store.TryAcquireAsync([name], f.Owner(card), Ttl, default)).Acquired);

        await f.Store.UpsertAsync([new ResourceDef(name, "custom", "global", 1, [], true)], "w", default);

        Assert.Equal(3, (await f.Store.PeekAsync([name], "host-a", default)).Single().Held); // running work is untouched
        Assert.False((await f.Store.TryAcquireAsync([name], f.Owner(card), Ttl, default)).Acquired);
    }

    [Fact]
    public async Task Cleanup_RemovesOnlyLongExpiredRows()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var name = await f.ResourceAsync("global", 5);
        var card = await f.CardAsync();
        var old = (await f.Store.TryAcquireAsync([name], f.Owner(card), Ttl, default)).LeaseIds[0];
        var recent = (await f.Store.TryAcquireAsync([name], f.Owner(card), Ttl, default)).LeaseIds[0];
        await f.Exec("UPDATE resource_lease SET expires_at_utc = now() - interval '2 hours' WHERE lease_id = $1", old);
        await f.Exec("UPDATE resource_lease SET expires_at_utc = now() - interval '5 minutes' WHERE lease_id = $1", recent);

        await f.Store.CleanupAsync(default);

        Assert.Equal(0, await f.Count("SELECT count(*) FROM resource_lease WHERE lease_id = $1", old));
        Assert.Equal(1, await f.Count("SELECT count(*) FROM resource_lease WHERE lease_id = $1", recent));
    }

    // ── Holders: a lease is renewed and freed only by the acquisition that took it ──────────────────────

    [Fact]
    public async Task Renewal_NeedsTheHolder_AndAnotherHoldersCredentialRenewsAndFreesNothing()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var name = await f.ResourceAsync("global", 2);
        var card = await f.CardAsync();
        var a = (await f.Store.TryAcquireAsync([name], f.Owner(card), TimeSpan.FromSeconds(30), default)).Leases[0];
        var b = (await f.Store.TryAcquireAsync([name], f.Owner(card), TimeSpan.FromSeconds(30), default)).Leases[0];
        Assert.NotEqual(a.Holder, b.Holder);

        // A holds a's id with B's credential: nothing is renewed, nothing is freed.
        var wrong = new LeaseHandle(a.Id, b.Holder);
        Assert.Empty(await f.Store.RenewAsync([wrong], TimeSpan.FromMinutes(10), default));
        await f.Store.ReleaseAsync([wrong], default);
        Assert.Equal(2, (await f.Store.PeekAsync([name], "host-a", default)).Single().Held);
        Assert.Equal(0, await f.Count("SELECT count(*) FROM resource_lease WHERE lease_id = $1 AND expires_at_utc > now() + interval '5 minutes'", a.Id));

        Assert.Equal([a.Id], await f.Store.RenewAsync([a, new LeaseHandle(b.Id, "nope")], TimeSpan.FromMinutes(10), default));
        await f.Store.ReleaseAsync([a], default);
        Assert.Equal(1, (await f.Store.PeekAsync([name], "host-a", default)).Single().Held);
    }

    [Fact]
    public async Task ALostCardClaim_StopsRenewal_ButReleaseStillWorks()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var name = await f.ResourceAsync("global", 1);
        var card = await f.CardAsync();
        var lease = (await f.Store.TryAcquireAsync([name], f.Owner(card), TimeSpan.FromSeconds(30), default)).Leases[0];
        Assert.Equal([lease.Id], await f.Store.RenewAsync([lease], TimeSpan.FromSeconds(30), default));

        // Another worker took the card over (a new token) ...
        await f.Exec("UPDATE board_card SET claim_token = 'someone-else' WHERE card_id = $1", card.Id);
        Assert.Empty(await f.Store.RenewAsync([lease], TimeSpan.FromMinutes(10), default));
        // ... or the claim ran out.
        await f.Exec("UPDATE board_card SET claim_token = $2, claim_expires_utc = now() - interval '1 second' WHERE card_id = $1", card.Id, card.Token);
        Assert.Empty(await f.Store.RenewAsync([lease], TimeSpan.FromMinutes(10), default));
        // The lease was never extended past its first TTL.
        Assert.Equal(0, await f.Count("SELECT count(*) FROM resource_lease WHERE lease_id = $1 AND expires_at_utc > now() + interval '5 minutes'", lease.Id));

        await f.Store.ReleaseAsync([lease], default); // cleanup needs no live claim
        Assert.Equal(0, (await f.Store.PeekAsync([name], "host-a", default)).Single().Held);
    }

    [Fact]
    public async Task RenewingNeverLocksTheCardRow()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var name = await f.ResourceAsync("global", 1);
        var card = await f.CardAsync();
        var lease = (await f.Store.TryAcquireAsync([name], f.Owner(card), TimeSpan.FromSeconds(30), default)).Leases[0];

        await using var conn = await f.Ds.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var lk = new NpgsqlCommand("SELECT 1 FROM board_card WHERE card_id = $1 FOR UPDATE", conn, tx))
        {
            lk.Parameters.AddWithValue(card.Id);
            await lk.ExecuteScalarAsync(); // a decision holds the card row
        }

        Assert.Equal([lease.Id], await f.Store.RenewAsync([lease], TimeSpan.FromMinutes(1), default).WaitAsync(TimeSpan.FromSeconds(5)));
        await tx.RollbackAsync();
    }

    // ── Keys: no label or host name can make two resources share a key ──────────────────────────────

    [Fact]
    public void ResourceKeys_AreUnambiguous_AndParseBack()
    {
        Assert.NotEqual(ResourceKeys.For("gpu@HOST-A", "global", "x"), ResourceKeys.For("gpu", "host", "HOST-A"));
        Assert.NotEqual(ResourceKeys.For("a", "host", "b|c"), ResourceKeys.For("a|1|b", "host", "c"));
        Assert.NotEqual(ResourceKeys.For("a", "global", ""), ResourceKeys.For("a", "host", ""));
        foreach (var (name, host) in new[] { ("gpu", "HOST-A"), ("we|ird@name", "h|o@st"), ("ünï", "höst"), ("a", "") })
            Assert.Equal((name, host), ResourceKeys.TryParseHost(ResourceKeys.For(name, "host", host)));
        Assert.Null(ResourceKeys.TryParseHost(ResourceKeys.For("gpu", "global", "")));
        Assert.Null(ResourceKeys.TryParseHost("h|99|short|x"));
    }

    [Fact]
    public async Task ALoginLabelWithAnAt_NeverSharesCountsOrMarksWithAPerHostResource()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var card = await f.CardAsync();
        var host = await f.ResourceAsync("host", 1); // per host
        var tricky = host + "@HOST-A"; // a global resource whose NAME looks like the per-host key of the first
        await f.Store.UpsertAsync([new ResourceDef(tricky, "custom", "global", 1, [], true)], "test", default);
        try
        {
            await f.Store.SetExternalAsync(ResourceKeys.For(host, "host", "HOST-A"), TimeSpan.FromMinutes(1), "hold-file", null, "w", default);

            // The tricky global label is not blocked by the per-host mark, and does not count the per-host leases.
            Assert.True((await f.Store.TryAcquireAsync([tricky], f.Owner(card, "HOST-A"), Ttl, default)).Acquired);
            Assert.False((await f.Store.TryAcquireAsync([host], f.Owner(card, "HOST-A"), Ttl, default)).Acquired); // the mark does block its own
        }
        finally
        {
            await f.Exec("DELETE FROM resource WHERE name = $1", tricky);
        }
    }

    // ── Legacy aliases never change an existing row ─────────────────────────────────────────────────

    [Fact]
    public async Task ALegacyWorker_CannotChangeACapacityTheOwnerSet()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var name = f.Name("legacy");
        await f.Store.UpsertAsync([new ResourceDef(name, "custom", "global", 5, [], true)], "owner-config", default);

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"ResourcePool:Pools:{name}:MaxConcurrent"] = "1",
        }).Build();
        var plan = TaskBoard.Worker.Clients.ResourceConfig.Resolve(config, new TaskBoard.Board.Quota.QuotaAccounts(), []);
        var legacy = plan.Defs.Single(d => d.Name == name);
        Assert.False(legacy.CapacityIsExplicit);

        var result = (await f.Store.UpsertAsync([legacy], "old-worker", default)).Single();

        Assert.False(result.CapacityChanged);
        Assert.Equal(5, await f.Count("SELECT capacity FROM resource WHERE name = $1", name));
    }

    // ── Live updates: inserts and deletes notify, renewals never do (M6) ───────────────────────────────

    private sealed class Listener : IAsyncDisposable
    {
        private readonly NpgsqlConnection _conn;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _pump;
        public ConcurrentQueue<(string Channel, string Payload)> Received { get; } = new();

        private Listener(NpgsqlConnection conn)
        {
            _conn = conn;
            _conn.Notification += (_, e) => Received.Enqueue((e.Channel, e.Payload));
            _pump = Task.Run(async () =>
            {
                try { while (!_cts.IsCancellationRequested) await _conn.WaitAsync(_cts.Token); }
                catch (OperationCanceledException) { }
            });
        }

        public static async Task<Listener> StartAsync()
        {
            var conn = new NpgsqlConnection(TestDb.ConnectionString);
            await conn.OpenAsync();
            await using (var cmd = new NpgsqlCommand("LISTEN aiboard_ui; LISTEN aiboard_board;", conn)) await cmd.ExecuteNonQueryAsync();
            return new Listener(conn);
        }

        public async Task<int> CountAsync(string channel, string payload, int settleMs = 400)
        {
            if (settleMs > 0) await Task.Delay(settleMs);
            return Received.Count(r => r.Channel == channel && r.Payload == payload);
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { await _pump; } catch { }
            await _conn.DisposeAsync();
        }
    }

    [Fact]
    public async Task LeaseInsert_NotifiesTheUi_Delete_NotifiesUiAndWorkers_RenewalNotifiesNobody()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var name = await f.ResourceAsync("global", 2);
        var card = await f.CardAsync();
        await using var l = await Listener.StartAsync();
        var ui = $"{f.Project} 0 Q";

        var lease = await f.Store.TryAcquireAsync([name], f.Owner(card), Ttl, default);
        Assert.Equal(1, await l.CountAsync("aiboard_ui", ui));
        Assert.Equal(0, await l.CountAsync("aiboard_board", f.Project, 0)); // an insert wakes no worker

        await f.Store.RenewAsync(lease.Leases, Ttl, default);
        await f.Store.RenewAsync(lease.Leases, Ttl, default);
        Assert.Equal(1, await l.CountAsync("aiboard_ui", ui)); // renewals are silent
        Assert.Equal(0, await l.CountAsync("aiboard_board", f.Project, 0));

        await f.Store.ReleaseAsync(lease.Leases, default);
        Assert.Equal(2, await l.CountAsync("aiboard_ui", ui));
        Assert.Equal(1, await l.CountAsync("aiboard_board", f.Project, 0)); // a freed slot wakes the workers
    }

    [Fact]
    public async Task OutsideUseMarks_NotifyWhenTheyAppearChangeOrClear_NotWhenExtended()
    {
        await using var f = await Fixture.TryCreateAsync();
        if (f is null) return;
        var name = await f.ResourceAsync("host", 1);
        await using var l = await Listener.StartAsync();
        var ui = $"{f.Project} 0 Q";
        var key = ResourceKeys.For(name, "host", "host-a");

        await f.Store.SetExternalAsync(key, TimeSpan.FromMinutes(1), "hold-file", null, "w", default);
        Assert.Equal(1, await l.CountAsync("aiboard_ui", ui));
        await f.Store.SetExternalAsync(key, TimeSpan.FromMinutes(1), "hold-file", null, "w", default); // extended
        Assert.Equal(1, await l.CountAsync("aiboard_ui", ui));
        await f.Store.SetExternalAsync(key, TimeSpan.FromMinutes(1), "gpu-utilization", null, "w", default); // a new reason
        Assert.Equal(2, await l.CountAsync("aiboard_ui", ui));
        await f.Store.SetExternalAsync(key, TimeSpan.FromMinutes(1), "gpu-utilization", null, "w", default); // extended again: silent
        Assert.Equal(2, await l.CountAsync("aiboard_ui", ui));
        await f.Store.SetExternalAsync(key, TimeSpan.FromMinutes(1), "hold-file", "rendering", "w", default); // the reason changed back and a detail appeared
        Assert.Equal(3, await l.CountAsync("aiboard_ui", ui));
        await f.Store.SetExternalAsync(key, TimeSpan.FromMinutes(1), "hold-file", "game night", "w", default); // only the detail changed
        Assert.Equal(4, await l.CountAsync("aiboard_ui", ui));
        await f.Store.SetExternalAsync(key, TimeSpan.FromMinutes(1), "hold-file", "game night", "w", default); // same detail, extended: silent
        Assert.Equal(4, await l.CountAsync("aiboard_ui", ui));
        await f.Store.ClearExternalAsync(key, default);
        Assert.Equal(5, await l.CountAsync("aiboard_ui", ui));
        Assert.Equal(5, await l.CountAsync("aiboard_board", f.Project, 0)); // external marks wake the workers too
    }
}
