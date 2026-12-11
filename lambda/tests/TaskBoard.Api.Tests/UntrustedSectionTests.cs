using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Api.Board;
using TaskBoard.Board.Sections;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Api.Tests;

/// <summary>P3-2 R1: the card page says which sections came from outside (row flag, or a step marked untrusted in the workflow).</summary>
public class UntrustedSectionTests
{
    private const string Workflow =
        """
        {
          "states": {
            "Backlog": { "name": "Backlog", "gateType": "manual_entry", "transitions": {} },
            "Ready for Research": { "name": "Researching", "gateType": "agent_run",
              "steps": [{ "name": "look_up", "section": "research", "untrusted": true }, { "name": "other" }],
              "transitions": { "COMPLETE": "Research Review" } },
            "Research Review": { "name": "Research Review", "gateType": "manual_gate", "transitions": {} },
            "Done": { "name": "Done", "gateType": "terminal", "transitions": {} }
          }
        }
        """;

    [Fact]
    public void TheWorkflowFile_NamesTheUntrustedSectionKeys()
    {
        var path = Path.Combine(Path.GetTempPath(), "wf-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, Workflow);
        try
        {
            var wf = WorkflowColumns.Load(path, Path.GetTempPath(), NullLogger.Instance);
            Assert.Equal(["research"], wf.UntrustedSectionKeys.ToArray()); // explicit section key; the other step is trusted
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Sections_AreFlagged_ByTheWorkflowKey_OrTheRow_AndOnlyThen()
    {
        await using var db = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
        try { await using var probe = db.CreateCommand("SELECT untrusted FROM card_section LIMIT 1"); await probe.ExecuteScalarAsync(); }
        catch (Exception e) { ApiFactory.FailIfDbRequired(e); return; }

        var path = Path.Combine(Path.GetTempPath(), "wf-" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(path, Workflow);
        await using var factory = new ApiFactory { WorkflowPath = path };
        var http = factory.ClientWith(ApiFactory.Token("owner@example.com"));
        var project = "unt-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/api/projects", new { id = project })).StatusCode);
            var created = await (await http.PostAsJsonAsync($"/api/projects/{project}/cards", new { title = "Card", column = "Research Review" }))
                .Content.ReadFromJsonAsync<JsonElement>();
            var card = created.GetProperty("id").GetString()!;
            var sections = new PgCardSections(db, Options.Create(new DbBoardOptions { Project = project }), NullLogger<PgCardSections>.Instance);
            await sections.WriteAgentAsync(card, "research", "By the workflow key.", "a", "look_up", "r", default);   // row flag NOT set
            await sections.WriteAgentAsync(card, "findings", "By the row flag.", "a", "look_up", "r", default, untrusted: true);
            await sections.WriteAgentAsync(card, "design", "Trusted.", "a", "create_design", "r", default);

            var detail = await http.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/cards/{card}");
            var flags = detail.GetProperty("sections").EnumerateArray()
                .ToDictionary(s => s.GetProperty("key").GetString()!, s => s.GetProperty("untrusted").GetBoolean());
            Assert.Equal(new Dictionary<string, bool> { ["research"] = true, ["findings"] = true, ["design"] = false }, flags);

            // an owner edit keeps the flag in the response and in the database
            var section = detail.GetProperty("sections").EnumerateArray().Single(s => s.GetProperty("key").GetString() == "findings");
            var put = await http.PutAsJsonAsync($"/api/projects/{project}/cards/{card}/sections/findings",
                new { content = "Edited by the owner.", baseHash = section.GetProperty("contentHash").GetString() });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            Assert.True((await put.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("untrusted").GetBoolean());
            var stored = (await sections.ListAsync(card, default)).ToDictionary(s => s.Key);
            Assert.True(stored["findings"].Untrusted);
            Assert.Equal("owner", stored["findings"].UpdatedKind);
            Assert.False(stored["design"].Untrusted);

            // history entries carry the event's flag
            var events = new TaskBoard.Board.Events.PgCardEvents(db, Options.Create(new DbBoardOptions { Project = project }));
            await events.AddAsync(new TaskBoard.Board.Events.CardEvent(card, "step", "from outside", Untrusted: true), default);
            await events.AddAsync(new TaskBoard.Board.Events.CardEvent(card, "step", "from the worker"), default);
            var after = await http.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/cards/{card}");
            var history = after.GetProperty("history").EnumerateArray()
                .ToDictionary(h => h.GetProperty("body").GetString()!, h => h.GetProperty("untrusted").GetBoolean());
            Assert.True(history["from outside"]);
            Assert.False(history["from the worker"]);
        }
        finally
        {
            await using var cmd = db.CreateCommand("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1");
            cmd.Parameters.AddWithValue(project);
            await cmd.ExecuteNonQueryAsync();
            File.Delete(path);
        }
    }
}
