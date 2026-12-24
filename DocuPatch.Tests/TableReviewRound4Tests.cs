using System.Xml.Linq;

namespace DocuPatch.Tests;

/// <summary>
/// Regressions from the November 2026 review, second batch: table removal, row and column commands, captions.
/// </summary>
public class TableReviewRound4Tests
{
    private static readonly XNamespace W = EditFixture.W;

    private static EditFixture TableBetweenParagraphs()
    {
        var fixture = new EditFixture();
        fixture.Edit(new { p = "Intro" }, new { table = new[] { new[] { "a", "b" }, new[] { "c", "d" } } }, new { p = "After" });
        return fixture;
    }

    private static void AssertBookmarkInOrder(EditFixture fixture, string id)
    {
        var markers = fixture.Read("word/document.xml").Descendants()
            .Where(e => (e.Name == W + "bookmarkStart" || e.Name == W + "bookmarkEnd") && e.Attribute(W + "id")?.Value == id)
            .Select(e => e.Name.LocalName).ToList();
        Assert.Equal(new[] { "bookmarkStart", "bookmarkEnd" }, markers);
    }

    /// <summary>Bookmark starting in the last row and ending at body level right after the table, as Word writes it.</summary>
    private static void BookmarkFromLastRowToAfterTable(EditFixture fixture) =>
        fixture.Rewrite("word/document.xml", xml =>
        {
            var table = xml.Descendants(W + "tbl").Single();
            table.Elements(W + "tr").Last().Descendants(W + "p").First().AddFirst(new XElement(W + "bookmarkStart",
                new XAttribute(W + "id", "77"), new XAttribute(W + "name", "TblMark")));
            table.AddAfterSelf(new XElement(W + "bookmarkEnd", new XAttribute(W + "id", "77")));
        });

    [Fact]
    public void DeleteRow_KeepsABookmarkEndingRightAfterTheTableInOrder()
    {
        using var fixture = TableBetweenParagraphs();
        BookmarkFromLastRowToAfterTable(fixture);

        fixture.Edit(new { delete_row = fixture.RowIds()[1] });

        AssertBookmarkInOrder(fixture, "77");
    }

    [Fact]
    public void DeleteTable_KeepsABookmarkEndingRightAfterTheTableInOrder()
    {
        using var fixture = TableBetweenParagraphs();
        BookmarkFromLastRowToAfterTable(fixture);

        fixture.Edit(new { delete_table = fixture.RowIds()[0] });

        AssertBookmarkInOrder(fixture, "77");
    }

    [Fact]
    public void DeleteTable_KeepsABookmarkStartingRightBeforeTheTableInOrder()
    {
        using var fixture = TableBetweenParagraphs();
        fixture.Rewrite("word/document.xml", xml =>
        {
            var table = xml.Descendants(W + "tbl").Single();
            table.AddBeforeSelf(new XElement(W + "bookmarkStart",
                new XAttribute(W + "id", "78"), new XAttribute(W + "name", "Lead")));
            table.Descendants(W + "p").Last().Add(new XElement(W + "bookmarkEnd", new XAttribute(W + "id", "78")));
        });

        fixture.Edit(new { delete_table = fixture.RowIds()[0] });

        AssertBookmarkInOrder(fixture, "78");
    }

    private static void WrapTableInContentControl(EditFixture fixture) =>
        fixture.Rewrite("word/document.xml", xml =>
        {
            var table = xml.Descendants(W + "tbl").Single();
            var control = new XElement(W + "sdt",
                new XElement(W + "sdtPr", new XElement(W + "id", new XAttribute(W + "val", "777"))),
                new XElement(W + "sdtContent"));
            table.ReplaceWith(control);
            control.Element(W + "sdtContent")!.Add(table);
        });

