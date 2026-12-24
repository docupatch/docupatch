using System.Xml.Linq;

namespace DocuPatch.Tests;

/// <summary>
/// Regressions from the November 2026 review: table placement and table look.
/// </summary>
public class TableReviewRound3Tests
{
    private static readonly XNamespace W = EditFixture.W;
    private static readonly string[][] Cells = { new[] { "A", "B" }, new[] { "1", "2" } };

    /// <summary>The body's blocks after the blank fixture's own empty first paragraph.</summary>
    private static List<string> BodyBlocks(EditFixture fixture) =>
        fixture.Read("word/document.xml").Root!.Element(W + "body")!.Elements()
            .Where(e => e.Name == W + "p" || e.Name == W + "tbl").Skip(1).Select(e => e.Name.LocalName).ToList();

    private static XElement Look(EditFixture fixture) =>
        fixture.Read("word/document.xml").Descendants(W + "tblLook").Single();

    private static string Flags(XElement look) => string.Join(" ",
        new[] { "firstRow", "lastRow", "firstColumn", "lastColumn", "noHBand", "noVBand" }
            .Select(name => $"{name}={look.Attribute(W + name)!.Value}"));

    [Fact]
    public void TwoTablesInARow_AreSeparatedByAnEmptyParagraph()
    {
        using var fixture = new EditFixture();

        var result = fixture.Edit(new { p = "hello" }, new { table = Cells }, new { table = Cells });

        Assert.Equal(new[] { "p", "tbl", "p", "tbl" }, BodyBlocks(fixture));
        Assert.Contains("keep it separate from the adjacent table", result);
    }

    [Fact]
    public void TableAddedBeforeOrAfterAnExistingTable_IsSeparatedFromIt()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Intro" }, new { table = Cells }, new { p = "End" });
        var row = fixture.RowIds()[0];

        fixture.Edit(new { add_before = row, table = Cells });
        fixture.Edit(new { add_after = fixture.ParagraphId("Intro"), table = Cells });

        // Intro, new table, separator, new table, separator, original table, End
        Assert.Equal(new[] { "p", "tbl", "p", "tbl", "p", "tbl", "p" }, BodyBlocks(fixture));
    }

    [Fact]
    public void TableBetweenParagraphs_GetsNoSeparator()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Intro" }, new { p = "End" });

        var result = fixture.Edit(new { add_after = fixture.ParagraphId("Intro"), table = Cells });

        Assert.Equal(new[] { "p", "tbl", "p" }, BodyBlocks(fixture));
        Assert.DoesNotContain("adjacent table", result);
    }

    [Fact]
    public void EditTableLook_ChangesOnlyTheOptionsGiven()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = Cells, look = new { first_column = false, last_row = true } });
        Assert.Equal("firstRow=1 lastRow=1 firstColumn=0 lastColumn=0 noHBand=0 noVBand=1", Flags(Look(fixture)));

        fixture.Edit(new { edit_table = fixture.RowIds()[0], look = new { banded_rows = false } });

        var look = Look(fixture);
        Assert.Equal("firstRow=1 lastRow=1 firstColumn=0 lastColumn=0 noHBand=1 noVBand=1", Flags(look));
        Assert.Equal("0660", look.Attribute(W + "val")!.Value);
    }

    [Fact]
    public void EditTableLook_ReadsFlagsFromTheBitmaskOfOlderDocuments()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = Cells });
        fixture.Rewrite("word/document.xml", doc =>
            doc.Descendants(W + "tblLook").Single().ReplaceAttributes(new XAttribute(W + "val", "0160")));

        fixture.Edit(new { edit_table = fixture.RowIds()[0], look = new { banded_columns = true } });

        // 0160 = first row, last row, last column; banded columns clears noVBand.
        Assert.Equal("firstRow=1 lastRow=1 firstColumn=0 lastColumn=1 noHBand=0 noVBand=0", Flags(Look(fixture)));
    }

    [Fact]
    public void TableLook_RejectsValuesThatAreNotAnObjectOfBooleans()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = Cells });
        var row = fixture.RowIds()[0];

        fixture.EditFails("'look' must be an object", new { edit_table = row, look = "none" });
        fixture.EditFails("must be true or false", new { edit_table = row, look = new { first_row = "yes" } });
        fixture.EditFails("must be true or false", new { table = Cells, look = new { first_row = 1 } });
    }

    [Fact]
    public void PercentageWidth_NextToAnIndentedParagraph_StaysInsideTheRightMargin()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { bullet = new[] { "Item" } });

        var result = fixture.Edit(new { add_after = fixture.ParagraphId("Item"), table = Cells, width = "100%" });

        var table = fixture.Read("word/document.xml").Descendants(W + "tbl").Single();
        var tblPr = table.Element(W + "tblPr")!;
        Assert.Equal("720", tblPr.Element(W + "tblInd")!.Attribute(W + "w")!.Value);
        Assert.Equal("8640", tblPr.Element(W + "tblW")!.Attribute(W + "w")!.Value);
        Assert.Equal("dxa", tblPr.Element(W + "tblW")!.Attribute(W + "type")!.Value);
        Assert.Equal(8640, table.Element(W + "tblGrid")!.Elements(W + "gridCol").Sum(c => int.Parse(c.Attribute(W + "w")!.Value)));
        Assert.Contains("6in wide (100% of the width left after the indent)", result);
    }

    [Fact]
    public void PercentageWidth_WithoutAnIndent_StaysAPercentage()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Plain" });

        fixture.Edit(new { add_after = fixture.ParagraphId("Plain"), table = Cells, width = "50%" });

        var tblW = fixture.Read("word/document.xml").Descendants(W + "tblW").Single();
        Assert.Equal(("2500", "pct"), (tblW.Attribute(W + "w")!.Value, tblW.Attribute(W + "type")!.Value));
    }
}
