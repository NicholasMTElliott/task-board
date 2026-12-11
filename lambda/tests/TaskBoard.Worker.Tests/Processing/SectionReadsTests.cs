using TaskBoard.Board.Sections;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// <see cref="SectionReads"/>: which sections a main step sees (its task file) and hashes (rerun cache).
/// </summary>
public class SectionReadsTests
{
    private static readonly InMemoryCardSections Factory = new();

    private static WorkflowStep S(string name, string? section = null, List<string>? reads = null, bool? writes = null) =>
        new(name, "role", TaskPromptFile: "p.md", WritesDescriptionSection: writes, Section: section, Reads: reads);

    private static WorkflowState State(List<WorkflowStep> steps, params string[] optional) =>
        new("Ready for Design", null, GateTypes.AgentRun, null, new(),
            Steps: steps,
            OptionalSteps: optional.Select(o => new OptionalStepDefinition(o, "role", TaskPromptFile: "p.md")).ToList());

    private static List<CardSection> Card(params string[] keys) =>
        keys.Select((k, i) => Factory.Make(k, $"text of {k}", i)).ToList();

    private static string[] Keys(IEnumerable<CardSection> s) => s.Select(x => x.Key).ToArray();

    [Fact]
    public void Default_ExcludesLaterMainSteps_AndThisStatesOptionalSections_AndIncludesOtherStates()
    {
        var state = State([S("a"), S("b"), S("c")], "ux_review");
        var all = Card("earlier_state", "a", "b", "c", "optional:ux_review");

        var view = SectionReads.Resolve(state, stepIndex: 1);

        Assert.Equal(["earlier_state", "a", "b"], Keys(view.Visible(all)));
    }

    [Fact]
    public void Default_HashedIsVisibleMinusOwnSection()
    {
        var state = State([S("a"), S("b"), S("c")]);
        var all = Card("earlier_state", "a", "b", "c");

        var hashed = SectionReads.Resolve(state, 1).Hashed(all);

        Assert.Equal(["a", "earlier_state"], hashed.Select(h => h.Key).ToArray());
        Assert.All(hashed, h => Assert.NotNull(h.Hash));
    }

    [Fact]
    public void Default_FirstRunAndRerunHashTheSameKeys()
    {
        // On a re-run, later steps' sections exist from the previous run. They must not leak into step 1's inputs.
        var state = State([S("a"), S("b")]);
        var firstRun = Card("a");
        var rerun = Card("a", "b");

        var first = SectionReads.Resolve(state, 0).Hashed(firstRun);
        var again = SectionReads.Resolve(state, 0).Hashed(rerun);

        Assert.Equal(first, again);
    }

    [Fact]
    public void ExplicitReads_VisibleIsReadsPlusOwn_AndNothingElse()
    {
        var state = State([S("a"), S("design", reads: ["a"]), S("c")]);
        var all = Card("earlier_state", "a", "design", "c");

        var view = SectionReads.Resolve(state, 1);

        Assert.Equal(["a", "design"], Keys(view.Visible(all)));
    }

    [Fact]
    public void ExplicitReads_OwnSectionIsVisible_ButNeverHashed()
    {
        var state = State([S("a"), S("design", reads: ["a"])]);
        var all = Card("a", "design");

        var hashed = SectionReads.Resolve(state, 1).Hashed(all);

        Assert.Equal(["a"], hashed.Select(h => h.Key).ToArray());
    }

    [Fact]
    public void ExplicitReads_DeclaredKeyWithoutARow_HashesAsAbsent()
    {
        var state = State([S("a"), S("b", reads: ["a", "missing"])]);

        var hashed = SectionReads.Resolve(state, 1).Hashed(Card("a"));

        Assert.Equal([("a", Card("a")[0].ContentHash), ("missing", (string?)null)], hashed.Select(h => (h.Key, h.Hash)).ToArray());
    }

    [Fact]
    public void EmptyReads_SeesOnlyItsOwnSection_AndHashesNothing()
    {
        var state = State([S("a", reads: []), S("b")]);
        var all = Card("earlier_state", "a", "b");

        var view = SectionReads.Resolve(state, 0);

        Assert.Equal(["a"], Keys(view.Visible(all)));
        Assert.Empty(view.Hashed(all));
    }

    [Fact]
    public void StepWithoutASection_HasNoOwnKey()
    {
        var state = State([S("gatelike", writes: false), S("b")]);

        var view = SectionReads.Resolve(state, 0);

        Assert.Null(view.OwnKey);
        Assert.Equal(["x"], Keys(view.Visible(Card("x"))));
    }

    [Fact]
    public void CustomSectionKey_IsTheOwnKey()
    {
        var state = State([S("create_design", section: "design")]);

        Assert.Equal("design", SectionReads.Resolve(state, 0).OwnKey);
    }

    [Fact]
    public void GateView_LeavesOutOnlyThisStatesOptionalSections()
    {
        var state = State([S("a"), S("b")], "ux_review");
        var all = Card("other", "a", "b", "optional:ux_review");

        Assert.Equal(["other", "a", "b"], Keys(SectionReads.GateView(state).Visible(all)));
    }

    [Fact]
    public void Hashed_IncludesTheOwnerFlag_SoAThenOwnerBThenOwnerAIsNotTheOriginalA()
    {
        var state = State([S("a"), S("b", reads: ["design"])]);
        var view = SectionReads.Resolve(state, 1);
        var agentA = Factory.Make("design", "A", 0, kind: "agent");
        var ownerB = Factory.Make("design", "B", 0, kind: "owner");
        var ownerA = Factory.Make("design", "A", 0, kind: "owner");

        var h1 = view.Hashed([agentA]);
        var h2 = view.Hashed([ownerB]);
        var h3 = view.Hashed([ownerA]);

        Assert.NotEqual(h1, h2);
        Assert.NotEqual(h1, h3);                                   // same text, but now owner-authored
        Assert.Equal(agentA.ContentHash, ownerA.ContentHash);      // the edit-conflict token stays content-only
    }

    [Fact]
    public void TrustedView_ShowsEverything_ExceptUntrustedKeys()
    {
        var all = Card("other", "a", "optional:ux_review");

        Assert.Equal(["other", "a", "optional:ux_review"], Keys(SectionReads.TrustedView().Visible(all)));
        Assert.Equal(["other", "optional:ux_review"], Keys(SectionReads.TrustedView(new HashSet<string> { "a" }).Visible(all)));
    }
}
