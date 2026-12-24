using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Models;
using DocuPatch.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

/// <summary>add_placeholder and how later edits treat the controls it creates.</summary>
public class PlaceholderControlTests
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace W14 = Namespaces.W14;

    #region Creating a placeholder

    [Fact]
    public void AddPlaceholder_WrapsParagraphInTemporaryRichTextControl()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Before" }, new { p = "Prompt" }, new { p = "After" });
        var id = f.IdOf("Prompt");

        var result = f.Edit(new { add_placeholder = id, text = "Enter the client name" });

        Assert.True(result.Saved, result.ToMarkdown());
        var paragraph = f.Paragraph("Enter the client name");
        Assert.Equal(id, paragraph.Attribute(W14 + "paraId")!.Value);
        var sdt = Assert.IsType<XElement>(paragraph.Parent!.Parent);
        Assert.Equal(W + "sdt", sdt.Name);
        Assert.Equal(W + "body", sdt.Parent!.Name);
        Assert.Equal(
            ["id", "temporary", "showingPlcHdr", "richText"],
            sdt.Element(W + "sdtPr")!.Elements().Select(e => e.Name.LocalName));
        Assert.Equal(["PlaceholderText"], StylesOf(paragraph));
    }

    [Fact]
    public void AddPlaceholder_WithoutText_KeepsTheParagraphsTextAsThePrompt()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Existing **prompt** text" });

        f.Apply(new { add_placeholder = f.IdOf("Existing prompt text") });

        var paragraph = f.Paragraph("Existing prompt text");
        Assert.Equal(W + "sdtContent", paragraph.Parent!.Name);
        var runs = paragraph.Elements(W + "r").ToList();
        Assert.Equal(3, runs.Count);
        Assert.All(StylesOf(paragraph), style => Assert.Equal("PlaceholderText", style));
        Assert.NotNull(runs[1].Element(W + "rPr")!.Element(W + "b"));
    }

    [Fact]
    public void AddPlaceholder_DefinesThePlaceholderTextStyleOnce()
    {
        using var f = new Fixture();
        f.Apply(new { p = "One" }, new { p = "Two" });

        f.Apply(new { add_placeholder = f.IdOf("One") }, new { add_placeholder = f.IdOf("Two") });

        var style = Assert.Single(f.Read("word/styles.xml").Descendants(W + "style"),
            s => s.Attribute(W + "styleId")?.Value == "PlaceholderText");
        Assert.Equal("character", style.Attribute(W + "type")!.Value);
        Assert.Equal("Placeholder Text", style.Element(W + "name")!.Attribute(W + "val")!.Value);
        Assert.Equal(OoxmlOrder.Style.Where(name => style.Element(W + name) != null),
            style.Elements().Select(e => e.Name.LocalName));
        Assert.NotNull(style.Element(W + "rPr")!.Element(W + "color"));
    }

    [Fact]
    public void AddPlaceholder_UsesAnExistingStyleEvenWhenItsIdDiffers()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Prompt" });
        f.Rewrite("word/styles.xml", styles => styles.Root!.Add(new XElement(W + "style",
            new XAttribute(W + "type", "character"), new XAttribute(W + "styleId", "Platzhaltertext"),
            new XElement(W + "name", new XAttribute(W + "val", "Placeholder Text")))));

        f.Apply(new { add_placeholder = f.IdOf("Prompt") });

        Assert.Equal(["Platzhaltertext"], StylesOf(f.Paragraph("Prompt")));
        Assert.DoesNotContain(f.Read("word/styles.xml").Descendants(W + "style"),
            s => s.Attribute(W + "styleId")?.Value == "PlaceholderText");
    }

    [Fact]
    public void AddPlaceholder_GivesEachControlADistinctId()
    {
        using var f = new Fixture();
        f.Apply(new { p = "One" }, new { p = "Two" }, new { p = "Three" });
        f.Rewrite("word/document.xml", doc => doc.Descendants(W + "p").First().AddBeforeSelf(
            new XElement(W + "sdt",
                new XElement(W + "sdtPr", new XElement(W + "id", new XAttribute(W + "val", "-123456"))),
                new XElement(W + "sdtContent", new XElement(W + "p",
                    new XAttribute(W14 + "paraId", "1A2B3C4D"), new XAttribute(W14 + "textId", "77777777"))))));

        f.Apply(new { add_placeholder = f.IdOf("One") }, new { add_placeholder = f.IdOf("Two") });
        f.Apply(new { add_placeholder = f.IdOf("Three") });

        var ids = f.Read().Descendants(W + "sdtPr").Elements(W + "id")
            .Select(id => id.Attribute(W + "val")!.Value).ToList();
        Assert.Equal(4, ids.Count);
        Assert.Equal(4, ids.Distinct().Count());
    }

    [Fact]
    public void AddPlaceholder_ClearsDirectColorSoTheStyleShows_AndKeepsFormattingForTypedText()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Prompt" }, new { edit = "PREV", color = "#FF0000", bold = true });

        f.Apply(new { add_placeholder = f.IdOf("Prompt") });

        var paragraph = f.Paragraph("Prompt");
        var runProperties = paragraph.Elements(W + "r").Single().Element(W + "rPr")!;
        Assert.Null(runProperties.Element(W + "color"));
        Assert.NotNull(runProperties.Element(W + "b"));
        Assert.Equal("rStyle", runProperties.Elements().First().Name.LocalName);

        var controlProperties = paragraph.Parent!.Parent!.Element(W + "sdtPr")!;
        Assert.Equal("rPr", controlProperties.Elements().First().Name.LocalName);
        var typed = controlProperties.Element(W + "rPr")!;
        Assert.Equal("FF0000", typed.Element(W + "color")!.Attribute(W + "val")!.Value);
        Assert.Null(typed.Element(W + "rStyle"));
    }

    [Fact]
    public void AddPlaceholder_WorksInTableCellsAndHeaders()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "Cell", "B" } } },
            new { set_header = "default", content = "Header prompt" });
        var headerName = f.PartNames().Single(name => name.Contains("header"));
        var headerId = f.Read(headerName).Descendants(W + "p").Single().Attribute(W14 + "paraId")!.Value;

        f.Apply(new { add_placeholder = f.IdOf("Cell") }, new { add_placeholder = headerId });

        Assert.Equal(W + "tc", f.Paragraph("Cell").Parent!.Parent!.Parent!.Name);
        Assert.Equal(W + "hdr", f.Read(headerName).Descendants(W + "p").Single().Parent!.Parent!.Parent!.Name);
    }

    [Fact]
    public void AddPlaceholder_DryRunDoesNotChangeTheFile()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Prompt" });
        var before = File.ReadAllBytes(f.FilePath);

        var result = f.Tool.EditWithResult(f.FilePath, JsonSerializer.SerializeToElement(
            new object[] { new { add_placeholder = f.IdOf("Prompt") } }), dryRun: true);

        Assert.Empty(result.Failed);
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
    }

    #endregion

    #region Rejected targets

    [Fact]
    public void AddPlaceholder_RejectsParagraphWithoutText()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Keep" }, new { p = "" });
        var id = f.Read().Descendants(W + "p").Last().Attribute(W14 + "paraId")!.Value;

        Assert.Contains("no text", f.EditFails(new { add_placeholder = id }));
        Assert.Contains("no text", f.EditFails(new { add_placeholder = f.IdOf("Keep"), text = "  " }));
    }

    [Fact]
    public void AddPlaceholder_RejectsParagraphAlreadyInAControl()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Prompt" });
        var id = f.IdOf("Prompt");
        f.Apply(new { add_placeholder = id });

        Assert.Contains("already inside a content control", f.EditFails(new { add_placeholder = id }));
    }

    [Theory]
    [InlineData("See [the site](https://example.com)")]
    [InlineData("Page {PAGE}")]
    public void AddPlaceholder_RejectsContentThatTypingWouldDelete(string text)
    {
        using var f = new Fixture();
        f.Apply(new { p = "Prompt" });

        Assert.Contains("would delete", f.EditFails(new { add_placeholder = f.IdOf("Prompt"), text }));
    }

    [Fact]
    public void AddPlaceholder_RejectsParagraphWithFootnote()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Prompt" }, new { add_footnote = "PREV", text = "Note" });
        var id = f.IdOf("Prompt");

        Assert.Contains("would delete", f.EditFails(new { add_placeholder = id }));
        Assert.Contains("would delete", f.EditFails(new { add_placeholder = id, text = "Replacement" }));
    }

    [Fact]
    public void AddPlaceholder_RejectsParagraphThatEndsASection()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Prompt" }, new { p = "Next" }, new { section_break = "PREV" });
        var id = f.Read().Descendants(W + "sectPr").First(s => s.Parent!.Name == W + "pPr")
            .Ancestors(W + "p").First().Attribute(W14 + "paraId")!.Value;

        Assert.Contains("ends a section", f.EditFails(new { add_placeholder = id }));
    }

    [Fact]
    public void AddPlaceholder_RejectsATableRowTarget()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "A" } } });
        var rowId = f.Read().Descendants(W + "tr").Single().Attribute(W14 + "paraId")!.Value;

        Assert.Contains("add_placeholder", f.EditFails(new { add_placeholder = rowId }));
    }

    [Fact]
    public void AddPlaceholder_IsRejectedWhenPreservingLayout()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Prompt" });

        var result = f.Tool.EditWithResult(f.FilePath,
            JsonSerializer.SerializeToElement(new object[] { new { add_placeholder = f.IdOf("Prompt") } }),
            preserveLayout: true);

        Assert.False(result.Saved);
        Assert.Contains("add_placeholder", result.Error);
    }

    #endregion

    #region Later edits

    [Fact]
    public void EditText_EndsThePlaceholderAndRemovesTheControl()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Prompt" });
        var id = f.IdOf("Prompt");
        f.Apply(new { add_placeholder = id });

        f.Apply(new { edit = id, text = "Acme Corporation" });

        var paragraph = f.Paragraph("Acme Corporation");
        Assert.Equal(W + "body", paragraph.Parent!.Name);
        Assert.Empty(f.Read().Descendants(W + "sdt"));
        Assert.Empty(StylesOf(paragraph));
    }

    [Fact]
    public void EditText_RestoresTheFormattingKeptOnTheControl()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Prompt" }, new { edit = "PREV", color = "#FF0000" });
        var id = f.IdOf("Prompt");
        f.Apply(new { add_placeholder = id });

        f.Apply(new { edit = id, text = "Acme Corporation" });

        var runProperties = f.Paragraph("Acme Corporation").Elements(W + "r").Single().Element(W + "rPr")!;
        Assert.Equal("FF0000", runProperties.Element(W + "color")!.Attribute(W + "val")!.Value);
        Assert.Null(runProperties.Element(W + "rStyle"));
    }

    [Fact]
    public void FindReplace_AlsoEndsThePlaceholder()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Hello [name]" });
        var id = f.IdOf("Hello [name]");
        f.Apply(new { add_placeholder = id });

        f.Apply(new { edit = id, find = "[name]", replace_with = "Sam" });

        Assert.Equal(W + "body", f.Paragraph("Hello Sam").Parent!.Name);
        Assert.Empty(StylesOf(f.Paragraph("Hello Sam")));
    }

    [Fact]
    public void FormattingOnlyEdit_KeepsThePlaceholder()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Prompt" });
        var id = f.IdOf("Prompt");
        f.Apply(new { add_placeholder = id });

        f.Apply(new { edit = id, alignment = "center" });

        var paragraph = f.Paragraph("Prompt");
        Assert.NotNull(paragraph.Parent!.Parent!.Element(W + "sdtPr")!.Element(W + "showingPlcHdr"));
        Assert.Equal(["PlaceholderText"], StylesOf(paragraph));
    }

    [Fact]
    public void EditText_InNonTemporaryControl_KeepsTheControlButEndsThePlaceholder()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Prompt" });
        var id = f.IdOf("Prompt");
        f.Apply(new { add_placeholder = id });
        f.Rewrite("word/document.xml", doc => doc.Descendants(W + "temporary").Remove());

        f.Apply(new { edit = id, text = "Acme Corporation" });

        var sdt = Assert.Single(f.Read().Descendants(W + "sdt"));
        Assert.Null(sdt.Element(W + "sdtPr")!.Element(W + "showingPlcHdr"));
        Assert.Equal("Acme Corporation", TextOf(sdt));
    }

    [Fact]
    public void Reword_InOneBatch()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Old prompt" });
        var id = f.IdOf("Old prompt");
        f.Apply(new { add_placeholder = id });

        f.Apply(new { edit = id, text = "New prompt" }, new { add_placeholder = id });

        var sdt = Assert.Single(f.Read().Descendants(W + "sdt"));
        Assert.Equal("New prompt", TextOf(sdt));
        Assert.Equal(["PlaceholderText"], StylesOf(f.Paragraph("New prompt")));
    }

    [Fact]
    public void DeletingThePlaceholderParagraph_RemovesTheControl()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Keep" }, new { p = "Prompt" });
        var id = f.IdOf("Prompt");
        f.Apply(new { add_placeholder = id });

        f.Apply(new { delete = id });

        Assert.Empty(f.Read().Descendants(W + "sdt"));
        Assert.DoesNotContain("Prompt", f.Read().Descendants(W + "body").Single().Value);
    }

    [Fact]
    public void MovingThePlaceholderParagraph_LeavesNoEmptyControlBehind()
    {
        using var f = new Fixture();
        f.Apply(new { p = "First" }, new { p = "Prompt" });
        var id = f.IdOf("Prompt");
        f.Apply(new { add_placeholder = id });

        f.Apply(new { move = id, before = f.IdOf("First") });

        Assert.Empty(f.Read().Descendants(W + "sdt"));
        var order = f.Read().Descendants(W + "p").Select(TextOf).Where(text => text.Length > 0);
        Assert.Equal(["Prompt", "First"], order);
    }

    [Fact]
    public void AddAfterPlaceholder_InsertsOutsideTheControl()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Prompt" });
        var id = f.IdOf("Prompt");
        f.Apply(new { add_placeholder = id });

        f.Apply(new { p = "Following", after = id });

        Assert.Equal(W + "body", f.Paragraph("Following").Parent!.Name);
        Assert.Equal(W + "sdtContent", f.Paragraph("Prompt").Parent!.Name);
    }

    [Fact]
    public void RemoveContentControls_UnwrapsThePlaceholder()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Prompt" });
        f.Apply(new { add_placeholder = f.IdOf("Prompt") });

        f.Apply(new { remove_content_controls = true });

        Assert.Empty(f.Read().Descendants(W + "sdt"));
        Assert.Equal(W + "body", f.Paragraph("Prompt").Parent!.Name);
    }

    #endregion

    private static List<string> StylesOf(XElement paragraph) => paragraph.Elements(W + "r")
        .Select(run => run.Element(W + "rPr")?.Element(W + "rStyle")?.Attribute(W + "val")?.Value)
        .OfType<string>().ToList();

    private static string TextOf(XElement element) => string.Concat(element.Descendants(W + "t").Select(t => t.Value));

    private sealed class Fixture : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "docupatch-placeholder-" + Guid.NewGuid().ToString("N"));
        private readonly ServiceProvider services = Program.BuildDirectServices();
        public string FilePath { get; }
        public EditTool Tool => services.GetRequiredService<EditTool>();

        public Fixture()
        {
            Directory.CreateDirectory(directory);
            FilePath = Path.Combine(directory, "test.docx");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), FilePath);
        }

        public XElement Paragraph(string text) => Read().Descendants(W + "p").Single(p => TextOf(p) == text);

        public string IdOf(string text) => Paragraph(text).Attribute(W14 + "paraId")!.Value;

        public EditResult Edit(params object[] commands) =>
            Tool.EditWithResult(FilePath, JsonSerializer.SerializeToElement(commands));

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

        public IReadOnlyList<string> PartNames()
        {
            using var archive = ZipFile.OpenRead(FilePath);
            return archive.Entries.Select(entry => entry.FullName).ToList();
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
}
