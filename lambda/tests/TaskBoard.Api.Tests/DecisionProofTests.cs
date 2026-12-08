using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TaskBoard.Api.Board;
using TaskBoard.Board.Events;

namespace TaskBoard.Api.Tests;

/// <summary>GET …/cards/{id} carries <c>eventId</c>, <c>state</c>, <c>outcome</c> on history entries and a <c>decisionProof</c>.</summary>
public class DecisionProofEndpointTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record Created(string Id);

    [Fact]
    public async Task CardDetail_ReturnsEventFieldsAndTheResolvedProof()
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
        var project = "dp-" + Guid.NewGuid().ToString("N")[..8];
        await using var db = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
        try
        {
            Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/api/projects", new { id = project })).StatusCode);
            var r = await http.PostAsJsonAsync($"/api/projects/{project}/cards", new { title = "t", column = "Designed" });
            var card = long.Parse((await r.Content.ReadFromJsonAsync<Created>())!.Id);

            async Task Event(string kind, string state, string step, string run, string outcome, string body)
            {
                await using var cmd = db.CreateCommand(
                    "INSERT INTO card_event (card_id, kind, state_name, step_name, run_id, outcome, author, body) VALUES ($1,$2,$3,$4,$5,$6,'aiboard-agent',$7)");
                cmd.Parameters.AddWithValue(card); cmd.Parameters.AddWithValue(kind); cmd.Parameters.AddWithValue(state);
                cmd.Parameters.AddWithValue(step); cmd.Parameters.AddWithValue(run); cmd.Parameters.AddWithValue(outcome);
                cmd.Parameters.AddWithValue(body);
                await cmd.ExecuteNonQueryAsync();
            }
            await Event("step", "Ready for Design", "create_design", "r1", "COMPLETE", "The design is ready.");
            await Event("cache_hit", "Ready for Design", "create_design", "r2", "COMPLETE", "cache hit");
            await http.PostAsJsonAsync($"/api/projects/{project}/cards/{card}/comments", new { body = "a person says hi" });

            var doc = await http.GetFromJsonAsync<JsonElement>($"/api/projects/{project}/cards/{card}");
            var history = doc.GetProperty("history").EnumerateArray().ToList();
            var step = history.Single(h => h.GetProperty("kind").GetString() == "step");
            Assert.Equal("Ready for Design", step.GetProperty("state").GetString());
            Assert.Equal("COMPLETE", step.GetProperty("outcome").GetString());
            var comment = history.Single(h => h.GetProperty("kind").GetString() == "comment");
            Assert.Equal(JsonValueKind.Null, comment.GetProperty("eventId").ValueKind);
            var proof = doc.GetProperty("decisionProof");
            Assert.Equal("events", proof.GetProperty("status").GetString());
            Assert.Equal([step.GetProperty("eventId").GetInt64()], proof.GetProperty("eventIds").EnumerateArray().Select(x => x.GetInt64()).ToArray());
        }
        finally
        {
            await using var cmd = db.CreateCommand("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1");
            cmd.Parameters.AddWithValue(project);
            await cmd.ExecuteNonQueryAsync();
        }
    }
}

/// <summary>
/// UX1 slice 6: the proof for a manual decision is the result that produced it, resolved from the workflow and the card's
/// events. Event shapes are the ones the worker writes (AgentRunner, StepLoopRunner, MergeRunner).
/// </summary>
public class DecisionProofTests
{
    private static string Repo(string file) => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../", file));

    private static WorkflowColumns Steps { get; } = WorkflowColumns.Load(Repo("workflow.steps.json"), AppContext.BaseDirectory, NullLogger.Instance);
    private static WorkflowColumns Classic { get; } = WorkflowColumns.Load(Repo("workflow.classic.json"), AppContext.BaseDirectory, NullLogger.Instance);

