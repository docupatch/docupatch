using System.Xml.Linq;

namespace DocuPatch.Tests;

/// <summary>
/// Regressions from the November 2026 review: markdown import block parsing.
/// </summary>
public class MarkdownImportReviewRound3Tests
{
    private static readonly XNamespace W = EditFixture.W;

    private static void Import(EditFixture fixture, string markdown)
    {
        var path = Path.Combine(Path.GetDirectoryName(fixture.Path)!, "import.md");
        File.WriteAllText(path, markdown);
        fixture.Edit(new { import_markdown = path });
    }

    private static int Level(EditFixture fixture, string text) =>
        int.Parse(fixture.Paragraph(text).Element(W + "pPr")!.Element(W + "numPr")!.Element(W + "ilvl")!.Attribute(W + "val")!.Value);

    [Theory]
    [InlineData("- a\n  - b\n    - c\n      - d\n")]
    [InlineData("* a\n    * b\n        * c\n            * d\n")]
    [InlineData("- a\n\t- b\n\t\t- c\n\t\t\t- d\n")]
    [InlineData("1. a\n   1. b\n      1. c\n         1. d\n")]
    public void NestedList_EachDeeperIndentIsOneLevelDeeper(string markdown)
    {
        using var fixture = new EditFixture();

        Import(fixture, markdown);

        Assert.Equal(new[] { 0, 1, 2, 3 }, new[] { "a", "b", "c", "d" }.Select(text => Level(fixture, text)));
    }

    [Fact]
    public void NestedList_ReturnsToTheMatchingOuterLevel()
    {
        using var fixture = new EditFixture();

        Import(fixture, "- a\n  - b\n    - c\n  - d\n- e\n");

        Assert.Equal(new[] { 0, 1, 2, 1, 0 }, new[] { "a", "b", "c", "d", "e" }.Select(text => Level(fixture, text)));
    }

    [Fact]
    public void ListIndentedUnderAParagraph_StartsAtTheTopLevel()
    {
        using var fixture = new EditFixture();

        Import(fixture, "Intro:\n\n  - x\n  - y\n");

        Assert.Equal(new[] { 0, 0 }, new[] { "x", "y" }.Select(text => Level(fixture, text)));
    }

    [Theory]
    [InlineData("|:-:|:-:|")]
    [InlineData("|-|-|")]
    [InlineData("| -- | -- |")]
    [InlineData("|---|:--:|")]
    public void Table_WithAShortDelimiterRow_IsImportedAsATable(string delimiter)
    {
        using var fixture = new EditFixture();

        Import(fixture, $"| h1 | h2 |\n{delimiter}\n| 1 | 2 |\n");

        var table = fixture.Read("word/document.xml").Descendants(W + "tbl").Single();
        Assert.Equal(new[] { "h1h2", "12" }, table.Elements(W + "tr").Select(row => row.Value));
    }
}
