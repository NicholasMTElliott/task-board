using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using TaskBoard.Api.Board;
using TaskBoard.Board.Quota;

namespace TaskBoard.Api.Tests;

/// <summary>
/// P4-4 slice 5: <c>card.wait</c> with reason <c>resource</c> (first call only, every running host, scoping of names, precedence:
/// capability, then quota, then resource) and the Workers screen's shared slots. Uses the capability fixture workflow, whose states
/// cover a plain step, a slot with two families, a local-model step and a step loop.
/// </summary>
[Collection("UiNotify")] // resource and quota changes notify every project, so these never overlap the live and notify tests
public class ResourceApiTests
{
    private static string WorkflowFile()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "fixtures", "capability-parity.workflow.json"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "fixtures", "capability-parity.workflow.json");
    }

    /// <summary>The worker test asserts the same lines for <c>ResourceSpecs.FirstCall</c> (parity).</summary>
    internal static readonly string[] ParityExpected =
    [
        "Backlog:",
        "Ready for Design:docker-claude-cli",
        "Ready for Art:docker-claude-cli",
        "Ready for Build:docker-claude-cli,docker-codex",
        "Ready for Mixed:docker-claude-cli,docker-claude-qwen",
        "Ready for Local:docker-claude-qwen",
        "Ready for Swap:docker-claude-cli",
        "Ready for Sub:docker-claude-cli",
        "Steps:stub",
        "Approved:",
        "Designed:",
        "Done:",
    ];

    [Fact]
    public void ApiFirstCall_ForTheParityWorkflow_AreTheWorkersLines()
    {
        var wf = WorkflowColumns.Load(WorkflowFile(), AppContext.BaseDirectory, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var lines = wf.States.Select(s => s.Key + ":" + string.Join(",", s.FirstCall!)).ToArray();
        Assert.Equal(ParityExpected, lines);
    }

    private sealed class Fx : IAsyncDisposable
    {
        public required ApiFactory Factory { get; init; }
        public required HttpClient Http { get; init; }
        public required NpgsqlDataSource Db { get; init; }
        public required string Project { get; init; }
        public required string Claude { get; init; }
        public required string Codex { get; init; }
        public string Local { get; } = "local-llm";
        private readonly List<string> _resources = [];

        public async Task<long> CardAsync(string column, string title = "t")
        {
            var r = await Http.PostAsJsonAsync($"/api/projects/{Project}/cards", new { title, column });
            return long.Parse((await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!);
        }

        public async Task WorkerAsync(string host = "HOST", string name = "W", string state = "running")
        {
            await ExecAsync(
                "INSERT INTO worker (worker_id, project_id, display_name, host, os, mode, version, state, last_seen_utc, capabilities) " +
                "VALUES (gen_random_uuid(), $1, $2, $3, 'TestOS', 'polling', '1', $4, now(), '{}'::jsonb)", Project, name, host, state);
        }

        public async Task ResourceAsync(string name, int capacity, string scope = "global")
        {
            await ExecAsync(
                "INSERT INTO resource (name, kind, scope, capacity) VALUES ($1, 'custom', $2, $3) " +
                "ON CONFLICT (name) DO UPDATE SET capacity = EXCLUDED.capacity, scope = EXCLUDED.scope", name, scope, capacity);
            _resources.Add(name);
        }

        public async Task<Guid> LeaseAsync(string name, long card, string host = "HOST", string? project = null, string? workerName = null)
        {
            var id = Guid.NewGuid();
            await using var cmd = Db.CreateCommand(
                "INSERT INTO resource_lease (lease_id, resource_key, resource_name, project_id, card_id, claim_token, worker_id, host, expires_at_utc) " +
                "SELECT $1, CASE WHEN scope = 'host' THEN name || '@' || $5 ELSE name END, name, $2, $3, 'x', " +
                "(SELECT worker_id FROM worker WHERE display_name = $6 AND project_id = $7 LIMIT 1), $5, now() + interval '5 minutes' FROM resource WHERE name = $4");
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = id });
            cmd.Parameters.AddWithValue(project ?? Project);
            cmd.Parameters.AddWithValue(card);
            cmd.Parameters.AddWithValue(name);
            cmd.Parameters.AddWithValue(host);
            cmd.Parameters.AddWithValue((object?)workerName ?? "none");
            cmd.Parameters.AddWithValue(Project);
            await cmd.ExecuteNonQueryAsync();
            return id;
        }

        public Task OutsideAsync(string key, string reason, string? detail = null) => ExecAsync(
            "INSERT INTO resource_external (resource_key, until_utc, reason, detail) VALUES ($1, now() + interval '5 minutes', $2, $3) " +
            "ON CONFLICT (resource_key) DO UPDATE SET until_utc = EXCLUDED.until_utc, reason = EXCLUDED.reason, detail = EXCLUDED.detail", key, reason, detail ?? (object)DBNull.Value);

        public async Task ExecAsync(string sql, params object[] args)
        {
            await using var cmd = Db.CreateCommand(sql);
            foreach (var a in args) cmd.Parameters.AddWithValue(a);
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

        public async ValueTask DisposeAsync()
        {
            foreach (var n in _resources)
            {
                await ExecAsync("DELETE FROM resource WHERE name = $1", n);
                await ExecAsync("DELETE FROM resource_external WHERE resource_key = $1 OR resource_key LIKE $2", n, n + "@%");
            }
            await ExecAsync("DELETE FROM resource_lease WHERE project_id = $1 OR project_id = $2", Project, "other-" + Project);
            await ExecAsync("DELETE FROM harness_quota WHERE account_key LIKE $1", Claude + "%");
            await ExecAsync("DELETE FROM worker WHERE project_id = $1", Project);
            await ExecAsync("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1", Project);
            await Db.DisposeAsync();
            await Factory.DisposeAsync();
        }
    }

    private static async Task<Fx?> StartAsync()
    {
        try
        {
            await using var probe = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
            await using var cmd = probe.CreateCommand("SELECT 1 FROM resource_lease LIMIT 1");
            await cmd.ExecuteScalarAsync();
        }
        catch (Exception e)
        {
            ApiFactory.FailIfDbRequired(e);
            return null;
        }
        var claude = "r-" + Guid.NewGuid().ToString("N")[..10];
        var codex = claude + "-codex";
        var factory = new ApiFactory { WorkflowPath = WorkflowFile(), Settings = { ["Quota:ClaudeAccount"] = claude, ["Quota:CodexAccount"] = codex } };
        var http = factory.ClientWith(ApiFactory.Token("owner@example.com"));
        var project = "res-" + Guid.NewGuid().ToString("N")[..8];
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/api/projects", new { id = project })).StatusCode);
        return new Fx { Factory = factory, Http = http, Db = NpgsqlDataSource.Create(ApiFactory.ConnectionString), Project = project, Claude = claude, Codex = codex };
    }

    // ── card.wait ────────────────────────────────────────────────────────────

    [Fact]
    public async Task AFullClaudeCap_MakesTheCardWait_AndDetailAgrees_WithoutNamingOtherProjects()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        await f.WorkerAsync();
        await f.ResourceAsync(f.Claude, 2);
        var holder = await f.CardAsync("Steps", "Holder one");
        await f.LeaseAsync(f.Claude, holder);
        await f.LeaseAsync(f.Claude, 999_999, project: "other-" + f.Project);
        var design = await f.CardAsync("Ready for Design");
        var designed = await f.CardAsync("Designed");
        var swap = await f.CardAsync("Ready for Swap");

        var w = (await f.WaitAsync(design))!.Value;
        Assert.Equal("resource", w.GetProperty("reason").GetString());
        Assert.False(w.GetProperty("needsOwner").GetBoolean());
        var r = w.GetProperty("resource");
        Assert.Equal("Claude", r.GetProperty("display").GetString());
        Assert.Equal((2, 2, false), (r.GetProperty("held").GetInt32(), r.GetProperty("capacity").GetInt32(), r.GetProperty("external").GetBoolean()));
        var named = r.GetProperty("heldBy").EnumerateArray().ToList();
        Assert.Single(named);
        Assert.Equal(holder.ToString(), named[0].GetProperty("cardId").GetString());
        Assert.Equal("Holder one", named[0].GetProperty("title").GetString());
        Assert.Equal(1, r.GetProperty("otherHolders").GetInt32()); // the other project's lease is counted, never named
        Assert.DoesNotContain("999999", r.GetRawText());

        Assert.Equal("resource", (await f.DetailWaitAsync(design))!.Value.GetProperty("reason").GetString());
        Assert.NotNull(await f.WaitAsync(swap));
        Assert.Null(await f.WaitAsync(designed)); // not an agent column
    }

    [Fact]
    public async Task AFreeSlot_NoWorker_OrAWorkingCard_NeverWaits()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        await f.ResourceAsync(f.Claude, 1);
        var holder = await f.CardAsync("Steps");
        await f.LeaseAsync(f.Claude, holder);
        var design = await f.CardAsync("Ready for Design");
        Assert.Null(await f.WaitAsync(design)); // no running worker: nothing can say it waits

        await f.WorkerAsync(state: "stopped");
        Assert.Null(await f.WaitAsync(design));

        await f.WorkerAsync();
        Assert.NotNull(await f.WaitAsync(design));
        await f.ExecAsync("UPDATE resource SET capacity = 2 WHERE name = $1", f.Claude);
        Assert.Null(await f.WaitAsync(design)); // one slot is free
    }

    [Fact]
    public async Task ASlotState_WaitsOnlyWhenEveryFamilyOfItsFirstCallIsFull()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        await f.WorkerAsync();
        await f.ResourceAsync(f.Claude, 1);
        await f.ResourceAsync(f.Local, 1, "host");
        var holder = await f.CardAsync("Steps");
        var mixed = await f.CardAsync("Ready for Mixed"); // claude + qwen candidates
        await f.LeaseAsync(f.Claude, holder);
        Assert.Null(await f.WaitAsync(mixed)); // the local model is free

        await f.LeaseAsync(f.Local, holder);
        var w = (await f.WaitAsync(mixed))!.Value;
        Assert.Equal("resource", w.GetProperty("reason").GetString());
        Assert.Equal("Claude", w.GetProperty("resource").GetProperty("display").GetString()); // the first alternative's block is shown
    }

    [Fact]
    public async Task APerHostResource_WaitsOnlyWhenEveryRunningHostIsFull()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        await f.WorkerAsync("HOST-A", "A");
        await f.WorkerAsync("HOST-B", "B");
        await f.ResourceAsync(f.Local, 1, "host");
        var holder = await f.CardAsync("Steps");
        var local = await f.CardAsync("Ready for Local");
        await f.LeaseAsync(f.Local, holder, host: "HOST-A");
        Assert.Null(await f.WaitAsync(local)); // HOST-B can start it

        await f.LeaseAsync(f.Local, holder, host: "HOST-B");
        var r = (await f.WaitAsync(local))!.Value.GetProperty("resource");
        Assert.Equal("the local model", r.GetProperty("display").GetString());
    }

    [Fact]
    public async Task AnOutsideUseMark_Blocks_AndSaysSo_PlainText()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        await f.WorkerAsync("HOST-A");
        await f.ResourceAsync(f.Local, 2, "host");
        var local = await f.CardAsync("Ready for Local");
        Assert.Null(await f.WaitAsync(local));

        await f.OutsideAsync(f.Local + "@HOST-A", "hold-file", "<b>rendering</b>\u0007");
        var r = (await f.WaitAsync(local))!.Value.GetProperty("resource");
        Assert.True(r.GetProperty("external").GetBoolean());
        Assert.Equal("hold-file", r.GetProperty("externalReason").GetString());
        Assert.DoesNotContain(r.GetProperty("externalDetail").GetString()!, char.IsControl); // plain text: no control characters
        Assert.Contains("rendering", r.GetProperty("externalDetail").GetString());
    }

    [Fact]
    public async Task Precedence_CapabilityFirst_ThenQuota_ThenResource()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        await f.WorkerAsync();
        await f.ExecAsync("UPDATE worker SET capabilities = $2::jsonb WHERE project_id = $1",
            f.Project, """{"os":"linux","ramGb":32,"cpu":8,"flags":["docker","harness:claude"]}""");
        await f.ResourceAsync(f.Claude, 1);
        var holder = await f.CardAsync("Steps");
        await f.LeaseAsync(f.Claude, holder);
        var art = await f.CardAsync("Ready for Art");       // needs a GPU this worker lacks
        var swap = await f.CardAsync("Ready for Swap");     // plain Claude step

        Assert.Equal("capability", (await f.WaitAsync(art))!.Value.GetProperty("reason").GetString());
        Assert.Equal("resource", (await f.WaitAsync(swap))!.Value.GetProperty("reason").GetString());

        await new PgHarnessQuota(f.Db).MarkOutAsync("claude", f.Claude, null, null, null, default);
        Assert.Equal("quota", (await f.WaitAsync(swap))!.Value.GetProperty("reason").GetString());
    }

    // ── Workers screen ───────────────────────────────────────────────────────

    [Fact]
    public async Task Workers_ListsEachResource_PerMachineForTheLocalOnes_WithHoldersAndOutsideUse()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        await f.WorkerAsync("HOST-A", "Alpha");
        await f.ResourceAsync(f.Claude, 2);
        await f.ResourceAsync(f.Local, 1, "host");
        var card = await f.CardAsync("Steps", "Holder one");
        await f.LeaseAsync(f.Claude, card, host: "HOST-A", workerName: "Alpha");
        await f.LeaseAsync(f.Claude, 424_242, project: "other-" + f.Project);
        await f.LeaseAsync(f.Local, card, host: "HOST-A");
        await f.OutsideAsync(f.Local + "@HOST-A", "gpu-utilization");

        var info = await f.Http.GetFromJsonAsync<JsonElement>($"/api/projects/{f.Project}/workers");
        var rows = info.GetProperty("resources").EnumerateArray().ToList();

        var claude = rows.Single(r => r.GetProperty("id").GetString() == f.Claude);
        Assert.Equal((2, 2, "global"), (claude.GetProperty("held").GetInt32(), claude.GetProperty("capacity").GetInt32(), claude.GetProperty("scope").GetString()));
        Assert.Equal(JsonValueKind.Null, claude.GetProperty("host").ValueKind);
        var holders = claude.GetProperty("holders").EnumerateArray().ToList();
        Assert.Equal(2, holders.Count);
        Assert.Contains(holders, h => h.GetProperty("worker").GetString() == "Alpha" && h.GetProperty("cardTitle").GetString() == "Holder one");
        Assert.Contains(holders, h => h.GetProperty("cardId").ValueKind == JsonValueKind.Null); // the other project's lease names no card
        Assert.DoesNotContain("424242", claude.GetRawText());

        var local = rows.Single(r => r.GetProperty("id").GetString() == f.Local + "@HOST-A");
        Assert.Equal("HOST-A", local.GetProperty("host").GetString());
        Assert.Equal("gpu-utilization", local.GetProperty("external").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Workers_NoResourcesRegistered_IsAnEmptyList()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var info = await f.Http.GetFromJsonAsync<JsonElement>($"/api/projects/{f.Project}/workers");
        // The database is shared: other tests' rows may exist, but none of ours do.
        Assert.DoesNotContain(info.GetProperty("resources").EnumerateArray(), r => r.GetProperty("id").GetString()!.StartsWith(f.Claude));
    }
}
