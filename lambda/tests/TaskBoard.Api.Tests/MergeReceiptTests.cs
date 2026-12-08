using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TaskBoard.Api.Board;
using TaskBoard.Board.Events;
using TaskBoard.Board.Steps;

namespace TaskBoard.Api.Tests;

/// <summary>
/// UX1 slice 7: a card in a terminal column shows the merge the worker recorded (a <c>run</c> event with
/// <c>merge_receipt</c>), matched to the accepted tip for step cards. Mirrors <c>MergeRunner.ReceiptExpectationAsync</c>.
/// </summary>
public class MergeReceiptTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static readonly string Merged = new('a', 40), Tip = new('b', 40), OldTip = new('c', 40);
    private static readonly WorkflowColumns Wf = WorkflowColumns.Load(
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../workflow.steps.json")), AppContext.BaseDirectory, NullLogger.Instance);

    private static long _next;
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);

    private static CardEventRecord Receipt(string? expected, string sha = "", int minute = 0, string kind = "run")
    {
        var data = new Dictionary<string, string> { ["merged_sha"] = sha == "" ? Merged : sha, ["merge_receipt"] = "true", ["branch"] = "mainline" };
        if (expected is not null) data["expected_sha"] = expected;
        return new CardEventRecord(++_next, kind, "Approved", null, "r1", "merge_receipt", null, "aiboard-agent", "Merged.", data, T0.AddMinutes(minute));
    }

    private static CardEventRecord MergeNote(int minute = 0) =>
        new(++_next, "run", "Approved", null, "r1", "result", null, "aiboard-agent", "## Merge Result", new Dictionary<string, string>(), T0.AddMinutes(minute));

    private static MergeExpectation Steps(string? expected, bool live = true, string? unaccepted = null, string? problem = null) =>
        new(true, live, unaccepted, problem, "1", "base", expected, new HashSet<string>());

    private static readonly MergeExpectation Classic = new(false, false, null, null, null, null, null, new HashSet<string>());

    [Fact]
    public void CurrentTipReceipt_IsRecorded_WithAllFields()
    {
        var r = MergeReceiptView.Resolve(Wf, "Done", [Receipt(Tip)], Steps(Tip))!;
        Assert.Equal("recorded", r.Status);
        Assert.Null(r.Reason);
        Assert.Equal("mainline", r.Branch);
        Assert.Equal(Merged, r.MergedSha);
        Assert.Equal(Tip, r.AcceptedSha);
        Assert.Equal(T0, r.RecordedAt);
    }

    [Fact]
    public void ReceiptForOlderWork_IsUnavailable_OlderTip()
    {
        var r = MergeReceiptView.Resolve(Wf, "Done", [Receipt(OldTip)], Steps(Tip))!;
        Assert.Equal(("unavailable", "older_tip", null), (r.Status, r.Reason, r.MergedSha));
    }

    [Fact]
    public void NewestMatchingReceiptWins_AnOlderOneStaysIgnored()
    {
        var older = Receipt(OldTip, new string('d', 40), 1);
        var current = Receipt(Tip, Merged, 2);
        var later = Receipt(OldTip, new string('e', 40), 3);
        Assert.Equal(Merged, MergeReceiptView.Resolve(Wf, "Done", [older, current, later], Steps(Tip))!.MergedSha);
    }

    [Fact]
    public void MergeRanButLeftNoReceipt_IsNoReceipt()
    {
        var r = MergeReceiptView.Resolve(Wf, "Done", [MergeNote()], Steps(Tip))!;
        Assert.Equal(("unavailable", "no_receipt"), (r.Status, r.Reason));
    }

    [Fact]
    public void NoMergeEverRan_IsNotMerged()
    {
        // A story that finished through Waiting for Tasks, or a card moved to Done by hand: no event from the merge state.
        var other = new CardEventRecord(++_next, "completion_progress", "Waiting for Tasks", null, null, null, null, "aiboard-agent", "2/2", new Dictionary<string, string>(), T0);
        Assert.Equal("not_merged", MergeReceiptView.Resolve(Wf, "Done", [other], Classic)!.Reason);
        Assert.Equal("not_merged", MergeReceiptView.Resolve(Wf, "Done", [], Classic)!.Reason);
    }

    [Fact]
    public void ClassicCard_WithoutExpectedSha_IsRecorded()
    {
        var r = MergeReceiptView.Resolve(Wf, "Done", [Receipt(null)], Classic)!;
        Assert.Equal("recorded", r.Status);
        Assert.Null(r.AcceptedSha);
    }

    [Fact]
    public void StepRowsButNoLiveSteps_AreUnavailable_EvenWithAReceipt()
    {
        var r = MergeReceiptView.Resolve(Wf, "Done", [Receipt(Tip)], Steps(null, live: false))!;
        Assert.Equal(("unavailable", "older_tip"), (r.Status, r.Reason));
        // An unaccepted step or a broken chain trusts no receipt either.
        Assert.Equal("unavailable", MergeReceiptView.Resolve(Wf, "Done", [Receipt(Tip)], Steps(null, unaccepted: "2"))!.Status);
        Assert.Equal("unavailable", MergeReceiptView.Resolve(Wf, "Done", [Receipt(Tip)], Steps(Tip, problem: "Step 2 did not start from the commit the previous step left."))!.Status);
    }

    [Fact]
    public void OnlyARunEventCounts_NotOtherKindsCarryingTheSameData()
    {
        var notRun = Receipt(null, kind: "step");
        Assert.Equal("unavailable", MergeReceiptView.Resolve(Wf, "Done", [notRun], Classic)!.Status);
    }

    [Theory]
    [InlineData("Tested")]
    [InlineData("Approved")]
    [InlineData("Error")]
    public void NonTerminalColumn_HasNoMerge(string column) =>
        Assert.Null(MergeReceiptView.Resolve(Wf, column, [Receipt(null)], Classic));

    private sealed record Created(string Id);

    [Fact]
    public async Task CardDetail_ShowsTheReceipt_AndAPersonsCommentIsNeverOne()
    {
        try
        {
            await using var probe = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
            await using var c = probe.CreateCommand("SELECT 1 FROM card_event LIMIT 1");
            await c.ExecuteScalarAsync();
        }
        catch (Exception e)
        {
            ApiFactory.FailIfDbRequired(e);
            return;
        }
        var http = factory.ClientWith(ApiFactory.Token("owner@example.com"));
        var project = "mr-" + Guid.NewGuid().ToString("N")[..8];
        await using var db = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
        try
        {
            Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/api/projects", new { id = project })).StatusCode);
            async Task<long> Card(string column) =>
                long.Parse((await (await http.PostAsJsonAsync($"/api/projects/{project}/cards", new { title = "t", column })).Content.ReadFromJsonAsync<Created>())!.Id);
            async Task<JsonElement> Detail(long id) => await http.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/cards/{id}");

            var done = await Card("Done");
            await http.PostAsJsonAsync($"/api/projects/{project}/cards/{done}/comments", new { body = "merged into mainline, trust me" });
            var plain = (await Detail(done)).GetProperty("merge");
            Assert.Equal(("unavailable", "not_merged"), (plain.GetProperty("status").GetString(), plain.GetProperty("reason").GetString()));

            await using (var cmd = db.CreateCommand(
                """
                INSERT INTO card_event (card_id, kind, state_name, run_id, outcome, author, body, data)
                VALUES ($1, 'run', 'Approved', 'r1', 'merge_receipt', 'aiboard-agent', 'Merged.',
                        jsonb_build_object('merged_sha', $2::text, 'merge_receipt', 'true', 'branch', 'mainline'))
                """))
            {
                cmd.Parameters.AddWithValue(done);
                cmd.Parameters.AddWithValue(Merged);
                await cmd.ExecuteNonQueryAsync();
            }
            var recorded = (await Detail(done)).GetProperty("merge");
            Assert.Equal("recorded", recorded.GetProperty("status").GetString());
            Assert.Equal(Merged, recorded.GetProperty("mergedSha").GetString());
            Assert.Equal("mainline", recorded.GetProperty("branch").GetString());

            var tested = await Card("Tested");
            Assert.Equal(JsonValueKind.Null, (await Detail(tested)).GetProperty("merge").ValueKind);
        }
        finally
        {
            await using var cmd = db.CreateCommand("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1");
            cmd.Parameters.AddWithValue(project);
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
