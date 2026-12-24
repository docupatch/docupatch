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

/// <summary>
/// Regression tests for the explore-view regression review: wrapped table rows, full-view pagination
/// inside tables and annotation lists, shared headers shown once, titlePg handling, the shared
/// section-break rule, deleted paragraph marks before wrappers, and text boxes inside field results.
/// </summary>
public class ViewRegressionFixTests
{
    private static readonly XNamespace W = Namespaces.W;

    private const string Ns =
        "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" " +
        "xmlns:w14=\"http://schemas.microsoft.com/office/word/2010/wordml\" " +
        "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" " +
        "xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\" " +
        "xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\" " +
        "xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" " +
        "xmlns:wps=\"http://schemas.microsoft.com/office/word/2010/wordprocessingShape\"";

    private const string FinalSectPr = "<w:sectPr><w:pgSz w:w=\"12240\" w:h=\"15840\"/><w:pgMar w:top=\"1440\" w:right=\"1440\" w:bottom=\"1440\" w:left=\"1440\" w:header=\"720\" w:footer=\"720\" w:gutter=\"0\"/></w:sectPr>";

    private static string P(string id, string content = "", string pPr = "") =>
        $"<w:p w14:paraId=\"{id}\" w14:textId=\"77777777\">{(pPr.Length > 0 ? $"<w:pPr>{pPr}</w:pPr>" : "")}{content}</w:p>";

    private static string R(string text) => $"<w:r><w:t xml:space=\"preserve\">{text}</w:t></w:r>";

