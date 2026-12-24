using System.Xml.Linq;

namespace DocuPatch.Tests;

/// <summary>
/// Regressions from the November 2026 review: command targeting and state carried across a batch.
/// </summary>
public class EngineReviewRound3Tests
{
    private static readonly XNamespace W = EditFixture.W;

    private static List<string> BodyTexts(EditFixture fixture) =>
        fixture.Read("word/document.xml").Root!.Element(W + "body")!.Elements(W + "p")
            .Select(p => p.Value).Where(text => text.Length > 0).ToList();

    private static string? NumId(XElement paragraph) =>
        paragraph.Element(W + "pPr")?.Element(W + "numPr")?.Element(W + "numId")?.Attribute(W + "val")?.Value;

    [Fact]
    public void MatchStyle_CopiesTheSourceParagraphsStyle()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { h1 = "Head" }, new { p = "Body" });

        fixture.Edit(new { match_style = fixture.ParagraphId("Body"), from = fixture.ParagraphId("Head") });

        Assert.Equal("Heading1",
            fixture.Paragraph("Body").Element(W + "pPr")!.Element(W + "pStyle")!.Attribute(W + "val")!.Value);
    }

    [Fact]
    public void ReassignList_MovesTheParagraphToTheOtherList()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { bullet = new[] { "b1", "b2" } }, new { p = "Between" }, new { numbered = new[] { "n1" } });
        var numberedNumId = NumId(fixture.Paragraph("n1"));
        Assert.NotEqual(numberedNumId, NumId(fixture.Paragraph("b1")));

        fixture.Edit(new { reassign_list = fixture.ParagraphId("b1"), to_num_id = int.Parse(numberedNumId!) });

        Assert.Equal(numberedNumId, NumId(fixture.Paragraph("b1")));
    }

    [Fact]
    public void EditInsideARowDeletedEarlierInTheBatch_IsRejected()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Intro" }, new { table = new[] { new[] { "a", "b" }, new[] { "c", "d" } } }, new { p = "Tail" });
        var row = fixture.RowIds()[0];
        var cellParagraph = fixture.ParagraphId("a");

        fixture.EditFails("not found", new { delete = row }, new { edit = cellParagraph, text = "CHANGED" });
        fixture.EditFails("not found", new { delete = row }, new { add_after = cellParagraph, p = "NEW" });
    }

    [Fact]
    public void MovedElement_NoLongerAnchorsLaterMoves()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "P1" }, new { p = "P2" }, new { p = "P3" }, new { p = "P4" });
        string Id(string text) => fixture.ParagraphId(text);

        // P4 is placed after P1 and then moved on; a later "after P1" must not follow it there.
        fixture.Edit(
            new { move = Id("P4"), after = Id("P1") },
            new { move = Id("P4"), after = Id("P3") },
            new { move = Id("P2"), after = Id("P1") });

        Assert.Equal(new[] { "P1", "P2", "P3", "P4" }, BodyTexts(fixture));
    }

    [Fact]
    public void MovedTarget_TakesLaterInsertsWithIt()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "P1" }, new { p = "P2" }, new { p = "P3" });
        string Id(string text) => fixture.ParagraphId(text);

        fixture.Edit(
            new { add_after = Id("P1"), p = "A" },
            new { move = Id("P1"), after = Id("P3") },
            new { add_after = Id("P1"), p = "B" });

        Assert.Equal(new[] { "A", "P2", "P3", "P1", "B" }, BodyTexts(fixture));
    }

    [Fact]
    public void InsertAfterTheSameTarget_StillWorksOnceTheFirstInsertIsDeleted()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "P1" }, new { p = "P2" });
        var p1 = fixture.ParagraphId("P1");

        fixture.Edit(new { add_after = p1, p = "A" }, new { delete = "PREV" }, new { add_after = p1, p = "B" });

        Assert.Equal(new[] { "P1", "B", "P2" }, BodyTexts(fixture));
    }

    [Fact]
    public void RepeatedInsertsAfterOneTarget_KeepCommandOrder()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "P1" }, new { p = "P2" });
        var p1 = fixture.ParagraphId("P1");

        fixture.Edit(new { add_after = p1, p = "A" }, new { add_after = p1, p = "B" }, new { add_after = p1, p = "C" });

        Assert.Equal(new[] { "P1", "A", "B", "C", "P2" }, BodyTexts(fixture));
    }

    [Fact]
    public void SetHeader_ForASectionCreatedEarlierInTheBatch_UsesTheLiveSectionNumbering()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "P1" }, new { p = "P2" }, new { p = "P3" }, new { p = "P4" }, new { p = "P5" });
        string Id(string text) => fixture.ParagraphId(text);
        fixture.Edit(
            new { set_header = "default", content = "Header ONE" },
            new { add_section_break = Id("P4") },
            new { set_header = "default", section = 2, content = "Header TWO" });

        // The new break makes P3..P4 section 2; before the fix the stale section list pointed at P5's section.
        fixture.Edit(
            new { add_section_break = Id("P2") },
            new { set_header = "default", section = 2, content = "Header MIDDLE" });

        var explore = fixture.Explore();
        Assert.Contains("Header ONE", explore);
        Assert.Contains("Header MIDDLE", explore);
        Assert.Contains("Header TWO", explore);
        var middleSection = fixture.Paragraph("P4").Element(W + "pPr")!.Element(W + "sectPr")!;
        Assert.NotNull(middleSection.Elements(W + "headerReference")
            .SingleOrDefault(r => r.Attribute(W + "type")?.Value == "default"));
    }

    [Fact]
    public void SetFooter_WithMalformedContent_FailsAndKeepsTheExistingFooter()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { set_footer = "default", content = "Real footer text" });

        fixture.EditFails("table must be an array of rows",
            new { set_footer = "default", content = new object[] { new { table = "a|b" } } });
        fixture.EditFails("table must be an array of rows",
            new { set_footer = "default", content = new object[] { new { table = new { rows = new[] { new[] { "a", "b" } } } } } });
        fixture.EditFails("row 1 must be an array",
            new { set_footer = "default", content = new object[] { new { table = new object[] { new[] { "L", "R" }, "oops" } } } });
        fixture.EditFails("content must be text", new { set_footer = "default", content = 42 });
        fixture.EditFails("content items must be text", new { set_footer = "default", content = new object[] { 42 } });

        Assert.Contains("Real footer text", fixture.Explore());
    }

    [Fact]
    public void SetFooter_WithATable_StillWorks()
    {
        using var fixture = new EditFixture();

        fixture.Edit(new { set_footer = "default", content = new object[] { new { table = new[] { new[] { "Left", "Right" } } } } });

        var explore = fixture.Explore();
        Assert.Contains("Left", explore);
        Assert.Contains("Right", explore);
    }
}
