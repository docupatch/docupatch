using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Import;
using DocuPatch.Models;
using DocuPatch.Parsing;
using DocuPatch.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

/// <summary>Regressions for the paragraph/text/formatting review findings.</summary>
public class TextReviewFixTests
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace W14 = Namespaces.W14;

    #region Insertion next to cell paragraphs (content controls)

    [Theory]
    [InlineData("row")]
    [InlineData("cell")]
    [InlineData("table")]
    public void AddNextToCellParagraph_StaysInCellWhenTableStructureIsWrappedInContentControl(string wrapped)
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "A", "B" }, new[] { "C", "D" } } });
        f.Rewrite("word/document.xml", doc =>
        {
            var target = wrapped switch
            {
                "row" => doc.Descendants(W + "tr").First(),
                "cell" => doc.Descendants(W + "tc").First(),
                _ => doc.Descendants(W + "tbl").First()
            };
            WrapInContentControl(target);
        });
        var cellParagraphId = f.Read().Descendants(W + "tc").First().Element(W + "p")!.Attribute(W14 + "paraId")!.Value;

        f.Apply(new { p = "Added paragraph", after = cellParagraphId },
            new { h2 = "Added heading", before = cellParagraphId },
            new { bullet = new[] { "Added item" }, after = cellParagraphId });

        var doc = f.Read();
        foreach (var text in new[] { "Added paragraph", "Added heading", "Added item" })
        {
            var paragraph = doc.Descendants(W + "p").Single(p => TextOf(p) == text);
            Assert.Equal(W + "tc", paragraph.Parent!.Name);
            Assert.Same(doc.Descendants(W + "tc").First(), paragraph.Parent);
        }
        Assert.Empty(doc.Descendants(W + "tbl").Elements(W + "p"));
        Assert.Empty(doc.Descendants(W + "tr").Elements(W + "p"));
    }

    [Fact]
    public void AddNextToParagraphInBlockContentControl_StillInsertsOutsideTheControl()
    {
        using var f = new Fixture();
        f.Rewrite("word/document.xml", doc => WrapInContentControl(doc.Descendants(W + "p").First()));
        f.Apply(new { p = "Outside", after = f.FirstId });
        var paragraph = f.Read().Descendants(W + "p").Single(p => TextOf(p) == "Outside");
        Assert.Equal(W + "body", paragraph.Parent!.Name);
        Assert.Equal(W + "sdt", paragraph.ElementsBeforeSelf().Last().Name);
    }

    #endregion

    #region Deleting a cell's final paragraph

    [Fact]
    public void DeleteOnlyCellParagraph_IsRejectedWithoutSaving()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "Only" } } });
        var id = f.Read().Descendants(W + "tc").Single().Element(W + "p")!.Attribute(W14 + "paraId")!.Value;
        var failure = f.EditFails(new { delete = id });
        Assert.Contains("table cell", failure);
        Assert.Contains("Only", TextOf(f.Read().Descendants(W + "tc").Single()));
        // The suggested alternative empties the cell while keeping its paragraph.
        f.Apply(new { edit = id, text = "" });
        Assert.Equal("", TextOf(f.Read().Descendants(W + "tc").Single()));
        Assert.Single(f.Read().Descendants(W + "tc").Single().Elements(W + "p"));
    }

    [Fact]
    public void DeleteFinalCellParagraphAfterNestedTable_IsRejected_ButOtherCellParagraphsDelete()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "First" } } });
        f.Rewrite("word/document.xml", doc =>
        {
            var cell = doc.Descendants(W + "tc").Single();
            cell.Add(
                new XElement(W + "tbl", new XElement(W + "tblPr"),
                    new XElement(W + "tblGrid", new XElement(W + "gridCol", new XAttribute(W + "w", 1000))),
                    new XElement(W + "tr", new XAttribute(W14 + "paraId", "6A000001"),
                        new XElement(W + "tc", new XElement(W + "tcPr"),
                            new XElement(W + "p", new XAttribute(W14 + "paraId", "6A000002"),
                                new XElement(W + "r", new XElement(W + "t", "Nested")))))),
                new XElement(W + "p", new XAttribute(W14 + "paraId", "6A000003"),
                    new XElement(W + "r", new XElement(W + "t", "Last"))),
                new XElement(W + "p", new XAttribute(W14 + "paraId", "6A000004"),
                    new XElement(W + "r", new XElement(W + "t", "Extra"))));
        });

        // [p, tbl, p, p]: the final paragraph can go because another paragraph then ends the cell.
        f.Apply(new { delete = "6A000004" });
        // [p, tbl, p]: deleting the final paragraph would leave the cell ending with a table.
        Assert.Contains("must end with a paragraph", f.EditFails(new { delete = "6A000003" }));
        var firstId = f.Read().Descendants(W + "tc").First().Element(W + "p")!.Attribute(W14 + "paraId")!.Value;
        f.Apply(new { delete = firstId });
        Assert.Equal(W + "p", f.Read().Descendants(W + "tc").First().Elements().Last().Name);
    }

    #endregion

    #region Tab markers

    [Theory]
    [InlineData("See [Table 3] below")]
    [InlineData("[Table: Results]")]
    [InlineData("[Tabulated] data")]
    [InlineData("[TABLE]")]
    public void BracketTextStartingWithTab_IsLiteral(string text)
    {
        var runs = MarkdownParser.Parse(text);
        Assert.All(runs, run => Assert.Null(run.TabType));
        Assert.Equal(text, string.Concat(runs.Select(run => run.Text)));
    }

    [Theory]
    [InlineData("[TAB]", "tab")]
    [InlineData("[tab]", "tab")]
    [InlineData("[TAB:center]", "ptab:center")]
    [InlineData("[Tab:Right]", "ptab:right")]
    [InlineData("[TAB:left]", "ptab:left")]
    public void ExactTabMarkers_AreTabs(string text, string expected)
    {
        Assert.Equal(expected, Assert.Single(MarkdownParser.Parse(text)).TabType);
    }

    [Fact]
    public void UnknownTabAlignment_IsRejected()
    {
        var error = Assert.Throws<InvalidCommandException>(() => MarkdownParser.Parse("A[TAB:middle]B"));
        Assert.Contains("[TAB:center]", error.Message);

        using var f = new Fixture();
        f.EditFails(new { p = "A[TAB:middle]B" });
        f.Apply(new { p = "[Table: Results]" });
        Assert.Empty(f.Read().Descendants(W + "ptab"));
        Assert.Contains(f.Read().Descendants(W + "p"), p => TextOf(p) == "[Table: Results]");
    }

    #endregion

    #region Markdown inline literals and escapes

    [Theory]
    [InlineData("Terms apply*", "Terms apply*")]
    [InlineData("5 * 3 * 2", "5 * 3 * 2")]
    [InlineData("**unclosed bold", "**unclosed bold")]
    [InlineData("a ~~ b", "a ~~ b")]
    [InlineData(@"\*not italic\*", "*not italic*")]
    [InlineData(@"\*\*not bold\*\*", "**not bold**")]
    [InlineData(@"C:\temp\new", @"C:\temp\new")]
    [InlineData(@"one \\ two", @"one \\ two")] // backslashes are not escapable, so UNC paths survive
    [InlineData(@"\\server\share", @"\\server\share")]
    [InlineData(@"\[TAB\] and \~~x\~~", "[TAB] and ~~x~~")]
    public void UnpairedOrEscapedMarkers_StayLiteral(string markdown, string expected)
    {
        var runs = MarkdownParser.Parse(markdown);
        Assert.Equal(expected, string.Concat(runs.Select(run => run.Text)));
        Assert.All(runs, run =>
        {
            Assert.False(run.Bold);
            Assert.False(run.Italic);
            Assert.False(run.Strike);
            Assert.Null(run.TabType);
        });
    }

    [Fact]
    public void PairedMarkers_StillFormat()
    {
        var runs = MarkdownParser.Parse("**bold** and *it* plus ~~gone~~ and ***both***");
        Assert.Contains(runs, run => run.Text == "bold" && run.Bold && !run.Italic);
        Assert.Contains(runs, run => run.Text == "it" && run.Italic && !run.Bold);
        Assert.Contains(runs, run => run.Text == "gone" && run.Strike);
        Assert.Contains(runs, run => run.Text == "both" && run.Bold && run.Italic);
        Assert.Equal("bold and it plus gone and both", string.Concat(runs.Select(run => run.Text)));
    }

    [Fact]
    public void LinkUrls_KeepBalancedParentheses()
    {
        var link = Assert.Single(MarkdownParser.Parse("[x](https://en.wikipedia.org/wiki/Foo_(bar))"));
        Assert.Equal("x", link.Text);
        Assert.Equal("https://en.wikipedia.org/wiki/Foo_(bar)", link.Hyperlink);

        var runs = MarkdownParser.Parse("See [docs](https://example.com/a) (details).");
        Assert.Equal("https://example.com/a", runs.Single(run => run.Hyperlink != null).Hyperlink);
        Assert.Equal("See docs (details).", string.Concat(runs.Select(run => run.Text)));
    }

    [Fact]
    public void EscapedFieldBraces_AreLiteralWhileFieldsStillExpand()
    {
        using var f = new Fixture();
        f.Apply(new { p = @"Literal \{PAGE\} and field {PAGE}" });
        var paragraph = f.Read().Descendants(W + "p").Single(p => p.Descendants(W + "instrText").Any());
        Assert.Single(paragraph.Descendants(W + "instrText"));
        Assert.Contains("Literal {PAGE} and field ", TextOf(paragraph));
    }

    [Fact]
    public void TableCellBackslashes_MatchParagraphRules()
    {
        var table = MarkdownBlockParser.Parse("| Path | Value |\n| --- | --- |\n| C:\\temp | a \\| b |\n").Single();
        Assert.Equal(new[] { "C:\\temp", "a \\| b" }, table.Rows[1]);
        Assert.Equal("C:\\temp", string.Concat(MarkdownParser.Parse(table.Rows[1][0]).Select(r => r.Text)));
        Assert.Equal("a | b", string.Concat(MarkdownParser.Parse(table.Rows[1][1]).Select(r => r.Text)));

        using var f = new Fixture();
        var markdown = f.WriteFile("cells.md", "Folder C:\\temp\n\n| Path | Value |\n| --- | --- |\n| C:\\temp | a \\| b |\n\nUse \\` literally\n");
        f.Apply(new { import_markdown = markdown });
        var doc = f.Read();
        var cells = doc.Descendants(W + "tc").Select(TextOf).ToList();
        Assert.Contains("C:\\temp", cells);
        Assert.Contains("a | b", cells);
        Assert.Contains(doc.Descendants(W + "p"), p => TextOf(p) == "Folder C:\\temp");
        Assert.Contains(doc.Descendants(W + "p"), p => TextOf(p) == "Use ` literally");
    }

    [Theory]
    [InlineData("## Learning C#", "Learning C#")]
    [InlineData("## Title ##", "Title")]
    [InlineData("# F# and C# #", "F# and C#")]
    public void HeadingClosingSequence_RequiresPrecedingSpace(string line, string expected)
    {
        Assert.Equal(expected, MarkdownBlockParser.Parse(line).Single().Text);
    }

    #endregion

    #region Schema-valid values

    [Theory]
    [InlineData("darkBlue", "darkBlue")]
    [InlineData("DARKBLUE", "darkBlue")]
    [InlineData("lightgray", "lightGray")]
    [InlineData("Yellow", "yellow")]
    public void Highlight_UsesCanonicalSpellingOnEditAndAdd(string input, string expected)
    {
        using var f = new Fixture();
        f.Apply(new { p = "Existing" });
        f.Apply(new { edit = f.IdOf("Existing"), highlight = input }, new { p = "Added", highlight = input });
        var values = f.Read().Descendants(W + "r").Descendants(W + "highlight").Select(h => h.Attribute(W + "val")?.Value).ToList();
        Assert.Equal(2, values.Count);
        Assert.All(values, value => Assert.Equal(expected, value));
    }

    [Theory]
    [InlineData("atleast", "atLeast")]
    [InlineData("EXACT", "exact")]
    [InlineData("Auto", "auto")]
    public void LineRule_UsesCanonicalSpelling(string input, string expected)
    {
        using var f = new Fixture();
        f.Apply(new { edit = f.FirstId, spacing = new { line = 14, line_rule = input } });
        Assert.Equal(expected, f.Read().Descendants(W + "spacing").Single().Attribute(W + "lineRule")?.Value);
        f.EditFails(new { edit = f.FirstId, spacing = new { line = 14, line_rule = "sometimes" } });
    }

    [Theory]
    [InlineData(11.25, "23")]
    [InlineData(10.5, "21")]
    [InlineData(10.75, "22")]
    [InlineData(12, "24")]
    public void FontSize_IsAnIntegerHalfPointCountOnEditAndAdd(double size, string expected)
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            using var f = new Fixture();
            f.Apply(new { p = "Existing" });
            f.Apply(new { edit = f.IdOf("Existing"), font_size = size }, new { p = "Added", font_size = size });
            var values = f.Read().Descendants(W + "r").Descendants(W + "sz").Select(sz => sz.Attribute(W + "val")?.Value).ToList();
            Assert.Equal(2, values.Count);
            Assert.All(values, value => Assert.Equal(expected, value));
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    [InlineData(5000)]
    public void InvalidFontSize_IsRejected(double size)
    {
        using var f = new Fixture();
        f.EditFails(new { edit = f.FirstId, font_size = size });
        f.EditFails(new { p = "Added", font_size = size });
    }

    [Theory]
    [InlineData("color", "red")]
    [InlineData("highlight", "purple")]
    [InlineData("underline", "squiggly")]
    public void AddPath_ValidatesRunValuesLikeEdit(string property, string value)
    {
        using var f = new Fixture();
        f.EditFails(new Dictionary<string, object> { ["p"] = "Added", [property] = value });
        f.EditFails(new Dictionary<string, object> { ["edit"] = f.FirstId, [property] = value });
    }

    [Fact]
    public void AddPath_CanonicalizesUnderlineAndColor()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Added", underline = "DOUBLE", color = "#ff0000" });
        var rPr = f.Read().Descendants(W + "p").Single(p => TextOf(p) == "Added").Descendants(W + "rPr").Single();
        Assert.Equal("double", rPr.Element(W + "u")?.Attribute(W + "val")?.Value);
        Assert.Equal("FF0000", rPr.Element(W + "color")?.Attribute(W + "val")?.Value);
    }

    #endregion

    #region Toggle semantics

    [Fact]
    public void ToggleTrue_TurnsOnExistingExplicitlyOffProperty()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Toggle me" });
        var id = f.IdOf("Toggle me");
        f.Rewrite("word/document.xml", doc =>
        {
            var run = doc.Descendants(W + "p").Single(p => TextOf(p) == "Toggle me").Descendants(W + "r").Single();
            run.AddFirst(new XElement(W + "rPr",
                new[] { "b", "i", "caps", "smallCaps", "strike", "dstrike" }
                    .Select(name => new XElement(W + name, new XAttribute(W + "val", "0")))));
        });
        f.Apply(new { edit = id, bold = true, italic = true, all_caps = true, small_caps = true, strike = true });
        var rPr = f.Read().Descendants(W + "p").Single(p => TextOf(p) == "Toggle me").Descendants(W + "r").Descendants(W + "rPr").Single();
        foreach (var name in new[] { "b", "i", "caps", "smallCaps", "strike" })
            Assert.Null(rPr.Element(W + name)!.Attribute(W + "val"));
        f.Apply(new { edit = id, double_strike = true });
        rPr = f.Read().Descendants(W + "p").Single(p => TextOf(p) == "Toggle me").Descendants(W + "r").Descendants(W + "rPr").Single();
        Assert.Null(rPr.Element(W + "dstrike")!.Attribute(W + "val"));
    }

    [Fact]
    public void ToggleFalse_OverridesStyleInheritedValueAndOnlyRemovesWhenNotInherited()
    {
        using var f = new Fixture();
        f.Rewrite("word/styles.xml", styles => styles.Root!.Add(
            new XElement(W + "style", new XAttribute(W + "type", "paragraph"), new XAttribute(W + "styleId", "StrongBase"),
                new XElement(W + "name", new XAttribute(W + "val", "Strong Base")),
                new XElement(W + "pPr", new XElement(W + "keepNext")),
                new XElement(W + "rPr", new XElement(W + "b"), new XElement(W + "caps"))),
            new XElement(W + "style", new XAttribute(W + "type", "paragraph"), new XAttribute(W + "styleId", "StrongDerived"),
                new XElement(W + "name", new XAttribute(W + "val", "Strong Derived")),
                new XElement(W + "basedOn", new XAttribute(W + "val", "StrongBase"))),
            // basedOn cycle must not hang resolution
            new XElement(W + "style", new XAttribute(W + "type", "paragraph"), new XAttribute(W + "styleId", "CycleA"),
                new XElement(W + "name", new XAttribute(W + "val", "Cycle A")),
                new XElement(W + "basedOn", new XAttribute(W + "val", "CycleB"))),
            new XElement(W + "style", new XAttribute(W + "type", "paragraph"), new XAttribute(W + "styleId", "CycleB"),
                new XElement(W + "name", new XAttribute(W + "val", "Cycle B")),
                new XElement(W + "basedOn", new XAttribute(W + "val", "CycleA")))));
        f.Apply(new { p = "Styled", style = "StrongDerived", bold = true }, new { p = "Plain", bold = true },
            new { p = "Cyclic", style = "CycleA", bold = true });

        f.Apply(new { edit = f.IdOf("Styled"), bold = false, all_caps = false, keep_with_next = false },
            new { edit = f.IdOf("Plain"), bold = false, keep_with_next = false },
            new { edit = f.IdOf("Cyclic"), bold = false });

        var doc = f.Read();
        var styled = doc.Descendants(W + "p").Single(p => TextOf(p) == "Styled");
        Assert.Equal("0", styled.Descendants(W + "r").Single().Element(W + "rPr")!.Element(W + "b")!.Attribute(W + "val")?.Value);
        Assert.Equal("0", styled.Descendants(W + "r").Single().Element(W + "rPr")!.Element(W + "caps")!.Attribute(W + "val")?.Value);
        Assert.Equal("0", styled.Element(W + "pPr")!.Element(W + "keepNext")!.Attribute(W + "val")?.Value);

        var plain = doc.Descendants(W + "p").Single(p => TextOf(p) == "Plain");
        Assert.Empty(plain.Descendants(W + "b"));
        Assert.Empty(plain.Descendants(W + "keepNext"));
        Assert.Empty(doc.Descendants(W + "p").Single(p => TextOf(p) == "Cyclic").Descendants(W + "b"));
    }

    #endregion

    #region Mismatched edit options

    [Theory]
    [InlineData("{\"find\":\"First\",\"with\":\"Second\"}", "replace_with")]
    [InlineData("{\"replace\":\"First\",\"replace_with\":\"Second\"}", "'with'")]
    [InlineData("{\"insert\":\"x\"}", "'at'")]
    [InlineData("{\"at\":\"start\"}", "insert")]
    [InlineData("{\"text\":\"New\",\"insert\":\"x\",\"at\":\"start\"}", "only one")]
    public void MismatchedEditOptions_FailInsteadOfReportingSuccess(string options, string expected)
    {
        using var f = new Fixture();
        f.Apply(new { p = "First words" });
        var command = JsonSerializer.Deserialize<Dictionary<string, object>>(options)!;
        command["edit"] = f.IdOf("First words");
        Assert.Contains(expected, f.EditFails(command));
    }

    #endregion

    #region Invariant number parsing

    [Fact]
    public void TabAndBorderSizes_ParseInvariantlyUnderGermanCulture()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            using var f = new Fixture();
            f.Apply(new
            {
                edit = f.FirstId,
                tabs = new[] { new { pos = "1.5in", type = "right" } },
                borders = new { bottom = new { style = "single", width = "1.5pt", space = "2.5pt" } }
            });
            var pPr = f.Read().Descendants(W + "pPr").First();
            Assert.Equal("2160", pPr.Element(W + "tabs")!.Element(W + "tab")!.Attribute(W + "pos")?.Value);
            Assert.Equal("12", pPr.Element(W + "pBdr")!.Element(W + "bottom")!.Attribute(W + "sz")?.Value);
            Assert.Equal("2", pPr.Element(W + "pBdr")!.Element(W + "bottom")!.Attribute(W + "space")?.Value);
            f.EditFails(new { edit = f.FirstId, tabs = new[] { new { pos = "1,5in" } } });
            f.EditFails(new { edit = f.FirstId, borders = new { bottom = new { width = "thin" } } });
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    #endregion

    #region Schema order

    [Fact]
    public void ParagraphPropertiesAndRunProperties_AreInsertedInSchemaOrder()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Ordered" });
        var id = f.IdOf("Ordered");
        f.Rewrite("word/document.xml", doc =>
        {
            var paragraph = doc.Descendants(W + "p").Single(p => TextOf(p) == "Ordered");
            // Existing trailing children: paragraph-mark rPr in pPr, and late run properties.
            paragraph.AddFirst(new XElement(W + "pPr", new XElement(W + "rPr", new XElement(W + "b"))));
            paragraph.Descendants(W + "r").Single().AddFirst(new XElement(W + "rPr",
                new XElement(W + "lang", new XAttribute(W + "val", "en-US"))));
        });
        f.Apply(new
        {
            edit = id, alignment = "center", style = "Normal", keep_with_next = true, widow_control = false,
            spacing = new { before = 6 }, indent = new { left = 0.5 }, tabs = new[] { new { pos = "1in" } },
            shading = "#EEEEEE", borders = new { bottom = "single" },
            bold = true, italic = true, color = "#112233", font_size = 13, highlight = "yellow", underline = "single",
            font = "Arial", text_shading = "#DDDDDD", superscript = true, all_caps = true
        });
        var paragraph = f.Read().Descendants(W + "p").Single(p => TextOf(p) == "Ordered");
        AssertSchemaOrder(paragraph.Element(W + "pPr")!, OoxmlOrder.ParagraphProperties);
        AssertSchemaOrder(paragraph.Descendants(W + "r").Single().Element(W + "rPr")!, OoxmlOrder.RunProperties);
        Assert.Equal("lang", paragraph.Descendants(W + "r").Single().Element(W + "rPr")!.Elements().Last().Name.LocalName);
        Assert.Equal("rPr", paragraph.Element(W + "pPr")!.Elements().Last().Name.LocalName);

        f.Apply(new { p = "[Linked](https://example.com) text", bold = true, italic = true, strike = true, underline = "double",
            color = "#445566", highlight = "green", font = "Arial", font_size = 9, superscript = true,
            alignment = "right", keep_with_next = true, spacing = new { after = 4 }, style = "Normal" });
        var added = f.Read().Descendants(W + "p").Single(p => TextOf(p) == "Linked text");
        AssertSchemaOrder(added.Element(W + "pPr")!, OoxmlOrder.ParagraphProperties);
        foreach (var rPr in added.Descendants(W + "rPr"))
            AssertSchemaOrder(rPr, OoxmlOrder.RunProperties);
        Assert.Equal("rStyle", added.Descendants(W + "hyperlink").Single().Descendants(W + "rPr").Single().Elements().First().Name.LocalName);
    }

    #endregion

    #region Note-mark insertion

    [Theory]
    [InlineData("footnote")]
    [InlineData("endnote")]
    public void InsertAtStartOfNoteParagraph_GoesAfterTheNoteMark(string kind)
    {
        using var f = new Fixture();
        f.Apply(new Dictionary<string, object> { [$"add_{kind}"] = f.FirstId, ["text"] = "Note body" });
        var part = $"word/{kind}s.xml";
        var noteParagraph = f.Read(part).Descendants(W + "p").Single(p => p.Descendants(W + $"{kind}Ref").Any());
        f.Apply(new { edit = noteParagraph.Attribute(W14 + "paraId")!.Value, insert = "Start:", at = "start" });

        var runs = f.Read(part).Descendants(W + "p").Single(p => p.Descendants(W + $"{kind}Ref").Any())
            .Elements(W + "r").ToList();
        var markIndex = runs.FindIndex(r => r.Element(W + $"{kind}Ref") != null);
        var insertedIndex = runs.FindIndex(r => r.Element(W + "t")?.Value == "Start:");
        Assert.True(markIndex >= 0 && insertedIndex > markIndex, "inserted text must follow the note mark");
    }

    #endregion

    #region Invalid XML characters

    [Theory]
    [InlineData("p")]
    [InlineData("edit")]
    [InlineData("insert")]
    [InlineData("replace")]
    [InlineData("watermark")]
    [InlineData("metadata")]
    public void ControlCharacters_AreRejectedWithClearError(string operation)
    {
        using var f = new Fixture();
        object command = operation switch
        {
            "p" => new { p = "bad\u000Bchar" },
            "watermark" => new { set_watermark = "DRA\u0001FT" },
            "metadata" => new { set_metadata = new { title = "Bad\u0007title" } },
            "edit" => new { edit = f.FirstId, text = "bad\u0001char" },
            "insert" => new { edit = f.FirstId, insert = "bad\u0002", at = "end" },
            _ => new { edit = f.FirstId, find = "x", replace_with = "bad\u001F" }
        };
        if (operation == "replace") f.Apply(new { edit = f.FirstId, text = "x marks" });
        Assert.Contains("cannot be stored", f.EditFails(command));
    }

    [Fact]
    public void LoneSurrogatesAndSplitPairs_AreRejected()
    {
        Assert.Throws<InvalidCommandException>(() => RunBuilder.ValidateText("a\uD800b", "Text"));
        Assert.Throws<InvalidCommandException>(() => RunBuilder.ValidateText("a\uDC00", "Text"));
        RunBuilder.ValidateText("tab\tnew\nline \U0001F600", "Text");

        XElement Paragraph() => new(W + "p", new XElement(W + "r", new XElement(W + "t", "a\U0001F600b")));
        Assert.Throws<InvalidCommandException>(() => ParagraphTextEditor.Insert(Paragraph(), "x", "2"));
        Assert.Throws<InvalidCommandException>(() => ParagraphTextEditor.Insert(Paragraph(), "\uD800", "1"));
        Assert.Throws<InvalidCommandException>(() => ParagraphTextEditor.Replace(Paragraph(), "\uD83D", "x"));
        var paragraph = Paragraph();
        ParagraphTextEditor.Insert(paragraph, "x", "3");
        Assert.Equal("a\U0001F600xb", TextOf(paragraph));
    }

    #endregion

    #region Background display setting

    [Fact]
    public void SetBackground_EnablesAndRemovesDisplayBackgroundShape()
    {
        using var f = new Fixture();
        f.Apply(new { set_background = "#FFF2CC" });
        var settings = f.Read("word/settings.xml").Root!;
        Assert.Single(settings.Elements(W + "displayBackgroundShape"));
        AssertSchemaOrder(settings, OoxmlOrder.Settings);

        f.Apply(new { set_background = "#DDEEFF" });
        Assert.Single(f.Read("word/settings.xml").Root!.Elements(W + "displayBackgroundShape"));

        f.Apply(new { set_background = false });
        Assert.Empty(f.Read("word/settings.xml").Root!.Elements(W + "displayBackgroundShape"));
        Assert.Empty(f.Read().Root!.Elements(W + "background"));
    }

    #endregion

    #region Helpers

    private static void WrapInContentControl(XElement element)
    {
        var sdt = new XElement(W + "sdt", new XElement(W + "sdtPr"), new XElement(W + "sdtContent"));
        element.ReplaceWith(sdt);
        sdt.Element(W + "sdtContent")!.Add(element);
    }

    private static string TextOf(XElement element) => string.Concat(element.Descendants(W + "t").Select(t => t.Value));

    private static void AssertSchemaOrder(XElement parent, IReadOnlyList<string> order)
    {
        var indexes = parent.Elements().Select(e => OoxmlOrder.IndexOf(e.Name, order)).Where(i => i >= 0).ToList();
        Assert.True(indexes.SequenceEqual(indexes.OrderBy(i => i)),
            $"Children of {parent.Name.LocalName} are out of schema order: {string.Join(", ", parent.Elements().Select(e => e.Name.LocalName))}");
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "docupatch-text-" + Guid.NewGuid().ToString("N"));
        private readonly ServiceProvider services = Program.BuildDirectServices();
        public string FilePath { get; }
        public string FirstId => Read().Descendants(W + "p").First().Attribute(W14 + "paraId")!.Value;

        public Fixture()
        {
            Directory.CreateDirectory(directory);
            FilePath = Path.Combine(directory, "test.docx");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), FilePath);
        }

        public string IdOf(string text) => Read().Descendants(W + "p")
            .Single(p => TextOf(p) == text).Attribute(W14 + "paraId")!.Value;

        public string WriteFile(string name, string content)
        {
            var path = Path.Combine(directory, name);
            File.WriteAllText(path, content);
            return path;
        }

        public EditResult Edit(params object[] commands) => services.GetRequiredService<EditTool>()
            .EditWithResult(FilePath, JsonSerializer.SerializeToElement(commands));

        public void Apply(params object[] commands)
        {
            var result = Edit(commands);
            Assert.True(result.Saved, result.ToMarkdown());
        }

        /// <summary>Asserts the batch fails as an invalid command without saving; returns the error text.</summary>
        public string EditFails(params object[] commands)
        {
            var before = File.ReadAllBytes(FilePath);
            var result = Edit(commands);
            Assert.False(result.Saved, result.ToMarkdown());
            var failure = Assert.Single(result.Failed);
            Assert.Equal("INVALID_COMMAND", failure.ErrorCode);
            Assert.Equal(before, File.ReadAllBytes(FilePath));
            return failure.Error + " " + failure.Suggestion;
        }

        public XDocument Read(string part = "word/document.xml")
        {
            using var archive = ZipFile.OpenRead(FilePath);
            using var stream = archive.GetEntry(part)!.Open();
            return XDocument.Load(stream);
        }

        public void Rewrite(string part, Action<XDocument> change)
        {
            var doc = Read(part);
            change(doc);
            using var archive = ZipFile.Open(FilePath, ZipArchiveMode.Update);
            archive.GetEntry(part)!.Delete();
            using var stream = archive.CreateEntry(part).Open();
            doc.Save(stream);
        }

        public void Dispose()
        {
            services.Dispose();
            Directory.Delete(directory, true);
        }
    }

    #endregion
}
