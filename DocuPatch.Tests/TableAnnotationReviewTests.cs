using System.Xml.Linq;
using DocuPatch.Tools;

namespace DocuPatch.Tests;

/// <summary>Regression tests for the November 2026 full review: table values, built-in styles, MCP arguments.</summary>
public class TableAnnotationReviewTests
{
    private static readonly XNamespace W = EditFixture.W;

    [Theory]
    [InlineData("middle")]
    [InlineData("centre")]
    public void EditCell_RejectsInvalidVerticalAlignment(string value)
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "a", "b" } } });
        var row = fixture.RowIds()[0];
        fixture.EditFails("Invalid valign", new { edit_cell = $"{row}[0]", valign = value });
    }

    [Fact]
    public void EditCell_ValidatesAndNormalizesShading()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "a", "b" } } });
        var row = fixture.RowIds()[0];
        fixture.EditFails("Invalid shading", new { edit_cell = $"{row}[0]", shading = "red" });
        fixture.EditFails("Invalid shading", new { edit_cell = $"{row}[0]", shading = "#F00" });
        fixture.Edit(new { edit_cell = $"{row}[0]", shading = "#ffff00", valign = "Center" });
        var tcPr = fixture.Read("word/document.xml").Descendants(W + "tcPr").First();
        Assert.Equal("FFFF00", tcPr.Element(W + "shd")!.Attribute(W + "fill")!.Value);
        Assert.Equal("center", tcPr.Element(W + "vAlign")!.Attribute(W + "val")!.Value);
    }

    [Fact]
    public void EditTable_ValidatesAlignmentAndMapsAutoLayout()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "a", "b" } } });
        var row = fixture.RowIds()[0];
        fixture.EditFails("Invalid table alignment", new { edit_table = row, alignment = "middle" });
        fixture.EditFails("Invalid layout", new { edit_table = row, layout = "stretch" });
        fixture.Edit(new { edit_table = row, alignment = "center", layout = "auto" });
        var tblPr = fixture.Read("word/document.xml").Descendants(W + "tblPr").First();
        Assert.Equal("center", tblPr.Element(W + "jc")!.Attribute(W + "val")!.Value);
        Assert.Equal("autofit", tblPr.Element(W + "tblLayout")!.Attribute(W + "type")!.Value);
    }

    [Fact]
    public void Table_KeepsCellsOfRowsLongerThanTheFirst()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "a", "b" }, new[] { "1", "2", "3" } } });
        var table = fixture.Read("word/document.xml").Descendants(W + "tbl").Single();
        Assert.Equal(3, table.Element(W + "tblGrid")!.Elements(W + "gridCol").Count());
        Assert.All(table.Elements(W + "tr"), row => Assert.Equal(3, row.Elements(W + "tc").Count()));
        Assert.Contains("3", table.Value);
    }

    [Fact]
    public void Table_AcceptsNumbersAndRejectsOtherCellValues()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new object[] { new object[] { "x", 1.5 } } });
        Assert.Contains("1.5", fixture.Read("word/document.xml").Descendants(W + "tbl").Single().Value);
        fixture.EditFails("must be a string or number", new { table = new object[] { new object[] { "x", true } } });
    }

    [Fact]
    public void TableLook_UsesWordBandBits()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "a" } } });
        var look = fixture.Read("word/document.xml").Descendants(W + "tblLook").Single();
        // Word's default look: first row, first column, banded rows (noVBand=1) => 04A0.
        Assert.Equal("04A0", look.Attribute(W + "val")!.Value);
        Assert.Equal("1", look.Attribute(W + "noVBand")!.Value);
    }

    [Fact]
    public void Footnote_Hyperlink_AddWordBuiltInStylesWhenMissing()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Body [Link](https://example.com)" });
        var id = fixture.ParagraphId("Body Link");
        fixture.Edit(new { add_footnote = id, text = "Note" });
        var styles = fixture.Read("word/styles.xml").Root!.Elements(W + "style")
            .ToDictionary(s => s.Attribute(W + "styleId")!.Value);
        Assert.Equal("superscript", styles["FootnoteReference"].Descendants(W + "vertAlign").Single().Attribute(W + "val")!.Value);
        Assert.Equal("paragraph", styles["FootnoteText"].Attribute(W + "type")!.Value);
        Assert.Equal("single", styles["Hyperlink"].Descendants(W + "u").Single().Attribute(W + "val")!.Value);

        // Adding another note does not duplicate the definitions.
        fixture.Edit(new { add_footnote = id, text = "Second" });
        Assert.Single(fixture.Read("word/styles.xml").Root!.Elements(W + "style"),
            s => s.Attribute(W + "styleId")!.Value == "FootnoteReference");
    }

    [Fact]
    public void AddComment_RejectsHeaderParagraphs()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { set_header = "default", content = "Header text" });
        var headerPara = fixture.Read("word/header1.xml").Descendants(W + "p").Single()
            .Attribute(EditFixture.W14 + "paraId")!.Value;
        fixture.EditFails("headers or footers", new { add_comment = headerPara, text = "Hi" });
    }

    [Theory]
    [InlineData("dry_run", "dryRun")]
    [InlineData("preserve_layout", "preserveLayout")]
    [InlineData("include_unused", "includeUnused")]
    [InlineData("data_file", "dataFile")]
    [InlineData("dryRun", "dryRun")]
    public void StrictArguments_MapsSnakeCaseToDeclaredCamelCase(string input, string expected)
    {
        Assert.Equal(expected, StrictArgumentsTool.SnakeToCamel(input));
    }

    [Fact]
    public void StrictArguments_WrapsEveryTool()
    {
        var tools = StrictArgumentsTool.FromAssembly(typeof(EditTool).Assembly).ToList();
        Assert.Equal(new[] { "edit", "explore", "help", "template" }, tools.Select(t => t.ProtocolTool.Name).Order());
        Assert.All(tools, t => Assert.IsType<StrictArgumentsTool>(t));
    }

    [Fact]
    public void StrictArguments_TemplateTool_DeclaresCamelCaseParametersSoSnakeCaseMapsToThem()
    {
        var template = StrictArgumentsTool.FromAssembly(typeof(EditTool).Assembly)
            .Single(t => t.ProtocolTool.Name == "template");
        var declared = template.ProtocolTool.InputSchema.GetProperty("properties")
            .EnumerateObject().Select(p => p.Name).Order().ToArray();

        Assert.Equal(new[] { "action", "data", "dataFile", "dryRun", "output", "overwrite", "source" }, declared);
        // data_file / dry_run are accepted as dataFile / dryRun; the strict wrapper rejects anything else.
        Assert.Contains(StrictArgumentsTool.SnakeToCamel("data_file"), declared);
        Assert.Contains(StrictArgumentsTool.SnakeToCamel("dry_run"), declared);
    }
}
