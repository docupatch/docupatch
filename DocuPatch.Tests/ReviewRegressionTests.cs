using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using DocuPatch.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocuPatch.Tests;

public class ReviewRegressionTests
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace V = "urn:schemas-microsoft-com:vml";
    private static readonly XNamespace O = "urn:schemas-microsoft-com:office:office";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";

    [Theory]
    [InlineData("0in")]
    [InlineData("-1in")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("999999999in")]
    [InlineData("badin")]
    public void InvalidImageDimensions_AreRejectedWithoutSaving(string width)
    {
        using var f = new Fixture();
        var before = File.ReadAllBytes(f.FilePath);
        foreach (var command in new object[]
        {
            new { add_image = f.FirstId, file = f.ImagePath, width },
            new { set_watermark = new { image = f.ImagePath }, width }
        })
        {
            var result = f.Edit(command);
            Assert.False(result.Saved);
            Assert.Equal("INVALID_COMMAND", result.Failed.Single().ErrorCode);
            Assert.Equal(before, File.ReadAllBytes(f.FilePath));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImageDimensions_AreIndependentOfMachineLocale(bool watermark)
    {
        var originalCulture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            using var f = new Fixture();
            object command = watermark ? new { set_watermark = new { image = f.ImagePath }, width = "1.5in" }
                : new { add_image = f.FirstId, file = f.ImagePath, width = "1.5in" };
            f.Apply(command);
            var content = f.Read(watermark ? "word/header1.xml" : "word/document.xml");
            Assert.Equal("1371600", content.Descendants(Namespaces.Wp + "extent").Single().Attribute("cx")?.Value);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = originalCulture; }
    }

    [Theory]
    [InlineData("comments")]
    [InlineData("footnotes")]
    [InlineData("endnotes")]
    public void ProtectedAnnotationContent_RejectsUnexpectedMutation(string part)
    {
        var paragraph = new XElement(W + "p", new XAttribute(Namespaces.W14 + "paraId", "12345678"),
            new XElement(W + "r", new XElement(W + "t", "Protected note")));
        var document = new XDocument(new XElement(W + part, paragraph));
        var structure = new DocumentStructure();
        structure.AllElements["12345678"] = (part, paragraph);
        var guard = new SafetyGuard(NullLogger<SafetyGuard>.Instance);
        var session = guard.BeginEdit(structure, []);
        paragraph.Descendants(W + "t").Single().Value = "Unexpected change";
        Assert.Throws<CollateralDamageException>(() => guard.ValidateNoCollateralDamage(structure, session));
    }

    [Theory]
    [InlineData("footnote")]
    [InlineData("endnote")]
    public void DeleteNote_PreservesOtherRunContent(string kind)
    {
        using var f = new Fixture();
        f.Apply(new Dictionary<string, object> { [$"add_{kind}"] = f.FirstId, ["text"] = "A note" });
        f.Rewrite("word/document.xml", doc =>
        {
            var run = doc.Descendants(W + $"{kind}Reference").Single().Parent!;
            run.Add(new XElement(W + "t", "KEEP THIS BODY TEXT"), new XElement(W + "tab"));
        });
        f.Apply(new Dictionary<string, object> { [$"delete_{kind}"] = f.FirstId });
        var body = f.Read();
        Assert.Contains("KEEP THIS BODY TEXT", body.ToString());
        Assert.Single(body.Descendants(W + "tab"));
        Assert.Empty(body.Descendants(W + $"{kind}Reference"));
    }

    [Theory]
    [InlineData("comment")]
    [InlineData("footnote")]
    [InlineData("endnote")]
    public void AnnotationSelector_ChoosesSecondAndRejectsAmbiguity(string kind)
    {
        using var f = new Fixture();
        f.Apply(new Dictionary<string, object> { [$"add_{kind}"] = f.FirstId, ["text"] = "First note" },
            new Dictionary<string, object> { [$"add_{kind}"] = f.FirstId, ["text"] = "Second note" });
        var references = f.Read().Descendants(W + $"{kind}Reference").ToList();
        var secondId = int.Parse(references[1].Attribute(W + "id")!.Value);
        var before = File.ReadAllBytes(f.FilePath);
        var failure = f.Edit(new Dictionary<string, object> { [$"delete_{kind}"] = f.FirstId });
        Assert.Contains("annotation_id", failure.Failed.Single().Error);
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
        f.Apply(new Dictionary<string, object> { [$"delete_{kind}"] = f.FirstId, ["annotation_id"] = secondId });
        Assert.Single(f.Read().Descendants(W + $"{kind}Reference"));
        var notes = f.Read($"word/{kind}s.xml");
        Assert.Contains("First note", notes.ToString());
        Assert.DoesNotContain("Second note", notes.ToString());
    }

    [Theory]
    [InlineData("comment")]
    [InlineData("footnote")]
    [InlineData("endnote")]
    public void AnnotationLinks_AreSavedAndDiscoverable(string kind)
    {
        using var f = new Fixture();
        f.Apply(new Dictionary<string, object> { [$"add_{kind}"] = f.FirstId,
            ["text"] = $"Unique {kind} [Source](https://example.com/{kind})" });
        var note = f.Read($"word/{kind}s.xml");
        var link = note.Descendants(W + "hyperlink").Single();
        var id = link.Attribute(Namespaces.R + "id")!.Value;
        var relationships = f.Read($"word/_rels/{kind}s.xml.rels");
        Assert.Equal($"https://example.com/{kind}", relationships.Root!.Elements(Rel + "Relationship")
            .Single(e => e.Attribute("Id")?.Value == id).Attribute("Target")?.Value);
        var paragraphId = link.Ancestors(W + "p").Single().Attribute(Namespaces.W14 + "paraId")!.Value;
        var full = f.Explore("full");
        Assert.Contains($"Unique {kind}", full);
        Assert.Contains($"https://example.com/{kind}", full);
        Assert.Contains(paragraphId, f.Explore("targets"));
        Assert.Contains("annotation_id:", full);
        Assert.Contains(f.FirstId, full);
        Assert.Contains($"https://example.com/{kind}", f.Explore("links"));
    }

    [Theory]
    [InlineData("add_comment")]
    [InlineData("add_footnote")]
    [InlineData("add_endnote")]
    [InlineData("add_bookmark")]
    [InlineData("add_hyperlink")]
    [InlineData("add_image")]
    public void InlineAdditions_DoNotReplacePrev(string operation)
    {
        using var f = new Fixture();
        var command = new Dictionary<string, object> { [operation] = "PREV" };
        if (operation is not ("add_bookmark" or "add_image")) command["text"] = "Annotation";
        if (operation == "add_bookmark") command["bookmark_name"] = "Anchor";
        if (operation == "add_hyperlink") command["url"] = "https://example.com";
        if (operation == "add_image") command["file"] = f.ImagePath;
        f.Apply(new { p = "First" }, command, new { p = "Second", after = "PREV" });
        var text = f.Read().Descendants(W + "t").Select(e => e.Value).ToList();
        Assert.True(text.IndexOf("First") < text.IndexOf("Second"));
    }

    [Theory]
    [InlineData("document")]
    [InlineData("header1")]
    [InlineData("footnotes")]
    public void DeleteBookmark_WorksAcrossContentParts(string part)
    {
        using var f = new Fixture();
        if (part == "header1") f.Apply(new { set_header = "default", content = "Header" });
        if (part == "footnotes") f.Apply(new { add_footnote = f.FirstId, text = "Footnote" });
        var id = f.Read($"word/{part}.xml").Descendants(W + "p").Last().Attribute(Namespaces.W14 + "paraId")!.Value;
        f.Apply(new { add_bookmark = id, bookmark_name = "Anchor" });
        f.Apply(new { delete_bookmark = "Anchor" });
        Assert.Empty(f.Read($"word/{part}.xml").Descendants(W + "bookmarkStart"));
        Assert.Empty(f.Read($"word/{part}.xml").Descendants(W + "bookmarkEnd"));
    }

    [Fact]
    public void RangedBookmarkAndCommentDeletion_ProtectsUnrelatedParagraphs()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Last" }, new { add_comment = "PREV", text = "A comment" },
            new { add_bookmark = "PREV", bookmark_name = "Range" });
        f.Rewrite("word/document.xml", doc =>
        {
            var first = doc.Descendants(W + "p").First();
            foreach (var name in new[] { "bookmarkStart", "commentRangeStart" })
            {
                var marker = doc.Descendants(W + name).Single();
                marker.Remove(); first.Add(marker);
            }
        });
        var lastId = f.Read().Descendants(W + "p").Last().Attribute(Namespaces.W14 + "paraId")!.Value;
        f.Apply(new { delete_bookmark = "Range" }, new { delete_comment = lastId });
        Assert.Empty(f.Read().Descendants(W + "bookmarkStart"));
        Assert.Empty(f.Read().Descendants(W + "commentRangeStart"));
        Assert.Contains("Last", f.Read().ToString());
    }

    [Fact]
    public void DuplicateBookmarkName_IsRejectedWithoutSaving()
    {
        using var f = new Fixture();
        f.Apply(new { add_bookmark = f.FirstId, bookmark_name = "Anchor" });
        var before = File.ReadAllBytes(f.FilePath);
        var result = f.Edit(new { add_bookmark = f.FirstId, bookmark_name = "anchor" });
        Assert.Contains("already exists", result.Failed.Single().Error);
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Watermarks_RoundTripWithoutRemovingOrdinaryShapes(bool image)
    {
        using var f = new Fixture();
        f.Apply(new { set_header = "default", content = "Company" });
        f.Rewrite("word/header1.xml", doc => doc.Descendants(W + "p").Single().Add(
            new XElement(W + "r", new XElement(W + "pict", new XElement(V + "shape",
                new XAttribute("id", "CompanyLogo"), new XAttribute(O + "spid", "_x0000_s3000"))))));
        object command = image ? new { set_watermark = new { image = f.ImagePath }, width = "2in", opacity = 0.25 }
            : new { set_watermark = "DRAFT", font = "Arial", opacity = 0.25 };
        f.Apply(command);
        Assert.Contains("CompanyLogo", f.Read("word/header1.xml").ToString());
        Assert.All(f.Read("word/header1.xml").Descendants(W + "p"), p => Assert.NotNull(p.Attribute(Namespaces.W14 + "paraId")));
        Assert.DoesNotContain("MISSING_PARA_IDS", f.Explore("full"));
        f.Apply(command); // replacement must pass fingerprint checks too
        // The watermark is anchored in the existing header paragraph, so no blank line is added.
        Assert.Single(f.Read("word/header1.xml").Descendants(W + "p"));
        if (image)
        {
            var drawing = Assert.Single(f.Read("word/header1.xml").Descendants(W + "drawing"));
            Assert.Equal("25000", drawing.Descendants(Namespaces.A + "alphaModFix").Single().Attribute("amt")?.Value);
            Assert.Equal("1", drawing.Element(Namespaces.Wp + "anchor")?.Attribute("behindDoc")?.Value);
        }
        else Assert.Single(f.Read("word/header1.xml").Descendants(V + "shape"), e =>
            e.Attribute("id")?.Value.Contains("Watermark", StringComparison.OrdinalIgnoreCase) == true);
        f.Apply(new { remove_watermark = true });
        var header = f.Read("word/header1.xml").ToString();
        Assert.Contains("CompanyLogo", header);
        Assert.Contains("Company", header);
        Assert.DoesNotContain("Watermark", header, StringComparison.OrdinalIgnoreCase);
        Assert.Single(f.Read("word/header1.xml").Descendants(W + "p"));
    }

    [Fact]
    public void Watermark_UsesLiveSectionReferencesAndDoesNotDuplicateSharedHeaders()
    {
        using var f = new Fixture();
        f.Apply(new { set_header = "default", content = "Shared" }, new { set_watermark = "DRAFT" });
        Assert.Single(f.Read().Descendants(W + "headerReference"));
        f.Rewrite("word/document.xml", doc =>
        {
            var first = doc.Descendants(W + "p").First();
            var pPr = first.Element(W + "pPr");
            if (pPr == null) { pPr = new XElement(W + "pPr"); first.AddFirst(pPr); }
            pPr.Add(new XElement(doc.Descendants(W + "sectPr").Last()));
        });
        f.Apply(new { set_watermark = "FINAL" });
        Assert.Single(f.Read("word/header1.xml").Descendants(V + "shape"));
        Assert.Contains("Shared", f.Read("word/header1.xml").ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReferenceThatWasAlreadyBroken_DoesNotBlockUnrelatedEdits(bool dryRun)
    {
        using var f = new Fixture();
        f.Rewrite("word/document.xml", doc => doc.Descendants(W + "p").First().Add(
            new XElement(W + "hyperlink", new XAttribute(Namespaces.R + "id", "missing"),
                new XElement(W + "r", new XElement(W + "t", "Broken link"))),
            new XElement(W + "hyperlink", new XAttribute(Namespaces.R + "id", ""),
                new XElement(W + "r", new XElement(W + "t", "Empty link")))));
        var result = f.EditWithOptions([new { p = "Added" }], dryRun);
        Assert.Null(result.ErrorCode);
        Assert.Equal(!dryRun, result.Saved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DryRunAndSave_BothRejectANewUnresolvedRelationship(bool dryRun)
    {
        using var f = new Fixture();
        var before = File.ReadAllBytes(f.FilePath);
        using var services = Program.BuildDirectServices();
        var structure = services.GetRequiredService<DocumentReader>().Load(f.FilePath);
        structure.Document.Descendants(W + "p").First().Add(
            new XElement(W + "hyperlink", new XAttribute(Namespaces.R + "id", "missing")));
        structure.DirtyParts.Add("document");
        var error = Assert.Throws<DocumentCorruptionException>(() =>
            services.GetRequiredService<DocumentWriter>().Save(structure, validateOnly: dryRun));
        Assert.Contains("unresolved relationship references: missing", error.Message);
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
    }

    [Fact]
    public void SuccessfulDryRun_ValidatesPackageWithoutPublishingOrMutatingCache()
    {
        using var f = new Fixture();
        var before = File.ReadAllBytes(f.FilePath);
        var result = f.EditWithOptions([new { set_watermark = "DRAFT" }], true);
        Assert.Null(result.Error);
        Assert.True(result.PackageIntegrityValid);
        Assert.True(result.ProtectedElementsValid);
        Assert.False(result.Saved);
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
        f.Apply(new { p = "After dry run" });
        Assert.Empty(f.Read().Descendants(W + "headerReference"));
    }

    [Fact]
    public void FailedProtectedCheck_DoesNotClaimValidationSucceeded()
    {
        var result = new EditResult { Error = "Unexpected change", ErrorCode = "ELEMENT_MODIFIED", ProtectedElementsValid = false };
        result.Succeeded.Add(new CommandResult { Success = true });
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.ToJsonObject()));
        var validation = json.RootElement.GetProperty("validation");
        Assert.False(validation.GetProperty("safety_checks_passed").GetBoolean());
        Assert.Equal("failed", validation.GetProperty("protected_elements").GetString());
        Assert.Equal("not run", validation.GetProperty("package_integrity").GetString());
    }

    [Fact]
    public void AddColumn_PopulatesEveryRow()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "A", "B" }, new[] { "C", "D" } } });
        var id = f.Read().Descendants(W + "tr").First().Attribute(Namespaces.W14 + "paraId")!.Value;
        f.Apply(new { add_column = id, cells = new[] { "E", "F" } });
        var rows = f.Read().Descendants(W + "tr").ToList();
        Assert.Equal(new[] { "E", "F" }, rows.Select(row => string.Concat(row.Elements(W + "tc").Last().Descendants(W + "t").Select(e => e.Value))));
    }

    [Theory]
    [InlineData("{\"titel\":\"Report\"}")]
    [InlineData("{\"title\":123}")]
    [InlineData("{\"title\":\"A\",\"title\":\"B\"}")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void InvalidMetadata_FailsWithoutSaving(string metadata)
    {
        using var f = new Fixture();
        var before = File.ReadAllBytes(f.FilePath);
        var result = f.Edit(new { set_metadata = JsonSerializer.Deserialize<JsonElement>(metadata) });
        Assert.False(result.Saved);
        Assert.Equal("INVALID_COMMAND", result.Failed.Single().ErrorCode);
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
    }

    [Fact]
    public void TemplateCreation_PreservesTextlessDrawingAndLaterTextRuns()
    {
        using var f = new Fixture();
        f.Apply(new { add_image = f.FirstId, file = f.ImagePath });
        f.Rewrite("word/document.xml", doc => doc.Descendants(W + "p").First().Add(
            new XElement(W + "r", new XElement(W + "t", "")),
            new XElement(W + "r", new XElement(W + "t", "Template text"))));
        var result = f.Create(new { p = "Added paragraph" });
        Assert.True(result.Saved, result.ToMarkdown());
        using var archive = ZipFile.OpenRead(f.CreatedPath);
        using var stream = archive.GetEntry("word/document.xml")!.Open();
        var output = XDocument.Load(stream);
        Assert.Single(output.Descendants(W + "drawing"));
        Assert.Contains("Template text", output.ToString());
        Assert.Contains("Added paragraph", output.ToString());
    }

    [Fact]
    public void InvalidTemplate_DoesNotLeaveDestinationBehind()
    {
        using var f = new Fixture();
        f.Rewrite("word/document.xml", doc => doc.Descendants(W + "p").First().Attribute(Namespaces.W14 + "paraId")!.Remove());
        var result = f.Create(new { p = "Added" });
        Assert.Equal("MISSING_PARA_IDS", result.ErrorCode);
        Assert.False(File.Exists(f.CreatedPath));
    }

    [Fact]
    public void HeaderSelection_UsesSectionsCreatedEarlierInBatch()
    {
        using var f = new Fixture();
        f.Apply(new { add_section_break = f.FirstId }, new { set_header = "default", section = 1, content = "First section" },
            new { set_header = "default", section = 2, content = "Second section" });
        var sections = f.Read().Descendants(W + "sectPr").ToList();
        Assert.Equal(2, sections.Count);
        Assert.NotEqual(sections[0].Element(W + "headerReference")?.Attribute(Namespaces.R + "id")?.Value,
            sections[1].Element(W + "headerReference")?.Attribute(Namespaces.R + "id")?.Value);
        Assert.Contains("First section", f.Read("word/header1.xml").ToString());
        Assert.Contains("Second section", f.Read("word/header2.xml").ToString());
    }

    [Fact]
    public void HeaderTableLinksAndFields_UseTheirOwnPart()
    {
        using var f = new Fixture();
        f.Apply(new { p = "[Body](https://example.com/body)" },
            new { set_header = "default", content = "[Header](https://example.com/header)" });
        var headerId = f.Read("word/header1.xml").Descendants(W + "p").Single().Attribute(Namespaces.W14 + "paraId")!.Value;
        f.Apply(new { table = new[] { new[] { "[Table](https://example.com/table) {PAGE}" } }, after = headerId });
        var rowId = f.Read("word/header1.xml").Descendants(W + "tr").Single().Attribute(Namespaces.W14 + "paraId")!.Value;
        f.Apply(new { add_row = rowId, cells = new[] { "[Row](https://example.com/row)" } },
            new { add_column = rowId, cells = new[] { "[Column](https://example.com/column)", "" } });
        var header = f.Read("word/header1.xml");
        Assert.Single(header.Descendants(W + "instrText"));
        var relationships = f.Read("word/_rels/header1.xml.rels");
        foreach (var label in new[] { "header", "table", "row", "column" })
        {
            Assert.Contains($"https://example.com/{label}", relationships.ToString());
            Assert.Contains($"https://example.com/{label}", f.Explore("full"));
        }
        Assert.DoesNotContain("https://example.com/table", f.Read("word/_rels/document.xml.rels").ToString());
    }

    [Fact]
    public void ColumnInsertionInsideMerge_ExpandsSpanAndRejectsDiscardedValues()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "A", "B", "C" }, new[] { "D", "E", "F" } } });
        var rowId = f.Read().Descendants(W + "tr").First().Attribute(Namespaces.W14 + "paraId")!.Value;
        f.Apply(new { merge_cells = rowId, start = 0, count = 2 });
        var before = File.ReadAllBytes(f.FilePath);
        var rejected = f.Edit(new { add_column = rowId, index = 0, cells = new[] { "Cannot insert here", "Value" } });
        Assert.False(rejected.Saved);
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
        f.Apply(new { add_column = rowId, index = 0, cells = new[] { "", "New value" } });
        Assert.Equal("3", f.Read().Descendants(W + "gridSpan").Single().Attribute(W + "val")?.Value);
        Assert.Contains("New value", f.Read().ToString());
        Assert.Contains("B", f.Read().ToString());
    }

    [Theory]
    [InlineData("true")]
    [InlineData("123")]
    [InlineData("\"red\"")]
    public void InvalidBackground_IsRejected(string value)
    {
        using var f = new Fixture();
        var result = f.Edit(new { set_background = JsonSerializer.Deserialize<JsonElement>(value) });
        Assert.False(result.Saved);
        Assert.Equal("INVALID_COMMAND", result.Failed.Single().ErrorCode);
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(3)]
    public void AddColumn_RejectsOutOfRangeIndex(int index)
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "A", "B" } } });
        var id = f.Read().Descendants(W + "tr").Single().Attribute(Namespaces.W14 + "paraId")!.Value;
        Assert.False(f.Edit(new { add_column = id, index }).Saved);
        Assert.False(f.Edit(new { add_column = id, cells = new[] { "One", "Extra" } }).Saved);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "docupatch-review-" + Guid.NewGuid().ToString("N"));
        private readonly ServiceProvider services = Program.BuildDirectServices();
        public string FilePath { get; }
        public string ImagePath { get; }
        public string CreatedPath => Path.Combine(directory, "created.docx");
        public string FirstId => Read().Descendants(W + "p").First().Attribute(Namespaces.W14 + "paraId")!.Value;
        public Fixture()
        {
            Directory.CreateDirectory(directory);
            FilePath = Path.Combine(directory, "test.docx");
            ImagePath = Path.Combine(directory, "pixel.png");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), FilePath);
            File.WriteAllBytes(ImagePath, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j3ioAAAAASUVORK5CYII="));
        }
        public EditResult Edit(params object[] commands) => EditWithOptions(commands, false);
        public EditResult Create(params object[] commands) => services.GetRequiredService<EditTool>()
            .EditWithResult(CreatedPath, JsonSerializer.SerializeToElement(commands), template: FilePath);
        public EditResult EditWithOptions(object[] commands, bool dryRun) => services.GetRequiredService<EditTool>()
            .EditWithResult(FilePath, JsonSerializer.SerializeToElement(commands), dryRun: dryRun);
        public void Apply(params object[] commands)
        {
            var result = Edit(commands);
            Assert.True(result.Saved, result.ToMarkdown());
        }
        public XDocument Read(string part = "word/document.xml")
        {
            using var archive = ZipFile.OpenRead(FilePath);
            using var stream = archive.GetEntry(part)!.Open();
            return XDocument.Load(stream);
        }
        public void Rewrite(string part, Action<XDocument> change)
        {
            var doc = Read(part); change(doc);
            using var archive = ZipFile.Open(FilePath, ZipArchiveMode.Update);
            archive.GetEntry(part)!.Delete();
            using var stream = archive.CreateEntry(part).Open();
            doc.Save(stream);
        }
        public string Explore(string view) => services.GetRequiredService<ExploreTool>().Explore(FilePath, view, refresh: true);
        public void Dispose() { services.Dispose(); Directory.Delete(directory, true); }
    }
}
