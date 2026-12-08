using TaskBoard.Worker.Processing;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// Unit tests for <see cref="RerunHashBuilder"/> (version 2): the input hash covers the brief (title, type, body),
/// the people's comments, the hashes of the sections the step reads, and the config and prompts. Normalization
/// rules (CRLF to LF, NFC, trailing whitespace, one trailing newline) keep the hash byte-stable across hosts;
/// their own tests live in <c>SectionTextTests</c>.
/// </summary>
public class RerunHashBuilderTests
{
    private static InputHashInputs Inputs(
        string brief = "T\ntask\nops",
        IReadOnlyList<string>? comments = null,
        IReadOnlyList<(string, string?)>? sections = null,
        string config = "{}", string sys = "sys", string task = "task") =>
        new(brief, comments ?? [], sections ?? [], config, sys, task);

    private static string Hash(InputHashInputs i) => RerunHashBuilder.ComputeInputHash(i);

    [Fact]
    public void Deterministic_AndSha256Hex()
    {
        var a = Hash(Inputs());
        Assert.Equal(a, Hash(Inputs()));
        Assert.Matches("^[0-9a-f]{64}$", a);
    }

    [Fact]
    public void DifferentBrief_DifferentHash() =>
        Assert.NotEqual(Hash(Inputs(brief: "T\ntask\none")), Hash(Inputs(brief: "T\ntask\ntwo")));

    [Fact]
    public void BuildBrief_TitleAndTypeAreInputs()
    {
        var baseline = RerunHashBuilder.BuildBrief("Title", "task", "body");

        Assert.NotEqual(Hash(Inputs(baseline)), Hash(Inputs(RerunHashBuilder.BuildBrief("Other title", "task", "body"))));
        Assert.NotEqual(Hash(Inputs(baseline)), Hash(Inputs(RerunHashBuilder.BuildBrief("Title", "story", "body"))));
        Assert.NotEqual(Hash(Inputs(baseline)), Hash(Inputs(RerunHashBuilder.BuildBrief("Title", null, "body"))));
    }

    [Fact]
    public void BuildBrief_HasNoPriorityOrEstimate()
    {
        // The brief is title + type + body: reprioritising or re-estimating must not change the hash.
        Assert.Equal("T\ntask\nbody", RerunHashBuilder.BuildBrief("T", "task", "body"));
    }

    [Fact]
    public void CrlfVsLf_HashIdentical() =>
        Assert.Equal(Hash(Inputs(brief: "T\r\ntask\r\nhello\r\nworld\r\n")), Hash(Inputs(brief: "T\ntask\nhello\nworld\n")));

    [Fact]
    public void TrailingWhitespacePerLine_HashIdentical() =>
        Assert.Equal(Hash(Inputs(brief: "line one   \nline two\n")), Hash(Inputs(brief: "line one\nline two\n")));

    [Fact]
    public void TrailingNewlineCount_HashIdentical() =>
        Assert.Equal(Hash(Inputs(brief: "body\n\n\n")), Hash(Inputs(brief: "body")));

    [Fact]
    public void CommentOrder_Matters() =>
        Assert.NotEqual(Hash(Inputs(comments: ["a", "b"])), Hash(Inputs(comments: ["b", "a"])));

    [Fact]
    public void CommentAdded_ChangesHash() =>
        Assert.NotEqual(Hash(Inputs(comments: ["a"])), Hash(Inputs(comments: ["a", "b"])));

    [Fact]
    public void SectionOrder_DoesNotMatter()
    {
        var a = Hash(Inputs(sections: [("design", "h1"), ("review", "h2")]));
        var b = Hash(Inputs(sections: [("review", "h2"), ("design", "h1")]));

        Assert.Equal(a, b);
    }

    [Fact]
    public void SectionHashChange_ChangesHash() =>
        Assert.NotEqual(Hash(Inputs(sections: [("design", "h1")])), Hash(Inputs(sections: [("design", "h2")])));

    [Fact]
    public void SectionHashCase_IsIgnored() =>
        Assert.Equal(Hash(Inputs(sections: [("design", "ABC")])), Hash(Inputs(sections: [("design", "abc")])));

    [Fact]
    public void SectionKey_IsPartOfTheHash() =>
        Assert.NotEqual(Hash(Inputs(sections: [("design", "h1")])), Hash(Inputs(sections: [("other", "h1")])));

    [Fact]
    public void AbsentSection_DiffersFromAnyContent_AndFromNotDeclared()
    {
        var notDeclared = Hash(Inputs());
        var absent = Hash(Inputs(sections: [("design", null)]));
        var present = Hash(Inputs(sections: [("design", "h1")]));

        Assert.NotEqual(absent, present);
        Assert.NotEqual(absent, notDeclared);
    }

    [Fact]
    public void AbsentIsNotTheSameAsEmptyHash() =>
        Assert.NotEqual(Hash(Inputs(sections: [("design", null)])), Hash(Inputs(sections: [("design", "")])));

    [Fact]
    public void StepConfigChange_InvalidatesCache() =>
        Assert.NotEqual(Hash(Inputs(config: "{\"a\":1}")), Hash(Inputs(config: "{\"a\":2}")));

    [Fact]
    public void SystemPromptChange_InvalidatesCache() =>
        Assert.NotEqual(Hash(Inputs(sys: "one")), Hash(Inputs(sys: "two")));

    [Fact]
    public void TaskPromptChange_InvalidatesCache() =>
        Assert.NotEqual(Hash(Inputs(task: "one")), Hash(Inputs(task: "two")));

    [Fact]
    public void FieldBoundaries_AreNotAmbiguous()
    {
        // Moving text between fields must not collide.
        Assert.NotEqual(Hash(Inputs(sys: "a", task: "b")), Hash(Inputs(sys: "b", task: "a")));
    }
}