    [Fact]
    public void RemovingATableFromAContentControl_RemovesTheEmptyControl()
    {
        foreach (var remove in new Func<EditFixture, object[]>[]
                 {
                     f => [new { delete_table = f.RowIds()[0] }],
                     f => f.RowIds().Select(row => (object)new { delete_row = row }).ToArray(),
                     f => [new { delete_column = f.RowIds()[0], index = 0 }, new { delete_column = f.RowIds()[0], index = 0 }],
                 })
        {
            using var fixture = TableBetweenParagraphs();
            WrapTableInContentControl(fixture);

            fixture.Edit(remove(fixture));

            var body = fixture.Read("word/document.xml").Root!.Element(W + "body")!;
            Assert.Empty(body.Descendants(W + "tbl"));
            Assert.Empty(body.Descendants(W + "sdt"));
        }
    }

    [Fact]
    public void MoveRow_OntoItself_LeavesTheTableAsItIs()
    {
        using var fixture = TableBetweenParagraphs();
        var rows = fixture.RowIds();

        fixture.Edit(new { move_row = rows[1], after = rows[1] });
        fixture.Edit(new { move_row = rows[1], before = rows[1] });
        Assert.Equal(rows, fixture.RowIds());

        // The second command resolves "after rows[0]" to the row it just moved there.
        fixture.Edit(new { move_row = rows[1], before = rows[0] }, new { move_row = rows[1], before = rows[0] });
        Assert.Equal(new[] { rows[1], rows[0] }, fixture.RowIds());
    }

    [Fact]
    public void ColumnCommands_OnATableWithoutAGrid_FailWithARepairHint()
    {
        using var fixture = TableBetweenParagraphs();
        fixture.Rewrite("word/document.xml", xml => xml.Descendants(W + "tblGrid").Remove());
        var row = fixture.RowIds()[0];

        var message = fixture.EditFails("no column grid", new { add_column = row, index = 0 });
        Assert.DoesNotContain("INTERNAL_ERROR", message);
        Assert.DoesNotContain("Object reference", message);
        fixture.EditFails("no column grid", new { delete_column = row, index = 0 });
    }

    [Fact]
    public void AddRow_WithANullCell_IsRejected()
    {
        using var fixture = TableBetweenParagraphs();

        var message = fixture.EditFails("cell", new { add_row = fixture.RowIds()[0], cells = new string?[] { "x", null } });

        Assert.DoesNotContain("Object reference", message);
    }

    [Fact]
    public void AddCaption_ResolvesTheCaptionStyleAndRejectsAMissingOne()
    {
        using var fixture = TableBetweenParagraphs();
        var row = fixture.RowIds()[0];

        fixture.EditFails("Nope", new { add_caption = row, text = "y", caption_style = "Nope" });
        fixture.Edit(new { add_caption = row, label = "Table", text = "Named", caption_style = "heading 1" });

        var caption = fixture.Read("word/document.xml").Descendants(W + "p").Single(p => p.Value.EndsWith("Named"));
        Assert.Equal("Heading1", caption.Element(W + "pPr")!.Element(W + "pStyle")!.Attribute(W + "val")!.Value);
    }

    [Fact]
    public void TableAppendedAtTheEnd_TakesTheLastParagraphsIndentInAnyCall()
    {
        using var batched = new EditFixture();
        batched.Edit(new { p = "Intro" }, new { bullet = new[] { "one", "two" } }, new { table = new[] { new[] { "A", "B" } } });
        using var separate = new EditFixture();
        separate.Edit(new { p = "Intro" }, new { bullet = new[] { "one", "two" } });
        separate.Edit(new { table = new[] { new[] { "A", "B" } } });

        static string? Indent(EditFixture fixture) => fixture.Read("word/document.xml").Descendants(W + "tbl").Single()
            .Element(W + "tblPr")!.Element(W + "tblInd")?.Attribute(W + "w")?.Value;
        Assert.Equal("720", Indent(batched));
        Assert.Equal(Indent(batched), Indent(separate));
    }
}
