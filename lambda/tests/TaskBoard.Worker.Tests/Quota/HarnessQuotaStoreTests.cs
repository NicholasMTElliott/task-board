using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TaskBoard.Board.Quota;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests.Quota;

/// <summary>P4-3 slice 2: the quota rows on the real database (a unique account label per test: the row is shared).</summary>
public class HarnessQuotaStoreTests
{
    private static string Account() => "t-" + Guid.NewGuid().ToString("N")[..10];
    private static QuotaAccounts Accounts(string account) =>
        new(new Dictionary<string, string> { ["claude"] = account });

    private static async Task<QuotaFamilyState?> StateAsync(PgHarnessQuota store, string account) =>
        (await store.LoadAsync(["claude"], Accounts(account), CancellationToken.None)).ByFamily.GetValueOrDefault("claude");

    private static async Task Exec(NpgsqlDataSource ds, string sql, string account)
    {
        await using var cmd = ds.CreateCommand(sql);
        cmd.Parameters.AddWithValue(account);
        await cmd.ExecuteNonQueryAsync();
    }

    private static Task Cleanup(NpgsqlDataSource ds, string account) =>
        Exec(ds, "DELETE FROM harness_quota WHERE account_key = $1", account);

    [Fact]
    public async Task Mark_Load_KeepsTheEpisode_AndComputesOutFromTheDatabaseClock()
    {
        await using var ds = await TestDb.TryOpenAsync();
        if (ds is null) return;
        var store = new PgHarnessQuota(ds);
        var acc = Account();
        try
        {
            Assert.Null(await StateAsync(store, acc));
            var reset = DateTime.UtcNow.AddHours(2);
            await store.MarkOutAsync("claude", acc, reset, "five_hour", "msg", default);
            var s1 = (await StateAsync(store, acc))!;
            Assert.Equal(QuotaStatus.Out, s1.Status);
            Assert.Equal("five_hour", s1.LimitType);
            Assert.InRange((s1.ResetsAtUtc!.Value - reset).TotalSeconds, -1, 1);
            Assert.InRange(s1.NextProbeInSeconds!.Value, 2 * 3600 + 30, 2 * 3600 + 70); // reset + 60 s

            await store.MarkOutAsync("claude", acc, null, null, "again", default); // same episode, nothing moves
            var s2 = (await StateAsync(store, acc))!;
            Assert.Equal(s1.OutSinceUtc, s2.OutSinceUtc);
            Assert.Equal(s1.NextProbeUtc, s2.NextProbeUtc);
        }
        finally { await Cleanup(ds, acc); }
    }

    [Fact]
    public async Task OtherAccountLabel_DoesNotSeeTheRow()
    {
        await using var ds = await TestDb.TryOpenAsync();
        if (ds is null) return;
        var store = new PgHarnessQuota(ds);
        var acc = Account();
        try
        {
            await store.MarkOutAsync("claude", acc, null, null, null, default);
            Assert.Null(await StateAsync(store, Account()));
        }
        finally { await Cleanup(ds, acc); }
    }

    [Fact]
    public async Task ProbeOpens_WhenNextProbePasses_AndOnlyOneRunTakesTheSlot()
    {
        await using var ds = await TestDb.TryOpenAsync();
        if (ds is null) return;
        var store = new PgHarnessQuota(ds);
        var acc = Account();
        try
        {
            await store.MarkOutAsync("claude", acc, null, null, null, default);
            Assert.Null(await store.TryTakeProbeAsync("claude", acc, TimeSpan.FromMinutes(5), default)); // still out
            await Exec(ds, "UPDATE harness_quota SET next_probe_utc = now() - interval '1 second' WHERE account_key = $1", acc);
            Assert.Equal(QuotaStatus.ProbeFree, (await StateAsync(store, acc))!.Status);

            var takers = await Task.WhenAll(Enumerable.Range(0, 8)
                .Select(_ => store.TryTakeProbeAsync("claude", acc, TimeSpan.FromMinutes(5), default)));
            Assert.Single(takers.Where(t => t is not null));
            Assert.Equal(QuotaStatus.ProbeTaken, (await StateAsync(store, acc))!.Status);

            // An expired lease frees the slot by itself.
            await Exec(ds, "UPDATE harness_quota SET probe_until_utc = now() - interval '1 second' WHERE account_key = $1", acc);
            Assert.Equal(QuotaStatus.ProbeFree, (await StateAsync(store, acc))!.Status);
        }
        finally { await Cleanup(ds, acc); }
    }

