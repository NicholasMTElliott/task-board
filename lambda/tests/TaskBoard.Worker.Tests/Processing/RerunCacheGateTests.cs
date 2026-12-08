using Microsoft.Extensions.Logging.Abstractions;
using TaskBoard.Board.Sections;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// Pin tests for <see cref="RerunCacheGate"/> (cache v2). The hit rule: a prior COMPLETE exists, the input hashes
/// are equal, and either the prior run recorded no section or the step's own section still exists. An owner edit
/// of the step's own section is a hit (readers re-run, not the writer); deleting it is a miss. The gate hashes
/// every comment it is given: the board returns only people's comments.
/// </summary>
public class RerunCacheGateTests
{
    private static readonly NullLogger<RerunCacheGate> _log = NullLogger<RerunCacheGate>.Instance;
    private static readonly InMemoryCardSections Sections = new();

    private static WorkflowState State() =>
        new(Name: "Ready for Design", Role: null, GateType: GateTypes.AgentRun, TaskPrompt: null, Transitions: new());

    private static WorkflowStep Step() =>
        new(Name: "create_design", Role: "senior_engineer", TaskPromptFile: "prompts/design.md");

    private static InputHashInputs Inputs(
        string brief = "T\ntask\noperator content",
        IReadOnlyList<string>? comments = null,
        IReadOnlyList<(string, string?)>? sections = null) =>
        new(brief, comments ?? [], sections ?? [], "{}", "sys", "task");

    private static CacheCandidateRecord Prior(InputHashInputs inputs, string? sectionHash = null) =>
        new(Id: Guid.NewGuid(), RunId: "prior-run-1", CompletedAtUtc: DateTimeOffset.UtcNow.AddHours(-1),
            InputHash: RerunHashBuilder.ComputeInputHash(inputs), SectionOutputHash: sectionHash,
            OutputSummary: "prior summary", Detail: null);

    private static Task<CacheGateResult> Eval(RecordingRunStore store, InputHashInputs inputs, CardSection? own = null) =>
        new RerunCacheGate(store, _log).EvaluateAsync("42", inputs, own, State(), Step(), CancellationToken.None);

    [Fact]
    public void StepConfig_TreatsReadsAsASet_ButKeepsOmittedAndEmptyDistinct()
    {
        var role = new WorkflowRole("m", "sys");
        string Cfg(List<string>? reads) => RerunCacheGate.SerializeStepConfig(Step() with { Reads = reads }, role, null);

        Assert.Equal(Cfg(["design", "review_related_tickets"]), Cfg(["review_related_tickets", "design", "design"]));
        Assert.NotEqual(Cfg(null), Cfg([]));
        Assert.NotEqual(Cfg([]), Cfg(["design"]));
    }

    [Fact]
    public async Task NoPriorComplete_ReturnsMiss()
    {
        var result = await Eval(new RecordingRunStore { Prior = null }, Inputs());

        Assert.False(result.IsHit);
        Assert.NotNull(result.CurrentInputHash);
        Assert.Null(result.Source);
    }

    [Fact]
    public async Task SameInputs_AndOwnSectionPresent_IsHit()
    {
        var own = Sections.Make("create_design", "design text");
        var result = await Eval(new RecordingRunStore { Prior = Prior(Inputs(), own.ContentHash) }, Inputs(), own);

        Assert.True(result.IsHit);
        Assert.Equal("prior-run-1", result.Source!.RunId);
        Assert.Equal(own.ContentHash, result.CurrentSectionOutputHash);
    }

    [Fact]
    public async Task InputHashMismatch_ReturnsMiss()
    {
        var prior = Prior(Inputs()) with { InputHash = "deadbeefdeadbeef" + new string('0', 48) };
        var result = await Eval(new RecordingRunStore { Prior = prior }, Inputs(brief: "T\ntask\nOPERATOR EDITED"));

        Assert.False(result.IsHit);
        Assert.Null(result.Source);
    }

    [Fact]
    public async Task OwnSectionEditedByOwner_StillAHit()
    {
        // The step wrote section X (hash h1); the owner edited it (hash h2). The writer is not re-run, so the
        // owner's text can't be overwritten. Steps that READ the section have a different input hash and re-run.
        var written = Sections.Make("create_design", "agent design");
        var edited = Sections.Make("create_design", "owner design", kind: "owner");
        Assert.NotEqual(written.ContentHash, edited.ContentHash);

        var result = await Eval(new RecordingRunStore { Prior = Prior(Inputs(), written.ContentHash) }, Inputs(), edited);

        Assert.True(result.IsHit);
        Assert.Equal(edited.ContentHash, result.CurrentSectionOutputHash);
    }

