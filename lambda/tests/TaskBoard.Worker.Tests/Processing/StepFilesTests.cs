using TaskBoard.Worker.Processing;
using TaskBoard.Worker.Processing.Steps;

namespace TaskBoard.Worker.Tests.Processing;

public class StepFilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aiboard-stepfiles-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _outside = Path.Combine(Path.GetTempPath(), "aiboard-outside-" + Guid.NewGuid().ToString("N")[..8]);

    public StepFilesTests() => Directory.CreateDirectory(Path.Combine(_dir, ".aiboard", "evidence"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp */ }
        try { Directory.Delete(_outside, recursive: true); } catch { /* temp */ }
    }

    private void Write(string rel, string text) => File.WriteAllText(Path.Combine(_dir, rel), text);

    [Fact]
    public void ReadContract_ValidSteps_ReturnsSpecs()
    {
        Write(StepFiles.ContractPath, """
            { "steps": [ { "title": " A ", "doneCriteria": ["shall x"], "check": "  ", "proof": "p", "needsOwner": true } ] }
            """);
        var (steps, error) = StepFiles.ReadContract(_dir);
        Assert.Null(error);
        var s = Assert.Single(steps!);
        Assert.Equal("A", s.Title);
        Assert.Null(s.CheckCommand); // blank check → none
        Assert.True(s.NeedsOwner);
    }

    [Theory]
    [InlineData("not json", "not valid JSON")]
    [InlineData("""{ "steps": [] }""", "no steps")]
    [InlineData("""{ "steps": [ { "title": "", "doneCriteria": ["shall x"] } ] }""", "no title")]
    [InlineData("""{ "steps": [ { "title": "A" } ] }""", "no done criteria")]
    [InlineData("""{ "steps": [ { "title": "A", "doneCriteria": [" "] } ] }""", "empty done criterion")]
    public void ReadContract_Invalid_ReturnsReason(string json, string reason)
    {
        Write(StepFiles.ContractPath, json);
        var (steps, error) = StepFiles.ReadContract(_dir);
        Assert.Null(steps);
        Assert.Contains(reason, error);
    }

    [Fact]
    public void ReadContract_Missing_ReturnsReason()
    {
        Assert.Contains("did not write", StepFiles.ReadContract(_dir).Error);
    }

    [Fact]
    public void ReadContract_TooManySteps_Rejected()
    {
        var steps = string.Join(",", Enumerable.Range(0, StepFiles.MaxSteps + 1).Select(i => $$"""{ "title": "S{{i}}", "doneCriteria": ["shall"] }"""));
        Write(StepFiles.ContractPath, $$"""{ "steps": [{{steps}}] }""");
        Assert.Contains("Split the task", StepFiles.ReadContract(_dir).Error);
    }

    [Fact]
    public void ReadFixes_EmptyListMeansReviewPassed()
    {
        Write(StepFiles.FixesPath, """{ "fixes": [] }""");
        var (fixes, error) = StepFiles.ReadFixes(_dir);
        Assert.Null(error);
        Assert.Empty(fixes!);
    }

    [Fact]
    public void ReadFixes_ParsesFixesAsSteps()
    {
        Write(StepFiles.FixesPath, """{ "fixes": [ { "title": "Handle nulls", "doneCriteria": ["shall not throw on null"], "check": "dotnet test" } ] }""");
        var f = Assert.Single(StepFiles.ReadFixes(_dir).Fixes!);
        Assert.Equal(("Handle nulls", "dotnet test", false), (f.Title, f.CheckCommand, f.NeedsOwner));
    }

    [Theory]
    [InlineData(null, "did not write")]
    [InlineData("""{ "steps": [] }""", "needs a \"fixes\" list")]
    [InlineData("""{ "fixes": [ { "title": "No criteria" } ] }""", "Fix 1 has no done criteria")]
    public void ReadFixes_Invalid_ReturnsReason(string? json, string reason)
    {
        if (json is not null) Write(StepFiles.FixesPath, json);
        var (fixes, error) = StepFiles.ReadFixes(_dir);
        Assert.Null(fixes);
        Assert.Contains(reason, error);
    }

    [Fact]
    public void ReadFixes_TooMany_Rejected()
    {
        var items = string.Join(",", Enumerable.Range(0, StepFiles.MaxFixesPerRound + 1).Select(i => $$"""{ "title": "F{{i}}", "doneCriteria": ["shall"] }"""));
        Write(StepFiles.FixesPath, $$"""{ "fixes": [{{items}}] }""");
        Assert.Contains("per review", StepFiles.ReadFixes(_dir).Error);
    }

    [Fact]
    public void ReadManifest_KeepsValidItems_RejectsEscapesAndUnknownTypes()
    {
        Write(".aiboard/evidence/a.png", "png");
        Write(".aiboard/evidence/b.svg", "<svg/>");
        Write(".aiboard/secret.txt", "nope");
        Write(StepFiles.ManifestPath, """
            { "items": [
              { "file": "a.png", "caption": "Shows it", "criterion": 1 },
              { "file": "../secret.txt" },
              { "file": "C:/Windows/win.ini" },
              { "file": "b.svg" },
              { "file": "missing.md" },
              { "file": "a.png", "criterion": 9 }
            ] }
            """);
        var (items, problems) = StepFiles.ReadManifest(_dir, criteriaCount: 2);
        Assert.Equal(2, items.Count);
        Assert.Equal(("image", "image/png", "Shows it", (int?)1), (items[0].Kind, items[0].ContentType, items[0].Caption, items[0].CriterionIndex));
        Assert.Null(items[1].CriterionIndex); // out-of-range criterion dropped
        Assert.Equal("a.png", items[1].Caption); // caption defaults to file name
        Assert.Equal(4, problems.Count);
    }

    [Fact]
    public void ReadStepResult_NormalisesCallouts()
    {
        Write(StepFiles.StepResultPath, """
            { "verdict": " Works. ", "callouts": [ { "level": "blocker", "text": "Stop" }, { "level": "weird", "text": "Hm" }, { "text": " " } ] }
            """);
        var (verdict, callouts) = StepFiles.ReadStepResult(_dir);
        Assert.Equal("Works.", verdict);
        Assert.Equal([("BLOCKER", "Stop"), ("NOTE", "Hm")], callouts.Select(c => (c.Level, c.Text)));
    }

    [Fact]
    public void ReadStepResult_MalformedOrMissing_ReturnsEmpty()
    {
        Assert.Equal((null, 0), (StepFiles.ReadStepResult(_dir).Verdict, StepFiles.ReadStepResult(_dir).Callouts.Count));
        Write(StepFiles.StepResultPath, "{ nope");
        Assert.Null(StepFiles.ReadStepResult(_dir).Verdict);
    }

    [Fact]
    public void ReadStepResult_BlockerSurvivesTheCalloutCap()
    {
        var notes = string.Join(",", Enumerable.Range(1, 25).Select(i => $$"""{ "level": "NOTE", "text": "n{{i}}" }"""));
        Write(StepFiles.StepResultPath, $$"""{ "callouts": [ {{notes}}, { "level": "BLOCKER", "text": "Stop" } ] }""");
        var (_, callouts) = StepFiles.ReadStepResult(_dir);
        Assert.Equal(StepFiles.MaxCallouts, callouts.Count);
        Assert.Equal(("BLOCKER", "Stop"), (callouts[0].Level, callouts[0].Text));
        Assert.EndsWith("(+6 more not shown)", callouts[^1].Text);
    }

    // ── links (agents must not make the worker read or write outside the worktree) ──

    /// <summary>Directory symlink, or a junction where symlinks need privileges (Windows without dev mode).</summary>
    private static void LinkDir(string link, string target)
    {
        try { Directory.CreateSymbolicLink(link, target); }
        catch (Exception) when (OperatingSystem.IsWindows())
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "cmd.exe", ["/c", "mklink", "/J", link, target]) { RedirectStandardOutput = true, UseShellExecute = false })!;
            p.WaitForExit();
            Assert.True(Directory.Exists(link), "could not create a junction");
        }
    }

    [Fact]
    public void ResolveEvidence_RejectsFilesUnderALinkedFolder()
    {
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_outside, "secret.png"), "host file");
        LinkDir(Path.Combine(_dir, ".aiboard", "evidence", "sub"), _outside);

        var (item, problem) = StepFiles.ResolveEvidence(_dir, "sub/secret.png", null);
        Assert.Null(item);
        Assert.Contains("links are not allowed", problem);
    }

    [Fact]
    public void ReadContract_ThroughALinkedAiboardFolder_IsRejected()
    {
        var worktree = Path.Combine(_dir, "wt");
        Directory.CreateDirectory(worktree);
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_outside, "contract.json"), """{ "steps": [ { "title": "A", "doneCriteria": ["x"] } ] }""");
        LinkDir(Path.Combine(worktree, ".aiboard"), _outside);

        var (steps, error) = StepFiles.ReadContract(worktree);
        Assert.Null(steps);
        Assert.Contains("links are not allowed", error);
    }

    [Fact]
    public void ScrubAiboard_RemovesLinksButNeverTheirTargets()
    {
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_outside, "keep.txt"), "host file");
        LinkDir(Path.Combine(_dir, ".aiboard", "tasks"), _outside);
        LinkDir(Path.Combine(_dir, ".aiboard", "evidence", "deep"), _outside);
        Write(".aiboard/evidence/real.png", "png");

        var removed = WorktreeLinks.ScrubAiboard(_dir);

        Assert.Equal([".aiboard/evidence/deep", ".aiboard/tasks"], removed.Order());
        Assert.False(Directory.Exists(Path.Combine(_dir, ".aiboard", "tasks")));
        Assert.True(File.Exists(Path.Combine(_outside, "keep.txt")));
        Assert.True(File.Exists(Path.Combine(_dir, ".aiboard", "evidence", "real.png")));
    }

    [Fact]
    public void ScrubAiboard_ReplacesALinkedAiboardFolder()
    {
        var worktree = Path.Combine(_dir, "wt");
        Directory.CreateDirectory(worktree);
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_outside, "keep.txt"), "host file");
        LinkDir(Path.Combine(worktree, ".aiboard"), _outside);

        Assert.Equal([".aiboard"], WorktreeLinks.ScrubAiboard(worktree));
        Assert.False(Directory.Exists(Path.Combine(worktree, ".aiboard")));
        Assert.True(File.Exists(Path.Combine(_outside, "keep.txt")));
    }
}
