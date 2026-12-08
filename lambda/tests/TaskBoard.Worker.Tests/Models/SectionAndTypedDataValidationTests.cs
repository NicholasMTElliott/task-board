using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Tests.Models;

/// <summary>Validator rules added with typed card data (B5): section keys, reads, typed literals, `type:` labels.</summary>
public class SectionAndTypedDataValidationTests
{
    private static WorkflowStep S(string name, string? section = null, List<string>? reads = null, bool? writes = null) =>
        new(name, "ba", TaskPrompt: "prompt", WritesDescriptionSection: writes, Section: section, Reads: reads);

    private static WorkflowConfig Config(
        List<WorkflowStep> steps,
        Dictionary<string, TransitionTarget>? transitions = null,
        List<CardFilter>? filters = null,
        Dictionary<string, CardTypeDefinition>? cardTypes = null,
        PollingConfig? polling = null,
        List<OptionalStepDefinition>? optional = null,
        List<WorkflowStep>? otherStateSteps = null)
    {
        var states = new Dictionary<string, WorkflowState>
        {
            ["Work"] = new("Work", null, "agent_run", null,
                transitions ?? new Dictionary<string, TransitionTarget> { ["COMPLETE"] = TransitionTarget.ForColumn("Work") },
                Steps: steps, Filters: filters,
                GateCheck: optional is null ? null : new GateCheckConfig("ba", TaskPrompt: "gate"),
                OptionalSteps: optional),
        };
        if (otherStateSteps is not null)
        {
            states["Other"] = new("Other", null, "agent_run", null,
                new Dictionary<string, TransitionTarget> { ["COMPLETE"] = TransitionTarget.ForColumn("Work") },
                Steps: otherStateSteps);
        }
        return new WorkflowConfig(states,
            new Dictionary<string, WorkflowRole> { ["ba"] = new("m", "sys") },
            CardTypes: cardTypes, Polling: polling);
    }

    private static List<string> Errors(WorkflowConfig c) => WorkflowConfigValidator.Validate(c);

    // ── section keys ─────────────────────────────────────────────────────────

    [Fact]
    public void SectionKey_DefaultsToTheStepName_AndSectionOverridesIt()
    {
        Assert.Equal("create_design", S("create_design").SectionKey);
        Assert.Equal("design", S("create_design", section: "design").SectionKey);
        Assert.Null(S("create_design", writes: false).SectionKey);
    }

    [Fact]
    public void StepNameThatIsNotAValidKey_NeedsAnExplicitSection()
    {
        var bad = Errors(Config([S("Create Design")]));
        var ok = Errors(Config([S("Create Design", section: "design")]));

        Assert.Contains(bad, e => e.Contains("Create Design") && e.Contains("section"));
        Assert.DoesNotContain(ok, e => e.Contains("section key"));
    }

    [Fact]
    public void TwoMainSteps_CannotShareASectionKey_AcrossStates()
    {
        var errors = Errors(Config([S("a", section: "design")], otherStateSteps: [S("b", section: "design")]));

        Assert.Contains(errors, e => e.Contains("'design'") && e.Contains("written by both"));
    }

    [Fact]
    public void SectionWithWritesSectionFalse_IsAnError()
    {
        var errors = Errors(Config([S("a", section: "x", writes: false)]));

        Assert.Contains(errors, e => e.Contains("section") && e.Contains("writesDescriptionSection"));
    }

    // ── reads ────────────────────────────────────────────────────────────────

    [Fact]
    public void Reads_OfAnEarlierStepsSection_IsValid()
    {
        var errors = Errors(Config([S("a"), S("b", reads: ["a"])]));

        Assert.DoesNotContain(errors, e => e.Contains("reads"));
    }

    [Fact]
    public void Reads_OfAnotherStatesSection_IsValid()
    {
        var errors = Errors(Config([S("b", reads: ["design"])], otherStateSteps: [S("a", section: "design")]));

        Assert.DoesNotContain(errors, e => e.Contains("reads"));
    }

    [Fact]
    public void Reads_OfAnOptionalSection_IsValid()
    {
        var optional = new List<OptionalStepDefinition> { new("ux_review", "ba", TaskPrompt: "p") };

        var errors = Errors(Config([S("a", reads: ["optional:ux_review"])], optional: optional));

        Assert.DoesNotContain(errors, e => e.Contains("reads"));
    }

    [Fact]
    public void Reads_OfItsOwnSection_IsAnError()
    {
        var errors = Errors(Config([S("a", reads: ["a"])]));

        Assert.Contains(errors, e => e.Contains("'a'") && e.Contains("own section"));
    }

    [Fact]
    public void Reads_OfALaterStepInTheSameState_IsAnError()
    {
        var errors = Errors(Config([S("a", reads: ["b"]), S("b")]));

        Assert.Contains(errors, e => e.Contains("'b'") && e.Contains("later step"));
    }

    [Fact]
    public void Reads_OfASectionNoStepWrites_IsAnError()
    {
        var errors = Errors(Config([S("a", reads: ["nothing_writes_this"])]));

        Assert.Contains(errors, e => e.Contains("nothing_writes_this") && e.Contains("no step writes"));
    }

    [Fact]
    public void Audit_WarnsWhenReadsOmitsAnEarlierSameStateWriter()
    {
        var warnings = WorkflowConfigValidator.Audit(Config([S("a"), S("b", reads: [])]));

        Assert.Contains(warnings, w => w.Contains("'b'") && w.Contains("omits 'a'"));
    }

