using System.IO.Compression;
using System.Xml.Linq;

namespace DocuPatch.Tests;

/// <summary>
/// Regressions from the November 2026 review, second batch: built-in style references, PREV after a
/// deletion, numbering IDs, option types, and parts left behind.
/// </summary>
public class EngineReviewRound4Tests
{
    private static readonly XNamespace W = EditFixture.W;

    private static List<string> BodyTexts(EditFixture fixture) =>
        fixture.Read("word/document.xml").Root!.Element(W + "body")!.Elements()
            .Where(e => e.Name == W + "p" || e.Name == W + "tbl")
            .Select(e => e.Name == W + "tbl" ? "[table]" : e.Value).Where(text => text.Length > 0).ToList();

    private static string? StyleOf(XElement paragraph) =>
        paragraph.Element(W + "pPr")?.Element(W + "pStyle")?.Attribute(W + "val")?.Value;

    private static List<XElement> Styles(EditFixture fixture) =>
        fixture.Read("word/styles.xml").Root!.Elements(W + "style").ToList();

    private static void RenameStyle(XDocument styles, string id, string newId)
    {
        // The style keeps its built-in name (w:name); only its ID and the references to it change.
        foreach (var attribute in styles.Descendants().Attributes().Where(a => a.Value == id &&
                     a.Parent!.Name != W + "name" && (a.Name == W + "styleId" || a.Name == W + "val")).ToList())
            attribute.Value = newId;
    }

    // ---- built-in styles ----

    [Fact]
    public void Heading_WhenTheDocumentLacksThatLevel_AddsWordsDefinition()
    {
        using var fixture = new EditFixture();
        fixture.Rewrite("word/styles.xml", xml => xml.Root!.Elements(W + "style")
            .Where(s => s.Attribute(W + "styleId")!.Value is "Heading3" or "Heading3Char").Remove());

        fixture.Edit(new { h3 = "Sub-subsection" });

        Assert.Equal("Heading3", StyleOf(fixture.Paragraph("Sub-subsection")));
        var heading3 = Styles(fixture).Single(s => s.Attribute(W + "styleId")!.Value == "Heading3");
        Assert.Equal("heading 3", heading3.Element(W + "name")!.Attribute(W + "val")!.Value);
        Assert.Equal("2", heading3.Element(W + "pPr")!.Element(W + "outlineLvl")!.Attribute(W + "val")!.Value);
        Assert.DoesNotContain("Undefined Styles", fixture.Explore("styles"));
    }

    [Fact]
    public void Heading_UsesTheDocumentsOwnHeadingStyleWhenItsIdIsLocalized()
    {
        using var fixture = new EditFixture();
        fixture.Rewrite("word/styles.xml", xml =>
        {
            RenameStyle(xml, "Heading1", "berschrift1");
            RenameStyle(xml, "Normal", "Standard");
        });

        fixture.Edit(new { h1 = "Kapitel Eins" }, new { set_header = "default", content = new object[] { new { h1 = "Kopf" } } });

        Assert.Equal("berschrift1", StyleOf(fixture.Paragraph("Kapitel Eins")));
        Assert.DoesNotContain(Styles(fixture), s => s.Attribute(W + "styleId")!.Value == "Heading1");
        Assert.DoesNotContain("Undefined Styles", fixture.Explore("styles"));
    }

