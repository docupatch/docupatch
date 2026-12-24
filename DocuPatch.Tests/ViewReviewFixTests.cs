using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Models;
using DocuPatch.Tools;
using DocuPatch.Views;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

/// <summary>Regression tests for the explore-view review fixes (content controls, revisions, headers, text, fields, styles).</summary>
public class ViewReviewFixTests
{
    private const string Ns =
        "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" " +
        "xmlns:w14=\"http://schemas.microsoft.com/office/word/2010/wordml\" " +
        "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" " +
        "xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\" " +
        "xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\" " +
        "xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" " +
        "xmlns:pic=\"http://schemas.openxmlformats.org/drawingml/2006/picture\" " +
        "xmlns:wps=\"http://schemas.microsoft.com/office/word/2010/wordprocessingShape\" " +
        "xmlns:v=\"urn:schemas-microsoft-com:vml\" " +
        "xmlns:m=\"http://schemas.openxmlformats.org/officeDocument/2006/math\"";

    private const string NumPr = "<w:numPr><w:ilvl w:val=\"0\"/><w:numId w:val=\"1\"/></w:numPr>";
    private const string FinalSectPr = "<w:sectPr><w:pgSz w:w=\"12240\" w:h=\"15840\"/><w:pgMar w:top=\"1440\" w:right=\"1440\" w:bottom=\"1440\" w:left=\"1440\" w:header=\"720\" w:footer=\"720\" w:gutter=\"0\"/></w:sectPr>";

    private static string P(string id, string content = "", string pPr = "") =>
        $"<w:p w14:paraId=\"{id}\" w14:textId=\"77777777\">{(pPr.Length > 0 ? $"<w:pPr>{pPr}</w:pPr>" : "")}{content}</w:p>";

    private static string R(string text) => $"<w:r><w:t xml:space=\"preserve\">{text}</w:t></w:r>";

    private static string Field(string instruction, params string[] result) =>
        "<w:r><w:fldChar w:fldCharType=\"begin\"/></w:r>" +
        $"<w:r><w:instrText xml:space=\"preserve\">{instruction}</w:instrText></w:r>" +
        "<w:r><w:fldChar w:fldCharType=\"separate\"/></w:r>" +
        string.Concat(result.Select(R)) +
        "<w:r><w:fldChar w:fldCharType=\"end\"/></w:r>";

