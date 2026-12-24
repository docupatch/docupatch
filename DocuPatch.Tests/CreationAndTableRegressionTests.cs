using System.Xml.Linq;
using DocuPatch.Engine;

namespace DocuPatch.Tests;

public partial class StyleOutlineFooterRegressionTests
{
    [Theory]
    [InlineData("p")]
    [InlineData("h3")]
    [InlineData("footer_h3")]
    public void Creation_PreservesParagraphFormattingAndInlineFields(string operation)
    {
        using var fixture = new DocumentFixture();
        var command = new Dictionary<string, object?>
        {
            [operation == "footer_h3" ? "h3" : operation] = "Left[TAB:center]Middle[TAB:right]Page {PAGE}",
            ["font_size"] = 14, ["color"] = "123456", ["outline_level"] = 3,
            ["tabs"] = new[] { new { pos = "6in", type = "right" } },
            ["spacing"] = new { line = 1.5 }, ["keep_with_next"] = true
        };
        fixture.Edit(operation == "footer_h3" ? new { set_footer = "default", content = new[] { command } } : command);
        var doc = fixture.Read(operation == "footer_h3" ? "word/footer1.xml" : "word/document.xml");
        var para = doc.Descendants(W + "p").Single(p => p.Descendants(W + "instrText").Any());
        var pPr = para.Element(W + "pPr")!;
        if (operation != "p") Assert.Equal("Heading3", pPr.Element(W + "pStyle")?.Attribute(W + "val")?.Value);
        Assert.Equal("2", pPr.Element(W + "outlineLvl")?.Attribute(W + "val")?.Value);
        Assert.Equal("360", pPr.Element(W + "spacing")?.Attribute(W + "line")?.Value);
        Assert.Equal("auto", pPr.Element(W + "spacing")?.Attribute(W + "lineRule")?.Value);
        Assert.NotNull(pPr.Element(W + "keepNext"));
        Assert.Single(pPr.Elements(W + "tabs"));
        Assert.Equal(new[] { "center", "right" }, para.Descendants(W + "ptab").Select(t => t.Attribute(W + "alignment")?.Value));
        var field = para.Descendants(W + "instrText").Single().Parent!;
        Assert.Equal("28", field.Element(W + "rPr")?.Element(W + "sz")?.Attribute(W + "val")?.Value);
        Assert.Equal("123456", field.Element(W + "rPr")?.Element(W + "color")?.Attribute(W + "val")?.Value);
    }