    private static string Table(string rows, int columns = 1) =>
        $"<w:tbl><w:tblPr><w:tblW w:w=\"0\" w:type=\"auto\"/></w:tblPr><w:tblGrid>{string.Concat(Enumerable.Repeat("<w:gridCol w:w=\"2000\"/>", columns))}</w:tblGrid>{rows}</w:tbl>";

    private static string Row(string id, params string[] cells) =>
        $"<w:tr w14:paraId=\"{id}\" w14:textId=\"77777777\">{string.Concat(cells.Select(c => $"<w:tc><w:tcPr><w:tcW w:w=\"2000\" w:type=\"dxa\"/></w:tcPr>{c}</w:tc>"))}</w:tr>";

    private static string Id(int baseValue, int offset) => $"{baseValue + offset:X8}";

    private static int Count(string text, string value) => Regex.Matches(text, Regex.Escape(value)).Count;

    /// <summary>All full-view pages, in order.</summary>
    private static List<string> AllPages(TestDocument doc)
    {
        var pages = new List<string>();
        string output;
        do
        {
            output = doc.Explore("full", page: pages.Count + 1);
            pages.Add(output);
        } while (output.Contains("Continue with page=", StringComparison.Ordinal));
        return pages;
    }

    // ---- 1. Tables with rows in content controls -------------------------------------------------

    [Fact]
    public void WrappedRowTables_OfferNoRowCommandsButKeepCellParagraphIds()
    {
        var repeatingSection =
            "<w:sdt><w:sdtPr><w15:repeatingSection xmlns:w15=\"http://schemas.microsoft.com/office/word/2012/wordml\"/></w:sdtPr><w:sdtContent>" +
            "<w:sdt><w:sdtPr/><w:sdtContent>" + Row("11000003", P("11000004", R("Wrapped cell"))) + "</w:sdtContent></w:sdt>" +
            "</w:sdtContent></w:sdt>";
        using var doc = new TestDocument(
            Table(Row("11000001", P("11000002", R("Plain cell"))) + repeatingSection) +
            P("11000005") +
            Table(Row("11000006", P("11000007", R("Normal A"))) + Row("11000008", P("11000009", R("Normal B")))) +
            P("1100000A") + FinalSectPr);

        var tables = doc.Explore("tables", "11000001");
        Assert.Contains("content controls", tables);
        Assert.Contains("[11000002]", tables);
        Assert.Contains("[11000004]", tables);
        Assert.Contains("{\"edit\": \"11000002\"", tables);
        Assert.DoesNotContain("\"edit_cell\"", tables);
        Assert.DoesNotContain("\"add_row\"", tables);
        Assert.DoesNotContain("\"merge_cells\"", tables);
        Assert.DoesNotContain("\"merge_rows\"", tables);
        Assert.Contains("remove_content_controls", tables);

        // Ordinary tables keep their row/cell hints.
        var normal = doc.Explore("tables", "11000006");
        Assert.Contains("\"edit_cell\"", normal);
        Assert.Contains("\"add_row\"", normal);
        Assert.Contains("(in content controls)", doc.Explore("tables"));

        var targets = doc.Explore("targets");
        Assert.DoesNotContain("11000001: Rows:", targets);
        Assert.Contains("11000001: Cell paragraphs: 11000002, 11000004", targets);
        Assert.Contains("11000006: Rows: 11000006, 11000008", targets);

        var full = doc.Explore("full");
        Assert.Contains("Rows are inside content controls", full);
        Assert.Contains("[11000004|", full);
    }

    // ---- 2. Full-view pagination inside tables and annotation lists -----------------------------

    [Fact]
    public void FullView_PaginatesBetweenTableRowsWithContinuationContext()
    {
        const int rowCount = 2000;
        var rows = string.Concat(Enumerable.Range(0, rowCount).Select(i =>
            Row(Id(0x20000000, 2 * i), P(Id(0x20000000, 2 * i + 1), R($"Row {i} " + new string('x', 60))))));
        using var doc = new TestDocument(Table(rows) + P("2FFFFFFF") + FinalSectPr);

        var pages = AllPages(doc);
        Assert.True(pages.Count > 3, $"expected several pages, got {pages.Count}");
        Assert.All(pages, page => Assert.True(page.Length < FullView.MaxPageChars + 2000, $"page of {page.Length} chars"));

        // Every row and cell paragraph appears exactly once across the pages.
        var seen = new HashSet<string>();
        foreach (var page in pages)
        foreach (Match match in Regex.Matches(page, @"\*\*Row \d+\*\* `\[(2[0-9A-F]{7})\]`|\[(2[0-9A-F]{7})\|"))
        {
            var id = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            Assert.True(seen.Add(id), $"{id} repeated");
        }
        Assert.Equal(2 * rowCount + 1, seen.Count); // + the empty paragraph after the table (shown as *(empty)*)

        // A page that starts mid-table says which table and rows it shows.
        Assert.Matches(@"\*\(table \[20000000\] continued, rows \d+–\d+ of rows 0–1999\)\*", pages[1]);
        var second = Regex.Match(pages[1], @"continued, rows (\d+)–(\d+)");
        Assert.Contains($"**Row {second.Groups[1].Value}**", pages[1]);
        Assert.Contains($"**Row {second.Groups[2].Value}**", pages[1]);
        Assert.DoesNotContain($"**Row {int.Parse(second.Groups[2].Value) + 1}**", pages[1]);
    }

    [Fact]
    public void FullView_PaginatesBetweenFootnotes()
    {
        const int noteCount = 1500;
        var notes = string.Concat(Enumerable.Range(1, noteCount).Select(i =>
            $"<w:footnote w:id=\"{i}\">{P(Id(0x30000000, i), R($"Footnote {i} " + new string('y', 60)))}</w:footnote>"));
        using var doc = new TestDocument(P("3FFFFFFE", R("Body")) + FinalSectPr, footnotes: notes);

        var pages = AllPages(doc);
        Assert.True(pages.Count > 1);
        Assert.All(pages, page => Assert.True(page.Length < FullView.MaxPageChars + 2000, $"page of {page.Length} chars"));
        Assert.Contains("*(Footnotes continued)*", pages[1]);

        var seen = new HashSet<string>();
        foreach (var page in pages)
        foreach (Match match in Regex.Matches(page, @"\[(3000[0-9A-F]{4})\]"))
            Assert.True(seen.Add(match.Groups[1].Value), $"{match.Groups[1].Value} repeated");
        Assert.Equal(noteCount, seen.Count);
    }

    // ---- 3. Shared headers rendered once ------------------------------------------------------------

    [Fact]
    public void InheritedHeaders_AreRenderedOnceAndReferencedInLaterSections()
    {
        var body = P("40000001", R("Section one"),
                       "<w:sectPr><w:headerReference w:type=\"default\" r:id=\"rIdHeader1\"/></w:sectPr>") +
                   string.Concat(Enumerable.Range(2, 5).Select(i => P(Id(0x40000000, i), R($"Section {i}"), "<w:sectPr/>"))) +
                   P("40000010", R("Last section")) + FinalSectPr;
        using var doc = new TestDocument(body, parts: new[] { ("rIdHeader1", "header", P("41000001", R("Shared header text"))) });

        Assert.Equal(7, doc.Load().Sections.Count);

        var full = doc.Explore("full");
        Assert.Equal(1, Count(full, "Shared header text"));
        Assert.Equal(1, Count(full, "[41000001|"));
        Assert.Equal(6, Count(full, "### Header (default) — inherited from section 1 (shown above)"));

        var targets = doc.Explore("targets");
        Assert.Equal(1, Count(targets, "41000001 (header)"));
        Assert.Equal(6, Count(targets, "Header (default) — inherited from section 1 (IDs listed above)"));
    }

    // ---- 4. titlePg on/off and blank first-page headers -------------------------------------------

    [Fact]
    public void TitlePgOff_IsNotDifferentFirstPage()
    {
        using var doc = new TestDocument(
            P("50000001", R("Body")) +
            "<w:sectPr><w:headerReference w:type=\"default\" r:id=\"rIdHeader1\"/><w:headerReference w:type=\"first\" r:id=\"rIdHeader2\"/><w:titlePg w:val=\"0\"/></w:sectPr>",
            parts: new[]
            {
                ("rIdHeader1", "header", P("51000001", R("Default header"))),
                ("rIdHeader2", "header", P("51000002", R("Cover header")))
            });

        Assert.False(doc.Load().Sections[0].HasTitlePage);
        var full = doc.Explore("full");
        Assert.Contains("### Header (default)", full);
        Assert.Contains("Header (first page) — not displayed (Different First Page is off)", full);
        Assert.DoesNotContain("Different first page", doc.Explore("outline"));
    }

    [Fact]
    public void TitlePgWithoutFirstPagePart_ShowsBlankFirstPageHeaderAndFooter()
    {
        using var doc = new TestDocument(
            P("52000001", R("First"), "<w:sectPr><w:headerReference w:type=\"default\" r:id=\"rIdHeader1\"/>" +
                "<w:footerReference w:type=\"default\" r:id=\"rIdFooter1\"/></w:sectPr>") +
            P("52000002", R("Second")) +
            "<w:sectPr><w:titlePg/></w:sectPr>",
            parts: new[]
            {
                ("rIdHeader1", "header", P("53000001", R("Default header"))),
                ("rIdFooter1", "footer", P("53000002", R("Default footer")))
            });

        var sections = doc.Explore("full").Split("## Section ");
        Assert.DoesNotContain("first page", sections[1]);
        Assert.Contains("### Header (first page) — none (blank)", sections[2]);
        Assert.Contains("### Footer (first page) — none (blank)", sections[2]);
        Assert.Contains("Header (default) — inherited from section 1", sections[2]);

        var targets = doc.Explore("targets").Split("## Section ");
        Assert.Contains("Header (first page) — none (blank)", targets[2]);
        Assert.Contains("Footer (first page) — none (blank)", targets[2]);
    }

    // ---- 5. One section-break rule for reader, views, and header/footer commands --------------------

    [Fact]
    public void SectionBreaksInsideContentControls_CountEverywhereButCellBreaksDoNot()
    {
        const string breakSectPr = "<w:sectPr><w:pgSz w:w=\"12240\" w:h=\"15840\"/></w:sectPr>";
        using var doc = new TestDocument(
            P("60000001", R("Section one start")) +
            "<w:sdt><w:sdtPr/><w:sdtContent>" + P("60000002", R("Ends section one"), breakSectPr) + "</w:sdtContent></w:sdt>" +
            "<w:customXml w:element=\"part\">" + P("60000003", R("Ends section two"), breakSectPr) + "</w:customXml>" +
            Table(Row("60000004", P("60000005", R("Cell break ignored"), breakSectPr))) +
            P("60000006", R("Final section")) + FinalSectPr);

        var structure = doc.Load();
        Assert.Equal(3, structure.Sections.Count);
        Assert.Equal("60000002", structure.Sections[0].EndParagraphId);
        Assert.Equal("60000003", structure.Sections[1].EndParagraphId);
        Assert.Contains("60000005", structure.Sections[2].ElementIds);
        Assert.Equal(new[] { "60000001", "60000002" }, structure.Sections[0].ElementIds);

        var full = doc.Explore("full").Split("## Section ");
        Assert.Equal(4, full.Length);
        Assert.Contains("Ends section one", full[1]);
        Assert.Contains("Ends section two", full[2]);
        Assert.Contains("Cell break ignored", full[3]);
        Assert.Contains("Final section", full[3]);

        Assert.Contains("Section 3", doc.Explore("section", "60000005"));
        Assert.Contains("Section 2", doc.Explore("section", "60000003"));

        // set_header addresses sections by the same numbering.
        var result = doc.Edit(new { set_header = "default", section = 2, content = "Second header" });
        Assert.True(result.Saved, result.ToMarkdown());
        var document = doc.ReadPart("word/document.xml");
        var wrapped = document.Descendants(W + "customXml").Single().Descendants(W + "sectPr").Single();
        Assert.NotNull(wrapped.Element(W + "headerReference"));
        Assert.Null(document.Descendants(W + "sdt").Single().Descendants(W + "sectPr").Single().Element(W + "headerReference"));
        Assert.Null(document.Descendants(W + "tc").Single().Descendants(W + "sectPr").Single().Element(W + "headerReference"));

        var missing = doc.Edit(new { set_header = "default", section = 4, content = "No such section" });
        Assert.False(missing.Saved);
        Assert.Contains("3 sections", missing.ToMarkdown());
    }

    // ---- 6. Deleted paragraph marks before block wrappers --------------------------------------------

    [Fact]
    public void DeletedParagraphMark_DoesNotMergeAcrossBlockWrappers()
    {
        const string deletedMark = "<w:rPr><w:del w:id=\"91\" w:author=\"A\" w:date=\"2024-01-01T00:00:00Z\"/></w:rPr>";
        using var doc = new TestDocument(
            P("70000001", R("Before wrapper"), deletedMark) +
            "<w:customXml w:element=\"part\">" + P("70000002", R("Inside custom XML")) + "</w:customXml>" +
            P("70000003", R("After wrapper"), deletedMark) +
            "<mc:AlternateContent><mc:Choice Requires=\"w14\">" + P("70000004", R("Inside choice")) + "</mc:Choice></mc:AlternateContent>" +
            P("70000005", R("Joined "), deletedMark) +
            "<w:bookmarkStart w:id=\"1\" w:name=\"mark\"/><w:bookmarkEnd w:id=\"1\"/>" +
            P("70000006", R("target")) + FinalSectPr);

        var full = doc.Explore("full");
        Assert.True(full.IndexOf("Before wrapper", StringComparison.Ordinal) < full.IndexOf("Inside custom XML", StringComparison.Ordinal));
        Assert.True(full.IndexOf("After wrapper", StringComparison.Ordinal) < full.IndexOf("Inside choice", StringComparison.Ordinal));
        Assert.DoesNotContain("Before wrapperInside", full);
        Assert.DoesNotContain("After wrapperInside", full);
        // A paragraph that is the next block (range markers in between) still absorbs the content.
        Assert.Contains("[70000006|Normal] Joined target", full);
    }

    // ---- 7. Text boxes inside an in-paragraph field result ------------------------------------------

    [Fact]
    public void TextBoxInsideFieldResult_IsRenderedInFullView()
    {
        var textBox =
            "<w:r><w:drawing><wp:anchor><wp:extent cx=\"914400\" cy=\"457200\"/><wp:docPr id=\"1\" name=\"Text Box 1\"/>" +
            "<a:graphic><a:graphicData uri=\"http://schemas.microsoft.com/office/word/2010/wordprocessingShape\">" +
            "<wps:wsp><wps:txbx><w:txbxContent>" + P("80000002", R("Boxed text")) + "</w:txbxContent></wps:txbx></wps:wsp>" +
            "</a:graphicData></a:graphic></wp:anchor></w:drawing></w:r>";
        var field =
            "<w:r><w:fldChar w:fldCharType=\"begin\"/></w:r><w:r><w:instrText xml:space=\"preserve\"> REF _Ref1 \\h </w:instrText></w:r>" +
            "<w:r><w:fldChar w:fldCharType=\"separate\"/></w:r>" + R("Result") + textBox +
            "<w:r><w:fldChar w:fldCharType=\"end\"/></w:r>";
        using var doc = new TestDocument(P("80000001", R("See ") + field) + FinalSectPr);

        var full = doc.Explore("full");
        Assert.Contains("{REF:Result", full);
        Assert.Contains("Text box:", full);
        Assert.Contains("[80000002|", full);
        Assert.Contains("Boxed text", full);
        Assert.Contains("80000002", doc.Explore("targets"));
    }

    /// <summary>Disposable DOCX built from the blank template with a custom body and optional parts.</summary>
    private sealed class TestDocument : IDisposable
    {
        private readonly string _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"docupatch-views2-{Guid.NewGuid():N}");
        private readonly ServiceProvider _services = Program.BuildDirectServices();

        public string Path { get; }

        public TestDocument(string body, IEnumerable<(string RId, string Kind, string Xml)>? parts = null, string? footnotes = null)
        {
            Directory.CreateDirectory(_directory);
            Path = System.IO.Path.Combine(_directory, "views.docx");
            File.Copy(System.IO.Path.Combine(AppContext.BaseDirectory, "blank.docx"), Path);

            using var archive = ZipFile.Open(Path, ZipArchiveMode.Update);
            Replace(archive, "word/document.xml", $"<w:document {Ns}><w:body>{body}</w:body></w:document>");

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

            if (footnotes != null)
            {
                Replace(archive, "word/footnotes.xml", $"<w:footnotes {Ns}>{footnotes}</w:footnotes>");
                relationships.Root!.Add(new XElement(rel + "Relationship", new XAttribute("Id", "rIdFootnotes"),
                    new XAttribute("Type", Namespaces.RelationshipTypes.Footnotes), new XAttribute("Target", "footnotes.xml")));
            }

            Replace(archive, "word/_rels/document.xml.rels", relationships.ToString(SaveOptions.DisableFormatting));
        }

        public DocumentStructure Load() =>
            _services.GetRequiredService<DocumentReader>().Load(Path, DocumentAccessMode.ReadOnly);

        public string Explore(string view, string? target = null, int? page = null) =>
            _services.GetRequiredService<ExploreTool>().Explore(Path, view, target, null, refresh: true, page: page);

        public EditResult Edit(params object[] commands) => _services.GetRequiredService<EditTool>()
            .EditWithResult(Path, JsonSerializer.SerializeToElement(commands));

        public XDocument ReadPart(string name)
        {
            using var archive = ZipFile.OpenRead(Path);
            using var stream = archive.GetEntry(name)!.Open();
            return XDocument.Load(stream);
        }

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
            foreach (var file in Directory.GetFiles(_directory))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_directory, recursive: true);
        }
    }
}
