using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Models;
using DocuPatch.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

/// <summary>Regressions for placing inline content (tabs, markup, images, fields) inside existing paragraphs.</summary>
public class InlineContentEditTests
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace W14 = Namespaces.W14;
    private const string Omml = "<m:oMath xmlns:m=\"http://schemas.openxmlformats.org/officeDocument/2006/math\"><m:r><m:t>x</m:t></m:r></m:oMath>";

    #region Markup in insert and replace_with

    [Fact]
    public void Insert_AddsRealTabAndTextAfterLogo()
    {
        using var f = new Fixture();
        var id = f.AddParagraphWithLogo("");

        f.Apply(new { edit = id, insert = "[TAB:right]Placeholder", at = "end" });

        Assert.Equal(["IMG", "PTAB:right", "Placeholder"], f.Tokens(id));
    }

    [Fact]
    public void Insert_AtStartPlacesTextBeforeLogo()
    {
        using var f = new Fixture();
        var id = f.AddParagraphWithLogo("");

        f.Apply(new { edit = id, insert = "Title[TAB:right]", at = "start" });

        Assert.Equal(["Title", "PTAB:right", "IMG"], f.Tokens(id));
    }

    [Fact]
    public void Insert_BuildsMarkdownFieldsAndLinks()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Start" });
        var id = f.IdOf("Start");

        f.Apply(new { edit = id, insert = " **bold** {PAGE} [link](https://example.com)", at = "end" });

        var paragraph = f.Paragraph(id);
        Assert.NotNull(paragraph.Descendants(W + "r").Single(r => r.Element(W + "t")?.Value == "bold").Element(W + "rPr")?.Element(W + "b"));
        Assert.Contains(paragraph.Descendants(W + "instrText"), i => i.Value.Contains("PAGE"));
        Assert.Single(paragraph.Elements(W + "hyperlink"));
        Assert.DoesNotContain("**", TextOf(paragraph));
    }

    [Fact]
    public void Insert_AtIndexSplitsRunAndKeepsFormatting()
    {
        using var f = new Fixture();
        f.Apply(new { p = "**Hello world**" });
        var id = f.IdOf("Hello world");

        f.Apply(new { edit = id, insert = "[TAB]", at = 5 });

        Assert.Equal(["Hello", "TAB", " world"], f.Tokens(id));
        Assert.All(f.Paragraph(id).Descendants(W + "r"), run => Assert.NotNull(run.Element(W + "rPr")?.Element(W + "b")));
    }

    [Fact]
    public void Insert_PlainTextStaysInExistingRun()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Hello world" });
        var id = f.IdOf("Hello world");

        f.Apply(new { edit = id, insert = "\\[TAB] *", at = "5" });

        Assert.Single(f.Paragraph(id).Descendants(W + "r"));
        Assert.Equal("Hello[TAB] * world", TextOf(f.Paragraph(id)));
    }

    [Fact]
    public void Replace_BuildsContentForEveryMatchInOrder()
    {
        using var f = new Fixture();
        f.Apply(new { p = "A x B x C" });
        var id = f.IdOf("A x B x C");

        f.Apply(new { edit = id, find = " x ", replace_with = "[TAB]" });

        Assert.Equal(["A", "TAB", "B", "TAB", "C"], f.Tokens(id));
    }

    [Fact]
    public void Replace_WithMarkupKeepsLogoAndSurroundingText()
    {
        using var f = new Fixture();
        var id = f.AddParagraphWithLogo("Before NAME after");

        f.Apply(new { edit = id, replace = "NAME", with = "**Acme**[TAB:center]Inc." });

        Assert.Equal(["Before ", "Acme", "PTAB:center", "Inc.", " after", "IMG"], f.Tokens(id));
    }

    [Fact]
    public void Replace_SpanningRunsPlacesContentAtTheFirstRun()
    {
        using var f = new Fixture();
        f.Apply(new { p = "One **two** three" });
        var id = f.IdOf("One two three");

        f.Apply(new { edit = id, find = "One two", replace_with = "Left[TAB]Right" });

        Assert.Equal(["Left", "TAB", "Right", " three"], f.Tokens(id));
    }

    [Fact]
    public void Replace_WithLinkInsideHyperlinkIsRejected()
    {
        using var f = new Fixture();
        f.Apply(new { p = "[Existing link](https://example.com)" });
        var id = f.IdOf("Existing link");

        var error = f.EditFails(new { edit = id, find = "Existing", replace_with = "[New](https://example.org)" });

        Assert.Contains("inside another hyperlink", error);
    }

    [Fact]
    public void Insert_InHeaderCreatesLinkInHeaderPart()
    {
        using var f = new Fixture();
        f.Apply(new { set_header = "default", content = "Header" });
        var header = f.HeaderPart();
        var id = f.Read(header).Descendants(W + "p").Single().Attribute(W14 + "paraId")!.Value;

        f.Apply(new { edit = id, insert = " [link](https://example.com/header)", at = "end" });

        var relationshipId = f.Read(header).Descendants(W + "hyperlink").Single().Attribute(Namespaces.R + "id")!.Value;
        var relationships = f.Read(header.Replace("word/", "word/_rels/") + ".rels");
        Assert.Contains(relationships.Root!.Elements(), r =>
            r.Attribute("Id")?.Value == relationshipId && r.Attribute("Target")?.Value == "https://example.com/header");
    }

    [Fact]
    public void FullTextOnLogoParagraph_PointsToInsertAndFind()
    {
        using var f = new Fixture();
        var id = f.AddParagraphWithLogo("");

        var error = f.EditFails(new { edit = id, text = "[TAB:right]Placeholder" });

        Assert.Contains("insert/at", error);
        Assert.Contains("[TAB]", error);
    }

    #endregion

    #region Placement with at

    [Theory]
    [InlineData("start", new[] { "IMG", "Hello" })]
    [InlineData("end", new[] { "Hello", "IMG" })]
    [InlineData("2", new[] { "He", "IMG", "llo" })]
    public void AddImage_HonorsAt(string at, string[] expected)
    {
        using var f = new Fixture();
        f.Apply(new { p = "Hello" });
        var id = f.IdOf("Hello");

        f.Apply(new { add_image = id, file = f.ImagePath, at });

        Assert.Equal(expected, f.Tokens(id));
    }

    [Fact]
    public void AddImage_HonorsNumericAt()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Hello" });
        var id = f.IdOf("Hello");

        f.Apply(new { add_image = id, file = f.ImagePath, at = 2 });

        Assert.Equal(["He", "IMG", "llo"], f.Tokens(id));
    }

    [Fact]
    public void AddImage_DefaultsToEnd()
    {
        using var f = new Fixture();
        var id = f.AddParagraphWithLogo("Hello");
        Assert.Equal(["Hello", "IMG"], f.Tokens(id));
    }

    [Fact]
    public void AddImage_FloatingKeepsPositionOffsetSeparateFromAt()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Hello" });
        var id = f.IdOf("Hello");

        f.Apply(new { add_image = id, file = f.ImagePath, floating = true, position = new { x = "1in", y = "0in" }, at = "start" });

        Assert.Equal(["IMG", "Hello"], f.Tokens(id));
        Assert.Equal("914400", f.Paragraph(id).Descendants(Namespaces.Wp + "posOffset").First().Value);
    }

    [Fact]
    public void AddHyperlinkFieldMathAndSeq_HonorAt()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Hello" });
        var id = f.IdOf("Hello");

        f.Apply(new { add_hyperlink = id, url = "https://example.com", text = "Link", at = "start" },
            new { add_math = id, omml = Omml, at = "start" },
            new { add_field = id, field_code = "AUTHOR", at = "start" },
            new { add_seq = id, seq_name = "Figure", text = "Figure ", at = "start" });

        var children = f.Paragraph(id).Elements().Select(e => e.Name.LocalName).ToList();
        Assert.Equal("oMath", children[^3]);
        Assert.Equal("hyperlink", children[^2]);
        Assert.Equal("r", children[^1]);
        Assert.Equal("Hello", f.Paragraph(id).Elements(W + "r").Last().Value);
        Assert.Equal("Figure ", f.Paragraph(id).Elements(W + "r").First().Value);
    }

    [Theory]
    [InlineData("add_footnote", "footnoteReference")]
    [InlineData("add_endnote", "endnoteReference")]
    public void NoteReference_CanSitInsideParagraphText(string command, string reference)
    {
        using var f = new Fixture();
        f.Apply(new { p = "Hello world" });
        var id = f.IdOf("Hello world");

        f.Apply(new Dictionary<string, object> { [command] = id, ["text"] = "Note", ["at"] = 5 });

        var paragraph = f.Paragraph(id);
        var mark = paragraph.Descendants(W + reference).Single();
        Assert.Equal("Hello", string.Concat(mark.Parent!.ElementsBeforeSelf().Select(e => e.Value)));
        Assert.Equal(" world", string.Concat(mark.Parent!.ElementsAfterSelf().Select(e => e.Value)));
    }

    [Fact]
    public void NoteReference_RejectsAtWithPosition()
    {
        using var f = new Fixture();
        Assert.Contains("not both", f.EditFails(new { add_footnote = f.FirstId, text = "Note", at = "start", position = "end" }));
    }

    [Fact]
    public void AddImage_RejectsInvalidAt()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Hello" });
        Assert.Contains("Insert position", f.EditFails(new { add_image = f.IdOf("Hello"), file = f.ImagePath, at = "99" }));
    }

    [Fact]
    public void At_IsRejectedOnCommandsThatDoNotPlaceInlineContent()
    {
        using var f = new Fixture();
        var result = f.Edit(new { p = "New", at = "start" });
        Assert.False(result.Saved);
        Assert.Contains("'at'", result.ToMarkdown());
    }

    #endregion

    #region Moving images

    [Theory]
    [InlineData("start", new[] { "IMG", "Hello" })]
    [InlineData("3", new[] { "Hel", "IMG", "lo" })]
    public void MoveImage_RepositionsWithinParagraph(string at, string[] expected)
    {
        using var f = new Fixture();
        var id = f.AddParagraphWithLogo("Hello");

        f.Apply(new { move_image = id, at });

        Assert.Equal(expected, f.Tokens(id));
    }

    [Fact]
    public void MoveImage_KeepsCropSizeAltTextAndRelationship()
    {
        using var f = new Fixture();
        var id = f.AddParagraphWithLogo("Hello");
        f.Rewrite("word/document.xml", doc => doc.Descendants(Namespaces.Pic + "blipFill").Single().Add(
            new XElement(Namespaces.A + "srcRect", new XAttribute("l", "10000"), new XAttribute("r", "20000"))));
        var before = f.Paragraph(id).Descendants(W + "drawing").Single().ToString(SaveOptions.DisableFormatting);

        f.Apply(new { move_image = id, at = "start" });

        Assert.Equal(before, f.Paragraph(id).Descendants(W + "drawing").Single().ToString(SaveOptions.DisableFormatting));
    }

    [Fact]
    public void MoveImage_KeepsRunProperties()
    {
        using var f = new Fixture();
        var id = f.AddParagraphWithLogo("Hello");
        f.Rewrite("word/document.xml", doc => doc.Descendants(W + "drawing").Single().Parent!
            .AddFirst(new XElement(W + "rPr", new XElement(W + "noProof"))));

        f.Apply(new { move_image = id, at = "start" });

        Assert.NotNull(f.Paragraph(id).Descendants(W + "drawing").Single().Parent!.Element(W + "rPr")?.Element(W + "noProof"));
    }

    [Fact]
    public void MoveImage_ToAnotherParagraph()
    {
        using var f = new Fixture();
        var source = f.AddParagraphWithLogo("Source");
        f.Apply(new { p = "Destination" });
        var destination = f.IdOf("Destination");

        f.Apply(new { move_image = source, to = destination, at = "start" });

        Assert.Equal(["Source"], f.Tokens(source));
        Assert.Equal(["IMG", "Destination"], f.Tokens(destination));
    }

    [Fact]
    public void MoveImage_ToAnotherParagraphDefaultsToEnd()
    {
        using var f = new Fixture();
        var source = f.AddParagraphWithLogo("Source");
        f.Apply(new { p = "Destination" });
        var destination = f.IdOf("Destination");

        f.Apply(new { move_image = source, to = destination });

        Assert.Equal(["Destination", "IMG"], f.Tokens(destination));
    }

    [Fact]
    public void MoveImage_ReordersTwoPictures()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Text" });
        var id = f.IdOf("Text");
        f.Apply(new { add_image = id, file = f.ImagePath, alt = "one", at = "start" },
            new { add_image = id, file = f.ImagePath, alt = "two" });

        f.Apply(new { move_image = id, index = 1, at = "start" });

        Assert.Equal(["two", "one"], f.Paragraph(id).Descendants(Namespaces.Wp + "docPr")
            .Select(d => d.Attribute("descr")!.Value));
    }

    [Fact]
    public void MoveImage_SplitsRunSharedWithTextAndKeepsThatText()
    {
        using var f = new Fixture();
        var id = f.AddParagraphWithLogo("Hello");
        f.Rewrite("word/document.xml", doc =>
        {
            var drawingRun = doc.Descendants(W + "drawing").Single().Parent!;
            drawingRun.Add(new XElement(W + "t", " world"));
        });

        f.Apply(new { move_image = id, at = "start" });

        Assert.Equal(["IMG", "Hello", " world"], f.Tokens(id));
    }

    [Fact]
    public void MoveImage_RequiresPictureIndexWhenAmbiguous()
    {
        using var f = new Fixture();
        var id = f.AddParagraphWithLogo("Hello");
        f.Apply(new { add_image = id, file = f.ImagePath });
        Assert.Contains("'index'", f.EditFails(new { move_image = id, at = "start" }));
    }

    [Fact]
    public void MoveImage_RequiresAtOrTo()
    {
        using var f = new Fixture();
        var id = f.AddParagraphWithLogo("Hello");
        Assert.Contains("requires 'at'", f.EditFails(new { move_image = id }));
    }

    [Fact]
    public void MoveImage_RejectsMoveBetweenParts()
    {
        using var f = new Fixture();
        var id = f.AddParagraphWithLogo("Hello");
        f.Apply(new { set_header = "default", content = "Header" });
        var headerParagraph = f.Read(f.HeaderPart()).Descendants(W + "p").Single().Attribute(W14 + "paraId")!.Value;

        Assert.Contains("between document parts", f.EditFails(new { move_image = id, to = headerParagraph }));
    }

    [Fact]
    public void MoveImage_RejectsTableRowDestination()
    {
        using var f = new Fixture();
        var id = f.AddParagraphWithLogo("Hello");
        f.Apply(new { table = new[] { new[] { "A" } } });
        var rowId = f.Read().Descendants(W + "tr").Single().Attribute(W14 + "paraId")!.Value;

        Assert.Contains("not a 'p'", f.EditFails(new { move_image = id, to = rowId }));
    }

    [Fact]
    public void MoveImage_RejectsPictureInsideHyperlink()
    {
        using var f = new Fixture();
        var id = f.AddParagraphWithLogo("Hello");
        f.Rewrite("word/document.xml", doc =>
        {
            var run = doc.Descendants(W + "drawing").Single().Parent!;
            run.ReplaceWith(new XElement(W + "hyperlink", new XAttribute(W + "anchor", "somewhere"), new XElement(run)));
        });

        Assert.Contains("cannot be moved", f.EditFails(new { move_image = id, at = "start" }));
    }

    [Fact]
    public void MoveImage_RejectsInvalidAtWithoutSaving()
    {
        using var f = new Fixture();
        var id = f.AddParagraphWithLogo("Hello");
        Assert.Contains("Insert position", f.EditFails(new { move_image = id, at = "99" }));
    }

    #endregion

    #region Tabs and line breaks

    [Fact]
    public void TabAndLineBreakCharacters_BecomeWordElements()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Start" });
        var id = f.IdOf("Start");

        f.Apply(new { edit = id, text = "A\tB\nC\r\nD" });
        Assert.Equal(["A", "TAB", "B", "BR", "C", "BR", "D"], f.Tokens(id));

        f.Apply(new { edit = id, insert = "E\tF", at = "end" });
        Assert.Equal(["A", "TAB", "B", "BR", "C", "BR", "D", "E", "TAB", "F"], f.Tokens(id));
    }

    [Fact]
    public void TableCellText_WritesLineBreakElement()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "One\nTwo" } } });
        Assert.Single(f.Read().Descendants(W + "tc").Descendants(W + "br"));
    }

    #endregion

    #region Captions

    [Fact]
    public void Caption_KeepsTabAndExpandsField()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "A" } } });
        var rowId = f.Read().Descendants(W + "tr").Single().Attribute(W14 + "paraId")!.Value;

        f.Apply(new { add_caption = rowId, text = "Left[TAB:right]Page {PAGE}" });

        var caption = f.Read().Descendants(W + "p").Single(p => p.Element(W + "pPr")?.Element(W + "pStyle")?.Attribute(W + "val")?.Value == "Caption");
        Assert.Single(caption.Descendants(W + "ptab"));
        Assert.Contains(caption.Descendants(W + "instrText"), i => i.Value.Contains("PAGE"));
        Assert.DoesNotContain("{PAGE}", caption.Value);
    }

    [Fact]
    public void Caption_CombinesLabelAndText()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "A" } } });
        var rowId = f.Read().Descendants(W + "tr").Single().Attribute(W14 + "paraId")!.Value;

        f.Apply(new { add_caption = rowId, label = "Table", text = "Sales Data" });

        var caption = f.Read().Descendants(W + "p").Single(p => p.Element(W + "pPr")?.Element(W + "pStyle")?.Attribute(W + "val")?.Value == "Caption");
        Assert.Contains(caption.Descendants(W + "instrText"), i => i.Value.Contains("SEQ Table"));
        Assert.Equal("Table 1: Sales Data", TextOf(caption));
    }

    #endregion

    #region Page and column breaks

    [Fact]
    public void FullText_KeepsTrailingPageBreak()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Before" });
        var id = f.IdOf("Before");
        f.Apply(new { add_page_break = id });

        f.Apply(new { edit = id, text = "After" });

        Assert.Equal(["After", "PAGEBREAK"], f.Tokens(id));
    }

    [Fact]
    public void FullText_KeepsBreakInParagraphWithNoText()
    {
        using var f = new Fixture();
        f.Rewrite("word/document.xml", doc => doc.Descendants(W + "p").First().Add(
            new XElement(W + "r", new XElement(W + "br", new XAttribute(W + "type", "column")))));
        var id = f.FirstId;

        f.Apply(new { edit = id, text = "Now with text" });

        Assert.Equal(["COLUMNBREAK", "Now with text"], f.Tokens(id));
    }

    [Fact]
    public void FullText_RejectsBreakInsideText()
    {
        using var f = new Fixture();
        f.Apply(new { p = "OneTwo" });
        var id = f.IdOf("OneTwo");
        f.Rewrite("word/document.xml", doc =>
        {
            var run = doc.Descendants(W + "r").Single(r => r.Value == "OneTwo");
            run.Element(W + "t")!.Value = "One";
            run.AddAfterSelf(new XElement(W + "r", new XElement(W + "br", new XAttribute(W + "type", "page"))),
                new XElement(W + "r", new XElement(W + "t", "Two")));
        });

        Assert.Contains("break inside the text", f.EditFails(new { edit = id, text = "Replaced" }));
    }

    #endregion

    #region Rejected input

    [Fact]
    public void HeaderContent_RejectsUnsupportedCommandInsteadOfDroppingIt()
    {
        using var f = new Fixture();
        var error = f.EditFails(new
        {
            set_header = "default",
            content = new object[] { new { p = "Kept" }, new { add_image = "x", file = f.ImagePath } }
        });
        Assert.Contains("Header/footer content supports", error);
    }

    [Fact]
    public void HeaderContent_ReportsMalformedItemAsInvalidCommand()
    {
        using var f = new Fixture();
        var error = f.EditFails(new { set_header = "default", content = new object[] { new { bullet = "not an array" } } });
        Assert.Contains("Invalid header/footer content", error);
    }

    [Fact]
    public void HyperlinkText_RejectsControlCharactersBeforeSaving()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Hello" });
        var id = f.IdOf("Hello");

        Assert.Contains("cannot be stored", f.EditFails(new { add_hyperlink = id, url = "https://example.com", text = "bad\u0002" }));

        f.Apply(new { add_hyperlink = id, url = "https://example.com", text = "good" });
        Assert.Contains("cannot be stored", f.EditFails(new { edit_hyperlink = id, text = "bad\u0002" }));
    }

    [Fact]
    public void ImageAltAndFieldCode_RejectControlCharactersBeforeSaving()
    {
        using var f = new Fixture();
        Assert.Contains("cannot be stored", f.EditFails(new { add_image = f.FirstId, file = f.ImagePath, alt = "bad\u0002" }));
        Assert.Contains("cannot be stored", f.EditFails(new { add_field = f.FirstId, field_code = "AUTHOR\u0002" }));
    }

    [Fact]
    public void PageBreak_RejectsUnknownPosition()
    {
        using var f = new Fixture();
        Assert.Contains("page break position", f.EditFails(new { add_page_break = f.FirstId, position = "sideways" }));
    }

    #endregion

    #region Helpers

    private static string TextOf(XElement paragraph) => string.Concat(paragraph.Descendants(W + "t").Select(t => t.Value));

    private sealed class Fixture : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "docupatch-inline-" + Guid.NewGuid().ToString("N"));
        private readonly ServiceProvider services = Program.BuildDirectServices();
        public string FilePath { get; }
        public string ImagePath { get; }
        public string FirstId => Read().Descendants(W + "p").First().Attribute(W14 + "paraId")!.Value;

        public Fixture()
        {
            Directory.CreateDirectory(directory);
            FilePath = Path.Combine(directory, "test.docx");
            ImagePath = Path.Combine(directory, "pixel.png");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), FilePath);
            File.WriteAllBytes(ImagePath, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j3ioAAAAASUVORK5CYII="));
        }

        public string IdOf(string text) => Read().Descendants(W + "p")
            .Single(p => TextOf(p) == text).Attribute(W14 + "paraId")!.Value;

        public XElement Paragraph(string id) => Read().Descendants(W + "p")
            .Single(p => p.Attribute(W14 + "paraId")?.Value == id);

        /// <summary>Adds a paragraph with the given text followed by an inline picture.</summary>
        public string AddParagraphWithLogo(string text)
        {
            const string marker = "LOGOPARAGRAPH";
            Apply(new { p = marker });
            var id = IdOf(marker);
            Apply(new { add_image = id, file = ImagePath });
            if (text.Length == 0)
                Apply(new { edit = id, find = marker, replace_with = "" });
            else
                Apply(new { edit = id, find = marker, replace_with = text });
            return id;
        }

        /// <summary>The paragraph's content in order, one token per text, tab, break, or picture.</summary>
        public string[] Tokens(string id) => Paragraph(id).Descendants()
            .Select(Token).Where(token => token != null).Select(token => token!).ToArray();

        private static string? Token(XElement element)
        {
            if (element.Name == Namespaces.Wp + "inline" || element.Name == Namespaces.Wp + "anchor") return "IMG";
            if (element.Name == W + "t") return element.Value.Length > 0 ? element.Value : null;
            if (element.Name == W + "tab") return "TAB";
            if (element.Name == W + "ptab") return $"PTAB:{element.Attribute(W + "alignment")?.Value}";
            if (element.Name == W + "br") return element.Attribute(W + "type")?.Value switch
            {
                "page" => "PAGEBREAK",
                "column" => "COLUMNBREAK",
                _ => "BR"
            };
            return null;
        }

        public string HeaderPart()
        {
            using var archive = ZipFile.OpenRead(FilePath);
            return archive.Entries.Select(e => e.FullName).Single(name => name.StartsWith("word/header"));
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