    [Theory]
    [InlineData("header")]
    [InlineData("footer")]
    public void RemovingOneSharedReference_KeepsOtherSectionContentEditable(string part)
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new Dictionary<string, object?> { [$"set_{part}"] = "default", ["content"] = "Shared content" });
        var id = fixture.Read($"word/{part}1.xml").Descendants(W + "p").Single().Attribute(Namespaces.W14 + "paraId")!.Value;
        fixture.Rewrite("word/document.xml", doc =>
        {
            var body = doc.Root!.Element(W + "body")!;
            var p = body.Element(W + "p")!;
            var pPr = p.Element(W + "pPr");
            if (pPr == null) { pPr = new XElement(W + "pPr"); p.AddFirst(pPr); }
            pPr.Add(new XElement(body.Element(W + "sectPr")!));
        });
        fixture.Edit(new Dictionary<string, object?> { [$"remove_{part}"] = "default", ["section"] = 1 });
        fixture.Edit(new { edit = id, text = "Still editable in section two" });
        Assert.Contains("Still editable", fixture.Read($"word/{part}1.xml").ToString());
        Assert.Single(fixture.Read("word/document.xml").Descendants(W + $"{part}Reference"));
    }

    [Theory]
    [InlineData("header")]
    [InlineData("footer")]
    public void BatchStyleChange_SavesHeaderFooterChanges(string part)
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new Dictionary<string, object?> { [$"set_{part}"] = "default", ["content"] = "Content", ["style"] = "Normal" });
        fixture.Edit(new { change_style = "Normal", to = "Heading1" });
        Assert.Equal("Heading1", fixture.Read($"word/{part}1.xml").Descendants(W + "pStyle").Single().Attribute(W + "val")?.Value);
    }

    [Theory]
    [InlineData("header", true)]
    [InlineData("footer", true)]
    [InlineData("header", false)]
    [InlineData("footer", false)]
    public void RemovingLastReference_DoesNotReappearAfterReload(string part, bool sameBatch)
    {
        using var fixture = new DocumentFixture();
        var create = new Dictionary<string, object?> { [$"set_{part}"] = "default", ["content"] = "Removed content" };
        var remove = new Dictionary<string, object?> { [$"remove_{part}"] = "default" };
        if (sameBatch) fixture.Edit(create, remove);
        else { fixture.Edit(create); fixture.Edit(remove); }
        Assert.DoesNotContain("Removed content", fixture.ExploreFresh());
        Assert.Empty(fixture.Read("word/document.xml").Descendants(W + $"{part}Reference"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RedistributeColumns_SynchronizesGridAndSpanningCellWidths(bool proportional)
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { table = new[] { new[] { "A", "B", "C" }, new[] { "D", "E", "F" } } });
        fixture.Rewrite("word/document.xml", doc =>
        {
            var table = doc.Descendants(W + "tbl").Single();
            var widths = new[] { 1000, 2000, 1000 };
            foreach (var (col, index) in table.Element(W + "tblGrid")!.Elements().Select((col, i) => (col, i)))
                col.SetAttributeValue(W + "w", widths[index]);
            var cells = table.Element(W + "tr")!.Elements(W + "tc").ToList();
            cells[0].Element(W + "tcPr")!.Add(new XElement(W + "gridSpan", new XAttribute(W + "val", 2)));
            cells[1].Remove();
        });
        var table = fixture.Read("word/document.xml").Descendants(W + "tbl").Single();
        var rowId = table.Element(W + "tr")!.Attribute(Namespaces.W14 + "paraId")!.Value;
        fixture.Edit(proportional
            ? new { redistribute_columns = rowId, method = "proportional", width = "6in" }
            : (object)new { redistribute_columns = rowId });
        table = fixture.Read("word/document.xml").Descendants(W + "tbl").Single();
        var expected = proportional ? new[] { 2160, 4320, 2160 } : new[] { 1334, 1333, 1333 };
        Assert.Equal(expected, table.Element(W + "tblGrid")!.Elements().Select(c => int.Parse(c.Attribute(W + "w")!.Value)));
        Assert.Equal(new[] { expected[0] + expected[1], expected[2] }, table.Element(W + "tr")!.Elements(W + "tc")
            .Select(c => int.Parse(c.Element(W + "tcPr")!.Element(W + "tcW")!.Attribute(W + "w")!.Value)));
        Assert.Equal(expected, table.Elements(W + "tr").Last().Elements(W + "tc")
            .Select(c => int.Parse(c.Element(W + "tcPr")!.Element(W + "tcW")!.Attribute(W + "w")!.Value)));
        if (proportional) Assert.Equal("8640", table.Element(W + "tblPr")!.Element(W + "tblW")!.Attribute(W + "w")?.Value);
    }

    [Fact]
    public void PreferredTableWidth_DoesNotSilentlyRewriteColumnWidths()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { table = new[] { new[] { "A", "B" } } });
        var before = fixture.Read("word/document.xml").Descendants(W + "tbl").Single();
        fixture.Edit(new { edit_table = before.Element(W + "tr")!.Attribute(Namespaces.W14 + "paraId")!.Value, width = "6in" });
        var after = fixture.Read("word/document.xml").Descendants(W + "tbl").Single();
        Assert.True(XNode.DeepEquals(before.Element(W + "tblGrid"), after.Element(W + "tblGrid")));
        Assert.Equal("8640", after.Element(W + "tblPr")!.Element(W + "tblW")!.Attribute(W + "w")?.Value);
    }

    [Theory]
    [InlineData("100%")]
    [InlineData("-1in")]
    [InlineData("0")]
    [InlineData("nonsense")]
    [InlineData("9999999999999999999999999999999999999999in")]
    public void RedistributeColumns_RejectsInvalidWidthsWithoutSaving(string width)
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { table = new[] { new[] { "A", "B" } } });
        var id = fixture.Read("word/document.xml").Descendants(W + "tr").Single().Attribute(Namespaces.W14 + "paraId")!.Value;
        fixture.EditFails("width", new { redistribute_columns = id, width });
    }

    [Fact]
    public void RedistributeColumns_RejectsUnknownMethodWithoutSaving()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { table = new[] { new[] { "A", "B" } } });
        var id = fixture.Read("word/document.xml").Descendants(W + "tr").Single().Attribute(Namespaces.W14 + "paraId")!.Value;
        fixture.EditFails("method", new { redistribute_columns = id, method = "random" });
    }

    [Fact]
    public void RedistributeColumns_UpdatesOmittedColumnWidthsAndRejectsInconsistentSpans()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { table = new[] { new[] { "A", "B", "C" }, new[] { "D", "E", "F" } } });
        fixture.Rewrite("word/document.xml", doc =>
        {
            var row = doc.Descendants(W + "tr").Last();
            row.Elements(W + "tc").First().Remove();
            row.Elements(W + "tc").Last().Remove();
            var trPr = row.Element(W + "trPr");
            if (trPr == null) { trPr = new XElement(W + "trPr"); row.AddFirst(trPr); }
            trPr.Add(new XElement(W + "gridBefore", new XAttribute(W + "val", 1)),
                new XElement(W + "gridAfter", new XAttribute(W + "val", 1)));
        });
        var id = fixture.Read("word/document.xml").Descendants(W + "tr").First().Attribute(Namespaces.W14 + "paraId")!.Value;
        fixture.Edit(new { redistribute_columns = id, method = "equal", width = "6in" });
        var updated = fixture.Read("word/document.xml").Descendants(W + "tr").Last();
        Assert.Equal("2880", updated.Element(W + "trPr")!.Element(W + "wBefore")?.Attribute(W + "w")?.Value);
        Assert.Equal("2880", updated.Element(W + "trPr")!.Element(W + "wAfter")?.Attribute(W + "w")?.Value);
        Assert.Equal("2880", updated.Descendants(W + "tcW").Single().Attribute(W + "w")?.Value);

        fixture.Rewrite("word/document.xml", doc => doc.Descendants(W + "tr").Last().Element(W + "trPr")!.Element(W + "gridAfter")!.Remove());
        fixture.EditFails("spans", new { redistribute_columns = id, width = "5in" });
    }
}
