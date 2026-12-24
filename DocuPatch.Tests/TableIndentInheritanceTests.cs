using System.Xml.Linq;

namespace DocuPatch.Tests;

/// <summary>
/// Like Word 16's Insert Table (measured via COM on a 6.5in text width): a table placed by an indented
/// paragraph gets that paragraph's left indent as w:tblInd (direct 0.5in → 720, style 0.6in → 864, a hanging
/// list item → its 0.5in left), and its columns share the remaining width. First-line and right indents do
/// not move the table.
/// </summary>
public class TableIndentInheritanceTests
{
    private static readonly XNamespace W = EditFixture.W;
    private static readonly string[][] Cells = { new[] { "a", "b", "c" }, new[] { "1", "2", "3" } };

    private static XElement Table(EditFixture fixture) =>
        fixture.Read("word/document.xml").Descendants(W + "tbl").Single();

    private static int? TableIndent(XElement table) =>
        table.Element(W + "tblPr")!.Element(W + "tblInd") is { } ind ? int.Parse(ind.Attribute(W + "w")!.Value) : null;

    private static (string Width, string Type) TableWidth(XElement table)
    {
        var tblW = table.Element(W + "tblPr")!.Element(W + "tblW")!;
        return (tblW.Attribute(W + "w")!.Value, tblW.Attribute(W + "type")!.Value);
    }

    private static int GridWidth(XElement table) =>
        table.Element(W + "tblGrid")!.Elements(W + "gridCol").Sum(c => int.Parse(c.Attribute(W + "w")!.Value));

    [Fact]
    public void Table_AfterDirectlyIndentedParagraph_TakesItsIndentAndTheRemainingWidth()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Indented", indent = new { left = 0.5 } });

        var result = fixture.Edit(new { add_after = fixture.ParagraphId("Indented"), table = Cells });

        var table = Table(fixture);
        Assert.Equal(720, TableIndent(table));
        Assert.Equal(("8640", "dxa"), TableWidth(table));
        Assert.Equal(8640, GridWidth(table));
        Assert.Contains("indented 0.5in to match the paragraph", result);
        Assert.Contains("6in wide", result);
    }

    [Fact]
    public void Table_AfterStyleIndentedParagraph_TakesTheStylesIndent()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "Indented Body", based_on = "Normal", indent = new { left = 0.6 } },
            new { p = "Body", style = "Indented Body" });

        fixture.Edit(new { add_after = fixture.ParagraphId("Body"), table = Cells });

        var table = Table(fixture);
        Assert.Equal(864, TableIndent(table));
        Assert.Equal(("8496", "dxa"), TableWidth(table));
    }

    [Fact]
    public void Table_AfterBulletItem_TakesTheListLevelsLeftIndent()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { bullet = new[] { "Item" } });

        fixture.Edit(new { add_after = fixture.ParagraphId("Item"), table = Cells });

        Assert.Equal(720, TableIndent(Table(fixture)));
    }

    [Fact]
    public void Table_BeforeIndentedParagraph_TakesItsIndent()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Indented", indent = new { left = 0.5 } });

        fixture.Edit(new { add_before = fixture.ParagraphId("Indented"), table = Cells });

        Assert.Equal(720, TableIndent(Table(fixture)));
    }

    [Fact]
    public void Table_AfterFirstLineOrRightIndent_StaysAtTheMargin()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Para", indent = new { firstLine = 0.5, right = 0.5 } });

        fixture.Edit(new { add_after = fixture.ParagraphId("Para"), table = Cells });

        var table = Table(fixture);
        Assert.Null(TableIndent(table));
        Assert.Equal(("5000", "pct"), TableWidth(table));
        Assert.Equal(9360, GridWidth(table));
    }

    [Fact]
    public void Table_ExplicitIndent_ReplacesTheParagraphsIndent()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Indented", indent = new { left = 0.5 } });

        fixture.Edit(new { add_after = fixture.ParagraphId("Indented"), table = Cells, indent = "0" });

        var table = Table(fixture);
        Assert.Null(TableIndent(table));
        Assert.Equal(("5000", "pct"), TableWidth(table));
    }

    [Fact]
    public void Table_ExplicitIndent_WithoutAnIndentedParagraph()
    {
        using var fixture = new EditFixture();

        fixture.Edit(new { table = Cells, indent = "1in" });

        var table = Table(fixture);
        Assert.Equal(1440, TableIndent(table));
        Assert.Equal(("7920", "dxa"), TableWidth(table));
    }

    [Fact]
    public void Table_ExplicitWidth_IsKeptWithTheInheritedIndent()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Indented", indent = new { left = 0.5 } });

        fixture.Edit(new { add_after = fixture.ParagraphId("Indented"), table = Cells, width = "4in" });

        var table = Table(fixture);
        Assert.Equal(720, TableIndent(table));
        Assert.Equal(("5760", "dxa"), TableWidth(table));
        Assert.Equal(5760, GridWidth(table));
    }

    [Fact]
    public void Table_Centered_InheritsNoIndent()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Indented", indent = new { left = 0.5 } });

        fixture.Edit(new { add_after = fixture.ParagraphId("Indented"), table = Cells, alignment = "center" });

        Assert.Null(TableIndent(Table(fixture)));
    }

    [Fact]
    public void Table_RemainingWidth_FollowsTheSectionsMargins()
    {
        using var fixture = new EditFixture();
        fixture.Rewrite("word/document.xml", doc =>
        {
            var pgMar = doc.Descendants(W + "pgMar").Single();
            pgMar.SetAttributeValue(W + "left", 1800);
            pgMar.SetAttributeValue(W + "right", 1800);
        });
        fixture.Edit(new { p = "Indented", indent = new { left = 0.5 } });

        fixture.Edit(new { add_after = fixture.ParagraphId("Indented"), table = Cells });

        Assert.Equal(("7920", "dxa"), TableWidth(Table(fixture)));
    }
}