    private static long _next;
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);

    private static CardEventRecord Ev(string kind, string? state = null, string? step = null, string? run = null, string? outcome = null,
        int minute = 0, string body = "body") =>
        new(++_next, kind, state, step, run, outcome, null, "aiboard-agent", body, new Dictionary<string, string>(), T0.AddMinutes(minute));

    private static readonly IReadOnlySet<string> NoSections = new HashSet<string>();
    private static IReadOnlySet<string> Sections(params string[] keys) => new HashSet<string>(keys);

    private static DecisionProofDto Resolve(WorkflowColumns wf, string column, bool questions, params CardEventRecord[] events) =>
        DecisionProof.Resolve(wf, column, questions, events, NoSections);

    [Fact]
    public void Designed_UsesCreateDesign_NotALaterCacheHit()
    {
        var design = Ev("step", "Ready for Design", "create_design", "r1", "COMPLETE", 1);
        var cache = Ev("cache_hit", "Ready for Design", "create_design", "r2", "COMPLETE", 5, "**Step: create_design** — cache hit");
        var notice = Ev("shutdown_notice", "Ready for Design", null, "r2", null, 6);
        var proof = DecisionProof.Resolve(Steps, "Designed", false, [design, cache, notice], Sections("design"));
        Assert.Equal("events", proof.Status);
        Assert.Equal([design.Id], proof.EventIds);
        // workflow.steps.json's create_design has an explicit section "design".
        Assert.Equal("design", proof.SectionKey);
    }

    [Fact]
    public void Designed_WithoutAStepEvent_IsMissing()
    {
        var proof = Resolve(Steps, "Designed", false, Ev("cache_hit", "Ready for Design", "create_design", "r2", "COMPLETE"),
            Ev("run", "Ready for Design", null, "r2", "warning"));
        Assert.Equal("missing", proof.Status);
        Assert.Empty(proof.EventIds);
    }

    [Fact]
    public void StateName_MatchesCaseInsensitively_AndFallsBackToTheKey()
    {
        var e = Ev("step", "ready for design", "CREATE_DESIGN", "r1", "complete");
        Assert.Equal([e.Id], Resolve(Steps, "Designed", false, e).EventIds);
    }

    [Fact]
    public void GateEvent_OfTheSameRun_IsAppended_OtherRunsAndKindsAreNot()
    {
        var design = Ev("step", "Ready for Design", "create_design", "r1", "COMPLETE", 1);
        var gate = Ev("gate", "Ready for Design", "gate_check", "r1", "COMPLETE", 2);
        var otherRunGate = Ev("gate", "Ready for Design", "gate_check", "r0", "COMPLETE", 0);
        var sameRunNotice = Ev("run", "Ready for Design", null, "r1", "warning", 3);
        var proof = Resolve(Classic, "Designed", false, otherRunGate, design, sameRunNotice, gate);
        Assert.Equal([design.Id, gate.Id], proof.EventIds);
    }

    [Fact]
    public void HeadlineIsTheProducersPrimaryStep_NotAnEarlierOrLaterSibling()
    {
        // workflow.classic.json: create_design carries the explicit section; the other design steps do not.
        var related = Ev("step", "Ready for Design", "review_related_tickets", "r1", "COMPLETE", 1);
        var design = Ev("step", "Ready for Design", "create_design", "r1", "COMPLETE", 2);
        var estimate = Ev("step", "Ready for Design", "estimate_ticket", "r1", "COMPLETE", 3);
        var proof = DecisionProof.Resolve(Classic, "Designed", false, [related, design, estimate], Sections("design"));
        Assert.Equal([design.Id], proof.EventIds);
        Assert.Equal("design", proof.SectionKey);
    }

    [Fact]
    public void WhenThePrimaryStepNeverRan_TheLatestStepOfAProducerWithAMatchingOutcomeIsUsed()
    {
        var related = Ev("step", "Ready for Design", "review_related_tickets", "r1", "COMPLETE", 1);
        var estimate = Ev("step", "Ready for Design", "estimate_ticket", "r1", "COMPLETE", 3);
        Assert.Equal([estimate.Id], Resolve(Classic, "Designed", false, related, estimate).EventIds);
    }

    [Fact]
    public void OutcomeMustLeadToTheColumn()
    {
        // A step that asked questions did not produce the "Designed" decision.
        var asked = Ev("step", "Ready for Design", "create_design", "r1", "NEEDS_INFO", 1);
        Assert.Equal("missing", Resolve(Steps, "Designed", false, asked).Status);
        // ...but it is the proof for the questions column when no structured question is open.
        Assert.Equal([asked.Id], Resolve(Steps, "Design Questions", false, asked).EventIds);
    }

    [Fact]
    public void QuestionsColumn_AfterAGateEscalation_UsesTheEscalatedGateEvent()
    {
        // AgentRunner: after the step events, the gate writes kind gate / outcome "escalated" and the card goes to NEEDS_INFO.
        var design = Ev("step", "Ready for Design", "create_design", "r1", "COMPLETE", 1);
        var gate = Ev("gate", "Ready for Design", "gate_check", "r1", "escalated", 2);
        var proof = DecisionProof.Resolve(Steps, "Design Questions", false, [design, gate], Sections("design"));
        Assert.Equal("events", proof.Status);
        Assert.Equal([gate.Id], proof.EventIds);
        Assert.Equal("design", proof.SectionKey);

        // Structured questions still win; an older escalation does not hide a newer step that asked.
        Assert.Equal("structured", Resolve(Steps, "Design Questions", true, design, gate).Status);
        var asked = Ev("step", "Ready for Design", "create_design", "r2", "NEEDS_INFO", 5);
        Assert.Equal([asked.Id], Resolve(Steps, "Design Questions", false, design, gate, asked).EventIds);
        // A gate that failed but did not escalate is not a questions proof.
        Assert.Equal("missing", Resolve(Steps, "Design Questions", false, Ev("gate", "Ready for Design", "gate_check", "r1", "ERROR", 2)).Status);
    }

    [Fact]
    public void QuestionsColumn_AfterAnEscalation_ALaterOrdinaryGateNeedsInfoWins()
    {
        var design = Ev("step", "Ready for Design", "create_design", "r1", "COMPLETE", 1);
        var escalated = Ev("gate", "Ready for Design", "gate_check", "r1", "escalated", 2);
        var later = Ev("gate", "Ready for Design", "gate_check", "r2", "NEEDS_INFO", 8);
        Assert.Equal([later.Id], Resolve(Steps, "Design Questions", false, design, escalated, later).EventIds);
        // ...and the other way round the escalation stays the newest.
        var earlier = Ev("gate", "Ready for Design", "gate_check", "r0", "NEEDS_INFO", 0);
        Assert.Equal([escalated.Id], Resolve(Steps, "Design Questions", false, earlier, design, escalated).EventIds);
    }

    [Fact]
    public void Error_AfterAnUnresolvedMergeConflict_UsesTheRunResultEventTheWorkerWrites()
    {
        // MergeRunner: kind run, outcome "result", state = the system_merge state's name.
        var older = Ev("run", "Ready for Design", null, "r0", "error", 1);
        var conflict = Ev("run", "Approved", null, "r5", "result", 9, "Merge conflicts between `a` and `main` could not be resolved automatically.");
        Assert.Equal([conflict.Id], Resolve(Steps, "Error", false, older, conflict).EventIds);
    }

    [Fact]
    public void Tested_UsesTheCodeReviewResult()
    {
        var review = Ev("step", "Ready for Code Review", "code_review", "r9", "COMPLETE", 4, "Looks right.");
        var proof = Resolve(Steps, "Tested", false, Ev("step_loop", null, "done", null, null, 3), review);
        Assert.Equal([review.Id], proof.EventIds);
        Assert.Null(proof.SectionKey);
    }

    [Theory]
    [InlineData("step", "Ready for Design", "create_design", "ERROR")]
    [InlineData("optional", "Ready for Design", "security_threat_model", "ERROR")]
    [InlineData("run", "Ready for Design", null, "error")]
    [InlineData("run", "Approved", null, "result")]
    [InlineData("RUN", "Approved", null, "RESULT")]
    [InlineData("step_loop", null, "halt", null)]
    public void Error_IsTheLatestFailureEntry_InEachShapeTheWorkerWrites(string kind, string? state, string? step, string? outcome)
    {
        var older = Ev("run", "Ready for Design", null, "r0", "error", 1);
        var failure = Ev(kind, state, step, "r1", outcome, 2);
        var proof = Resolve(Steps, "Error", false, older, failure);
        Assert.Equal("events", proof.Status);
        Assert.Equal([failure.Id], proof.EventIds);
    }

    [Fact]
    public void Error_NeverUsesNoticesCacheHitsWarningsReceiptsOrKickbacks()
    {
        var failure = Ev("run", "Ready for Design", null, "r1", "error", 1);
        var later = new[]
        {
            Ev("cache_hit", "Ready for Design", "create_design", "r2", "COMPLETE", 2),
            Ev("shutdown_notice", null, null, "r2", null, 3),
            Ev("rate_limit_notice", null, null, "r2", null, 4),
            Ev("dependency_blocked", null, null, null, null, 5),
            Ev("completion_progress", null, null, null, null, 6),
            Ev("run", "Steps", null, null, "warning", 7),
            Ev("run", "Approved", null, "r3", "git_note", 8),
            Ev("run", "Approved", null, "r3", "merge_kickback", 9),
            Ev("run", "Approved", null, "r3", "merge_receipt", 10),
            Ev("step", "Ready for Design", "create_design", "r4", "COMPLETE", 11),
            Ev("step_loop", null, "rework", null, null, 12),
        };
        Assert.Equal([failure.Id], Resolve(Steps, "Error", false, [failure, .. later]).EventIds);
        Assert.Equal("missing", Resolve(Steps, "Error", false, later).Status);
    }

    [Fact]
    public void Comments_AreNeverChosen_BecauseOnlyEventsAreResolved()
    {
        // The resolver takes event records only; a person's text cannot be a proof. An empty list is missing, not a guess.
        Assert.Equal("missing", Resolve(Steps, "Tested", false).Status);
    }

    [Fact]
    public void Structured_ForOpenQuestions_PlanReviewAndStepReview()
    {
        Assert.Equal("structured", Resolve(Steps, "Design Questions", true).Status);
        Assert.Equal("structured", Resolve(Steps, "Contract Review", false).Status);
        Assert.Equal("structured", Resolve(Steps, "Step Review", false).Status);
    }

    [Theory]
    [InlineData("Backlog")]
    [InlineData("Ready for Design")]
    [InlineData("Steps")]
    [InlineData("Approved")]
    [InlineData("Done")]
    public void None_ForColumnsThatAskNothingOfTheOwner(string column) =>
        Assert.Equal("none", Resolve(Steps, column, false).Status);

    [Fact]
    public void WorkflowColumns_ParsesArrayTransitions_AndDerivesTerminalAndEntryColumns()
    {
        // workflow.classic.json: "Ready for Design" COMPLETE is an action array ending in the move to Designed.
        var design = Classic.States.Single(s => s.Name == "Ready for Design");
        Assert.Equal("Designed", design.Transitions["COMPLETE"]);
        Assert.Equal("Design Questions", design.Transitions["NEEDS_INFO"]);
        Assert.Equal("create_design", design.Steps.First(s => s.Section is not null).Name);
        Assert.Contains("Done", Steps.TerminalColumns);
        Assert.Contains("Backlog", Steps.ManualEntryColumns);
        Assert.DoesNotContain("Error", Steps.TerminalColumns);
    }
}