    [Fact]
    public async Task FailedProbe_WithAKnownReset_SchedulesAfterTheReset_SameEpisode()
    {
        await using var ds = await TestDb.TryOpenAsync();
        if (ds is null) return;
        var store = new PgHarnessQuota(ds);
        var acc = Account();
        try
        {
            await store.MarkOutAsync("claude", acc, null, null, null, default);
            var episode = (await StateAsync(store, acc))!.OutSinceUtc;
            await Exec(ds, "UPDATE harness_quota SET next_probe_utc = now() - interval '1 second' WHERE account_key = $1", acc);
            var probe = await store.TryTakeProbeAsync("claude", acc, TimeSpan.FromMinutes(5), default);
            Assert.Equal(episode, probe);

            await store.MarkOutAsync("claude", acc, DateTime.UtcNow.AddHours(2), "five_hour", null, default); // the probe failed
            var s = (await StateAsync(store, acc))!;
            Assert.Equal(QuotaStatus.Out, s.Status);
            Assert.Equal(episode, s.OutSinceUtc);
            Assert.InRange(s.NextProbeInSeconds!.Value, 2 * 3600 + 30, 2 * 3600 + 70);
        }
        finally { await Cleanup(ds, acc); }
    }

    [Fact]
    public async Task Clear_IsEpisodeBound_AndNeedsAProbeOpenAccountWithoutOne()
    {
        await using var ds = await TestDb.TryOpenAsync();
        if (ds is null) return;
        var store = new PgHarnessQuota(ds);
        var acc = Account();
        try
        {
            await store.MarkOutAsync("claude", acc, null, null, null, default);
            var episode = (await StateAsync(store, acc))!.OutSinceUtc!.Value;

            Assert.False(await store.ClearAsync("claude", acc, null, default));                    // not probe-open: a late result clears nothing
            Assert.False(await store.ClearAsync("claude", acc, episode.AddMinutes(-3), default));   // another episode
            Assert.Equal(QuotaStatus.Out, (await StateAsync(store, acc))!.Status);

            Assert.True(await store.ClearAsync("claude", acc, episode, default));
            Assert.Null(await StateAsync(store, acc));
        }
        finally { await Cleanup(ds, acc); }
    }

    [Fact]
    public async Task Clear_WithoutEpisode_WorksOnceProbeOpen()
    {
        await using var ds = await TestDb.TryOpenAsync();
        if (ds is null) return;
        var store = new PgHarnessQuota(ds);
        var acc = Account();
        try
        {
            await store.MarkOutAsync("claude", acc, null, null, null, default);
            await Exec(ds, "UPDATE harness_quota SET next_probe_utc = now() WHERE account_key = $1", acc);
            Assert.True(await store.ClearAsync("claude", acc, null, default));
        }
        finally { await Cleanup(ds, acc); }
    }

    [Fact]
    public async Task TryNow_OpensTheProbeAtOnce_WithoutRaisingTheCount()
    {
        await using var ds = await TestDb.TryOpenAsync();
        if (ds is null) return;
        var store = new PgHarnessQuota(ds);
        var acc = Account();
        try
        {
            await store.MarkOutAsync("claude", acc, null, null, null, default);
            Assert.True(await store.TryNowAsync("claude", acc, default));
            Assert.Equal(QuotaStatus.ProbeFree, (await StateAsync(store, acc))!.Status);
            Assert.False(await store.TryNowAsync("claude", acc, default)); // already open

            await using var cmd = ds.CreateCommand("SELECT probe_count FROM harness_quota WHERE account_key = $1");
            cmd.Parameters.AddWithValue(acc);
            Assert.Equal(0, (int)(await cmd.ExecuteScalarAsync())!);
        }
        finally { await Cleanup(ds, acc); }
    }