    [Fact]
    public void Hyperlink_UsesTheDocumentsOwnHyperlinkStyleInsteadOfAddingASecondOne()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "See [site](https://example.com)" });
        if (Styles(fixture).Any(s => s.Attribute(W + "styleId")!.Value == "Hyperlink"))
            fixture.Rewrite("word/styles.xml", xml => RenameStyle(xml, "Hyperlink", "Lienhypertexte"));
        fixture.Rewrite("word/document.xml", xml => xml.Descendants(W + "rStyle").Attributes(W + "val")
            .Where(a => a.Value == "Hyperlink").ToList().ForEach(a => a.Value = "Lienhypertexte"));

        fixture.Edit(new { p = "And [another](https://example.org)" });

        var named = Styles(fixture).Where(s => s.Element(W + "name")?.Attribute(W + "val")?.Value == "Hyperlink").ToList();
        Assert.Single(named);
        Assert.Equal("Lienhypertexte", named[0].Attribute(W + "styleId")!.Value);
        Assert.All(fixture.Read("word/document.xml").Descendants(W + "rStyle"),
            style => Assert.Equal("Lienhypertexte", style.Attribute(W + "val")!.Value));
    }

    [Fact]
    public void Heading_InAPackageWithoutAStylesPart_CreatesThePartWithTheStyle()
    {
        using var fixture = new EditFixture();
        using (var archive = ZipFile.Open(fixture.Path, ZipArchiveMode.Update))
            archive.GetEntry("word/styles.xml")!.Delete();
        fixture.Rewrite("[Content_Types].xml", xml => xml.Root!.Elements()
            .Where(e => e.Attribute("PartName")?.Value == "/word/styles.xml").Remove());
        fixture.Rewrite("word/_rels/document.xml.rels", xml => xml.Root!.Elements()
            .Where(e => e.Attribute("Target")?.Value == "styles.xml").Remove());

        fixture.Edit(new { h1 = "Title" });

        Assert.True(fixture.HasPart("word/styles.xml"));
        var ids = Styles(fixture).Select(s => s.Attribute(W + "styleId")!.Value).ToList();
        Assert.Contains("Heading1", ids);
        Assert.Contains("Normal", ids);
        Assert.Contains(fixture.Read("word/_rels/document.xml.rels").Root!.Elements(),
            e => e.Attribute("Target")?.Value == "styles.xml");
        Assert.Contains(fixture.Read("[Content_Types].xml").Root!.Elements(),
            e => e.Attribute("PartName")?.Value == "/word/styles.xml");
    }

    // ---- PREV after a deletion ----

    [Fact]
    public void Prev_AfterDeletingTheFirstElement_IsTheStartOfTheDocument()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "P1" }, new { p = "P2" });

        fixture.Edit(new { add_before = "first", p = "A" }, new { delete = "PREV" }, new { add_after = "PREV", p = "B" });

        Assert.Equal("B", BodyTexts(fixture)[0]);
        Assert.Equal(new[] { "B", "P1", "P2" }, BodyTexts(fixture).Where(t => t is "B" or "P1" or "P2"));
    }

    [Fact]
    public void Prev_AfterDeletingTheTableOrRowItNamed_IsTheContentBeforeIt()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "P1" }, new { p = "P2" });
        var p1 = fixture.ParagraphId("P1");
        var table = new[] { new[] { "a", "b" }, new[] { "c", "d" } };

        fixture.Edit(new { add_after = p1, table }, new { delete_table = "PREV" }, new { add_after = "PREV", p = "X" });
        Assert.Equal(new[] { "P1", "X", "P2" }, BodyTexts(fixture));

        fixture.Edit(new { add_after = p1, table }, new { delete_row = "PREV" }, new { add_after = "PREV", p = "Y" });
        Assert.Equal(new[] { "P1", "Y", "[table]", "X", "P2" }, BodyTexts(fixture));
    }

    // ---- numbering IDs ----

    [Fact]
    public void NewList_DoesNotTakeANumIdAParagraphAlreadyReferences()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Dangling para" });
        fixture.Rewrite("word/document.xml", xml =>
        {
            var paragraph = xml.Descendants(W + "p").Single(p => p.Value == "Dangling para");
            paragraph.AddFirst(new XElement(W + "pPr", new XElement(W + "numPr",
                new XElement(W + "ilvl", new XAttribute(W + "val", "0")),
                new XElement(W + "numId", new XAttribute(W + "val", "1")))));
        });

        fixture.Edit(new { bullet = new[] { "b1", "b2" } });

        var numId = fixture.Paragraph("b1").Element(W + "pPr")!.Element(W + "numPr")!.Element(W + "numId")!.Attribute(W + "val")!.Value;
        Assert.NotEqual("1", numId);
        Assert.DoesNotContain("Dangling para", fixture.Explore("lists"));
    }

    // ---- parts left behind ----

    [Fact]
    public void RemovingAHeaderInTheBatchThatAddedItsImage_LeavesNoMediaPart()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { set_header = "default", content = "Header text" });
        var headerParagraph = fixture.Read("word/header1.xml").Descendants(W + "p").First()
            .Attribute(EditFixture.W14 + "paraId")!.Value;
        var image = Path.Combine(Path.GetDirectoryName(fixture.Path)!, "dot.png");
        File.WriteAllBytes(image, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));

        fixture.Edit(new { add_image = headerParagraph, file = image, width = "1in", height = "1in" },
            new { remove_header = "default" });

        using var archive = ZipFile.OpenRead(fixture.Path);
        Assert.DoesNotContain(archive.Entries, entry => entry.FullName.StartsWith("word/media/", StringComparison.Ordinal));
    }

    // ---- change_style reaches every story ----

    [Fact]
    public void ChangeStyle_AlsoChangesFootnoteParagraphs()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Body text" });
        fixture.Edit(new { add_footnote = fixture.ParagraphId("Body text"), text = "A footnote" });
        Assert.Equal("FootnoteText", StyleOf(fixture.Read("word/footnotes.xml").Descendants(W + "p").Last()));

        var result = fixture.Edit(new { change_style = "FootnoteText", to = "Normal" });

        Assert.DoesNotContain("No paragraphs found", result);
        Assert.NotEqual("FootnoteText", StyleOf(fixture.Read("word/footnotes.xml").Descendants(W + "p").Last()));
        fixture.Edit(new { delete_style = "FootnoteText" });
    }

    // ---- conflicting and mistyped options ----

    [Fact]
    public void Edit_WithBothTextAndContent_IsRejected()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Original" });

        fixture.EditFails("content", new { edit = fixture.ParagraphId("Original"), text = "AAA", content = "BBB" });
    }

    [Fact]
    public void OptionsOfTheWrongJsonType_AreInvalidCommandsNotInternalErrors()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Body" }, new { numbered = new[] { "one" } });
        var item = fixture.ParagraphId("one");

        foreach (var command in new object[]
                 {
                     new { bullet = new[] { "a" }, indent_level = "1" },
                     new { edit_section = "document", page_numbers = new { start = "3" } },
                     new { edit_section = "document", line_numbers = new { count_by = "2" } },
                     new { edit_section = "document", line_numbers = new { start = "2" } },
                     new { edit_list_level = item, level_formats = new object[] { new { level = 0, start = "5" } } },
                     new { edit_list_level = item, level_formats = new object[] { new { level = 0, text = 5 } } },
                 })
        {
            var before = File.ReadAllBytes(fixture.Path);
            var response = fixture.TryEdit(command);
            var message = (response.ErrorInfo?.Message ?? "") + response.Result;
            Assert.False(response.Ok, message);
            Assert.DoesNotContain("INTERNAL_ERROR", message);
            Assert.DoesNotContain("DocuPatch bug", message);
            Assert.Equal(before, File.ReadAllBytes(fixture.Path));
        }
    }
}
