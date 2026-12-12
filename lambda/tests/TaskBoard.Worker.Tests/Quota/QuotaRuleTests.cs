using TaskBoard.Board.Quota;

namespace TaskBoard.Worker.Tests.Quota;

/// <summary>P4-3: the mark rule (next probe never in the past) and the hold table (policy x quota state).</summary>
public class QuotaRuleTests
{
    private static readonly DateTime Now = new(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);

    // ── Parity with the API (P4-3): both build the same spec from the same workflow file ──

    /// <summary>One line per state: name, then each role as name|families|policy|fallback families|chain. Same text as in the API test.</summary>
    internal static readonly string[] ParityExpected =
    [
        "Backlog:",
        "Ready for Design:se|claude|ask|codex|S|main;gate|claude|wait|codex|S|main;sec_role|claude|substitute|-|S|main",
        "Ready for Build:se2|claude,codex|wait||C|main;judge|codex|wait||S|evaluator",
        "Ready for Mixed:se3|claude|wait||CQ|main;judge|codex|wait||S|evaluator",
        "Ready for Local:local||wait||S|main",
        "Approved:merger|claude|wait||S|merge",
        "Designed:",
        "Done:",
    ];

    internal static string Describe(QuotaStateSpec spec) => spec.StateName + ":" + string.Join(";", spec.Roles.Select(r =>
        $"{r.Name}|{string.Join(",", r.Families)}|{r.Policy}|{string.Join(",", r.FallbackFamilies.Select(f => f ?? "-"))}|{(r.Chain ? (r.QuotaFree ? "CQ" : "C") : "S")}|{r.Use}"));