    [Fact]
    public async Task ConcurrentMarks_LeaveOneConsistentEpisode()
    {
        await using var ds = await TestDb.TryOpenAsync();
        if (ds is null) return;
        var store = new PgHarnessQuota(ds);
        var acc = Account();
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => store.MarkOutAsync("claude", acc, null, null, null, default)));
            var s = (await StateAsync(store, acc))!;
            Assert.Equal(QuotaStatus.Out, s.Status);
            Assert.InRange(s.NextProbeInSeconds!.Value, 29 * 60, 31 * 60); // 30 min: no mark counted as a failed probe
        }
        finally { await Cleanup(ds, acc); }
    }

    [Fact]
    public async Task QuotaChange_NotifiesWorkersAndTheUi_AndAProbeLeaseToo()
    {
        await using var ds = await TestDb.TryOpenAsync();
        if (ds is null) return;
        var project = "t-q-" + Guid.NewGuid().ToString("N")[..8];
        await TestDb.EnsureProjectAsync(ds, project);
        var acc = Account();
        var seen = new List<string>();
        await using var listener = new NpgsqlConnection(TestDb.ConnectionString);
        await listener.OpenAsync();
        listener.Notification += (_, e) => { lock (seen) seen.Add(e.Channel + ":" + e.Payload); };
        await using (var l = new NpgsqlCommand("LISTEN aiboard_ui; LISTEN aiboard_board;", listener)) await l.ExecuteNonQueryAsync();
        try
        {
            var store = new PgHarnessQuota(ds);
            await store.MarkOutAsync("claude", acc, null, null, null, default);
            await WaitFor(listener, seen, $"aiboard_ui:{project} 0 Q");
            await WaitFor(listener, seen, $"aiboard_board:{project}");
        }
        finally { await Cleanup(ds, acc); await TestDb.DeleteProjectAsync(ds, project); }
    }

    private static async Task WaitFor(NpgsqlConnection listener, List<string> seen, string expected)
    {
        for (var i = 0; i < 30; i++)
        {
            await listener.WaitAsync(TimeSpan.FromMilliseconds(100));
            lock (seen) if (seen.Contains(expected)) return;
        }
        throw new Xunit.Sdk.XunitException($"No notification {expected}; saw: {string.Join(", ", seen)}");
    }

    // ── The executor wrapper ─────────────────────────────────────────────────

    private sealed class FakeStore : PgHarnessQuota
    {
        public FakeStore() : base(null!) { }
        public List<string> Calls { get; } = [];
        public bool Fail { get; set; }
        public override Task MarkOutAsync(string family, string account, DateTime? resetsAtUtc, string? limitType, string? message, CancellationToken ct)
        {
            Calls.Add($"mark {family} {account} {resetsAtUtc:u} {limitType}");
            return Fail ? throw new InvalidOperationException("db down") : Task.CompletedTask;
        }
        public override Task<bool> ClearAsync(string family, string account, DateTime? episodeUtc, CancellationToken ct)
        {
            Calls.Add($"clear {account} {episodeUtc:u}");
            return Fail ? throw new InvalidOperationException("db down") : Task.FromResult(true);
        }
        public override Task ExtendProbeAsync(string family, string account, DateTime episodeUtc, TimeSpan lease, CancellationToken ct)
        {
            Calls.Add($"extend {account} {episodeUtc:u} {lease.TotalMinutes}");
            return Task.CompletedTask;
        }
        public override Task ReleaseProbeAsync(string family, string account, DateTime episodeUtc, CancellationToken ct)
        {
            Calls.Add($"release {account} {episodeUtc:u}");
            return Task.CompletedTask;
        }
    }

    private sealed class ScriptedExecutor(Func<AgentResult> run) : IAgentExecutor
    {
        public Task<AgentResult> ExecuteAsync(AgentExecutionContext c, CancellationToken ct) => Task.FromResult(run());
    }

    private static AgentExecutionContext Ctx() => new("1", "t", "w", "p", "s", "m");

    private static QuotaTrackingExecutor Wrap(IAgentExecutor inner, FakeStore store) =>
        new(inner, "claude", store, Accounts("acct"), NullLogger.Instance);

    [Fact]
    public async Task Wrapper_RecordsASignal_ThenRethrowsTheSameException()
    {
        var store = new FakeStore();
        var reset = DateTimeOffset.UtcNow.AddHours(1);
        var ex = new RateLimitException("limit", signal: new RateLimitSignal("claude", reset, "five_hour"));
        var thrown = await Assert.ThrowsAsync<RateLimitException>(() =>
            Wrap(new ScriptedExecutor(() => throw ex), store).ExecuteAsync(Ctx(), default));
        Assert.Same(ex, thrown);
        Assert.Single(store.Calls);
        Assert.StartsWith("mark claude acct", store.Calls[0]);
        Assert.Contains("five_hour", store.Calls[0]);
    }

    [Fact]
    public async Task Wrapper_NoSignal_WritesNothing()
    {
        var store = new FakeStore();
        await Assert.ThrowsAsync<RateLimitException>(() =>
            Wrap(new ScriptedExecutor(() => throw new RateLimitException("overloaded")), store).ExecuteAsync(Ctx(), default));
        Assert.Empty(store.Calls);
    }

    [Fact]
    public async Task Wrapper_StoreFailure_NeverMasksTheRateLimit_NorFailsASuccessfulRun()
    {
        var store = new FakeStore { Fail = true };
        await Assert.ThrowsAsync<RateLimitException>(() =>
            Wrap(new ScriptedExecutor(() => throw new RateLimitException("l", signal: new RateLimitSignal("claude"))), store)
                .ExecuteAsync(Ctx(), default));
        var result = await Wrap(new ScriptedExecutor(() => new AgentResult(AgentOutcome.COMPLETE, "ok")), store).ExecuteAsync(Ctx(), default);
        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
    }

    [Fact]
    public async Task Wrapper_Success_ClearsWithoutAnEpisode_UnderAProbe_WithIt()
    {
        var store = new FakeStore();
        await Wrap(new ScriptedExecutor(() => new AgentResult(AgentOutcome.COMPLETE, "ok")), store).ExecuteAsync(Ctx(), default);
        Assert.Equal(["clear acct "], store.Calls.Select(c => c.TrimEnd() + " ").ToList());

        var store2 = new FakeStore();
        var episode = new DateTime(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);
        using (QuotaProbeScope.Enter(new Dictionary<string, DateTime> { ["claude"] = episode }))
            await Wrap(new ScriptedExecutor(() => new AgentResult(AgentOutcome.COMPLETE, "ok")), store2).ExecuteAsync(Ctx(), default);
        Assert.Equal(2, store2.Calls.Count);
        Assert.StartsWith("extend acct", store2.Calls[0]);
        Assert.Contains("130", store2.Calls[0]);
        Assert.StartsWith("clear acct 2026-12-12 09:00:00Z", store2.Calls[1]);
    }

    [Fact]
    public async Task Wrapper_ProbeRun_ThatEndsWithoutAVerdict_ReleasesTheSlot()
    {
        var store = new FakeStore();
        var episode = new DateTime(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);
        using (QuotaProbeScope.Enter(new Dictionary<string, DateTime> { ["claude"] = episode }))
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Wrap(new ScriptedExecutor(() => throw new InvalidOperationException("boom")), store).ExecuteAsync(Ctx(), default));
        Assert.Contains(store.Calls, c => c.StartsWith("release acct"));
        Assert.DoesNotContain(store.Calls, c => c.StartsWith("clear"));
    }

    [Fact]
    public void Wrapper_Scope_DoesNotLeakOutsideItsRun()
    {
        using (QuotaProbeScope.Enter(new Dictionary<string, DateTime> { ["claude"] = DateTime.UtcNow }))
            Assert.NotNull(QuotaProbeScope.Episode("claude"));
        Assert.Null(QuotaProbeScope.Episode("claude"));
    }
}
