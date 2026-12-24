using System.Xml.Linq;

namespace DocuPatch.Tests;

/// <summary>
/// add_row and add_column copy formatting the way Word 16's Insert Row Above/Below and Insert Column
/// Right do. The fixture table and the expectations mirror what Word wrote when those ribbon commands
/// were run on the same table through COM: a row copies the anchor's row properties (header flag
/// included) and every cell's properties; a column copies only borders and shading; both give the new
/// cell its source cell's first-paragraph properties and, as character formatting, the source cell's
/// first run's formatting rather than its paragraph mark's.
/// </summary>
public class TableFormattingInheritanceTests
{
    private static readonly XNamespace W = EditFixture.W;
    private static readonly XNamespace W14 = EditFixture.W14;

    [Fact]
    public void AddRow_CopiesTheAnchorRowsFormattingLikeWord()
    {
        using var fixture = FormattedTable();
        var rows = fixture.RowIds();
        fixture.Edit(new { add_row = rows[1], cells = new[] { "a", "b", "c" } });

        var added = Rows(fixture)[2];
        var rowProperties = added.Element(W + "trPr")!;
        Assert.NotNull(rowProperties.Element(W + "cantSplit"));
        Assert.Equal("500", rowProperties.Element(W + "trHeight")!.Attribute(W + "val")!.Value);
        Assert.Equal("exact", rowProperties.Element(W + "trHeight")!.Attribute(W + "hRule")!.Value);
        Assert.Null(rowProperties.Element(W + "tblHeader"));
        Assert.Null(rowProperties.Element(W + "cnfStyle"));

        var cells = added.Elements(W + "tc").ToList();
        var third = cells[2].Element(W + "tcPr")!;
        Assert.Equal("3120", third.Element(W + "tcW")!.Attribute(W + "w")!.Value);
        Assert.Equal("double", third.Element(W + "tcBorders")!.Element(W + "bottom")!.Attribute(W + "val")!.Value);
        Assert.Equal("FFFF00", third.Element(W + "shd")!.Attribute(W + "fill")!.Value);
        Assert.NotNull(third.Element(W + "noWrap"));
        Assert.Equal("180", third.Element(W + "tcMar")!.Element(W + "left")!.Attribute(W + "w")!.Value);
        Assert.Equal("center", third.Element(W + "vAlign")!.Attribute(W + "val")!.Value);
        Assert.Null(third.Element(W + "cnfStyle"));

        // The first run's bold carries over to the mark and the new text.
        Assert.NotNull(MarkProperties(cells[0])?.Element(W + "b"));
        Assert.NotNull(TextProperties(cells[0], "a")?.Element(W + "b"));

        // A paragraph mark's own color does not: Word takes the formatting at the start of the cell.
        Assert.Null(MarkProperties(cells[1])?.Element(W + "color"));
        Assert.Null(TextProperties(cells[1], "b")?.Element(W + "color"));

        // Only the first paragraph's properties carry over, into a single paragraph.
        var paragraph = Assert.Single(cells[2].Elements(W + "p"));
        var paragraphProperties = paragraph.Element(W + "pPr")!;
        Assert.Equal("center", paragraphProperties.Element(W + "jc")!.Attribute(W + "val")!.Value);
        Assert.Equal("240", paragraphProperties.Element(W + "spacing")!.Attribute(W + "after")!.Value);
        Assert.Equal("Arial", MarkProperties(cells[2])!.Element(W + "rFonts")!.Attribute(W + "ascii")!.Value);
        var text = TextProperties(cells[2], "c")!;
        Assert.Equal("Arial", text.Element(W + "rFonts")!.Attribute(W + "ascii")!.Value);
        Assert.Equal("28", text.Element(W + "sz")!.Attribute(W + "val")!.Value);
        Assert.Null(text.Element(W + "i"));
    }

    [Fact]
    public void AddRowBefore_CopiesTheAnchorRowsFormatting()
    {
        using var fixture = FormattedTable();
        var rows = fixture.RowIds();
        fixture.Edit(new { add_row_before = rows[1], cells = new[] { "a", "b", "c" } });

        var added = Rows(fixture)[1];
        Assert.Equal("a", string.Concat(added.Elements(W + "tc").First().Descendants(W + "t").Select(t => t.Value)));
        Assert.NotNull(added.Element(W + "trPr")!.Element(W + "cantSplit"));
        Assert.Equal("FFFF00", added.Elements(W + "tc").ElementAt(2).Element(W + "tcPr")!
            .Element(W + "shd")!.Attribute(W + "fill")!.Value);
    }