    [Fact]
    public void WorkerSpec_ForTheParityWorkflow_IsTheExpectedOne()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "fixtures", "quota-parity.workflow.json"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var json = File.ReadAllText(Path.Combine(dir!.FullName, "fixtures", "quota-parity.workflow.json"));
        var config = System.Text.Json.JsonSerializer.Deserialize<TaskBoard.Worker.Models.WorkflowConfig>(json,
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase })!;
        var lines = config.States.Values.Select(s => Describe(TaskBoard.Worker.Processing.QuotaSpecs.For(config, s))).ToArray();
        Assert.Equal(ParityExpected, lines);
    }

    // ── QuotaMarkRule ────────────────────────────────────────────────────────

    [Fact]
    public void Fresh_KnownReset_ProbesOneMinuteAfterIt()
    {
        var m = QuotaMarkRule.Compute(null, Now, Now.AddHours(3), "five_hour");
        Assert.Equal(Now, m.OutSinceUtc);
        Assert.Equal(Now.AddHours(3).AddSeconds(60), m.NextProbeUtc);
        Assert.Equal("five_hour", m.LimitType);
    }

    [Fact]
    public void Fresh_UnknownReset_ProbesAfterThirtyMinutes()
    {
        var m = QuotaMarkRule.Compute(null, Now, null, null);
        Assert.Null(m.ResetsAtUtc);
        Assert.Equal(Now.AddMinutes(30), m.NextProbeUtc);
    }

    [Fact]
    public void Fresh_ResetNotInTheFuture_IsTreatedAsUnknown()
    {
        var m = QuotaMarkRule.Compute(null, Now, Now.AddSeconds(-5), null);
        Assert.Null(m.ResetsAtUtc);
        Assert.Equal(Now.AddMinutes(30), m.NextProbeUtc);
    }

    private static QuotaRow OutRow(DateTime nextProbe, DateTime? resets = null, int count = 0) =>
        new("out", Now.AddHours(-2), resets, nextProbe, count, Now.AddHours(-2), null);

    [Fact]
    public void FailedProbe_WithKnownReset_NeverProbesBeforeResetAndNeverInThePast()
    {
        // H1: the probe time passed, the probe failed, and the CLI named a reset 2 h away.
        var existing = OutRow(nextProbe: Now.AddMinutes(-1), resets: Now.AddMinutes(-2), count: 0);
        var m = QuotaMarkRule.Compute(existing, Now, Now.AddHours(2), "five_hour");
        Assert.Equal(Now.AddHours(2).AddSeconds(60), m.NextProbeUtc);
        Assert.Equal(1, m.ProbeCount);
        Assert.Equal(existing.OutSinceUtc, m.OutSinceUtc); // the episode does not change
        Assert.True(m.NextProbeUtc > Now);
    }

    [Fact]
    public void FailedProbe_WithStaleReset_BacksOffInsteadOfRetryingAtOnce()
    {
        var existing = OutRow(nextProbe: Now.AddMinutes(-1), resets: Now.AddMinutes(-30), count: 0);
        var m = QuotaMarkRule.Compute(existing, Now, null, null);
        Assert.Equal(Now.AddMinutes(60), m.NextProbeUtc); // 30 min x 2^1
        Assert.Null(m.ResetsAtUtc);
        Assert.Equal(1, m.ProbeCount);
    }

    [Theory]
    [InlineData(0, 30)]
    [InlineData(1, 60)]
    [InlineData(2, 120)]
    [InlineData(3, 240)]
    [InlineData(9, 240)]
    public void Backoff_DoublesToFourHours(int count, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), QuotaMarkRule.Backoff(count));

    [Fact]
    public void MarkWhileOut_BeforeNextProbe_MovesNothing()
    {
        var existing = OutRow(nextProbe: Now.AddMinutes(20), resets: null, count: 2);
        var m = QuotaMarkRule.Compute(existing, Now, null, null);
        Assert.Equal(existing.NextProbeUtc, m.NextProbeUtc);
        Assert.Equal(2, m.ProbeCount);
    }

    [Fact]
    public void MarkWhileOut_WithALaterReset_MovesTheProbe()
    {
        var existing = OutRow(nextProbe: Now.AddHours(1).AddSeconds(60), resets: Now.AddHours(1));
        var m = QuotaMarkRule.Compute(existing, Now, Now.AddHours(3), null);
        Assert.Equal(Now.AddHours(3).AddSeconds(60), m.NextProbeUtc);
        var earlier = QuotaMarkRule.Compute(existing, Now, Now.AddMinutes(10), null);
        Assert.Equal(existing.NextProbeUtc, earlier.NextProbeUtc); // an earlier reset moves nothing
    }

    [Fact]
    public void LimitComingBackStraightAfterAClear_KeepsItsBackoff()
    {
        var cleared = new QuotaRow("ok", null, null, null, 2, Now.AddMinutes(-3), null);
        Assert.Equal(Now.AddMinutes(120), QuotaMarkRule.Compute(cleared, Now, null, null).NextProbeUtc);
        var old = cleared with { UpdatedAtUtc = Now.AddMinutes(-11) };
        Assert.Equal(Now.AddMinutes(30), QuotaMarkRule.Compute(old, Now, null, null).NextProbeUtc);
    }

    [Fact]
    public void NextProbe_IsNeverInThePast_ForAnyInput()
    {
        foreach (var reset in new DateTime?[] { null, Now.AddSeconds(-1), Now.AddSeconds(1), Now.AddDays(7) })
        foreach (var existing in new QuotaRow?[]
                 {
                     null, OutRow(Now.AddMinutes(-5)), OutRow(Now.AddMinutes(5), Now.AddMinutes(4)),
                     OutRow(Now.AddMinutes(-5), Now.AddMinutes(-9), 3),
                     new("ok", null, null, null, 1, Now.AddMinutes(-1), null),
                 })
        {
            Assert.True(QuotaMarkRule.Compute(existing, Now, reset, null).NextProbeUtc > Now);
        }
    }

    // ── QuotaGate: policy x quota state ──────────────────────────────────────

    private static QuotaRoleSpec Role(string policy, params string?[] fallbackFamilies) =>
        new("r", ["claude"], policy, fallbackFamilies);

    private static QuotaSnapshot Snap(string family, QuotaStatus status, DateTime? since = null) =>
        new(new Dictionary<string, QuotaFamilyState>
        {
            [family] = new(family, family + ":a", status, since ?? Now.AddHours(-1), Now.AddHours(3), "five_hour", Now.AddHours(3), 10800),
        });

    private static QuotaVerdict Eval(QuotaSnapshot snap, QuotaDecisionView? d = null, params QuotaRoleSpec[] roles) =>
        QuotaGate.Evaluate(new QuotaStateSpec("Ready for Design", roles), snap, d, Now);

    [Theory]
    [InlineData("wait", QuotaStatus.Out, true)]
    [InlineData("ask", QuotaStatus.Out, true)]
    [InlineData("substitute", QuotaStatus.Out, false)]        // runs the fallback
    [InlineData("wait", QuotaStatus.ProbeFree, false)]        // the primary is the probe
    [InlineData("ask", QuotaStatus.ProbeFree, false)]
    [InlineData("substitute", QuotaStatus.ProbeFree, false)]
    [InlineData("wait", QuotaStatus.ProbeTaken, true)]
    [InlineData("ask", QuotaStatus.ProbeTaken, true)]
    [InlineData("substitute", QuotaStatus.ProbeTaken, false)] // runs the fallback
    [InlineData("wait", QuotaStatus.Ok, false)]
    public void HoldTable_PolicyByState_WithAFallback(string policy, QuotaStatus status, bool held)
    {
        var v = Eval(Snap("claude", status), null, Role(policy, "codex"));
        Assert.Equal(held, v.Hold is not null);
    }

    [Fact]
    public void Substitute_WithoutAUsableFallback_ActsLikeWait()
    {
        var v = Eval(Snap("claude", QuotaStatus.Out), null, Role("substitute" /* no fallback */));
        Assert.NotNull(v.Hold);
        Assert.False(v.Hold!.CanSubstitute);
        Assert.False(v.Hold.NeedsOwner);
    }

    [Fact]
    public void Ask_NeedsTheOwnerOnlyWhenEveryRoleCanSubstitute()
    {
        var snap = Snap("claude", QuotaStatus.Out);
        var ok = Eval(snap, null, Role("ask", "codex"), Role("wait", "codex"));
        Assert.True(ok.Hold!.NeedsOwner);
        Assert.True(ok.Hold.CanSubstitute);
        Assert.Equal("codex", ok.Hold.SubstituteFamily);

        // H3: one role on the family has no fallback: no substitution is possible, so no question either.
        var mixed = Eval(snap, null, Role("ask", "codex"), Role("wait"));
        Assert.False(mixed.Hold!.CanSubstitute);
        Assert.False(mixed.Hold.NeedsOwner);
    }

    [Fact]
    public void Fallback_OnTheSameFamily_Or_OnABlockedFamily_IsNotUsable()
    {
        Assert.False(Eval(Snap("claude", QuotaStatus.Out), null, Role("ask", "claude")).Hold!.CanSubstitute);
        var both = new QuotaSnapshot(new Dictionary<string, QuotaFamilyState>
        {
            ["claude"] = new("claude", "a", QuotaStatus.Out, Now, null, null, Now.AddHours(1), 3600),
            ["codex"] = new("codex", "b", QuotaStatus.Out, Now, null, null, Now.AddHours(1), 3600),
        });
        Assert.False(Eval(both, null, Role("ask", "codex")).Hold!.CanSubstitute);
    }

    [Fact]
    public void LocalModelFallback_HasNoQuota_AndIsAlwaysUsable()
    {
        var v = Eval(Snap("claude", QuotaStatus.Out), null, Role("ask", [null]));
        Assert.True(v.Hold!.CanSubstitute);
        Assert.Equal("local", v.Hold.SubstituteFamily);
    }

    private static QuotaDecisionView Decision(string choice, DateTime episode, string state = "Ready for Design", DateTime? entered = null) =>
        new(1, choice, episode, state, entered ?? Now, "claude");

    [Fact]
    public void Decision_Substitute_FreesTheCard_AndNamesTheFamily()
    {
        var since = Now.AddHours(-1);
        var v = Eval(Snap("claude", QuotaStatus.Out, since), Decision("substitute", since), Role("ask", "codex"));
        Assert.Null(v.Hold);
        Assert.Contains("claude", v.OwnerSubstitute);
    }

    [Fact]
    public void Decision_Wait_StopsTheQuestion_KeepsTheHold()
    {
        var since = Now.AddHours(-1);
        var v = Eval(Snap("claude", QuotaStatus.Out, since), Decision("wait", since), Role("ask", "codex"));
        Assert.NotNull(v.Hold);
        Assert.False(v.Hold!.NeedsOwner);
        Assert.Equal("wait", v.Hold.Decided);
    }

    [Theory]
    [InlineData("episode")]
    [InlineData("state")]
    [InlineData("column")]
    public void Decision_ForAnotherEpisodeStateOrColumnVisit_IsIgnored(string what)
    {
        var since = Now.AddHours(-1);
        var d = what switch
        {
            "episode" => Decision("substitute", since.AddMinutes(-5)),
            "state" => Decision("substitute", since, state: "Other"),
            _ => Decision("substitute", since, entered: Now.AddMinutes(-7)),
        };
        var v = Eval(Snap("claude", QuotaStatus.Out, since), d, Role("ask", "codex"));
        Assert.NotNull(v.Hold);
        Assert.True(v.Hold!.NeedsOwner);
        Assert.Empty(v.OwnerSubstitute);
    }

    [Fact]
    public void Chain_IsHeldOnlyWhenEveryFamilyOfItIsBlocked()
    {
        var chain = new QuotaRoleSpec("step", ["claude", "codex"], "wait", [], Chain: true);
        Assert.Null(Eval(Snap("claude", QuotaStatus.Out), null, chain).Hold);
        var both = new QuotaSnapshot(new Dictionary<string, QuotaFamilyState>
        {
            ["claude"] = new("claude", "a", QuotaStatus.Out, Now, null, null, Now.AddHours(1), 3600),
            ["codex"] = new("codex", "b", QuotaStatus.ProbeTaken, Now, null, null, Now.AddHours(1), 3600),
        });
        Assert.NotNull(Eval(both, null, chain).Hold);
    }

    [Fact]
    public void RoleOnAFamilyWithNoQuota_IsNeverHeld()
    {
        var local = new QuotaRoleSpec("r", [], "wait", []);
        Assert.Null(Eval(Snap("claude", QuotaStatus.Out), null, local).Hold);
    }

    [Fact]
    public void SubstitutesByPolicy_OnlyWhenBlockedAndAFallbackIsUsable()
    {
        var snap = Snap("claude", QuotaStatus.Out);
        Assert.True(QuotaGate.SubstitutesByPolicy(Role("substitute", "codex"), snap));
        Assert.False(QuotaGate.SubstitutesByPolicy(Role("wait", "codex"), snap));
        Assert.False(QuotaGate.SubstitutesByPolicy(Role("substitute", "codex"), Snap("claude", QuotaStatus.ProbeFree)));
        Assert.False(QuotaGate.SubstitutesByPolicy(Role("substitute"), snap));
    }
}