    [Fact]
    public async Task OwnSectionDeleted_IsAMiss()
    {
        var written = Sections.Make("create_design", "agent design");
        var result = await Eval(new RecordingRunStore { Prior = Prior(Inputs(), written.ContentHash) }, Inputs(), own: null);

        Assert.False(result.IsHit);
        Assert.Null(result.CurrentSectionOutputHash);
    }

    [Fact]
    public async Task LeaveOnFirstRun_NoSection_CanStillHit()
    {
        // The step returned `leave` and never wrote a section: no placeholder is coerced, the prior row has no
        // section hash, so the unchanged inputs hit.
        var result = await Eval(new RecordingRunStore { Prior = Prior(Inputs(), sectionHash: null) }, Inputs(), own: null);

        Assert.True(result.IsHit);
    }

    [Fact]
    public async Task ReadSectionChanged_IsAMiss()
    {
        var before = Inputs(sections: [("design", Sections.Make("design", "v1").ContentHash)]);
        var after = Inputs(sections: [("design", Sections.Make("design", "v2").ContentHash)]);

        var result = await Eval(new RecordingRunStore { Prior = Prior(before) }, after);

        Assert.False(result.IsHit);
    }

    [Fact]
    public async Task UnreadSectionChanged_IsAHit()
    {
        // A section the step doesn't read is not in its inputs, so changing it can't invalidate the step.
        var inputs = Inputs(sections: [("design", Sections.Make("design", "v1").ContentHash)]);
        Sections.Seed("42", "other", "changed after the prior run");

        var result = await Eval(new RecordingRunStore { Prior = Prior(inputs) }, inputs);

        Assert.True(result.IsHit);
    }

    [Fact]
    public async Task DeclaredButAbsent_ThenCreated_IsAMiss()
    {
        var absent = Inputs(sections: [("design", null)]);
        var created = Inputs(sections: [("design", Sections.Make("design", "now it exists").ContentHash)]);

        var result = await Eval(new RecordingRunStore { Prior = Prior(absent) }, created);

        Assert.False(result.IsHit);
    }

    [Fact]
    public async Task DeclaredButAbsent_StillAbsent_IsAHit()
    {
        var absent = Inputs(sections: [("design", null)]);

        var result = await Eval(new RecordingRunStore { Prior = Prior(absent) }, absent);

        Assert.True(result.IsHit);
    }

    [Fact]
    public async Task Comments_AreHashed_OneVersusTwo()
    {
        var store = new RecordingRunStore { Prior = null };

        var one = await Eval(store, Inputs(comments: ["first operator comment"]));
        var two = await Eval(store, Inputs(comments: ["first operator comment", "second operator comment"]));

        Assert.NotEqual(one.CurrentInputHash, two.CurrentInputHash);
    }

    [Fact]
    public async Task CommentDeleted_BetweenRuns_IsAMiss()
    {
        var priorInputs = Inputs(comments: ["first operator comment", "second operator comment"]);
        var result = await Eval(new RecordingRunStore { Prior = Prior(priorInputs) },
            Inputs(comments: ["first operator comment"]));

        Assert.False(result.IsHit);
        Assert.NotEqual(RerunHashBuilder.ComputeInputHash(priorInputs), result.CurrentInputHash);
    }

    [Fact]
    public async Task EveryBoardComment_IsHashed_EvenWhenItLooksLikeAnOldMarker()
    {
        // Run output lives in card events, so the comments the gate sees are only people's: a person's comment
        // that looks like an old run-log marker is still operator input.
        const string lookalike = "<!-- aiboard-log kind:step run:r1 attempt:1\nA person wrote this.";

        var with = await Eval(new RecordingRunStore(), Inputs(comments: ["operator note", lookalike]));
        var without = await Eval(new RecordingRunStore(), Inputs(comments: ["operator note"]));

        Assert.NotEqual(with.CurrentInputHash, without.CurrentInputHash);
    }

    [Fact]
    public async Task Gate_HitsOnSameInputs_AndMissesWhenASectionChanges()
    {
        var inputs = Inputs(sections: [("design", Sections.Make("design", "v1").ContentHash)]);
        var store = new RecordingRunStore { Prior = Prior(inputs) };
        var gate = new RerunCacheGate(store, _log);

        var hit = await gate.EvaluateGateAsync("42", State(), inputs, CancellationToken.None);
        var miss = await gate.EvaluateGateAsync("42", State(),
            Inputs(sections: [("design", Sections.Make("design", "v2").ContentHash)]), CancellationToken.None);

        Assert.True(hit.IsHit);
        Assert.False(miss.IsHit);
    }