    [Fact]
    public void AddRow_RunOptionsOverrideTheCopiedFormatting()
    {
        using var fixture = FormattedTable();
        var rows = fixture.RowIds();
        fixture.Edit(new { add_row = rows[1], cells = new[] { "a", "b", "c" }, bold = false, font_size = 9 });

        var cells = Rows(fixture)[2].Elements(W + "tc").ToList();
        Assert.Equal("0", TextProperties(cells[0], "a")!.Element(W + "b")!.Attribute(W + "val")!.Value);
        var text = TextProperties(cells[2], "c")!;
        Assert.Equal("18", text.Element(W + "sz")!.Attribute(W + "val")!.Value);
        Assert.Equal("Arial", text.Element(W + "rFonts")!.Attribute(W + "ascii")!.Value);
    }

    [Fact]
    public void AddRow_AfterAHeaderRowMakesAHeaderRowAndSaysSo()
    {
        using var fixture = FormattedTable();
        var rows = fixture.RowIds();
        var result = fixture.Edit(new { add_row = rows[0], cells = new[] { "x", "y", "z" } });

        Assert.Contains("anchor is a header row", result);
        var added = Rows(fixture)[1];
        Assert.NotNull(added.Element(W + "trPr")!.Element(W + "tblHeader"));
        Assert.All(added.Elements(W + "tc"), cell =>
            Assert.Equal("C0C0C0", cell.Element(W + "tcPr")!.Element(W + "shd")!.Attribute(W + "fill")!.Value));
        Assert.DoesNotContain("anchor is a header row",
            fixture.Edit(new { add_row = fixture.RowIds()[^1], cells = new[] { "1", "2", "3" } }));
    }

