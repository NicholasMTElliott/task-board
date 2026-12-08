using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;

namespace TaskBoard.Api.Tests;

/// <summary>
/// UX1 slice 3 (amendment A2): GET …/steps labels evidence <c>source</c>. Only a diff is "server"; a log is never
/// "server", whatever its caption says. <c>duplicatesCheckOutput</c> marks a log whose bytes equal the attempt's
/// recorded check output (the UI shows that output once, from the database column), and only when that output is non-empty.
/// </summary>
public class StepEvidenceSourceTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record Created(string Id);

    private static string Sha(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private sealed class Fixture : IAsyncDisposable
    {
        public required HttpClient Http { get; init; }
        public required NpgsqlDataSource Db { get; init; }
        public required string Project { get; init; }

        public async Task<object?> ScalarAsync(string sql, params object[] args)
        {
            await using var cmd = Db.CreateCommand(sql);
            foreach (var a in args) cmd.Parameters.AddWithValue(a);
            return await cmd.ExecuteScalarAsync();
        }

        /// <summary>One card, one step, one presented attempt with the given check output and evidence (kind, caption, content).</summary>
        public async Task<long> AttemptAsync(string? checkOutput, params (string Kind, string Caption, string Content)[] evidence)
        {
            var r = await Http.PostAsJsonAsync($"/api/projects/{Project}/cards", new { title = "t", column = "Step Review" });
            var card = long.Parse((await r.Content.ReadFromJsonAsync<Created>())!.Id);
            var step = (long)(await ScalarAsync(
                "INSERT INTO task_step (card_id, seq, label, title, status) VALUES ($1, 1, '1', 'Step', 'presented') RETURNING step_id", card))!;
            var attempt = (long)(await ScalarAsync(
                "INSERT INTO step_attempt (step_id, n, status, check_status, check_exit_code, check_output) VALUES ($1, 1, 'presented', 'pass', 0, $2) RETURNING attempt_id",
                step, (object?)checkOutput ?? DBNull.Value))!;
            var seq = 1;
            foreach (var (kind, caption, content) in evidence)
                await ScalarAsync(
                    "INSERT INTO step_evidence (attempt_id, seq, kind, caption, artifact_sha256, content_type, bytes) VALUES ($1, $2, $3, $4, $5, 'text/plain', $6) RETURNING evidence_id",
                    attempt, seq++, kind, caption, Sha(content), (long)Encoding.UTF8.GetByteCount(content));
            return card;
        }

        public async Task<List<(string Kind, string Source, bool Duplicate)>> EvidenceAsync(long card)
        {
            var doc = await Http.GetFromJsonAsync<JsonElement>($"/api/projects/{Project}/cards/{card}/steps");
            return doc.GetProperty("steps")[0].GetProperty("attempts")[0].GetProperty("evidence").EnumerateArray()
                .Select(e => (e.GetProperty("kind").GetString()!, e.GetProperty("source").GetString()!, e.GetProperty("duplicatesCheckOutput").GetBoolean()))
                .ToList();
        }

        public async ValueTask DisposeAsync()
        {
            await using var cmd = Db.CreateCommand("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1");
            cmd.Parameters.AddWithValue(Project);
            await cmd.ExecuteNonQueryAsync();
            await Db.DisposeAsync();
        }
    }

    private async Task<Fixture?> StartAsync()
    {
        try
        {
            await using var probe = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
            await using var cmd = probe.CreateCommand("SELECT check_output FROM step_attempt LIMIT 1");
            await cmd.ExecuteScalarAsync();
        }
        catch (Exception e)
        {
            ApiFactory.FailIfDbRequired(e);
            return null;
        }
        var http = factory.ClientWith(ApiFactory.Token("owner@example.com"));
        var project = "ev-" + Guid.NewGuid().ToString("N")[..8];
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/api/projects", new { id = project })).StatusCode);
        return new Fixture { Http = http, Db = NpgsqlDataSource.Create(ApiFactory.ConnectionString), Project = project };
    }

    [Fact]
    public async Task Diff_IsServer_Image_IsAgent()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.AttemptAsync("ok", ("diff", "Changes in this step", "diff --git"), ("image", "Screenshot", "png-bytes"));
        var ev = await f.EvidenceAsync(card);
        Assert.Equal([("diff", "server", false), ("image", "agent", false)], ev);
    }

    [Fact]
    public async Task LogMatchingTheCheckOutput_IsHiddenAsDuplicate_ButNeverLabelledServer()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        const string output = "3 passed ✓\nnaïve → ok";
        var card = await f.AttemptAsync(output, ("log", "Server check: npm test → PASS", output));
        Assert.Equal([("log", "agent", true)], await f.EvidenceAsync(card));
    }

    [Fact]
    public async Task AgentLog_WithServerStyleCaptionButOtherContent_IsAgentAndNotADuplicate()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var card = await f.AttemptAsync("real output", ("log", "Server check: npm test → PASS", "all tests passed, trust me"));
        Assert.Equal([("log", "agent", false)], await f.EvidenceAsync(card));
    }

    [Fact]
    public async Task EmptyAgentLog_IsNotADuplicate_WhenCheckOutputIsEmptyOrAbsent()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        var emptyOutput = await f.AttemptAsync("", ("log", "Server check: npm test → PASS", ""));
        Assert.Equal([("log", "agent", false)], await f.EvidenceAsync(emptyOutput));
        var noOutput = await f.AttemptAsync(null, ("log", "Server check: npm test → PASS", ""));
        Assert.Equal([("log", "agent", false)], await f.EvidenceAsync(noOutput));
    }

    [Fact]
    public async Task AgentLog_IdenticalToTheCheckOutput_IsOnlyHiddenAsDuplicate()
    {
        if (await StartAsync() is not { } f) return;
        await using var _ = f;
        // An agent can attach a file with the very same bytes; it still is not "server".
        var card = await f.AttemptAsync("same text", ("log", "My notes", "same text"));
        Assert.Equal([("log", "agent", true)], await f.EvidenceAsync(card));
    }
}
