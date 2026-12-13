using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using TaskBoard.Api.Board;
using TaskBoard.Board.Capabilities;
using TaskBoard.Board.Quota;

namespace TaskBoard.Api.Tests;

/// <summary>
/// P4-2 slice 4: the spec the API builds from the workflow file (equal to the worker's), <c>card.wait</c> with reason
/// <c>capability</c> over the live workers, the composition with quota waits, and the Workers screen's "can run" data.
/// </summary>
[Collection("UiNotify")] // a quota change notifies every project, so these never overlap the live and notify tests
public class CapabilityApiTests
{
    private static string WorkflowFile()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "fixtures", "capability-parity.workflow.json"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "fixtures", "capability-parity.workflow.json");
    }

    /// <summary>The Worker test asserts the same lines for <c>CapabilitySpecs.For</c> (parity).</summary>
    private static readonly string[] ParityExpected =
    [
        "Backlog:",
        "Ready for Design:docker,godot,harness:claude,ram>=16",
        "Ready for Art:docker,gpu,harness:claude,vram>=12",
        "Ready for Build:cpu>=4,docker,harness:claude,harness:codex",
        "Ready for Mixed:docker,harness:claude,harness:codex,harness:qwen",
        "Ready for Local:docker,harness:qwen",
        "Ready for Swap:docker,harness:claude",
        "Ready for Sub:docker,godot,harness:claude",
        "Steps:docker",
        "Approved:broker",
        "Designed:",
        "Done:",
    ];

    [Fact]
    public void ApiNeeds_ForTheParityWorkflow_AreTheWorkersLines()
    {
        var wf = WorkflowColumns.Load(WorkflowFile(), AppContext.BaseDirectory, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var lines = wf.States.Select(s => s.Key + ":" + string.Join(",", s.Needs!.Select(r => r.ToString()))).ToArray();
        Assert.Equal(ParityExpected, lines);
    }

    // ── a database, a project, and workers ───────────────────────────────────

    private sealed class Fx : IAsyncDisposable
    {
        public required ApiFactory Factory { get; init; }
        public required HttpClient Http { get; init; }
        public required NpgsqlDataSource Db { get; init; }
        public required string Project { get; init; }
        public required string Account { get; init; }

        public async Task<long> CardAsync(string column)
        {
            var r = await Http.PostAsJsonAsync($"/api/projects/{Project}/cards", new { title = "t", column });
            return long.Parse((await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!);
        }

        public async Task<Guid> WorkerAsync(string capabilities, string state = "running", int seenSecondsAgo = 0, string name = "W")
        {
            var id = Guid.NewGuid();
            await using var cmd = Db.CreateCommand(
                "INSERT INTO worker (worker_id, project_id, display_name, host, os, mode, version, state, last_seen_utc, capabilities) " +
                "VALUES ($1, $2, $3, 'HOST', 'TestOS', 'polling', '1', $4, now() - make_interval(secs => $5), $6)");
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = id });
            cmd.Parameters.AddWithValue(Project);
            cmd.Parameters.AddWithValue(name);
            cmd.Parameters.AddWithValue(state);
            cmd.Parameters.AddWithValue((double)seenSecondsAgo);
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = capabilities });
            await cmd.ExecuteNonQueryAsync();
            return id;
        }

        public Task SetCapsAsync(Guid worker, string capabilities) => ExecAsync("UPDATE worker SET capabilities = $2 WHERE worker_id = $1", worker, capabilities);

        public async Task ExecAsync(string sql, params object[] args)
        {
            await using var cmd = Db.CreateCommand(sql);
            foreach (var a in args)
            {
                if (a is Guid g) cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = g });
                else if (a is string s && s.StartsWith('{')) cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = s });
                else cmd.Parameters.AddWithValue(a);
            }
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<JsonElement?> WaitAsync(long card)
        {
            var all = await Http.GetFromJsonAsync<JsonElement>($"/api/projects/{Project}/cards");
            var c = all.EnumerateArray().Single(x => x.GetProperty("id").GetString() == card.ToString());
            return c.TryGetProperty("wait", out var w) && w.ValueKind == JsonValueKind.Object ? w : null;
        }

        public async Task<JsonElement?> DetailWaitAsync(long card)
        {
            var d = await Http.GetFromJsonAsync<JsonElement>($"/api/projects/{Project}/cards/{card}");
            var c = d.GetProperty("card");
            return c.TryGetProperty("wait", out var w) && w.ValueKind == JsonValueKind.Object ? w : null;
        }

        public Task MarkClaudeOutAsync() => new PgHarnessQuota(Db).MarkOutAsync("claude", Account, null, null, null, default);

        public async ValueTask DisposeAsync()
        {
            await using (var cmd = Db.CreateCommand("DELETE FROM harness_quota WHERE account_key LIKE $1"))
            {
                cmd.Parameters.AddWithValue(Account + "%");
                await cmd.ExecuteNonQueryAsync();
            }
            await using (var cmd = Db.CreateCommand("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1"))
            {
                cmd.Parameters.AddWithValue(Project);
                await cmd.ExecuteNonQueryAsync();
            }
            await Db.DisposeAsync();
            await Factory.DisposeAsync();
        }
    }

    private static async Task<Fx?> StartAsync()
    {
        try
        {
            await using var probe = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
            await using var cmd = probe.CreateCommand("SELECT capabilities FROM worker LIMIT 1");
            await cmd.ExecuteScalarAsync();
        }
        catch (Exception e)
        {
            ApiFactory.FailIfDbRequired(e);
            return null;
        }
        var account = "c-" + Guid.NewGuid().ToString("N")[..10];
        var factory = new ApiFactory { WorkflowPath = WorkflowFile(), Settings = { ["Quota:ClaudeAccount"] = account, ["Quota:CodexAccount"] = account + "-codex" } };
        var http = factory.ClientWith(ApiFactory.Token("owner@example.com"));
        var project = "cap-" + Guid.NewGuid().ToString("N")[..8];
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/api/projects", new { id = project })).StatusCode);
        return new Fx { Factory = factory, Http = http, Db = NpgsqlDataSource.Create(ApiFactory.ConnectionString), Project = project, Account = account };
    }

    private static string Caps(string os = "linux", int ram = 32, int cpu = 8, int? vram = null, params string[] flags) =>
        JsonSerializer.Serialize(new
        {
            os, ramGb = ram, cpu, gpu = vram is { } v ? new { name = "GPU", vramGb = v } : null, flags,
        }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

    private static readonly string Full = Caps(flags: ["docker", "harness:claude", "harness:codex", "harness:qwen", "godot", "broker"]);

    private static string[] Missing(JsonElement wait) => wait.GetProperty("missing").EnumerateArray().Select(m => m.GetString()!).ToArray();

    // ── card.wait ────────────────────────────────────────────────────────────

    [Fact]
    public async Task NoLiveWorker_NoCapabilityWait()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var art = await f.CardAsync("Ready for Art");
        Assert.Null(await f.WaitAsync(art));
        // a stopped or silent worker is not live either
        await f.WorkerAsync(Caps(flags: "docker"), "stopped");
        await f.WorkerAsync(Caps(flags: "docker"), "running", seenSecondsAgo: 600);
        Assert.Null(await f.WaitAsync(art));
    }

    [Fact]
    public async Task ALiveWorkerWithoutTheCapability_MakesTheCardWait_AndDetailAgrees()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var art = await f.CardAsync("Ready for Art");
        var design = await f.CardAsync("Ready for Design");
        var designed = await f.CardAsync("Designed");
        await f.WorkerAsync(Caps(flags: ["docker", "harness:claude"]));

        var w = (await f.WaitAsync(art))!.Value;
        Assert.Equal("capability", w.GetProperty("reason").GetString());
        Assert.Equal(["gpu", "vram>=12"], Missing(w));
        Assert.Equal(1, w.GetProperty("workers").GetInt32());
        Assert.False(w.GetProperty("needsOwner").GetBoolean());
        Assert.Equal(["gpu", "vram>=12"], Missing((await f.DetailWaitAsync(art))!.Value));

        Assert.Equal(["godot"], Missing((await f.WaitAsync(design))!.Value)); // ram 32 is enough; godot is not declared
        Assert.Null(await f.WaitAsync(designed)); // not an agent column
    }

    [Fact]
    public async Task AnyLiveWorkerThatCanRun_Clears_AndAppearingWorkersClearTheWait()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var art = await f.CardAsync("Ready for Art");
        await f.WorkerAsync(Caps(flags: "docker"));
        Assert.NotNull(await f.WaitAsync(art));

        await f.WorkerAsync(Caps(vram: 24, flags: ["docker", "gpu", "harness:claude"]), name: "GPU worker");
        Assert.Null(await f.WaitAsync(art));
        Assert.Null(await f.DetailWaitAsync(art));
    }

    [Fact]
    public async Task AWorkerWithUnknownCapabilities_NeverProducesACapabilityWait()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var art = await f.CardAsync("Ready for Art");
        var old = await f.WorkerAsync("{}"); // an older build wrote nothing
        Assert.Null(await f.WaitAsync(art));
        await f.WorkerAsync(Caps(flags: "docker"));
        Assert.Null(await f.WaitAsync(art)); // still: the old worker may be able to run it
        await f.ExecAsync("DELETE FROM worker WHERE worker_id = $1", old);
        Assert.NotNull(await f.WaitAsync(art));
    }

    [Fact]
    public async Task AStoppingWorker_IsNotCounted()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var art = await f.CardAsync("Ready for Art");
        await f.WorkerAsync(Caps(vram: 24, flags: ["docker", "gpu", "harness:claude"]), "stopping");
        Assert.Null(await f.WaitAsync(art));                       // no live worker at all
        await f.WorkerAsync(Caps(flags: "docker"));
        Assert.NotNull(await f.WaitAsync(art));                    // the capable one is finishing and takes nothing new
    }

    [Fact]
    public async Task Missing_IsTheSmallestSetOfAnyLiveWorker_WithADeterministicTieBreak()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var build = await f.CardAsync("Ready for Build"); // needs cpu>=4, docker, harness:claude, harness:codex
        var lacksCpu = await f.WorkerAsync(Caps(cpu: 2, flags: ["docker", "harness:claude", "harness:codex"]), name: "Lacks cpu");
        var lacksCodex = await f.WorkerAsync(Caps(cpu: 8, flags: ["docker", "harness:claude"]), name: "Lacks codex");
        Assert.Equal(["cpu>=4"], Missing((await f.WaitAsync(build))!.Value));            // one each: lexicographic
        Assert.Equal(2, (await f.WaitAsync(build))!.Value.GetProperty("workers").GetInt32());

        await f.SetCapsAsync(lacksCpu, Caps(cpu: 2, flags: ["docker", "harness:claude"]));   // now two missing there
        Assert.Equal(["harness:codex"], Missing((await f.WaitAsync(build))!.Value));     // the closest worker wins
        await f.SetCapsAsync(lacksCpu, Caps(cpu: 2, flags: ["docker", "harness:claude", "harness:codex"]));
        await f.SetCapsAsync(lacksCodex, Caps(cpu: 8, flags: ["docker", "harness:claude"]));
        Assert.Equal(["cpu>=4"], Missing((await f.WaitAsync(build))!.Value));            // the same answer for the same rows
    }

    [Fact]
    public async Task WorkingCards_NeverWait_AndSystemMergeColumnsDo()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var art = await f.CardAsync("Ready for Art");
        var approved = await f.CardAsync("Approved"); // the state requires `broker`
        await f.WorkerAsync(Caps(flags: ["docker", "harness:claude"]));
        Assert.NotNull(await f.WaitAsync(art));
        Assert.Equal(["broker"], Missing((await f.WaitAsync(approved))!.Value));
        await f.ExecAsync("UPDATE board_card SET claim_token='t', claim_expires_utc=now()+interval '2 minutes', claimed_column=column_name, claimed_by='w', claimed_at_utc=now() WHERE card_id=$1", art);
        Assert.Null(await f.WaitAsync(art));
    }

    [Fact]
    public async Task StepLoopColumn_NeedsDocker()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var steps = await f.CardAsync("Steps");
        await f.WorkerAsync(Caps(flags: "godot"));
        Assert.Equal(["docker"], Missing((await f.WaitAsync(steps))!.Value));
    }

    // ── composition with quota (A6) ──────────────────────────────────────────

    [Fact]
    public async Task CapabilityComesBeforeQuota_AndQuotaShowsOnceTheCapabilityIsThere()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var design = await f.CardAsync("Ready for Design");
        await f.MarkClaudeOutAsync();
        var worker = await f.WorkerAsync(Caps(flags: ["docker", "harness:claude"])); // no godot
        Assert.Equal("capability", (await f.WaitAsync(design))!.Value.GetProperty("reason").GetString());
        await f.SetCapsAsync(worker, Caps(flags: ["docker", "harness:claude", "godot"]));
        var w = (await f.WaitAsync(design))!.Value;
        Assert.Equal("quota", w.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, w.GetProperty("missing").ValueKind);
    }

    [Fact]
    public async Task CanSubstitute_NeedsALiveWorkerThatCanRunTheFallback_UnknownAndNoWorkerCountAsAble()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var swap = await f.CardAsync("Ready for Swap"); // ask policy, fallback Codex
        await f.MarkClaudeOutAsync();

        var w = (await f.WaitAsync(swap))!.Value;        // no live worker: not hidden by missing information
        Assert.Equal("quota", w.GetProperty("reason").GetString());
        Assert.True(w.GetProperty("canSubstitute").GetBoolean());
        Assert.True(w.GetProperty("needsOwner").GetBoolean());

        var worker = await f.WorkerAsync(Caps(flags: ["docker", "harness:claude"])); // cannot run Codex
        w = (await f.WaitAsync(swap))!.Value;
        Assert.Equal("quota", w.GetProperty("reason").GetString());
        Assert.False(w.GetProperty("canSubstitute").GetBoolean());
        Assert.False(w.GetProperty("needsOwner").GetBoolean()); // nothing to ask the owner about

        await f.SetCapsAsync(worker, Caps(flags: ["docker", "harness:claude", "harness:codex"]));
        Assert.True((await f.WaitAsync(swap))!.Value.GetProperty("canSubstitute").GetBoolean());

        await f.SetCapsAsync(worker, Caps(flags: "docker"));
        await f.WorkerAsync("{}");                                  // an old worker may be able
        Assert.True((await f.WaitAsync(swap))!.Value.GetProperty("canSubstitute").GetBoolean());
    }

    [Fact]
    public async Task AWorkerThatCanOnlyRunTheFallback_IsEnough_WhileClaudeQuotaIsOut()
    {
        // H3: "Ready for Sub" needs docker, godot and harness:claude, or harness:codex instead when Claude's quota is out
        // (policy substitute, fallback Codex). The only live worker has docker, godot and Codex but no Claude.
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var sub = await f.CardAsync("Ready for Sub");
        await f.WorkerAsync(Caps(flags: ["docker", "godot", "harness:codex"]));
        Assert.Equal(["harness:claude"], Missing((await f.WaitAsync(sub))!.Value)); // Claude is free: it needs Claude

        await f.MarkClaudeOutAsync();
        Assert.Null(await f.WaitAsync(sub));       // Claude is out: it runs on Codex there, so nothing waits
        Assert.Null(await f.DetailWaitAsync(sub));
    }

    [Fact]
    public async Task AFallbackWhoseAccountIsOutIsNoWayOut_EvenThoughNoRoleRunsOnIt()
    {
        // Codex is only a fallback in this workflow's Sub state, yet its quota row is read: with both accounts out the card waits
        // (for quota) instead of "running on Codex".
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var sub = await f.CardAsync("Ready for Sub");
        await f.WorkerAsync(Caps(flags: ["docker", "godot", "harness:claude", "harness:codex"]));
        await f.MarkClaudeOutAsync();
        Assert.Null(await f.WaitAsync(sub)); // Codex is free: substitute runs it there
        await new PgHarnessQuota(f.Db).MarkOutAsync("codex", f.Account + "-codex", null, null, null, default);
        var w = (await f.WaitAsync(sub))!.Value;
        Assert.Equal("quota", w.GetProperty("reason").GetString());
        Assert.False(w.GetProperty("canSubstitute").GetBoolean());
    }

    [Fact]
    public async Task SubstitutionIsJudgedPerWorker_NeverByMixingTwoWorkers()
    {
        // A can run everything but Codex; B has Codex but not godot. Neither can run the substituted card, so the owner must not be
        // offered a substitution that no single worker can carry out.
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var swap = await f.CardAsync("Ready for Swap"); // ask policy, fallback Codex; no state requirement
        var sub = await f.CardAsync("Ready for Sub");    // substitute policy; the state needs godot
        await f.MarkClaudeOutAsync();
        var a = await f.WorkerAsync(Caps(flags: ["docker", "godot", "harness:claude"]), name: "A");
        await f.WorkerAsync(Caps(flags: ["docker", "harness:codex"]), name: "B");

        // Sub: A is held by quota (it has no Codex); B lacks godot. No worker can run it: a wait, and it says quota, not "run it on Codex".
        var w = (await f.WaitAsync(sub))!.Value;
        Assert.Equal("quota", w.GetProperty("reason").GetString());
        Assert.False(w.GetProperty("canSubstitute").GetBoolean());

        // Swap has no state requirement: B can run it on Codex, so the owner may be asked.
        var s = (await f.WaitAsync(swap))!.Value;
        Assert.Equal("quota", s.GetProperty("reason").GetString());
        Assert.True(s.GetProperty("canSubstitute").GetBoolean());

        // A gets Codex too: now A alone can carry the substitution, and Sub runs.
        await f.SetCapsAsync(a, Caps(flags: ["docker", "godot", "harness:claude", "harness:codex"]));
        Assert.Null(await f.WaitAsync(sub));
    }

    // ── the Workers screen ───────────────────────────────────────────────────

    [Fact]
    public async Task WorkersEndpoint_CarriesWhatEachWorkerCanRun_AsPlainText()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        await f.WorkerAsync(Caps("windows", 64, 16, 24, "docker", "gpu", new string('t', 200)), name: "Known");
        await f.WorkerAsync("{}", name: "Old build");

        var res = await f.Http.GetFromJsonAsync<JsonElement>($"/api/projects/{f.Project}/workers");
        var workers = res.GetProperty("workers").EnumerateArray().ToList();
        var known = workers.Single(w => w.GetProperty("name").GetString() == "Known").GetProperty("can");
        Assert.True(known.GetProperty("known").GetBoolean());
        Assert.Equal("windows", known.GetProperty("os").GetString());
        Assert.Equal(64, known.GetProperty("ramGb").GetInt32());
        Assert.Equal(24, known.GetProperty("vramGb").GetInt32());
        Assert.Equal("GPU", known.GetProperty("gpuName").GetString());
        var flags = known.GetProperty("flags").EnumerateArray().Select(x => x.GetString()!).ToList();
        Assert.Contains("docker", flags);
        Assert.All(flags, x => Assert.True(x.Length <= 40)); // a 200-character tag is cut

        var old = workers.Single(w => w.GetProperty("name").GetString() == "Old build").GetProperty("can");
        Assert.False(old.GetProperty("known").GetBoolean());
        Assert.Empty(old.GetProperty("flags").EnumerateArray());
    }

    [Fact]
    public async Task ACapabilityChange_NotifiesTheWorkersListOnce()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var worker = await f.WorkerAsync("{}");
        var listener = new NpgsqlConnection(ApiFactory.ConnectionString);
        await listener.OpenAsync();
        var seen = 0;
        listener.Notification += (_, e) => { if (e.Payload == $"{f.Project} 0 W") Interlocked.Increment(ref seen); };
        await using (var listen = new NpgsqlCommand("LISTEN aiboard_ui", listener)) await listen.ExecuteNonQueryAsync();
        var pump = Task.Run(async () => { try { while (true) await listener.WaitAsync(); } catch { /* closed */ } });
        GC.KeepAlive(pump);
        await Task.Delay(300);
        var baseline = Volatile.Read(ref seen); // anything that arrived while the listener was starting is not ours

        await f.ExecAsync("UPDATE worker SET last_seen_utc = now() WHERE worker_id = $1", worker);            // a heartbeat: silent
        await f.ExecAsync("UPDATE worker SET capabilities_at_utc = now() WHERE worker_id = $1", worker);      // the timestamp alone: silent
        await Task.Delay(300);
        Assert.Equal(baseline, Volatile.Read(ref seen));
        await f.SetCapsAsync(worker, Full);
        await Task.Delay(300);
        Assert.Equal(baseline + 1, Volatile.Read(ref seen));
    }
}