    [Fact]
    public void SerializeStepConfig_IncludesProviderModelAndParams()
    {
        var step = new WorkflowStep(Name: "create_design", Role: "senior_engineer", TaskPromptFile: "prompts/design.md");
        var role = new WorkflowRole(Model: "claude-opus-4-6", SystemPrompt: "", SystemPromptFile: "prompts/sr.md", Provider: "claude-cli");
        var stateParams = new Dictionary<string, string> { ["effort"] = "max" };

        var json = RerunCacheGate.SerializeStepConfig(step, role, stateParams);

        Assert.Contains("\"name\":\"create_design\"", json);
        Assert.Contains("\"role\":\"senior_engineer\"", json);
        Assert.Contains("\"taskPromptFile\":\"prompts/design.md\"", json);
        Assert.Contains("\"provider\":\"claude-cli\"", json);
        Assert.Contains("\"model\":\"claude-opus-4-6\"", json);
        Assert.Contains("\"effort\":\"max\"", json);
    }

    [Fact]
    public void SerializeStepConfig_SectionAndReads_AreInputs_AndNullReadsDiffersFromEmpty()
    {
        var role = new WorkflowRole(Model: "m", SystemPrompt: "", SystemPromptFile: "p.md");
        string Json(WorkflowStep s) => RerunCacheGate.SerializeStepConfig(s, role, null);
        var plain = new WorkflowStep(Name: "create_design", Role: "r", TaskPromptFile: "p.md");

        Assert.Contains("\"section\":\"create_design\"", Json(plain));
        Assert.Contains("\"section\":\"design\"", Json(plain with { Section = "design" }));
        Assert.NotEqual(Json(plain), Json(plain with { Reads = [] }));
        Assert.NotEqual(Json(plain with { Reads = [] }), Json(plain with { Reads = ["design"] }));
    }

    private sealed class RecordingRunStore : IRunStore
    {
        public CacheCandidateRecord? Prior { get; set; }

        public Task<CacheCandidateRecord?> GetMostRecentCompleteForStepAsync(
            string cardId, string stateName, string stepName, CancellationToken ct)
            => Task.FromResult(Prior);

        // Stubbed out — RerunCacheGate doesn't use any of these.
        public Task CreateRunAsync(RunRecord run, CancellationToken ct) => Task.CompletedTask;
        public Task UpdateRunProgressAsync(string runId, int completedSteps, CancellationToken ct) => Task.CompletedTask;
        public Task CompleteRunAsync(string runId, AgentOutcome outcome, string? errorDetail, FailureReason? failureReason, CancellationToken ct) => Task.CompletedTask;
        public Task SaveStepResultAsync(StepResultRecord result, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<StepResultRecord>> GetStepResultsForCardAsync(string cardId, string? stateName, CancellationToken ct) => Task.FromResult<IReadOnlyList<StepResultRecord>>([]);
        public Task<IReadOnlyList<StepResultRecord>> GetLatestRunStepResultsAsync(string cardId, string stateName, CancellationToken ct) => Task.FromResult<IReadOnlyList<StepResultRecord>>([]);
        public Task UpdateRunEstimateAsync(string runId, double estimate, CancellationToken ct) => Task.CompletedTask;
        public Task UpdateRunSessionStartupMsAsync(string runId, int startupMs, CancellationToken ct) => Task.CompletedTask;
        public Task UpdateCandidateEvaluationAsync(string runId, Guid candidateGroupId, int candidateIndex, bool selected, decimal? qualityScore, string? evaluatorReasoning, CancellationToken ct) => Task.CompletedTask;
        public Task IncrementRateLimitEventsAsync(string runId, CancellationToken ct) => Task.CompletedTask;
        public Task FlagWinnersRegressedForRunAsync(string runId, CancellationToken ct) => Task.CompletedTask;
        public Task<int> GetStepAttemptCountAsync(string cardId, string stateName, string stepName, CancellationToken ct) => Task.FromResult(0);
        public Task<string?> GetEarliestStateEntryShaAsync(string cardId, string stateName, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task SetStateEntryShaAsync(string runId, string sha, CancellationToken ct) => Task.CompletedTask;
        public Task UpdateStateEntryShaForCardStateAsync(string cardId, string stateName, string sha, CancellationToken ct) => Task.CompletedTask;
    }
}