    [Fact]
    public void Audit_NoWarningWhenReadsListsTheEarlierWriters_OrIsNotDeclared()
    {
        Assert.DoesNotContain(WorkflowConfigValidator.Audit(Config([S("a"), S("b", reads: ["a"])])), w => w.Contains("omits"));
        Assert.DoesNotContain(WorkflowConfigValidator.Audit(Config([S("a"), S("b")])), w => w.Contains("omits"));
    }

    // ── `type:` labels ───────────────────────────────────────────────────────

    [Fact]
    public void TypeLabelFilter_IsRefused_WithThePointerToTheTypeField()
    {
        var filters = new List<CardFilter> { new(FilterTypes.Label, FilterOperators.Exists, Value: "type:story") };

        var errors = Errors(Config([S("a")], filters: filters));

        Assert.Contains(errors, e => e.Contains("Card type is a field now") && e.Contains("\"field\": \"type\""));
    }

    [Theory]
    [InlineData(ActionTypes.AddLabel)]
    [InlineData(ActionTypes.RemoveLabel)]
    public void TypeLabelAction_IsRefused(string actionType)
    {
        var transitions = new Dictionary<string, TransitionTarget>
        {
            ["COMPLETE"] = new([new TransitionAction(ActionTypes.MoveToColumn, "Work"), new TransitionAction(actionType, "type:task")]),
        };

        var errors = Errors(Config([S("a")], transitions: transitions));

        Assert.Contains(errors, e => e.Contains("Card type is a field now"));
    }

    [Fact]
    public void OtherLabels_AreStillFine()
    {
        var filters = new List<CardFilter> { new(FilterTypes.Label, FilterOperators.Exists, Value: "needs-design") };

        Assert.DoesNotContain(Errors(Config([S("a")], filters: filters)), e => e.Contains("Card type is a field now"));
    }

    [Fact]
    public void FieldFilterOnTypeEquals_IsFine()
    {
        var filters = new List<CardFilter> { new(FilterTypes.Field, FilterOperators.Equals, Value: "story", Field: "type") };
        var types = new Dictionary<string, CardTypeDefinition> { ["story"] = new("Story") };

        Assert.Empty(Errors(Config([S("a")], filters: filters, cardTypes: types)));
    }

    // ── typed literals ───────────────────────────────────────────────────────

    private static Dictionary<string, TransitionTarget> SetField(string field, string value) => new()
    {
        ["COMPLETE"] = new([new TransitionAction(ActionTypes.MoveToColumn, "Work"), new TransitionAction(ActionTypes.SetField, value, field)]),
    };

    [Theory]
    [InlineData("priority", "P1", true)]
    [InlineData("Priority", "p2", true)]
    [InlineData("priority", "urgent", false)]
    [InlineData("priority", "P10", false)]
    [InlineData("estimate", "3", true)]
    [InlineData("Estimate", "2.5", true)]
    [InlineData("estimate", "{{estimation}}", true)]
    [InlineData("estimate", "lots", false)]
    [InlineData("estimate", "-1", false)]
    public void SetField_OnTypedFields_IsCheckedAtLoad(string field, string value, bool valid)
    {
        var errors = Errors(Config([S("a")], transitions: SetField(field, value)));

        Assert.Equal(!valid, errors.Any(e => e.Contains("setField") || e.Contains("not valid")));
    }

    [Fact]
    public void SetFieldType_MustBeACardTypeKey_AfterLowerCasing()
    {
        var types = new Dictionary<string, CardTypeDefinition> { ["story"] = new("Story"), ["task"] = new("Task") };

        Assert.Empty(Errors(Config([S("a")], transitions: SetField("type", "Story"), cardTypes: types)));
        Assert.Contains(Errors(Config([S("a")], transitions: SetField("type", "epic"), cardTypes: types)),
            e => e.Contains("'epic'") && e.Contains("cardTypes"));
    }

    [Fact]
    public void GenerationSetFields_TypedValuesAreChecked()
    {
        var types = new Dictionary<string, CardTypeDefinition> { ["task"] = new("Task") };
        var bad = new GenerationConfig("task", SetFields: new Dictionary<string, string> { ["priority"] = "high" });
        var step = new WorkflowStep("gen", "ba", TaskPrompt: "p", GenerationConfig: bad);

        var errors = Errors(Config([step], cardTypes: types));

        Assert.Contains(errors, e => e.Contains("setFields['priority']"));
    }

    [Fact]
    public void FieldFilter_OnPriorityEquals_IsChecked()
    {
        var filters = new List<CardFilter> { new(FilterTypes.Field, FilterOperators.Equals, Value: "soon", Field: "priority") };

        Assert.Contains(Errors(Config([S("a")], filters: filters)), e => e.Contains("Priority") && e.Contains("soon"));
    }

    [Fact]
    public void PriorityOrder_EntriesMustBeP0ToP9()
    {
        var bad = WorkflowConfigValidator.Validate(Config([S("a")], polling: new PollingConfig(["P0", "high"])), validatePolling: true);
        var ok = WorkflowConfigValidator.Validate(Config([S("a")], polling: new PollingConfig(["P0", "P1"])), validatePolling: true);

        Assert.Contains(bad, e => e.Contains("priorityOrder") && e.Contains("high"));
        Assert.DoesNotContain(ok, e => e.Contains("priorityOrder"));
    }

    // ── card type keys ───────────────────────────────────────────────────────

    [Theory]
    [InlineData("story", true)]
    [InlineData("user-story", true)]
    [InlineData("Story", false)]
    [InlineData("1story", false)]
    [InlineData("two words", false)]
    public void CardTypeKeys_MustMatchTheColumnRule(string key, bool valid)
    {
        var errors = Errors(Config([S("a")], cardTypes: new Dictionary<string, CardTypeDefinition> { [key] = new("Name") }));

        Assert.Equal(!valid, errors.Any(e => e.Contains("cardTypes key")));
    }
}