    [Fact]
    public void AddRow_DoesNotCopyAVerticalMergeOutOfTheMergedRegion()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "a", "b" }, new[] { "c", "d" } } });
        var rows = fixture.RowIds();
        fixture.Edit(new { merge_rows = rows[0], column = 0, count = 2 });
        fixture.Edit(new { add_row = rows[1], cells = new[] { "e", "f" } });

        var added = Rows(fixture)[2];
        Assert.All(added.Elements(W + "tc"), cell => Assert.Null(cell.Element(W + "tcPr")?.Element(W + "vMerge")));
    }

    [Fact]
    public void AddColumn_CopiesTheLeftNeighborsBordersShadingAndParagraphFormattingLikeWord()
    {
        using var fixture = FormattedTable();
        var rows = fixture.RowIds();
        fixture.Edit(new { add_column = rows[0], index = 2, cells = new[] { "H4", "d", "" } });

        var cell = Rows(fixture)[1].Elements(W + "tc").ElementAt(3);
        var properties = cell.Element(W + "tcPr")!;
        Assert.Equal("double", properties.Element(W + "tcBorders")!.Element(W + "bottom")!.Attribute(W + "val")!.Value);
        Assert.Equal("FFFF00", properties.Element(W + "shd")!.Attribute(W + "fill")!.Value);
        Assert.Null(properties.Element(W + "noWrap"));
        Assert.Null(properties.Element(W + "tcMar"));
        Assert.Null(properties.Element(W + "vAlign"));
        Assert.Equal("center", cell.Element(W + "p")!.Element(W + "pPr")!.Element(W + "jc")!.Attribute(W + "val")!.Value);
        Assert.Equal("Arial", TextProperties(cell, "d")!.Element(W + "rFonts")!.Attribute(W + "ascii")!.Value);

        var header = Rows(fixture)[0].Elements(W + "tc").ElementAt(3);
        Assert.Equal("C0C0C0", header.Element(W + "tcPr")!.Element(W + "shd")!.Attribute(W + "fill")!.Value);
        Assert.NotNull(TextProperties(header, "H4")!.Element(W + "b"));
    }

    [Fact]
    public void AddColumn_InTheMiddleCopiesTheCellToItsLeft()
    {
        using var fixture = FormattedTable();
        var rows = fixture.RowIds();
        fixture.Edit(new { add_column = rows[0], index = 0, cells = new[] { "", "d", "" } });

        var cell = Rows(fixture)[1].Elements(W + "tc").ElementAt(1);
        Assert.NotNull(TextProperties(cell, "d")!.Element(W + "b"));
        Assert.Null(cell.Element(W + "tcPr")!.Element(W + "shd"));
    }

    private static List<XElement> Rows(EditFixture fixture) =>
        fixture.Read("word/document.xml").Descendants(W + "tbl").First().Elements(W + "tr").ToList();

    private static XElement? MarkProperties(XElement cell) =>
        cell.Element(W + "p")?.Element(W + "pPr")?.Element(W + "rPr");

    private static XElement? TextProperties(XElement cell, string text) =>
        cell.Descendants(W + "r").Single(r => string.Concat(r.Elements(W + "t").Select(t => t.Value)) == text)
            .Element(W + "rPr");

    /// <summary>
    /// The table Word was measured on: a repeating header row (gray, bold), a data row with an exact
    /// height and can't-split whose cells hold a bold-only first run, a red paragraph mark over
    /// uncolored text, and a formatted two-paragraph cell (yellow, double border, no-wrap, padding,
    /// centered; first paragraph centered with space after in Arial 14, second right-aligned italic),
    /// and a plain total row. Cached cnfStyle flags are added to show they are left behind.
    /// </summary>
    private static EditFixture FormattedTable()
    {
        var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "H1", "H2", "H3" }, new[] { "runonly", "markonly", "first" }, new[] { "total", "", "" } } });
        fixture.Rewrite("word/document.xml", xml =>
        {
            var rows = xml.Descendants(W + "tbl").First().Elements(W + "tr").ToList();
            var bold = () => new XElement(W + "b");

            SetRowProperties(rows[0], new XElement(W + "cnfStyle", new XAttribute(W + "val", "100000000000")),
                new XElement(W + "tblHeader"));
            foreach (var cell in rows[0].Elements(W + "tc"))
                SetCell(cell, [Shading("C0C0C0")], [new XElement(W + "rPr", bold())], new XElement(W + "rPr", bold()));

            SetRowProperties(rows[1], new XElement(W + "cantSplit"),
                new XElement(W + "trHeight", new XAttribute(W + "val", "500"), new XAttribute(W + "hRule", "exact")));
            var dataCells = rows[1].Elements(W + "tc").ToList();
            SetCell(dataCells[0], [], [], new XElement(W + "rPr", bold()));
            SetCell(dataCells[1], [], [new XElement(W + "rPr", new XElement(W + "color", new XAttribute(W + "val", "FF0000")))], null);
            var arial = () => new XElement(W + "rPr",
                new XElement(W + "rFonts", new XAttribute(W + "ascii", "Arial"), new XAttribute(W + "hAnsi", "Arial")),
                new XElement(W + "sz", new XAttribute(W + "val", "28")));
            SetCell(dataCells[2],
                [
                    new XElement(W + "cnfStyle", new XAttribute(W + "val", "000000100000")),
                    new XElement(W + "tcBorders", new XElement(W + "bottom", new XAttribute(W + "val", "double"),
                        new XAttribute(W + "sz", "4"), new XAttribute(W + "space", "0"), new XAttribute(W + "color", "auto"))),
                    Shading("FFFF00"),
                    new XElement(W + "noWrap"),
                    new XElement(W + "tcMar",
                        new XElement(W + "top", new XAttribute(W + "w", "120"), new XAttribute(W + "type", "dxa")),
                        new XElement(W + "left", new XAttribute(W + "w", "180"), new XAttribute(W + "type", "dxa"))),
                    new XElement(W + "vAlign", new XAttribute(W + "val", "center")),
                ],
                [
                    new XElement(W + "spacing", new XAttribute(W + "after", "240")),
                    new XElement(W + "jc", new XAttribute(W + "val", "center")),
                    arial(),
                ],
                arial());
            dataCells[2].Add(new XElement(W + "p",
                new XAttribute(W14 + "paraId", "6F00A001"), new XAttribute(W14 + "textId", "6F00A002"),
                new XElement(W + "pPr", new XElement(W + "jc", new XAttribute(W + "val", "right")),
                    new XElement(W + "rPr", new XElement(W + "i"))),
                new XElement(W + "r", new XElement(W + "rPr", new XElement(W + "i")), new XElement(W + "t", "second"))));

            SetRowProperties(rows[2]);
            foreach (var cell in rows[2].Elements(W + "tc"))
                SetCell(cell, [], [], null);
        });
        return fixture;
    }

    private static XElement Shading(string fill) => new(W + "shd",
        new XAttribute(W + "val", "clear"), new XAttribute(W + "color", "auto"), new XAttribute(W + "fill", fill));

    private static void SetRowProperties(XElement row, params XElement[] properties)
    {
        row.Element(W + "trPr")?.Remove();
        if (properties.Length == 0) return;
        var rowProperties = new XElement(W + "trPr", properties);
        if (row.Element(W + "tblPrEx") is { } exceptions) exceptions.AddAfterSelf(rowProperties);
        else row.AddFirst(rowProperties);
    }

    private static void SetCell(XElement cell, XElement[] cellProperties, XElement[] paragraphProperties, XElement? runProperties)
    {
        var tcPr = new XElement(W + "tcPr");
        var cnf = cellProperties.Where(p => p.Name == W + "cnfStyle");
        tcPr.Add(cnf, new XElement(W + "tcW", new XAttribute(W + "w", "3120"), new XAttribute(W + "type", "dxa")),
            cellProperties.Where(p => p.Name != W + "cnfStyle"));
        cell.Element(W + "tcPr")?.Remove();
        cell.AddFirst(tcPr);

        var paragraph = cell.Element(W + "p")!;
        paragraph.Element(W + "pPr")?.Remove();
        if (paragraphProperties.Length > 0)
            paragraph.AddFirst(new XElement(W + "pPr", paragraphProperties));
        foreach (var run in paragraph.Elements(W + "r"))
        {
            run.Element(W + "rPr")?.Remove();
            if (runProperties != null) run.AddFirst(new XElement(runProperties));
        }
    }
}
