using System.Globalization;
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

/// <summary>Regression tests for the engine review fixes (placeholder, targets, IDs, saving).</summary>
public class EngineReviewFixTests
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace W14 = Namespaces.W14;
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace ContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";
    private static readonly XNamespace Wps = "http://schemas.microsoft.com/office/word/2010/wordprocessingShape";
    private static readonly XNamespace V = "urn:schemas-microsoft-com:vml";

    // ---- Finding 1: template placeholder ----------------------------------------------------

    [Fact]
    public void TemplatePlaceholder_EditedThenAdd_KeepsEditedContent()
    {
        using var f = new Fixture();
        var result = f.Create(new { edit = "first", text = "Title" }, new { p = "Body" });
        Assert.True(result.Saved, result.ToMarkdown());
        Assert.Equal(new[] { "Title", "Body" }, f.ParagraphTexts(f.CreatedPath));
    }

    [Fact]
    public void TemplatePlaceholder_DoesNotCarryOverToLaterBatch()
    {
        using var f = new Fixture();
        Assert.True(f.Create(new { edit = "first", text = "Title" }).Saved);
        var result = f.EditAt(f.CreatedPath, new { p = "Body" });
        Assert.True(result.Saved, result.ToMarkdown());
        Assert.Equal(new[] { "Title", "Body" }, f.ParagraphTexts(f.CreatedPath));
    }

    [Fact]
    public void TemplatePlaceholder_FormattingOnlyEditAdoptsIt()
    {
        using var f = new Fixture();
        var result = f.Create(new { edit = "first", alignment = "center" }, new { p = "Body" });
        Assert.True(result.Saved, result.ToMarkdown());
        Assert.Equal(2, f.Read("word/document.xml", f.CreatedPath).Descendants(W + "body").Single().Elements(W + "p").Count());
    }

    [Fact]
    public void TemplatePlaceholder_IsStillReplacedByFirstAdd()
    {
        using var f = new Fixture();
        var result = f.Create(new { p = "Body" }, new { p = "More" });
        Assert.True(result.Saved, result.ToMarkdown());
        Assert.Equal(new[] { "Body", "More" }, f.ParagraphTexts(f.CreatedPath));
    }

    // ---- Finding 2: PREV / first / last target-type validation -------------------------------

    [Theory]
    [InlineData("edit")]
    [InlineData("add_page_break")]
    public void PrevAfterTable_IsValidatedAsRow(string operation)
    {
        using var f = new Fixture();
        var before = File.ReadAllBytes(f.FilePath);
        var command = new Dictionary<string, object> { [operation] = "PREV" };
        if (operation == "edit") command["text"] = "x";
        var result = f.Edit(new { table = new[] { new[] { "a" } } }, command);
        Assert.False(result.Saved);
        var failure = Assert.Single(result.Failed);
        Assert.Equal("INVALID_COMMAND", failure.ErrorCode);
        Assert.Contains("'tr'", failure.Error);
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
    }

    [Fact]
    public void FirstResolvingToTable_IsRejectedForParagraphCommands()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "a" } }, before = f.FirstId });
        Assert.Equal("tbl", f.Read().Descendants(W + "body").Single().Elements().First().Name.LocalName);
        var before = File.ReadAllBytes(f.FilePath);
        var result = f.Edit(new { edit = "first", text = "x" });
        Assert.Equal("INVALID_COMMAND", Assert.Single(result.Failed).ErrorCode);
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
    }

    [Fact]
    public void PrevAfterTable_StillWorksForInsertionAndRowCommands()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "a" } } }, new { add_row = "PREV", cells = new[] { "b" } },
            new { add_after = "PREV", p = "After table" });
        var text = string.Concat(f.Read().Descendants(W + "t").Select(t => t.Value));
        Assert.Contains("ab", text);
        Assert.Contains("After table", text);
        Assert.Equal(2, f.Read().Descendants(W + "tr").Count());
    }

    // ---- Finding 3: duplicate w14:paraId ------------------------------------------------------

    [Fact]
    public void DuplicateParaIds_ExploreWorks_EditRequiresRepair_RepairKeepsFirstCopy()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Second" });
        var firstId = f.FirstId;
        f.Rewrite("word/document.xml", doc =>
            doc.Descendants(W + "p").ElementAt(1).SetAttributeValue(W14 + "paraId", firstId));

        var explored = f.Explore("full");
        Assert.DoesNotContain("DUPLICATE_PARA_IDS", explored);
        Assert.Contains("Second", explored);

        var before = File.ReadAllBytes(f.FilePath);
        var rejected = f.Edit(new { edit = firstId, text = "Changed" });
        Assert.Equal("DUPLICATE_PARA_IDS", rejected.ErrorCode);
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));

        var repair = f.Edit(new { repair_missing_ids = true });
        Assert.True(repair.Saved, repair.ToMarkdown());
        Assert.Contains("replaced 1 duplicate", repair.ToMarkdown());
        var ids = f.Read().Descendants(W + "p").Select(p => p.Attribute(W14 + "paraId")!.Value).ToList();
        Assert.Equal(firstId, ids[0]);
        Assert.Equal(ids.Count, ids.Distinct().Count());

        f.Apply(new { edit = firstId, text = "Changed" });
        Assert.Equal(new[] { "Changed", "Second" }, f.ParagraphTexts(f.FilePath));
    }

    [Fact]
    public void DuplicateParaIds_HeaderCopyIsRepairedAndBodyKeepsId()
    {
        using var f = new Fixture();
        f.Apply(new { set_header = "default", content = "Header" });
        var bodyId = f.FirstId;
        f.Rewrite("word/header1.xml", doc =>
            doc.Descendants(W + "p").Single().SetAttributeValue(W14 + "paraId", bodyId));
        Assert.Equal("DUPLICATE_PARA_IDS", f.Edit(new { edit = bodyId, text = "Body" }).ErrorCode);

        Assert.True(f.Edit(new { repair_missing_ids = true }).Saved);
        Assert.Equal(bodyId, f.FirstId);
        Assert.NotEqual(bodyId, f.Read("word/header1.xml").Descendants(W + "p").Single().Attribute(W14 + "paraId")!.Value);
    }

    [Fact]
    public void HeaderPartReferencedTwice_IsNotReportedAsDuplicateIds()
    {
        using var f = new Fixture();
        f.Apply(new { set_header = "default", content = "Header" });
        f.Rewrite("word/_rels/document.xml.rels", doc => doc.Root!.Add(new XElement(Rel + "Relationship",
            new XAttribute("Id", "rIdSecondHeaderRef"),
            new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/header"),
            new XAttribute("Target", "header1.xml"))));

        var result = f.Edit(new { edit = f.FirstId, text = "Body" });

        Assert.True(result.Saved, result.ToMarkdown());
    }

    [Fact]
    public void DuplicateParaIds_InNonStandardPartName_AreRepaired()
    {
        using var f = new Fixture();
        f.Apply(new { set_header = "default", content = "Header" });
        var bodyId = f.FirstId;
        using (var archive = ZipFile.Open(f.FilePath, ZipArchiveMode.Update))
        {
            // Move the header to a name the old repair filter ignored, carrying the body paragraph's ID.
            XDocument header;
            using (var stream = archive.GetEntry("word/header1.xml")!.Open()) header = XDocument.Load(stream);
            header.Descendants(W + "p").Single().SetAttributeValue(W14 + "paraId", bodyId);
            archive.GetEntry("word/header1.xml")!.Delete();
            using (var output = archive.CreateEntry("word/pageTop.xml").Open()) header.Save(output);
            Rewrite(archive, "word/_rels/document.xml.rels", rels =>
                rels.Root!.Elements(Rel + "Relationship").Single(r => r.Attribute("Target")?.Value == "header1.xml")
                    .SetAttributeValue("Target", "pageTop.xml"));
            Rewrite(archive, "[Content_Types].xml", types =>
                types.Root!.Elements(ContentTypes + "Override")
                    .Single(o => o.Attribute("PartName")?.Value == "/word/header1.xml")
                    .SetAttributeValue("PartName", "/word/pageTop.xml"));
        }
        Assert.Equal("DUPLICATE_PARA_IDS", f.Edit(new { edit = bodyId, text = "Body" }).ErrorCode);

        Assert.True(f.Edit(new { repair_missing_ids = true }).Saved);

        Assert.True(f.Edit(new { edit = bodyId, text = "Body" }).Saved);
        Assert.NotEqual(bodyId, f.Read("word/pageTop.xml").Descendants(W + "p").Single().Attribute(W14 + "paraId")!.Value);
    }

    [Fact]
    public void AlternateContentFallbackCopies_AreNotAddressableOrDuplicates()
    {
        using var f = new Fixture();
        const string boxId = "1A2B3C4D";
        f.Rewrite("word/document.xml", doc =>
        {
            XElement TextBoxParagraph(string text) => new(W + "p",
                new XAttribute(W14 + "paraId", boxId), new XAttribute(W14 + "textId", "77777777"),
                new XElement(W + "r", new XElement(W + "t", text)));
            doc.Descendants(W + "p").First().Add(new XElement(W + "r",
                new XElement(Namespaces.Mc + "AlternateContent",
                    new XElement(Namespaces.Mc + "Choice", new XAttribute("Requires", "wps"),
                        new XElement(W + "drawing", new XElement(Wps + "txbx",
                            new XElement(W + "txbxContent", TextBoxParagraph("Choice text"))))),
                    new XElement(Namespaces.Mc + "Fallback",
                        new XElement(W + "pict", new XElement(V + "textbox",
                            new XElement(W + "txbxContent", TextBoxParagraph("Fallback text"))))))));
        });

        f.Apply(new { edit = boxId, text = "Edited" });
        var document = f.Read();
        Assert.Equal("Edited", string.Concat(document.Descendants(Namespaces.Mc + "Choice").Descendants(W + "t").Select(t => t.Value)));
        Assert.Equal("Fallback text", string.Concat(document.Descendants(Namespaces.Mc + "Fallback").Descendants(W + "t").Select(t => t.Value)));
    }

    // ---- Finding 4: culture-invariant edit_lists_where filter -------------------------------

    [Theory]
    [InlineData("1.27cm")]
    [InlineData("36pt")]
    [InlineData("0.5in")]
    public void EditListsWhere_CurrentIndentUnitsSelectTheSameTargetsAsTheHandler(string indent)
    {
        using var f = new Fixture();
        f.Apply(new { numbered = new[] { "One", "Two" } }, new { bullet = new[] { "Dot" } });
        var abstractNumId = int.Parse(f.Read("word/numbering.xml").Descendants(W + "abstractNum").Last()
            .Attribute(W + "abstractNumId")!.Value, CultureInfo.InvariantCulture);
        var filter = JsonSerializer.SerializeToElement(new { current_indent = indent });
        var result = f.Edit(new { edit_lists_where = filter, reassign_to = abstractNumId });
        Assert.True(result.Saved, result.ToMarkdown());
        // Every list item was reassigned (so the handler matched them) without collateral damage.
        // Separate lists keep separate num instances, all on the target abstractNum.
        var numbering = f.Read("word/numbering.xml");
        var numIds = f.Read().Descendants(W + "numId").Select(n => n.Attribute(W + "val")!.Value).Distinct().ToList();
        Assert.NotEmpty(numIds);
        Assert.All(numIds, numId => Assert.Equal(abstractNumId.ToString(CultureInfo.InvariantCulture),
            numbering.Descendants(W + "num").Single(n => n.Attribute(W + "numId")?.Value == numId)
                .Element(W + "abstractNumId")!.Attribute(W + "val")!.Value));
    }

    [Theory]
    [InlineData("\"0.5in\"", 720)]
    [InlineData("\"1.27cm\"", 720)]
    [InlineData("\"12.7mm\"", 720)]
    [InlineData("\"36pt\"", 720)]
    [InlineData("\"720\"", 720)]
    [InlineData("720", 720)]
    public void EditListsWhere_CurrentIndentFilterParsesInvariantly(string json, int expectedTwips)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal(expectedTwips, CommandExecutor.ParseFilterIndentTwips(JsonSerializer.Deserialize<JsonElement>(json)));
        }
        finally { CultureInfo.CurrentCulture = originalCulture; }
    }

    [Theory]
    [InlineData("abcin")]
    [InlineData("1.2.3cm")]
    [InlineData("wide")]
    public void EditListsWhere_MalformedCurrentIndentIsInvalidCommand(string indent)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            using var f = new Fixture();
            f.Apply(new { numbered = new[] { "One" } });
            var before = File.ReadAllBytes(f.FilePath);
            var filter = JsonSerializer.SerializeToElement(new { current_indent = indent });
            var result = f.Edit(new { edit_lists_where = filter, reassign_to = 0 });
            Assert.False(result.Saved);
            Assert.Equal("INVALID_COMMAND", result.ErrorCode ?? result.Failed.Single().ErrorCode);
            Assert.Equal(before, File.ReadAllBytes(f.FilePath));
        }
        finally { CultureInfo.CurrentCulture = originalCulture; }
    }

    // ---- Finding 5: preserve_layout ----------------------------------------------------------

    [Theory]
    [InlineData("[{\"add_after\":\"A1B2C3D4\",\"table\":[[\"A\",\"B\"]]}]")]
    [InlineData("[{\"after\":\"A1B2C3D4\",\"table\":[[\"A\",\"B\"]]}]")]
    [InlineData("[{\"add_before\":\"A1B2C3D4\",\"table\":[[\"A\"]]}]")]
    public void PreserveLayout_RejectsTablesInsertedWithPositioningKeys(string json)
    {
        var validator = new CommandValidator(NullLogger<CommandValidator>.Instance);
        using var document = JsonDocument.Parse(json);
        validator.ValidateCommands(document.RootElement);
        var exception = Assert.Throws<InvalidCommandException>(() => validator.ValidatePreserveLayout(document.RootElement));
        Assert.Contains("table", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PreserveLayout_StillAllowsPositionedParagraphs()
    {
        var validator = new CommandValidator(NullLogger<CommandValidator>.Instance);
        using var document = JsonDocument.Parse("[{\"add_after\":\"A1B2C3D4\",\"p\":\"Text\"},{\"add_after\":\"A1B2C3D4\",\"text\":\"Text\"}]");
        validator.ValidateCommands(document.RootElement);
        validator.ValidatePreserveLayout(document.RootElement);
    }

    // ---- Finding 6: bookmark IDs across parts ------------------------------------------------

    [Fact]
    public void BookmarkIds_AreUniqueAcrossHeaderBatches()
    {
        using var f = new Fixture();
        f.Apply(new { set_header = "default", content = "Header" });
        var headerId = f.Read("word/header1.xml").Descendants(W + "p").Single().Attribute(W14 + "paraId")!.Value;
        f.Apply(new { add_bookmark = headerId, bookmark_name = "First" });
        f.Apply(new { add_bookmark = headerId, bookmark_name = "Second" });
        var ids = f.Read("word/header1.xml").Descendants(W + "bookmarkStart").Select(b => b.Attribute(W + "id")!.Value).ToList();
        Assert.Equal(2, ids.Count);
        Assert.Equal(2, ids.Distinct().Count());

        f.Apply(new { delete_bookmark = "First" });
        var header = f.Read("word/header1.xml");
        Assert.Equal("Second", header.Descendants(W + "bookmarkStart").Single().Attribute(W + "name")!.Value);
        Assert.Single(header.Descendants(W + "bookmarkEnd"));
    }

    // ---- Finding 7: read-only destination ---------------------------------------------------

    [Fact]
    public void ReadOnlyDestination_IsRejectedWithoutChangingAnything()
    {
        using var f = new Fixture();
        var before = File.ReadAllBytes(f.FilePath);
        File.SetAttributes(f.FilePath, File.GetAttributes(f.FilePath) | FileAttributes.ReadOnly);
        try
        {
            var result = f.Edit(new { p = "Added" });
            Assert.False(result.Saved);
            Assert.Equal("DESTINATION_READ_ONLY", result.ErrorCode);
            Assert.Equal(before, File.ReadAllBytes(f.FilePath));
            Assert.True(File.GetAttributes(f.FilePath).HasFlag(FileAttributes.ReadOnly));
            Assert.Equal(new[] { f.FilePath }, Directory.GetFiles(f.Directory, "*.docx*"));
            Assert.Empty(Directory.GetFiles(f.Directory, "*.recovery.docx"));
        }
        finally
        {
            File.SetAttributes(f.FilePath, File.GetAttributes(f.FilePath) & ~FileAttributes.ReadOnly);
        }
    }

    [Fact]
    public void Save_PreservesDestinationAttributes()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        File.SetAttributes(f.FilePath, File.GetAttributes(f.FilePath) | FileAttributes.Hidden);
        f.Apply(new { p = "Added" });
        Assert.True(File.GetAttributes(f.FilePath).HasFlag(FileAttributes.Hidden));
        Assert.Empty(Directory.GetFiles(f.Directory, "*.recovery.docx"));
    }

    [Fact]
    public void Warnings_AreReportedInMarkdownAndJson()
    {
        var result = new EditResult { Saved = true, OutputPath = "x.docx" };
        result.Succeeded.Add(new CommandResult { Success = true, Details = "done" });
        result.Warnings.Add(FileVersion.RecoveryWarning("C:\\docs\\.x.docx.abc.recovery.docx"));
        Assert.Contains(".x.docx.abc.recovery.docx", result.ToMarkdown());
        Assert.Contains(".x.docx.abc.recovery.docx", JsonSerializer.Serialize(result.ToJsonObject()));
    }

    // ---- Finding 8: new core.xml content type -----------------------------------------------

    [Fact]
    public void SetMetadata_CreatingCorePropertiesAddsContentTypeAndRelationship()
    {
        using var f = new Fixture();
        using (var archive = ZipFile.Open(f.FilePath, ZipArchiveMode.Update))
        {
            archive.GetEntry("docProps/core.xml")!.Delete();
            Rewrite(archive, "[Content_Types].xml", doc => doc.Root!.Elements(ContentTypes + "Override")
                .Where(o => o.Attribute("PartName")?.Value == "/docProps/core.xml").Remove());
            Rewrite(archive, "_rels/.rels", doc => doc.Root!.Elements(Rel + "Relationship")
                .Where(r => r.Attribute("Target")?.Value == "docProps/core.xml").Remove());
        }

        f.Apply(new { set_metadata = new { title = "Report" } });

        Assert.Contains("Report", f.Read("docProps/core.xml").ToString());
        Assert.Single(f.Read("[Content_Types].xml").Root!.Elements(ContentTypes + "Override"), o =>
            o.Attribute("PartName")?.Value == "/docProps/core.xml" &&
            o.Attribute("ContentType")?.Value == "application/vnd.openxmlformats-package.core-properties+xml");
        Assert.Single(f.Read("_rels/.rels").Root!.Elements(Rel + "Relationship"), r =>
            r.Attribute("Target")?.Value == "docProps/core.xml");
    }

    // ---- Finding 9: pre-existing relationship imperfections ---------------------------------

    [Fact]
    public void PreExistingDanglingRelationship_DoesNotBlockSaves()
    {
        using var f = new Fixture();
        f.Rewrite("word/_rels/document.xml.rels", doc => doc.Root!.Add(new XElement(Rel + "Relationship",
            new XAttribute("Id", "rIdStale"),
            new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/customXml"),
            new XAttribute("Target", "../customXml/item1.xml"))));

        f.Apply(new { p = "Added" });
        f.Apply(new { add_image = f.FirstId, file = f.ImagePath }); // new internal relationship still validated
        f.Apply(new { add_hyperlink = f.FirstId, text = "Link", url = "https://example.com" });
        Assert.Contains("rIdStale", f.Read("word/_rels/document.xml.rels").ToString());
    }

    [Theory]
    [InlineData("/word/media/my%20image.png", "word/media/My Image.PNG", true)]
    [InlineData("word/document.xml", "/WORD/Document.xml", true)]
    [InlineData("word/media/image1.png", "word/media/image2.png", false)]
    public void PartNames_CompareCaseInsensitivelyAndDecoded(string left, string right, bool same)
    {
        Assert.Equal(same, PackagePaths.SamePartName(left, right));
    }

    // ---- Finding 10: template creation leaves no stray files --------------------------------

    [Fact]
    public void TemplateCreation_WithSeparateOutput_LeavesNothingAtSource()
    {
        using var f = new Fixture();
        var output = Path.Combine(f.Directory, "output.docx");
        var result = f.CreateWith(f.CreatedPath, output, new { p = "Body" });
        Assert.True(result.Saved, result.ToMarkdown());
        Assert.Equal(output, result.OutputPath);
        Assert.False(File.Exists(f.CreatedPath));
        Assert.Equal(new[] { "Body" }, f.ParagraphTexts(output));
    }

    [Fact]
    public void TemplateCreation_FailureOrExceptionLeavesNothingAndRetryWorks()
    {
        using var f = new Fixture();
        var failed = f.Create(new { edit = "FFFFFFF0", text = "missing" });
        Assert.False(failed.Saved);
        Assert.False(File.Exists(f.CreatedPath));

        // Raised during target analysis, outside the per-command error handling.
        var filter = JsonSerializer.SerializeToElement(new { current_indent = "badin" });
        var thrown = f.Create(new { p = "Body" }, new { edit_lists_where = filter, reassign_to = 0 });
        Assert.False(thrown.Saved);
        Assert.False(File.Exists(f.CreatedPath));

        Assert.True(f.Create(new { p = "Body" }).Saved);
        Assert.True(File.Exists(f.CreatedPath));
    }

    // ---- Finding 11: save-time structural invariants ----------------------------------------

    [Fact]
    public void StructuralInvariants_DetectEachViolationKind()
    {
        XElement Row(params object[] content) => new(W + "tr", new XAttribute(W14 + "paraId", "00000001"), content);
        XElement Cell(params object[] content) => new(W + "tc", content);
        XElement Para() => new(W + "p");
        XElement Grid(int columns) => new(W + "tblGrid", Enumerable.Range(0, columns).Select(_ => new XElement(W + "gridCol")));

        var document = new XDocument(new XElement(W + "body",
            new XElement(W + "tbl", Row(Cell(Para()))),                                   // no grid
            new XElement(W + "tbl", Grid(1), Para(), Row(Cell(Para()))),                  // p in tbl
            new XElement(W + "tbl", Grid(1), Row(new XElement(W + "r"), Cell(Para()))),   // r in tr
            new XElement(W + "tbl", Grid(1), Row()),                                      // row without cells
            new XElement(W + "tbl", Grid(1), Row(Cell(new XElement(W + "tbl")))),         // cell not ending in p
            new XElement(W + "tbl", Grid(2), Row(Cell(Para())))));                        // grid mismatch

        var kinds = StructuralInvariants.Collect([document]).Select(v => v.Kind).ToList();
        Assert.Contains(StructuralViolation.MissingGrid, kinds);
        Assert.Contains(StructuralViolation.ContentInTable, kinds);
        Assert.Contains(StructuralViolation.ContentInRow, kinds);
        Assert.Contains(StructuralViolation.RowWithoutCells, kinds);
        Assert.Contains(StructuralViolation.CellWithoutFinalParagraph, kinds);
        Assert.Contains(StructuralViolation.GridMismatch, kinds);
    }

    [Fact]
    public void StructuralInvariants_SeeThroughContentControlAndCustomXmlWrappers()
    {
        var cell = new XElement(W + "tc", new XElement(W + "sdt", new XElement(W + "sdtPr"),
            new XElement(W + "sdtContent", new XElement(W + "p"))));
        var table = new XElement(W + "tbl",
            new XElement(W + "tblGrid", new XElement(W + "gridCol"), new XElement(W + "gridCol")),
            new XElement(W + "customXml", new XElement(W + "tr",
                new XElement(W + "trPr", new XElement(W + "gridBefore", new XAttribute(W + "val", "1"))),
                new XElement(W + "sdt", new XElement(W + "sdtContent", cell)))));
        Assert.Empty(StructuralInvariants.Collect([new XDocument(new XElement(W + "body", table))]));
    }

    [Fact]
    public void PreExistingTableOddity_DoesNotBlockEditsButNewViolationsDo()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "A", "B" }, new[] { "C", "D" } } });
        f.Rewrite("word/document.xml", doc => doc.Descendants(W + "tblGrid").Single().Remove());
        var rowId = f.Read().Descendants(W + "tr").First().Attribute(W14 + "paraId")!.Value;
        var cellParagraphId = f.Read().Descendants(W + "tc").First().Elements(W + "p").Single().Attribute(W14 + "paraId")!.Value;

        f.Apply(new { p = "Unrelated" });
        f.Apply(new { edit = cellParagraphId, text = "Edited cell" });

        // Deleting a cell's only paragraph would leave a cell Word cannot open.
        var before = File.ReadAllBytes(f.FilePath);
        var result = f.Edit(new { delete = cellParagraphId });
        Assert.False(result.Saved);
        Assert.Contains(result.ErrorCode ?? result.Failed.Single().ErrorCode, new[] { "INVALID_STRUCTURE", "INVALID_COMMAND" });
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
        Assert.NotNull(rowId);
    }

    [Fact]
    public void ChangeStyle_FromLocalizedDefaultStyle_TargetsUnstyledParagraphs()
    {
        using var f = new Fixture();
        f.Apply(new { p = "One" }, new { p = "Two" });
        f.Rewrite("word/styles.xml", doc =>
        {
            var normal = doc.Descendants(W + "style").Single(s => s.Attribute(W + "type")?.Value == "paragraph" &&
                s.Attribute(W + "default")?.Value == "1");
            var oldId = normal.Attribute(W + "styleId")!.Value;
            normal.SetAttributeValue(W + "styleId", "Standard");
            foreach (var reference in doc.Descendants().Where(e => e.Name.LocalName is "basedOn" or "next" &&
                         e.Attribute(W + "val")?.Value == oldId))
                reference.SetAttributeValue(W + "val", "Standard");
        });
        f.Rewrite("word/document.xml", doc => doc.Descendants(W + "pStyle").Remove());
        var target = f.Read("word/styles.xml").Descendants(W + "style")
            .First(s => s.Attribute(W + "type")?.Value == "paragraph" && s.Attribute(W + "default") == null)
            .Attribute(W + "styleId")!.Value;

        f.Apply(new { change_style = "Standard", to = target });

        Assert.All(f.Read().Descendants(W + "body").Single().Elements(W + "p"), p =>
            Assert.Equal(target, p.Element(W + "pPr")?.Element(W + "pStyle")?.Attribute(W + "val")?.Value));
    }

    [Fact]
    public void FindReplace_DoesNotCrossNonBreakingHyphensAndExplainsViewText()
    {
        using var f = new Fixture();
        f.Apply(new { p = "email" });
        f.Rewrite("word/document.xml", doc =>
        {
            var run = doc.Descendants(W + "t").Single(t => t.Value == "email").Parent!;
            run.Elements(W + "t").Remove();
            run.Add(new XElement(W + "t", "e"), new XElement(W + "noBreakHyphen"), new XElement(W + "t", "mail"));
        });
        var id = f.Read().Descendants(W + "noBreakHyphen").Single().Ancestors(W + "p").First().Attribute(W14 + "paraId")!.Value;
        var before = File.ReadAllBytes(f.FilePath);

        // "e-mail" is what explore shows; it spans the hyphen element.
        var viewText = f.Edit(new { edit = id, find = "e-mail", replace_with = "mail" });
        Assert.False(viewText.Saved);
        Assert.Contains("non-breaking hyphen", viewText.ToMarkdown());

        // Concatenated w:t text would otherwise match across the hyphen and strand it.
        var concatenated = f.Edit(new { edit = id, find = "email", replace_with = "post" });
        Assert.False(concatenated.Saved);
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
    }

    [Fact]
    public void FindReplace_SpansInvisibleSoftHyphens()
    {
        using var f = new Fixture();
        f.Apply(new { p = "We cooperate daily" });
        f.Rewrite("word/document.xml", doc =>
        {
            var run = doc.Descendants(W + "t").Single(t => t.Value == "We cooperate daily").Parent!;
            run.Elements(W + "t").Remove();
            run.Add(new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), "We co"),
                new XElement(W + "softHyphen"),
                new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), "operate daily"));
        });
        var id = f.Read().Descendants(W + "softHyphen").Single().Ancestors(W + "p").First().Attribute(W14 + "paraId")!.Value;

        f.Apply(new { edit = id, find = "cooperate", replace_with = "work" });

        var paragraph = f.Read().Descendants(W + "p").Single(p => p.Attribute(W14 + "paraId")?.Value == id);
        Assert.Equal("We work daily", string.Concat(paragraph.Descendants(W + "t").Select(t => t.Value)));
        Assert.Empty(paragraph.Descendants(W + "softHyphen"));
    }

    [Theory]
    [InlineData("sdt")]
    [InlineData("customXml")]
    public void RowCommands_RejectTablesWithWrappedRows(string wrapper)
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "A", "B" }, new[] { "C", "D" } } });
        f.Rewrite("word/document.xml", doc =>
        {
            var row = doc.Descendants(W + "tr").Last();
            var wrapped = wrapper == "sdt"
                ? new XElement(W + "sdt", new XElement(W + "sdtPr"), new XElement(W + "sdtContent", new XElement(row)))
                : new XElement(W + "customXml", new XAttribute(W + "element", "item"), new XElement(row));
            row.ReplaceWith(wrapped);
        });
        var rowId = f.Read().Descendants(W + "tr").First().Attribute(W14 + "paraId")!.Value;
        var before = File.ReadAllBytes(f.FilePath);

        var result = f.Edit(new { add_row = rowId, cells = new[] { "E", "F" } });

        Assert.False(result.Saved);
        Assert.Contains("content control", result.ToMarkdown());
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
    }

    [Fact]
    public void SetWatermark_ReplacesWatermarkWrittenInItsOwnParagraphByEarlierVersions()
    {
        using var f = new Fixture();
        f.Apply(new { set_header = "default", content = "Company" });
        // Earlier DocuPatch versions put the watermark in a separate first header paragraph.
        f.Rewrite("word/header1.xml", doc => doc.Root!.AddFirst(new XElement(W + "p",
            new XAttribute(W14 + "paraId", "1A2B3C4D"), new XAttribute(W14 + "textId", "77777777"),
            new XElement(W + "r", new XElement(W + "pict",
                new XElement(V + "shape", new XAttribute("id", "PowerPlusWaterMarkObject1")))))));

        f.Apply(new { set_watermark = "DRAFT" });

        var header = f.Read("word/header1.xml");
        Assert.Contains("Company", header.ToString());
        Assert.Single(header.Descendants(V + "shape"), shape =>
            shape.Attribute("id")?.Value.Contains("watermark", StringComparison.OrdinalIgnoreCase) == true);
    }

    [Fact]
    public void AddSectionBreak_SetsTypeOnNextBreakInsideContentControl()
    {
        using var f = new Fixture();
        f.Apply(new { p = "A" }, new { p = "B" }, new { p = "C" });
        f.Rewrite("word/document.xml", doc =>
        {
            var body = doc.Descendants(W + "body").Single();
            var b = body.Elements(W + "p").Single(p => p.Value == "B");
            var pPr = b.Element(W + "pPr") ?? new XElement(W + "pPr");
            if (pPr.Parent == null) b.AddFirst(pPr);
            var sectPr = new XElement(body.Element(W + "sectPr")!);
            sectPr.Elements(W + "type").Remove();
            pPr.Add(sectPr);
            b.ReplaceWith(new XElement(W + "sdt", new XElement(W + "sdtPr"), new XElement(W + "sdtContent", new XElement(b))));
        });
        var aId = f.Read().Descendants(W + "p").Single(p => p.Value == "A").Attribute(W14 + "paraId")!.Value;
        var finalTypeBefore = f.Read().Descendants(W + "body").Single().Element(W + "sectPr")!
            .Element(W + "type")?.Attribute(W + "val")?.Value;

        f.Apply(new { add_section_break = aId, type = "continuous" });

        var body = f.Read().Descendants(W + "body").Single();
        var wrappedBreak = body.Element(W + "sdt")!.Descendants(W + "sectPr").Single();
        Assert.Equal("continuous", wrappedBreak.Element(W + "type")?.Attribute(W + "val")?.Value);
        Assert.Equal(finalTypeBefore, body.Element(W + "sectPr")!.Element(W + "type")?.Attribute(W + "val")?.Value);
    }

    [Fact]
    public void Color_AcceptsAutomaticColorOnAddAndEdit()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Added", color = "auto" }, new { p = "Edited" });
        var editedId = f.Read().Descendants(W + "p").Single(p => p.Value == "Edited").Attribute(W14 + "paraId")!.Value;

        f.Apply(new { edit = editedId, color = "Auto" });

        Assert.All(f.Read().Descendants(W + "p").Where(p => p.Value is "Added" or "Edited"), p =>
            Assert.Equal("auto", p.Elements(W + "r").Descendants(W + "color").Single().Attribute(W + "val")?.Value));
    }

    [Fact]
    public void SetList_OnConsecutiveParagraphsFormsOneNumberedList()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Intro" }, new { p = "A" }, new { p = "B" }, new { p = "C" });
        var ids = f.Read().Descendants(W + "body").Single().Elements(W + "p")
            .Select(p => p.Attribute(W14 + "paraId")!.Value).ToArray();

        f.Apply(new { set_list = ids[^3], type = "numbered" }, new { set_list = ids[^2], type = "numbered" },
            new { set_list = ids[^1], type = "numbered" }, new { numbered = new[] { "Separate" } });

        var numIds = f.Read().Descendants(W + "body").Single().Elements(W + "p")
            .Select(p => p.Descendants(W + "numId").SingleOrDefault()?.Attribute(W + "val")?.Value).ToArray()[^5..];
        Assert.Null(numIds[0]);
        Assert.Single(numIds[1..4].Distinct());
        Assert.NotEqual(numIds[1], numIds[4]);
    }

    // ---- helpers ----------------------------------------------------------------------------

    private static void Rewrite(ZipArchive archive, string part, Action<XDocument> change)
    {
        XDocument doc;
        using (var stream = archive.GetEntry(part)!.Open()) doc = XDocument.Load(stream);
        change(doc);
        archive.GetEntry(part)!.Delete();
        using var output = archive.CreateEntry(part).Open();
        doc.Save(output);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly ServiceProvider services = Program.BuildDirectServices();
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "docupatch-engine-" + Guid.NewGuid().ToString("N"));
        public string FilePath { get; }
        public string ImagePath { get; }
        public string CreatedPath => Path.Combine(Directory, "created.docx");
        public string FirstId => Read().Descendants(W + "p").First().Attribute(W14 + "paraId")!.Value;

        public Fixture()
        {
            System.IO.Directory.CreateDirectory(Directory);
            FilePath = Path.Combine(Directory, "test.docx");
            ImagePath = Path.Combine(Directory, "pixel.png");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), FilePath);
            File.WriteAllBytes(ImagePath, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j3ioAAAAASUVORK5CYII="));
        }

        public EditResult Edit(params object[] commands) => EditAt(FilePath, commands);

        public EditResult EditAt(string path, params object[] commands) => services.GetRequiredService<EditTool>()
            .EditWithResult(path, JsonSerializer.SerializeToElement(commands));

        public EditResult Create(params object[] commands) => CreateWith(CreatedPath, null, commands);

        public EditResult CreateWith(string source, string? output, params object[] commands) =>
            services.GetRequiredService<EditTool>().EditWithResult(source, JsonSerializer.SerializeToElement(commands),
                output: output, template: Path.Combine(AppContext.BaseDirectory, "blank.docx"));

        public void Apply(params object[] commands)
        {
            var result = Edit(commands);
            Assert.True(result.Saved, result.ToMarkdown());
        }

        public XDocument Read(string part = "word/document.xml", string? path = null)
        {
            using var archive = ZipFile.OpenRead(path ?? FilePath);
            using var stream = archive.GetEntry(part)!.Open();
            return XDocument.Load(stream);
        }

        public string[] ParagraphTexts(string path) => Read("word/document.xml", path)
            .Descendants(W + "body").Single().Elements(W + "p")
            .Select(p => string.Concat(p.Descendants(W + "t").Select(t => t.Value)))
            .ToArray();

        public void Rewrite(string part, Action<XDocument> change)
        {
            using var archive = ZipFile.Open(FilePath, ZipArchiveMode.Update);
            EngineReviewFixTests.Rewrite(archive, part, change);
        }

        public string Explore(string view) => services.GetRequiredService<ExploreTool>().Explore(FilePath, view, refresh: true);

        public void Dispose()
        {
            services.Dispose();
            foreach (var file in System.IO.Directory.GetFiles(Directory))
                File.SetAttributes(file, FileAttributes.Normal);
            System.IO.Directory.Delete(Directory, true);
        }
    }
}