    private static string Table(string rows, int columns = 1) =>
        $"<w:tbl><w:tblPr><w:tblW w:w=\"0\" w:type=\"auto\"/></w:tblPr><w:tblGrid>{string.Concat(Enumerable.Repeat("<w:gridCol w:w=\"2000\"/>", columns))}</w:tblGrid>{rows}</w:tbl>";

    private static string Row(string id, params string[] cells) =>
        $"<w:tr w14:paraId=\"{id}\" w14:textId=\"77777777\">{string.Concat(cells.Select(c => $"<w:tc><w:tcPr><w:tcW w:w=\"2000\" w:type=\"dxa\"/></w:tcPr>{c}</w:tc>"))}</w:tr>";

    private static string InlineImage(string name) =>
        "<w:r><w:drawing><wp:inline><wp:extent cx=\"914400\" cy=\"914400\"/>" +
        $"<wp:docPr id=\"7\" name=\"{name}\"/><a:graphic><a:graphicData uri=\"http://schemas.openxmlformats.org/drawingml/2006/picture\">" +
        "<pic:pic><pic:blipFill><a:blip r:embed=\"rIdMissingImage\"/></pic:blipFill></pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r>";

    private static int Count(string text, string value) => Regex.Matches(text, Regex.Escape(value)).Count;

    [Fact]
    public void FullAndTargets_IncludeBodyAndFooterContentControls()
    {
        using var doc = new TestDocument(
            "<w:sdt><w:sdtPr><w:docPartObj><w:docPartGallery w:val=\"Table of Contents\"/></w:docPartObj></w:sdtPr><w:sdtContent>" +
            P("10000001", R("Contents")) + P("10000002", R("Chapter entry")) +
            "</w:sdtContent></w:sdt>" +
            P("10000003", R("Body text")) +
            "<w:sectPr><w:footerReference w:type=\"default\" r:id=\"rIdFooter1\"/><w:pgSz w:w=\"12240\" w:h=\"15840\"/></w:sectPr>",
            parts: new[]
            {
                ("rIdFooter1", "footer",
                    "<w:sdt><w:sdtContent>" + P("20000001", R("Page ") + Field(" PAGE ", "1") + R(" of ") + Field(" NUMPAGES ", "3")) + "</w:sdtContent></w:sdt>")
            });

        var full = doc.Explore("full");
        Assert.Contains("[10000001|", full);
        Assert.Contains("Chapter entry", full);
        Assert.Contains("[20000001|", full);
        Assert.Contains("Page [FIELD:PAGE] of [FIELD:NUMPAGES]", full);

        var targets = doc.Explore("targets");
        Assert.Contains("10000001", targets);
        Assert.Contains("10000002", targets);
        Assert.Contains("20000001", targets);

        var outline = doc.Explore("outline");
        Assert.Contains("[10000002]", outline);
    }

    [Fact]
    public void TrackedChanges_CurrentViewAppliesStructuralDeletionsAndStaysReadOnly()
    {
        var deletedMark = "<w:rPr><w:del w:id=\"91\" w:author=\"A\" w:date=\"2024-01-01T00:00:00Z\"/></w:rPr>";
        using var doc = new TestDocument(
            P("30000001", R("Item one"), NumPr) +
            P("30000002", R("Item two"), NumPr) +
            P("30000003", "<w:del w:id=\"90\" w:author=\"A\" w:date=\"2024-01-01T00:00:00Z\"><w:r><w:delText>Removed item</w:delText></w:r></w:del>", NumPr + deletedMark) +
            P("30000004", R("Item three"), NumPr) +
            P("30000005", R("Hello "), deletedMark) +
            P("30000006", R("world")) +
            Table(
                Row("30000007", P("30000008", R("Kept cell")),
                    $"<w:p w14:paraId=\"30000009\" w14:textId=\"77777777\">{R("CellToDelete")}</w:p>".Replace("<w:p ", "<w:p ")) +
                "<w:tr w14:paraId=\"3000000A\" w14:textId=\"77777777\"><w:trPr><w:del w:id=\"92\" w:author=\"A\" w:date=\"2024-01-01T00:00:00Z\"/></w:trPr>" +
                $"<w:tc>{P("3000000B", R("Gone row"))}</w:tc><w:tc>{P("3000000C")}</w:tc></w:tr>", 2) +
            P("3000000D") + FinalSectPr,
            numbering: "<w:abstractNum w:abstractNumId=\"1\"><w:lvl w:ilvl=\"0\"><w:start w:val=\"1\"/><w:numFmt w:val=\"decimal\"/><w:lvlText w:val=\"%1.\"/></w:lvl></w:abstractNum><w:num w:numId=\"1\"><w:abstractNumId w:val=\"1\"/></w:num>",
            rewriteDocument: document =>
            {
                // Mark the second cell of the first row as a tracked cell deletion.
                var cell = document.Descendants(Namespaces.W + "tc").ElementAt(1);
                cell.Element(Namespaces.W + "tcPr")!.Add(new XElement(Namespaces.W + "cellDel",
                    new XAttribute(Namespaces.W + "id", "93"), new XAttribute(Namespaces.W + "author", "A")));
            });

        var full = doc.Explore("full");
        Assert.Contains("all changes accepted", full);
        Assert.DoesNotContain("30000003", full);
        Assert.DoesNotContain("Removed item", full);
        Assert.Contains("3. [30000004|", full);
        Assert.Contains("[30000006|Normal] Hello world", full);
        Assert.DoesNotContain("30000005", full);
        Assert.DoesNotContain("Gone row", full);
        Assert.DoesNotContain("CellToDelete", full);
        Assert.DoesNotContain("Cell [1]", full);

        using var services = Program.BuildDirectServices();
        var edit = services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(new
        {
            tool = "edit", @params = new { source = doc.Path, commands = new[] { new { p = "Attempted edit" } } }
        }));
        Assert.False(edit.Ok);
        Assert.Contains("TRACKED_CHANGES_PRESENT", edit.Result);
    }

    [Fact]
    public void InheritedHeaders_AreAttributedToLaterSectionsAndShown()
    {
        using var doc = new TestDocument(
            P("40000001", R("First section"),
                "<w:sectPr><w:headerReference w:type=\"default\" r:id=\"rIdHeader1\"/><w:headerReference w:type=\"first\" r:id=\"rIdHeader2\"/><w:titlePg/></w:sectPr>") +
            P("40000002", R("Second section"), "<w:sectPr/>") +
            P("40000003", R("Third section")) +
            "<w:sectPr><w:titlePg/></w:sectPr>",
            parts: new[]
            {
                ("rIdHeader1", "header", P("50000001", R("Shared header"))),
                ("rIdHeader2", "header", P("50000002", R("Cover header")))
            });

        var outline = doc.Explore("outline");
        Assert.Contains("all sections; inherited by sections 2, 3", outline);
        Assert.Contains("section 1; inherited by section 3", outline);

        var full = doc.Explore("full");
        var sections = full.Split("## Section ");
        Assert.Contains("Header (default) — inherited from section 1", sections[2]);
        Assert.DoesNotContain("Cover header", sections[2]);
        Assert.Contains("Header (default) — inherited from section 1", sections[3]);
        Assert.Contains("Header (first page) — inherited from section 1", sections[3]);
        // Shared parts are rendered once (section 1) and referenced afterwards.
        Assert.Contains("Cover header", sections[1]);
        Assert.DoesNotContain("Cover header", sections[3]);
        Assert.Contains("(shown above)", sections[3]);

        var targets = doc.Explore("targets").Split("## Section ");
        Assert.Contains("50000001 (header)", targets[1]);
        Assert.Contains("Header (default) — inherited from section 1 (IDs listed above)", targets[2]);
        Assert.DoesNotContain("50000002", targets[2]);
        Assert.Contains("Header (first page) — inherited from section 1 (IDs listed above)", targets[3]);

        var structure = doc.Load();
        Assert.Equal("rIdHeader1", structure.Sections[2].EffectiveHeaderRefs["default"].RId);
        Assert.Equal(1, structure.Sections[2].EffectiveHeaderRefs["default"].SourceSection);
    }

    [Fact]
    public void LineBreaksAndSpecialCharacters_RenderConsistentlyAcrossViews()
    {
        using var doc = new TestDocument(
            P("60000001", R("Line one") + "<w:r><w:br/><w:t>Line two</w:t></w:r>") +
            P("60000002", "<w:r><w:t>e</w:t><w:noBreakHyphen/><w:t>mail</w:t><w:softHyphen/><w:sym w:font=\"Symbol\" w:char=\"03A9\"/></w:r>") +
            P("60000003", R("Value: ") +
                "<w:r><w:fldChar w:fldCharType=\"begin\"/></w:r><w:r><w:instrText xml:space=\"preserve\"> REF _Ref1 </w:instrText></w:r>" +
                "<w:r><w:instrText xml:space=\"preserve\">\\h </w:instrText></w:r><w:r><w:fldChar w:fldCharType=\"separate\"/></w:r>" +
                R("Sec") + R("tion 2") + "<w:r><w:fldChar w:fldCharType=\"end\"/></w:r>") +
            Table(Row("60000004", P("60000005", R("Cell") + "<w:r><w:cr/><w:t>text</w:t></w:r>"))) +
            P("60000006") + FinalSectPr);

        var outline = doc.Explore("outline");
        Assert.Contains("Line one⏎Line two", outline);
        Assert.Contains("e-mailΩ", outline);
        Assert.Contains("Value: Section 2", outline);
        Assert.DoesNotContain("_Ref1", outline);

        var full = doc.Explore("full");
        Assert.Contains("Line one\nLine two", full);
        Assert.Contains("e-mailΩ", full);
        Assert.Equal(1, Count(full, "{REF:Section 2}"));
        Assert.DoesNotContain("[FIELD:REF]", full);
        Assert.DoesNotContain("_Ref1", full);
        Assert.Contains("Cell\n", full);

        Assert.Contains("Cell⏎text", doc.Explore("tables", "60000004"));
        var section = doc.Explore("section", "60000001");
        Assert.Contains("Line one", section);
        Assert.Contains("⏎Line two", section);
    }

    [Fact]
    public void TableContent_InsideCellControlsNestedTablesAndRowControls_IsVisible()
    {
        var nested = Table(Row("70000004", P("70000005", R("Nested text"))));
        using var doc = new TestDocument(
            Table(
                Row("70000001",
                    "<w:sdt><w:sdtContent>" + P("70000002", R("In cell control")) + "</w:sdtContent></w:sdt>",
                    P("70000003", R("Outer")) + nested + P("70000006")) +
                "<w:sdt><w:sdtContent>" + Row("70000007", P("70000008", R("Row in control")), P("70000009")) + "</w:sdtContent></w:sdt>", 2) +
            P("7000000A") + FinalSectPr);

        var full = doc.Explore("full");
        foreach (var expected in new[] { "In cell control", "Nested text", "[70000005|", "Row in control", "`[70000007]`", "[70000004] Table:" })
            Assert.Contains(expected, full);

        var targets = doc.Explore("targets");
        // Rows in content controls are not row targets (row commands reject the table); cell paragraphs are.
        Assert.Contains("70000001: Cell paragraphs: 70000002, 70000003, 70000006, 70000008, 70000009", targets);
        Assert.DoesNotContain("70000001: Rows:", targets);
        Assert.Contains("70000004: Rows: 70000004", targets);

        var tables = doc.Explore("tables", "70000001");
        Assert.Contains("[70000002] In cell control", tables);
        Assert.Contains("[70000004] Nested table 1×1", tables);
        Assert.Contains("70000007", tables);

        Assert.Contains("Row in control", doc.Explore("section", "70000007"));
        Assert.Contains("Table 2×2", doc.Explore("outline"));
    }

    [Fact]
    public void TextBoxes_RenderFromChoiceOnlyWithTheirParagraphIds()
    {
        var textBox =
            "<w:r><mc:AlternateContent><mc:Choice Requires=\"wps\"><w:drawing><wp:anchor><wp:extent cx=\"914400\" cy=\"457200\"/>" +
            "<wp:docPr id=\"1\" name=\"Text Box 1\"/><a:graphic><a:graphicData uri=\"http://schemas.microsoft.com/office/word/2010/wordprocessingShape\">" +
            "<wps:wsp><wps:txbx><w:txbxContent>" + P("80000002", R("Inside box")) + "</w:txbxContent></wps:txbx></wps:wsp>" +
            "</a:graphicData></a:graphic></wp:anchor></w:drawing></mc:Choice>" +
            "<mc:Fallback><w:pict><v:shape><v:textbox><w:txbxContent>" + P("80000003", R("Inside box")) + "</w:txbxContent></v:textbox></v:shape></w:pict></mc:Fallback>" +
            "</mc:AlternateContent></w:r>";
        using var doc = new TestDocument(P("80000001", R("Anchor ") + textBox) + FinalSectPr);

        var full = doc.Explore("full");
        Assert.Contains("Anchor [TEXT BOX]", full);
        Assert.Contains("[80000002|Normal] Inside box", full);
        Assert.Equal(1, Count(full, "Inside box"));
        Assert.DoesNotContain("80000003", full);

        var targets = doc.Explore("targets");
        Assert.Contains("Text box paragraphs: 80000002", targets);
        Assert.DoesNotContain("80000003", targets);

        Assert.Contains("[TEXTBOX]", doc.Explore("outline"));
    }

    [Fact]
    public void Outline_ListsImageOnlyParagraphsAndCountsStatsOnce()
    {
        using var doc = new TestDocument(
            P("90000001", InlineImage("Figure")) +
            P("90000002", R("Body paragraph")) +
            Table(Row("90000003", P("90000004", InlineImage("In cell")), P("90000005", R("Cell words"))), 2) +
            P("90000006") + FinalSectPr);

        var outline = doc.Explore("outline");
        Assert.Contains("[90000001] [IMG 1.0\"×1.0\"]", outline);
        Assert.Contains("3 paragraphs", outline);
        Assert.Contains("1 table,", outline);
        Assert.Contains("2 images", outline);
    }

    [Fact]
    public void FieldsAndHyperlinks_ShowResultsOnceAndLinksIncludeFieldLinks()
    {
        using var doc = new TestDocument(
            P("A0000001", "<w:hyperlink r:id=\"rIdLink1\"><w:r><w:t xml:space=\"preserve\">Part </w:t></w:r>" +
                "<w:r><w:rPr><w:b/></w:rPr><w:t>one</w:t><w:t xml:space=\"preserve\"> two</w:t></w:r></w:hyperlink>") +
            P("A0000002", R("See ") + Field(" HYPERLINK \"https://example.com/field\" ", "Click ", "here") + R(" now")) +
            P("A0000003", "<w:fldSimple w:instr=\" MERGEFIELD Name \\* MERGEFORMAT \">" + R("«Name»") + "</w:fldSimple>") +
            P("A0000004",
                "<w:r><w:fldChar w:fldCharType=\"begin\"/></w:r><w:r><w:instrText xml:space=\"preserve\"> IF </w:instrText></w:r>" +
                Field(" MERGEFIELD Flag ", "abc") +
                "<w:r><w:instrText xml:space=\"preserve\"> = \"abc\" \"Yes\" \"No\" </w:instrText></w:r>" +
                "<w:r><w:fldChar w:fldCharType=\"separate\"/></w:r>" + R("Yes") + "<w:r><w:fldChar w:fldCharType=\"end\"/></w:r>") +
            FinalSectPr,
            extraRelationships: new[] { ("rIdLink1", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink", "https://example.com/rel") });

        var full = doc.Explore("full");
        Assert.Contains("[Part one two](https://example.com/rel)", full);
        Assert.Contains("See [Click here](https://example.com/field) now", full);
        Assert.Contains("{MERGEFIELD:«Name»}", full);
        Assert.Contains("{IF:Yes}", full);
        Assert.DoesNotContain("abc", full);

        var links = doc.Explore("links");
        Assert.Contains("Part one two", links);
        Assert.Contains("https://example.com/field", links);
        Assert.Contains("Click here", links);
        Assert.Contains("**Total:** 2 links", links);
    }

    [Fact]
    public void SectionView_ReportsLocationAndRendersSimpleFieldsOnceInOrder()
    {
        using var doc = new TestDocument(
            P("B1000001", R("Before ") + "<w:fldSimple w:instr=\" PAGE \">" + R("7") + "</w:fldSimple>" + R(" After")) +
            FinalSectPr.Replace("<w:sectPr>", "<w:sectPr><w:headerReference w:type=\"default\" r:id=\"rIdHeader1\"/>"),
            parts: new[] { ("rIdHeader1", "header", P("B1000002", R("Header text"))) });

        var body = doc.Explore("section", "B1000001");
        Assert.Contains("*Location: Body, Section 1*", body);
        Assert.Equal(1, Count(body, "\"7\""));
        Assert.Equal(1, Count(body, "[FIELD:  PAGE ]"));
        Assert.True(body.IndexOf("\"Before \"", StringComparison.Ordinal) < body.IndexOf("[FIELD:", StringComparison.Ordinal));
        Assert.True(body.IndexOf("[FIELD:", StringComparison.Ordinal) < body.IndexOf("\" After\"", StringComparison.Ordinal));

        var header = doc.Explore("section", "B1000002");
        Assert.Contains("*Location: Header (default)", header);

        var bulk = doc.Explore("section", targets: new[] { "B1000001", "B1000002" });
        Assert.Contains("# Bulk Section View (2 elements)", bulk);
        Assert.Contains("Header text", bulk);
    }

    [Fact]
    public void Styles_UseLocalizedDefaultExplicitOffAndDocumentDefaults()
    {
        const string styles =
            "<w:docDefaults><w:rPrDefault><w:rPr><w:sz w:val=\"22\"/></w:rPr></w:rPrDefault></w:docDefaults>" +
            "<w:style w:type=\"paragraph\" w:default=\"1\" w:styleId=\"Standard\"><w:name w:val=\"Normal\"/></w:style>" +
            "<w:style w:type=\"paragraph\" w:styleId=\"Strong\"><w:name w:val=\"Strong Para\"/><w:basedOn w:val=\"Standard\"/><w:rPr><w:b/></w:rPr></w:style>" +
            "<w:style w:type=\"paragraph\" w:styleId=\"NotBold\"><w:name w:val=\"Not Bold\"/><w:basedOn w:val=\"Strong\"/><w:rPr><w:b w:val=\"0\"/></w:rPr></w:style>" +
            "<w:style w:type=\"paragraph\" w:styleId=\"LoopA\"><w:name w:val=\"Loop A\"/><w:basedOn w:val=\"LoopB\"/></w:style>" +
            "<w:style w:type=\"paragraph\" w:styleId=\"LoopB\"><w:name w:val=\"Loop B\"/><w:basedOn w:val=\"LoopA\"/><w:rPr><w:sz w:val=\"12pt\"/></w:rPr></w:style>";
        using var doc = new TestDocument(
            P("B0000001", R("Plain"), "<w:jc w:val=\"center\"/>") +
            P("B0000002", "<w:r><w:rPr><w:b w:val=\"0\"/></w:rPr><w:t>Not bold run</w:t></w:r>") +
            P("B0000003", R("Looped"), "<w:pStyle w:val=\"LoopA\"/>") +
            FinalSectPr,
            styles: styles);

        var full = doc.Explore("full");
        Assert.Contains("[B0000001|Standard] Plain", full);
        Assert.Contains("[B0000002|Standard] Not bold run", full);
        Assert.DoesNotContain("**Not bold run**", full);

        var summary = doc.Explore("styles");
        Assert.Contains("`Standard`", summary);
        Assert.DoesNotContain("\"normalize_style\": \"Normal\"", summary);
        Assert.Contains("\"normalize_style\": \"Standard\"", summary);

        var notBold = doc.Explore("styles", "NotBold");
        Assert.Contains("- **Bold:** No", notBold);
        Assert.DoesNotContain("**Bold:** Yes", notBold);
        Assert.Contains("11pt *(from document defaults)*", notBold);

        var loop = doc.Explore("styles", "LoopA");
        Assert.Contains("12pt", loop);
        Assert.DoesNotContain("Error", loop);
    }

    [Fact]
    public void Styles_DoNotSuggestNormalizingAnUndefinedDefaultStyle()
    {
        using var doc = new TestDocument(
            P("B2000001", R("Plain"), "<w:jc w:val=\"center\"/>") + FinalSectPr,
            styles: "<w:style w:type=\"paragraph\" w:styleId=\"Body\"><w:name w:val=\"Body\"/><w:basedOn w:val=\"MissingBase\"/></w:style>");

        var summary = doc.Explore("styles");
        Assert.Contains("Direct Formatting Detected", summary);
        Assert.DoesNotContain("\"normalize_style\"", summary);

        // A basedOn chain that ends at an undefined style stops gracefully.
        Assert.Contains("`Body` → `MissingBase (missing)`", doc.Explore("styles", "Body"));
    }

    [Fact]
    public void Views_TolerateUniversalMeasuresAndPercentages()
    {
        using var doc = new TestDocument(
            P("C0000001", "<w:r><w:rPr><w:sz w:val=\"12pt\"/></w:rPr><w:t>Sized</w:t></w:r>",
                "<w:tabs><w:tab w:val=\"left\" w:pos=\"1in\"/></w:tabs><w:outlineLvl w:val=\"x\"/>") +
            "<w:tbl><w:tblPr><w:tblW w:w=\"50%\" w:type=\"pct\"/></w:tblPr><w:tblGrid><w:gridCol w:w=\"1.5in\"/></w:tblGrid>" +
            Row("C0000002", P("C0000003", R("Cell"))) + "</w:tbl>" +
            P("C0000004", R("Item"), "<w:numPr><w:ilvl w:val=\"one\"/><w:numId w:val=\"x\"/></w:numPr>") +
            FinalSectPr);

        var detail = doc.Explore("full", "C0000001");
        Assert.Contains("1.00in", detail);
        Assert.Contains("Size: 12pt", detail);

        var tables = doc.Explore("tables", "C0000002");
        Assert.Contains("50%", tables);
        Assert.Contains("1.50\"", tables);

        foreach (var view in new[] { "outline", "targets", "full", "styles", "tables", "lists", "links" })
        {
            var output = doc.Explore(view);
            Assert.DoesNotContain("UNEXPECTED", output, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("FormatException", output);
        }
        Assert.Contains("C0000004", doc.Explore("section", "C0000004"));
    }

    [Fact]
    public void FullView_PaginatesLargeDocumentsOnBlockBoundaries()
    {
        var paragraphs = string.Concat(Enumerable.Range(0, 1400)
            .Select(i => P($"{0x10000000 + i:X8}", R($"Paragraph {i} " + new string('x', 60)))));
        using var doc = new TestDocument(paragraphs + FinalSectPr);

        var first = doc.Explore("full");
        Assert.Contains("Continue with page=2", first);
        Assert.True(first.Length < FullView.MaxPageChars + 2000);

        var seen = new HashSet<string>();
        var page = 1;
        string output;
        do
        {
            output = doc.Explore("full", page: page);
            foreach (Match match in Regex.Matches(output, @"\[(1[0-9A-F]{7})\|"))
                Assert.True(seen.Add(match.Groups[1].Value), $"{match.Groups[1].Value} repeated on page {page}");
            page++;
        } while (output.Contains("Continue with page=", StringComparison.Ordinal));

        Assert.Contains("(end of document)", output);
        Assert.Equal(1400, seen.Count);
        Assert.Contains("does not exist", doc.Explore("full", page: page + 1));
    }

    /// <summary>Disposable DOCX built from the blank template with a custom body and optional parts.</summary>
    private sealed class TestDocument : IDisposable
    {
        private readonly string _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"docupatch-views-{Guid.NewGuid():N}");
        private readonly ServiceProvider _services = Program.BuildDirectServices();

        public string Path { get; }

        public TestDocument(
            string body,
            IEnumerable<(string RId, string Kind, string Xml)>? parts = null,
            string? numbering = null,
            string? styles = null,
            IEnumerable<(string RId, string Type, string Target)>? extraRelationships = null,
            Action<XDocument>? rewriteDocument = null)
        {
            Directory.CreateDirectory(_directory);
            Path = System.IO.Path.Combine(_directory, "views.docx");
            File.Copy(System.IO.Path.Combine(AppContext.BaseDirectory, "blank.docx"), Path);

            using var archive = ZipFile.Open(Path, ZipArchiveMode.Update);
            var document = XDocument.Parse($"<w:document {Ns}><w:body>{body}</w:body></w:document>", LoadOptions.PreserveWhitespace);
            rewriteDocument?.Invoke(document);
            Replace(archive, "word/document.xml", document.ToString(SaveOptions.DisableFormatting));

            XNamespace rel = "http://schemas.openxmlformats.org/package/2006/relationships";
            var relationships = Read(archive, "word/_rels/document.xml.rels");
            var index = 0;
            foreach (var (rId, kind, xml) in parts ?? Enumerable.Empty<(string, string, string)>())
            {
                index++;
                var root = kind == "header" ? "hdr" : "ftr";
                Replace(archive, $"word/{kind}{index}.xml", $"<w:{root} {Ns}>{xml}</w:{root}>");
                relationships.Root!.Add(new XElement(rel + "Relationship", new XAttribute("Id", rId),
                    new XAttribute("Type", $"http://schemas.openxmlformats.org/officeDocument/2006/relationships/{kind}"),
                    new XAttribute("Target", $"{kind}{index}.xml")));
            }

            if (numbering != null)
            {
                Replace(archive, "word/numbering.xml", $"<w:numbering {Ns}>{numbering}</w:numbering>");
                relationships.Root!.Add(new XElement(rel + "Relationship", new XAttribute("Id", "rIdNumbering"),
                    new XAttribute("Type", Namespaces.RelationshipTypes.Numbering), new XAttribute("Target", "numbering.xml")));
            }

            foreach (var (rId, type, target) in extraRelationships ?? Enumerable.Empty<(string, string, string)>())
            {
                relationships.Root!.Add(new XElement(rel + "Relationship", new XAttribute("Id", rId),
                    new XAttribute("Type", type), new XAttribute("Target", target), new XAttribute("TargetMode", "External")));
            }

            Replace(archive, "word/_rels/document.xml.rels", relationships.ToString(SaveOptions.DisableFormatting));

            if (styles != null)
                Replace(archive, "word/styles.xml", $"<w:styles {Ns}>{styles}</w:styles>");
        }

        public DocumentStructure Load() =>
            _services.GetRequiredService<DocumentReader>().Load(Path, DocumentAccessMode.ReadOnly);

        public string Explore(string view, string? target = null, string[]? targets = null, int? page = null) =>
            _services.GetRequiredService<ExploreTool>().Explore(Path, view, target, targets, refresh: true, page: page);

        private static XDocument Read(ZipArchive archive, string name)
        {
            using var stream = archive.GetEntry(name)!.Open();
            return XDocument.Load(stream);
        }

        private static void Replace(ZipArchive archive, string name, string content)
        {
            archive.GetEntry(name)?.Delete();
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(content);
        }

        public void Dispose()
        {
            _services.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
