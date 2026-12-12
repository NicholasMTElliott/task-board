using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using TaskBoard.Board.Artifacts;

namespace TaskBoard.Api.Tests;

/// <summary>P3-4 slice 3: <c>webTools</c> on the card detail and <c>GET …/cards/{id}/web-text/{sha}</c> (real Postgres with V42).</summary>
public sealed class WebToolsTests : IDisposable
{
    private sealed record Created(string Id);

    private readonly string _artifacts = Path.Combine(Path.GetTempPath(), "aiboard-webtools-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ApiFactory _factory;

    public WebToolsTests()
    {
        _factory = new ApiFactory { Settings = new Dictionary<string, string> { [FileArtifactStore.SectionKey] = _artifacts } };
    }

    public void Dispose()
    {
        _factory.Dispose();
        try { Directory.Delete(_artifacts, recursive: true); } catch { /* best effort */ }
    }

    private static async Task<bool> DbUsableAsync()
    {
        try
        {
            await using var db = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
            await using var probe = db.CreateCommand("SELECT count(*) FROM tool_call");
            await probe.ExecuteScalarAsync();
            return true;
        }
        catch (Exception e) { ApiFactory.FailIfDbRequired(e); return false; }
    }

    // "audit" + right-to-left override + zero-width space + line separator + a tag character + "logs" + bell + " query": built from code
    // points so the source holds no invisible character. The API must show it as "auditlogs query".
    private static readonly string HostileQuery = string.Concat("audit", (char)0x202E, (char)0x200B, (char)0x2028, char.ConvertFromUtf32(0xE0041), "logs", (char)7, " query");

    private static string Sha(string text) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static async Task InsertCallAsync(NpgsqlDataSource db, string project, long card, string run, string tool, string arg, string verdict,
        string? reason, int status = 200, int bytes = 0, string? sha = null, DateTime? at = null)
    {
        await using var cmd = db.CreateCommand(
            "INSERT INTO tool_call (call_id, project_id, card_id, run_id, container, tool, args, verdict, reason, status, bytes, text_sha, created_at_utc) " +
            "VALUES ($1, $2, $3, $4, 'aiboard-test', $5, $6, $7, $8, $9, $10, $11, $12)");
        cmd.Parameters.AddWithValue(Guid.NewGuid());
        cmd.Parameters.AddWithValue(project);
        cmd.Parameters.AddWithValue(card);
        cmd.Parameters.AddWithValue(run);
        cmd.Parameters.AddWithValue(tool);
        cmd.Parameters.Add(new NpgsqlParameter { Value = JsonSerializer.Serialize(new { value = arg }), NpgsqlDbType = NpgsqlDbType.Jsonb });
        cmd.Parameters.AddWithValue(verdict);
        cmd.Parameters.AddWithValue(reason is null ? DBNull.Value : reason);
        cmd.Parameters.AddWithValue(status);
        cmd.Parameters.AddWithValue(bytes);
        cmd.Parameters.AddWithValue(sha is null ? DBNull.Value : sha);
        cmd.Parameters.AddWithValue(at ?? DateTime.UtcNow);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task InsertToolEventAsync(NpgsqlDataSource db, long card, string run, string? seedsJson)
    {
        await using var cmd = db.CreateCommand(
            "INSERT INTO card_event (card_id, kind, run_id, author, body, data, untrusted) VALUES ($1, 'tool', $2, 'aiboard-agent', 'Web tools: 1 call(s)', $3, true)");
        cmd.Parameters.AddWithValue(card);
        cmd.Parameters.AddWithValue(run);
        cmd.Parameters.Add(new NpgsqlParameter { Value = seedsJson is null ? "{}" : JsonSerializer.Serialize(new { seeds = seedsJson }), NpgsqlDbType = NpgsqlDbType.Jsonb });
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task CardDetail_CarriesTheRuns_Newest_First_WithSeedsReasonsAndOnlyStoredTexts()
    {
        if (!await DbUsableAsync()) return;
        var http = _factory.ClientWith(ApiFactory.Token());
        var project = "wt-" + Guid.NewGuid().ToString("N")[..8];
        await using var db = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
        try
        {
            Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/api/projects", new { id = project })).StatusCode);
            var quiet = long.Parse((await (await http.PostAsJsonAsync($"/api/projects/{project}/cards", new { title = "no web", column = "Backlog" })).Content.ReadFromJsonAsync<Created>())!.Id);
            var card = long.Parse((await (await http.PostAsJsonAsync($"/api/projects/{project}/cards", new { title = "research", column = "Research Review" })).Content.ReadFromJsonAsync<Created>())!.Id);

            // a page text that is stored, and one whose artifact is gone
            var store = new FileArtifactStore(_artifacts);
            var page = "Audit logs are append-only.\nSecond line.";
            await using (var s = new MemoryStream(Encoding.UTF8.GetBytes(page))) await store.PutAsync(s, CancellationToken.None);
            var stored = Sha(page);
            var gone = Sha("a page that was never stored");

            var t0 = DateTime.UtcNow.AddMinutes(-10);
            await InsertCallAsync(db, project, card, "run-old", "web_fetch", "http://seed.example.com/a", "allowed", null, 200, 1200, stored, t0);
            await InsertCallAsync(db, project, card, "run-old", "web_fetch", "https://exfil.example.net/?d=1", "denied", "no provenance", 0, 0, null, t0.AddSeconds(1));
            await InsertCallAsync(db, project, card, "run-new", "web_fetch", "http://seed.example.com/gone", "allowed", null, 200, 50, gone, t0.AddMinutes(5));
            /* the first draft of the hostile query, kept out of the code:‮​ */
            await InsertCallAsync(db, project, card, "run-new", "web_search", HostileQuery, "denied", "weird" + (char)1 + " reason", 0, 0, null, t0.AddMinutes(5).AddSeconds(1));
            await InsertCallAsync(db, project, card, "run-new", "web_fetch", "http://192.168.1.1/", "allowed", "reader: blocked address", 0, 0, null, t0.AddMinutes(5).AddSeconds(2));
            await InsertCallAsync(db, project, card, "run-new", "web_fetch", "(withheld)", "denied", "leak", 0, 0, null, t0.AddMinutes(5).AddSeconds(3));
            await InsertToolEventAsync(db, card, "run-old", "[\"http://seed.example.com/a\",\"http://seed.example.com/b\"]");
            // run-new has a tool event too, with no seeds recorded (an older worker)
            await InsertToolEventAsync(db, card, "run-new", null);

            var detail = await http.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/cards/{card}");
            var runs = detail.GetProperty("webTools").GetProperty("runs").EnumerateArray().ToList();
            Assert.Equal(["run-new", "run-old"], runs.Select(r => r.GetProperty("runId").GetString()).ToArray()); // newest first

            var old = runs[1];
            Assert.Equal(["http://seed.example.com/a", "http://seed.example.com/b"], old.GetProperty("seeds").EnumerateArray().Select(x => x.GetString()).ToArray());
            var oldCalls = old.GetProperty("calls").EnumerateArray().ToList();
            Assert.Equal(2, oldCalls.Count);
            Assert.Equal(stored, oldCalls[0].GetProperty("textSha").GetString());
            Assert.Equal("allowed", oldCalls[0].GetProperty("verdict").GetString());
            Assert.Equal("no provenance", oldCalls[1].GetProperty("reason").GetString());
            Assert.Equal("not from a search result, a fetched page or your brief", oldCalls[1].GetProperty("reasonText").GetString());

            var fresh = runs[0];
            Assert.Equal(JsonValueKind.Null, fresh.GetProperty("seeds").ValueKind); // not recorded
            var calls = fresh.GetProperty("calls").EnumerateArray().ToList();
            Assert.Equal(JsonValueKind.Null, calls[0].GetProperty("textSha").ValueKind); // the artifact is missing: no sha
            Assert.Equal("audit" + "logs query", calls[1].GetProperty("arg").GetString()); // C0 and bidi controls stripped
            Assert.Equal("weird reason", calls[1].GetProperty("reason").GetString());
            Assert.Equal("weird reason", calls[1].GetProperty("reasonText").GetString()); // unknown code: shown as text
            Assert.Equal("the web reader refused it (blocked address)", calls[2].GetProperty("reasonText").GetString());
            Assert.Equal("(withheld)", calls[3].GetProperty("arg").GetString());
            Assert.StartsWith("a call of this run held one of the run's credentials", calls[3].GetProperty("reasonText").GetString());

            // a card with no calls has no webTools
            var none = await http.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/cards/{quiet}");
            Assert.Equal(JsonValueKind.Null, none.GetProperty("webTools").ValueKind);
        }
        finally { await DeleteProjectAsync(db, project); }
    }

    [Fact]
    public async Task TheWorkflow_SaysWhichSectionsTheOwnerReadsInWhichColumn()
    {
        var cols = await _factory.ClientWith(ApiFactory.Token()).GetFromJsonAsync<List<JsonElement>>("/api/workflow");
        string[] ReviewOf(string name) => cols!.Single(c => c.GetProperty("name").GetString() == name)
            .GetProperty("reviewSections").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(["research"], ReviewOf("Research Review")); // the COMPLETE target of the untrusted research step
        Assert.Empty(ReviewOf("Designed"));
        Assert.Empty(ReviewOf("Ready for Research"));
    }

    [Fact]
    public async Task ARunWithSeedsAndNoCalls_IsShown_WithNoCalls()
    {
        if (!await DbUsableAsync()) return;
        var http = _factory.ClientWith(ApiFactory.Token());
        var project = "wt-" + Guid.NewGuid().ToString("N")[..8];
        await using var db = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
        try
        {
            await http.PostAsJsonAsync("/api/projects", new { id = project });
            var card = long.Parse((await (await http.PostAsJsonAsync($"/api/projects/{project}/cards", new { title = "idle", column = "Research Review" })).Content.ReadFromJsonAsync<Created>())!.Id);
            await InsertToolEventAsync(db, card, "run-idle", "[\"http://seed.example.com/a\"]");

            var detail = await http.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/cards/{card}");
            var run = Assert.Single(detail.GetProperty("webTools").GetProperty("runs").EnumerateArray());
            Assert.Equal("run-idle", run.GetProperty("runId").GetString());
            Assert.Equal(["http://seed.example.com/a"], run.GetProperty("seeds").EnumerateArray().Select(x => x.GetString()).ToArray());
            Assert.Empty(run.GetProperty("calls").EnumerateArray());
        }
        finally { await DeleteProjectAsync(db, project); }
    }

    [Fact]
    public async Task OnlyTenRuns_AndNothingOfAnotherProject()
    {
        if (!await DbUsableAsync()) return;
        var http = _factory.ClientWith(ApiFactory.Token());
        var project = "wt-" + Guid.NewGuid().ToString("N")[..8];
        var other = "wt-" + Guid.NewGuid().ToString("N")[..8];
        await using var db = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
        try
        {
            await http.PostAsJsonAsync("/api/projects", new { id = project });
            await http.PostAsJsonAsync("/api/projects", new { id = other });
            var card = long.Parse((await (await http.PostAsJsonAsync($"/api/projects/{project}/cards", new { title = "a", column = "Backlog" })).Content.ReadFromJsonAsync<Created>())!.Id);
            var foreign = long.Parse((await (await http.PostAsJsonAsync($"/api/projects/{other}/cards", new { title = "b", column = "Backlog" })).Content.ReadFromJsonAsync<Created>())!.Id);
            for (var i = 0; i < 12; i++)
                await InsertCallAsync(db, project, card, $"run-{i:00}", "web_search", "q" + i, "allowed", null, 200, 10, null, DateTime.UtcNow.AddMinutes(-100 + i));
            await InsertCallAsync(db, other, foreign, "run-x", "web_search", "other project", "allowed", null);

            var detail = await http.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/cards/{card}");
            var runs = detail.GetProperty("webTools").GetProperty("runs").EnumerateArray().Select(r => r.GetProperty("runId").GetString()).ToList();
            Assert.Equal(10, runs.Count);
            Assert.Equal("run-11", runs[0]);
            Assert.DoesNotContain("run-x", runs);

            // a foreign card through this project's route is not found at all
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/projects/{project}/cards/{foreign}")).StatusCode);
        }
        finally { await DeleteProjectAsync(db, project); await DeleteProjectAsync(db, other); }
    }

    [Fact]
    public async Task WebText_IsServedAsPlainText_OnlyForACallOfThisCardInThisProject()
    {
        if (!await DbUsableAsync()) return;
        var http = _factory.ClientWith(ApiFactory.Token());
        var project = "wt-" + Guid.NewGuid().ToString("N")[..8];
        var other = "wt-" + Guid.NewGuid().ToString("N")[..8];
        await using var db = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
        try
        {
            await http.PostAsJsonAsync("/api/projects", new { id = project });
            await http.PostAsJsonAsync("/api/projects", new { id = other });
            async Task<long> NewCard(string p) => long.Parse((await (await http.PostAsJsonAsync($"/api/projects/{p}/cards", new { title = "c", column = "Backlog" })).Content.ReadFromJsonAsync<Created>())!.Id);
            var card = await NewCard(project);
            var sibling = await NewCard(project);
            var foreign = await NewCard(other);

            var store = new FileArtifactStore(_artifacts);
            var page = "<script>alert(1)</script>\nLine two‮ reversed\u0007 bell\n";
            await using (var s = new MemoryStream(Encoding.UTF8.GetBytes(page))) await store.PutAsync(s, CancellationToken.None);
            var sha = Sha(page);
            var orphan = Sha("logged but never stored");
            await InsertCallAsync(db, project, card, "run-1", "web_fetch", "http://seed.example.com/a", "allowed", null, 200, 30, sha);
            await InsertCallAsync(db, project, card, "run-1", "web_fetch", "http://seed.example.com/orphan", "allowed", null, 200, 30, orphan);

            var ok = await http.GetAsync($"/api/projects/{project}/cards/{card}/web-text/{sha}");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal("text/plain; charset=utf-8", ok.Content.Headers.ContentType!.ToString());
            Assert.Equal("inline", ok.Content.Headers.ContentDisposition?.DispositionType ?? ok.Headers.GetValues("Content-Disposition").Single());
            Assert.Equal("nosniff", ok.Headers.GetValues("X-Content-Type-Options").Single());
            var cache = ok.Headers.GetValues("Cache-Control").Single(); // the framework may reorder the directives
            Assert.True(cache.Contains("private", StringComparison.Ordinal) && cache.Contains("no-store", StringComparison.Ordinal), cache);
            Assert.Equal("default-src 'none'; sandbox", ok.Headers.GetValues("Content-Security-Policy").Single());
            // the text itself, as text: markup untouched, controls and bidi overrides removed
            Assert.Equal("<script>alert(1)</script>\nLine two reversed bell\n", await ok.Content.ReadAsStringAsync());

            // not this card, not this project, no such call, a bad sha, a logged sha whose artifact is gone
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/projects/{project}/cards/{sibling}/web-text/{sha}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/projects/{other}/cards/{foreign}/web-text/{sha}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/projects/{other}/cards/{card}/web-text/{sha}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/projects/{project}/cards/{card}/web-text/{Sha("nobody logged this")}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/projects/{project}/cards/{card}/web-text/{sha.ToUpperInvariant()}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/projects/{project}/cards/{card}/web-text/..%2F..%2Fsecret")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/projects/{project}/cards/{card}/web-text/{orphan}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/projects/{project}/cards/abc/web-text/{sha}")).StatusCode);

            // and it needs a signed-in owner like every other route
            Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.ClientWith(null).GetAsync($"/api/projects/{project}/cards/{card}/web-text/{sha}")).StatusCode);
        }
        finally { await DeleteProjectAsync(db, project); await DeleteProjectAsync(db, other); }
    }

    private static async Task DeleteProjectAsync(NpgsqlDataSource db, string project)
    {
        await using var cmd = db.CreateCommand("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1");
        cmd.Parameters.AddWithValue(project);
        await cmd.ExecuteNonQueryAsync();
    }
}
