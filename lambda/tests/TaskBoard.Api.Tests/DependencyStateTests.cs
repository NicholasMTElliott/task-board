using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TaskBoard.Api.Board;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Api.Tests;

/// <summary>
/// UX1 slice 8: the card page reports each prerequisite as satisfied or not by the worker's rule, and says whether the
/// workflow's dependency policy makes the worker wait for it.
/// </summary>
public class DependencyStateTests
{
    private const string PolicyWorkflow =
        """
        {
          "states": {
            "Backlog": { "name": "Backlog", "gateType": "manual_entry", "transitions": {} },
            "Designed": { "name": "Designed", "gateType": "manual_gate", "transitions": {} },
            "Ready for Implementation": { "name": "Implementing", "gateType": "agent_run", "steps": [{ "name": "implement" }], "transitions": { "COMPLETE": "Done" } },
            "Done": { "name": "Done", "gateType": "terminal", "transitions": {} }
          },
          "dependencyPolicy": { "enabled": true, "enforcedStates": ["implementing", "DESIGNED"] }
        }
        """;

    private static WorkflowColumns Load(string json)
    {
        var path = Path.Combine(Path.GetTempPath(), "wf-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, json);
        try { return WorkflowColumns.Load(path, Path.GetTempPath(), NullLogger.Instance); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TheStepsWorkflow_HasNoPolicy_SoNothingIsEnforced()
    {
        var wf = WorkflowColumns.Load(
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../workflow.steps.json")), AppContext.BaseDirectory, NullLogger.Instance);
        Assert.False(wf.DependenciesEnforced);
        Assert.Empty(wf.DependencyHoldsAt);
        Assert.Contains("Done", wf.SatisfiedColumns);
    }

    [Fact]
    public void PolicyOn_IsEnforced_AndHoldsAtTheColumnsOfTheNamedStates_CaseInsensitively()
    {
        var wf = Load(PolicyWorkflow);
        Assert.True(wf.DependenciesEnforced);
        Assert.Equal(["Designed", "Ready for Implementation"], wf.DependencyHoldsAt);
    }

    [Fact]
    public void PolicyEnabledButNamingNoStates_IsNotEnforced()
    {
        var wf = Load(PolicyWorkflow.Replace("[\"implementing\", \"DESIGNED\"]", "[]"));
        Assert.False(wf.DependenciesEnforced);
        Assert.Empty(wf.DependencyHoldsAt);
        var off = Load(PolicyWorkflow.Replace("\"enabled\": true", "\"enabled\": false"));
        Assert.False(off.DependenciesEnforced);
    }

    [Fact]
    public void SatisfiedColumns_DefaultToTerminal_OrUseThePolicysList()
    {
        Assert.Equal(["Done"], Load(PolicyWorkflow).SatisfiedColumns.ToArray());
        var custom = Load(PolicyWorkflow.Replace("\"enforcedStates\"", "\"satisfiedColumns\": [\"designed\"], \"enforcedStates\""));
        Assert.Equal(["designed"], custom.SatisfiedColumns.ToArray());
        Assert.Contains("Designed", custom.SatisfiedColumns); // case-insensitive
    }

    [Fact]
    public void SharedRule_ClosedAsCompletedSatisfies_ClosedAsNotPlannedDoesNot()
    {
        var done = new HashSet<string>(["Done"], StringComparer.OrdinalIgnoreCase);
        Assert.True(DependencySatisfaction.IsSatisfied(new CardDependency("1", ColumnId: "done"), done));
        Assert.True(DependencySatisfaction.IsSatisfied(new CardDependency("1", ColumnId: "Designed", IsClosed: true, StateReason: "completed"), done));
        Assert.True(DependencySatisfaction.IsSatisfied(new CardDependency("1", ColumnId: "Designed", IsClosed: true), done));
        Assert.False(DependencySatisfaction.IsSatisfied(new CardDependency("1", ColumnId: "Designed", IsClosed: true, StateReason: "not_planned"), done));
        Assert.False(DependencySatisfaction.IsSatisfied(new CardDependency("1", ColumnId: "Designed"), done));
    }

    public class Endpoint(ApiFactory factory) : IClassFixture<ApiFactory>
    {
        private sealed record Created(string Id);

        private static async Task<bool> DbUsable()
        {
            try
            {
                await using var probe = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
                await using var c = probe.CreateCommand("SELECT 1 FROM board_card_dependency LIMIT 1");
                await c.ExecuteScalarAsync();
                return true;
            }
            catch (Exception e)
            {
                ApiFactory.FailIfDbRequired(e);
                return false;
            }
        }

        private static async Task<long> Card(HttpClient http, string project, string column)
        {
            var r = await http.PostAsJsonAsync($"/api/projects/{project}/cards", new { title = "t " + column, column, type = "task" });
            Assert.Equal(HttpStatusCode.Created, r.StatusCode);
            return long.Parse((await r.Content.ReadFromJsonAsync<Created>())!.Id);
        }

        private static async Task Exec(NpgsqlDataSource db, string sql, params object[] args)
        {
            await using var cmd = db.CreateCommand(sql);
            foreach (var a in args) cmd.Parameters.AddWithValue(a);
            await cmd.ExecuteNonQueryAsync();
        }

        private static async Task Cleanup(NpgsqlDataSource db, string project) =>
            await Exec(db, "WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1", project);

        [Fact]
        public async Task BlockedBy_CarriesSatisfied_Type_AndWorking_AndTheGateIsNotEnforcedOnTheStepsWorkflow()
        {
            if (!await DbUsable()) return;
            var http = factory.ClientWith(ApiFactory.Token("owner@example.com"));
            var project = "dep-" + Guid.NewGuid().ToString("N")[..8];
            await using var db = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
            try
            {
                Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/api/projects", new { id = project })).StatusCode);
                var card = await Card(http, project, "Tested");
                var inDone = await Card(http, project, "Done");
                var inDesigned = await Card(http, project, "Designed");
                var closed = await Card(http, project, "Designed");
                var working = await Card(http, project, "Tested");
                await Exec(db, "UPDATE board_card SET is_closed = TRUE WHERE card_id = $1", closed);
                await Exec(db,
                    "UPDATE board_card SET claim_token = 't', claim_expires_utc = NOW() + interval '2 minutes', claimed_by = 'Cairns on HOST', claimed_at_utc = NOW(), claimed_column = column_name WHERE card_id = $1",
                    working);
                foreach (var b in new[] { inDone, inDesigned, closed, working })
                    await Exec(db, "INSERT INTO board_card_dependency (blocked_card_id, blocker_card_id) VALUES ($1, $2)", card, b);

                var doc = await http.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/cards/{card}");
                var by = doc.GetProperty("blockedBy").EnumerateArray().ToDictionary(b => long.Parse(b.GetProperty("id").GetString()!));
                Assert.True(by[inDone].GetProperty("satisfied").GetBoolean());
                Assert.False(by[inDesigned].GetProperty("satisfied").GetBoolean());
                Assert.True(by[closed].GetProperty("satisfied").GetBoolean());
                Assert.False(by[working].GetProperty("satisfied").GetBoolean());
                Assert.Equal("task", by[inDesigned].GetProperty("type").GetString());
                Assert.Equal("Designed", by[inDesigned].GetProperty("column").GetString());
                Assert.Equal(JsonValueKind.Null, by[inDesigned].GetProperty("working").ValueKind);
                Assert.Equal("Cairns on HOST", by[working].GetProperty("working").GetProperty("by").GetString());
                Assert.False(doc.GetProperty("dependencyGate").GetProperty("enforced").GetBoolean());
                Assert.Empty(doc.GetProperty("dependencyGate").GetProperty("holdsAt").EnumerateArray());
            }
            finally { await Cleanup(db, project); }
        }

        [Fact]
        public async Task WithThePolicyOn_TheGateIsEnforced_AndNamesWhereItHolds()
        {
            if (!await DbUsable()) return;
            var path = Path.Combine(Path.GetTempPath(), "wf-" + Guid.NewGuid().ToString("N") + ".json");
            await File.WriteAllTextAsync(path, PolicyWorkflow);
            await using var policyFactory = new ApiFactory { WorkflowPath = path };
            var http = policyFactory.ClientWith(ApiFactory.Token("owner@example.com"));
            var project = "dep-" + Guid.NewGuid().ToString("N")[..8];
            await using var db = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
            try
            {
                Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/api/projects", new { id = project })).StatusCode);
                var card = await Card(http, project, "Designed");
                var doc = await http.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/cards/{card}");
                var gate = doc.GetProperty("dependencyGate");
                Assert.True(gate.GetProperty("enforced").GetBoolean());
                Assert.Equal(["Designed", "Ready for Implementation"], gate.GetProperty("holdsAt").EnumerateArray().Select(x => x.GetString()!).ToArray());
            }
            finally
            {
                await Cleanup(db, project);
                File.Delete(path);
            }
        }
    }
}
