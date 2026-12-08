using TaskBoard.Worker.Processing.Steps;

namespace TaskBoard.Worker.Tests.Processing;

public class StepFilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aiboard-stepfiles-" + Guid.NewGuid().ToString("N")[..8]);

    public StepFilesTests() => Directory.CreateDirectory(Path.Combine(_dir, ".aiboard", "evidence"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp */ }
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
}
