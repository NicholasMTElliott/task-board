using TaskBoard.Board.Sections;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Processing;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// <see cref="SectionContent"/> turns an agent's <see cref="SectionUpdate"/> into section text: content plus
/// optional bullet lists, LF only, no markers, no automatic heading.
/// </summary>
public class SectionContentTests
{
    [Fact]
    public void NullUpdate_WritesNothing() => Assert.Null(SectionContent.Build(null));

    [Fact]
    public void Leave_WritesNothing() =>
        Assert.Null(SectionContent.Build(new SectionUpdate(SectionUpdateStrategy.Leave, Content: "ignored")));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n ")]
    public void Replace_WithoutContent_WritesNothing(string? content) =>
        Assert.Null(SectionContent.Build(new SectionUpdate(SectionUpdateStrategy.Replace, Content: content)));

    [Fact]
    public void Replace_ReturnsContentWithoutMarkersOrHeading()
    {
        var text = SectionContent.Build(new SectionUpdate(SectionUpdateStrategy.Replace, Content: "Use Postgres."));

        Assert.Equal("Use Postgres.\n", text);
        Assert.DoesNotContain("<!--", text);
        Assert.DoesNotContain("## ", text);
    }

    [Fact]
    public void Replace_KeepsAgentHeadingAsIs()
    {
        var text = SectionContent.Build(new SectionUpdate(SectionUpdateStrategy.Replace, Content: "## Approach\n\nUse Postgres."));

        Assert.Equal("## Approach\n\nUse Postgres.\n", text);
    }

    [Fact]
    public void AppendWithRevisionNotes_IsRenderedLikeReplace()
    {
        var text = SectionContent.Build(new SectionUpdate(SectionUpdateStrategy.AppendWithRevisionNotes, Content: "Revised: dropped MySQL."));

        Assert.Equal("Revised: dropped MySQL.\n", text);
    }

    [Fact]
    public void OpenQuestionsAndResolvedDecisions_BecomeBulletLists()
    {
        var text = SectionContent.Build(new SectionUpdate(
            SectionUpdateStrategy.Replace,
            Content: "Body.",
            OpenQuestions: ["Which region?", "  "],
            ResolvedDecisions: ["Postgres over MySQL"]));

        Assert.Equal(
            "Body.\n\n### Open Questions\n- Which region?\n\n### Resolved Decisions\n- Postgres over MySQL\n",
            text);
    }

    [Fact]
    public void EmptyLists_AddNoHeadings()
    {
        var text = SectionContent.Build(new SectionUpdate(
            SectionUpdateStrategy.Replace, Content: "Body.", OpenQuestions: [], ResolvedDecisions: [" "]));

        Assert.Equal("Body.\n", text);
    }

    [Fact]
    public void Crlf_IsNormalizedToLf()
    {
        var text = SectionContent.Build(new SectionUpdate(SectionUpdateStrategy.Replace, Content: "a\r\nb\r\n"));

        Assert.Equal("a\nb\n", text);
    }
}

public class SectionTextTests
{
    [Fact]
    public void Canonicalize_NormalizesLineEndingsAndTrailingWhitespace()
    {
        Assert.Equal("a\nb\n", SectionText.Canonicalize("a  \r\nb\t\r\n\r\n"));
    }

    [Fact]
    public void Canonicalize_IsIdempotent()
    {
        var once = SectionText.Canonicalize("x  \r\ny\n\n");
        Assert.Equal(once, SectionText.Canonicalize(once));
    }

    [Fact]
    public void Canonicalize_AppliesNfc()
    {
        Assert.Equal(SectionText.Canonicalize("café"), SectionText.Canonicalize("café"));
    }

    [Theory]
    [InlineData("design", "Design")]
    [InlineData("review_related_tickets", "Review Related Tickets")]
    [InlineData("optional:ux_review", "Ux Review")]
    public void Title_PrettifiesTheKey(string key, string title) => Assert.Equal(title, SectionText.Title(key));
}
