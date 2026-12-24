using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;

namespace DocuPatch.Tests;

/// <summary>Regression tests for the second engine review (validation, targeting, packaging, results).</summary>
public class EngineReviewRound2Tests
{
    private static readonly CommandValidator Validator = new(NullLogger<CommandValidator>.Instance);

    private static void Validate(string json)
    {
        using var document = JsonDocument.Parse(json);
        Validator.ValidateCommand(document.RootElement, 0);
    }

    private static InvalidCommandException Rejects(string json, string expected)
    {
        var exception = Assert.Throws<InvalidCommandException>(() => Validate(json));
        Assert.Contains(expected, exception.Message, StringComparison.OrdinalIgnoreCase);
        return exception;
    }

    /// <summary>Every single-line JSON example in help() must pass command validation.</summary>
    [Fact]
    public void HelpExamples_PassOptionValidation()
    {
        var docs = (Dictionary<string, string>)typeof(HelpTool)
            .GetField("_commandDocs", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var failures = new List<string>();
        var checkedCount = 0;
        foreach (var (topic, text) in docs)
        {
            var inJson = false;
            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("```")) { inJson = line.StartsWith("```json"); continue; }
                if (!inJson || !line.StartsWith('{')) continue;
                var commentAt = line.IndexOf("} //", StringComparison.Ordinal);
                if (commentAt > 0) line = line[..(commentAt + 1)];
                JsonDocument document;
                try { document = JsonDocument.Parse(line); }
                catch (JsonException) { continue; } // Illustrative placeholders such as [...]
                using (document)
                {
                    if (document.RootElement.ValueKind != JsonValueKind.Object ||
                        !document.RootElement.EnumerateObject().Any(p => CommandValidator.SupportedOperations.Contains(p.Name)))
                        continue;
                    checkedCount++;
                    try { Validator.ValidateCommand(document.RootElement, 0); }
                    catch (InvalidCommandException exception) { failures.Add($"{topic}: {line} -> {exception.Message}"); }
                }
            }
        }

        Assert.True(checkedCount > 100, $"Only {checkedCount} help examples were checked");
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Theory]
    [InlineData("""{"delete":"11111111","text":"r"}""", "'text' is not valid for 'delete'")]
    [InlineData("""{"move":"11111111","after":"22222222","text":"c"}""", "'text' is not valid for 'move'")]
    [InlineData("""{"p":"x","count":2}""", "'count' is not valid for 'p'")]
    [InlineData("""{"p":"x","url":"https://example.com"}""", "'url' is not valid for 'p'")]
    [InlineData("""{"h1":"x","level":2}""", "'level' is not valid for 'h1'")]
    [InlineData("""{"edit":"11111111","type":"bullet"}""", "'type' is not valid for 'edit'")]
    [InlineData("""{"edit":"11111111","section":2}""", "'section' is not valid for 'edit'")]
    [InlineData("""{"edit":"11111111","width":"2in"}""", "'width' is not valid for 'edit'")]
    [InlineData("""{"edit":"11111111","position":"before"}""", "'position' is not valid for 'edit'")]
    [InlineData("""{"edit":"11111111","outline_level":2}""", "'outline_level' is not valid for 'edit'")]
    [InlineData("""{"p":"x","text":"y"}""", "'text' is not valid for 'p'")]
    [InlineData("""{"bullet":["a"],"number_format":"upperRoman"}""", "'number_format' is not valid for 'bullet'")]
    [InlineData("""{"table":[["a"]],"layout":"fixed"}""", "'layout' is not valid for 'table'")]
    public void InapplicableOptions_AreRejected(string json, string expected) => Rejects(json, expected);

    [Theory]
    [InlineData("""{"p":"x","after":"11111111","before":"22222222"}""")]
    [InlineData("""{"add_after":"11111111","p":"x","after":"22222222"}""")]
    [InlineData("""{"add_after":"11111111","text":"x","before":"22222222"}""")]
    [InlineData("""{"move":"11111111","after":"22222222","to":"last"}""")]
    [InlineData("""{"table":[["a"]],"add_before":"11111111","after":"22222222"}""")]
    public void MoreThanOnePosition_IsRejected(string json) => Rejects(json, "more than one position");

    [Theory]
    [InlineData("""{"add_section_break":"11111111","type":"nextPage","break_type":"continuous"}""")]
    [InlineData("""{"add_hyperlink":"11111111","url":"https://example.com","bookmark_name":"b"}""")]
    public void ContradictoryOptions_AreRejected(string json) => Rejects(json, "cannot be combined");

    [Theory]
    [InlineData("""{"p":"x","after":"11111111","bold":true,"style":"Normal","alignment":"center"}""")]
    [InlineData("""{"add_after":"11111111","text":"x","italic":true}""")]
    [InlineData("""{"edit":"11111111","text":"x","all_caps":true,"text_shading":"FF0000"}""")]
    [InlineData("""{"move":"11111111","to":"last"}""")]
    [InlineData("""{"numbered":["a"],"start":3,"number_format":"lowerRoman","after":"11111111"}""")]
    [InlineData("""{"set_watermark":{"image":"x.png"},"width":"2in","opacity":0.5}""")]
    [InlineData("""{"table":[["a"]],"bold":true,"header":false}""")]
    [InlineData("""{"set_header":"default","content":"x","section":1,"alignment":"right"}""")]
    public void ApplicableOptions_AreAccepted(string json) => Validate(json);

    [Fact]
    public void OperationOptionsTable_CoversEveryOperation()
    {
        foreach (var operation in CommandValidator.SupportedOperations)
            Assert.NotNull(CommandValidator.GetOperationOptions(operation));
    }

    // ----- Helpers for document-level tests -----

    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace W14 = Namespaces.W14;
    private static readonly XNamespace ContentTypesNs = "http://schemas.openxmlformats.org/package/2006/content-types";

    /// <summary>Runs one edit request with arbitrary parameters through a fresh direct runner.</summary>
    private static DirectResponse RunEdit(object parameters)
    {
        using var services = Program.BuildDirectServices();
        return services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(new { tool = "edit", @params = parameters }));
    }

    private static string Text(DirectResponse response) => (response.ErrorInfo?.Message ?? "") + "\n" + response.Result;

    private static EditFixture ThreeParagraphs()
    {
        var fixture = new EditFixture();
        fixture.Edit(new { p = "A" }, new { p = "B" }, new { p = "C" });
        RemoveBlankParagraph(fixture);
        return fixture;
    }

    /// <summary>The fixture copies blank.docx, whose empty paragraph stays when content is added to an existing file.</summary>
    private static void RemoveBlankParagraph(EditFixture fixture) =>
        fixture.Edit(new { delete = fixture.ParagraphId("") });

    private static string ExploreOutline(string path)
    {
        using var services = Program.BuildDirectServices();
        var response = services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(new
        {
            tool = "explore", @params = new { source = path, view = "outline" }
        }));
        Assert.True(response.Ok, Text(response));
        return response.Result!;
    }

    private static List<string> BodyTexts(EditFixture fixture) =>
        fixture.Read("word/document.xml").Root!.Element(W + "body")!.Elements(W + "p").Select(p => p.Value).ToList();

    private static string MainContentType(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        using var stream = archive.GetEntry("[Content_Types].xml")!.Open();
        return XDocument.Load(stream).Root!.Elements(ContentTypesNs + "Override")
            .Single(o => o.Attribute("PartName")?.Value == "/word/document.xml").Attribute("ContentType")!.Value;
    }

    private static void SetMainContentType(string path, string contentType)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Update);
        var entry = archive.GetEntry("[Content_Types].xml")!;
        XDocument types;
        using (var stream = entry.Open()) types = XDocument.Load(stream);
        types.Root!.Elements(ContentTypesNs + "Override")
            .Single(o => o.Attribute("PartName")?.Value == "/word/document.xml").SetAttributeValue("ContentType", contentType);
        entry.Delete();
        using var output = archive.CreateEntry("[Content_Types].xml").Open();
        types.Save(output);
    }

    // ----- Finding 3: PREV/first/last resolve at run time -----

    [Fact]
    public void AliasTargets_ResolveWhenEachCommandRuns()
    {
        using var fixture = ThreeParagraphs();
        fixture.Edit(new { edit = "PREV", text = "c2" });
        Assert.Equal(["A", "B", "c2"], BodyTexts(fixture));

        fixture.Edit(new { delete = "last" }, new { edit = "last", text = "b2" });
        Assert.Equal(["A", "b2"], BodyTexts(fixture));

        fixture.Edit(new { move = fixture.ParagraphId("A"), after = fixture.ParagraphId("b2") }, new { edit = "first", text = "b3" });
        Assert.Equal(["b3", "A"], BodyTexts(fixture));

        fixture.Edit(new { delete = "PREV" });
        Assert.Equal(["b3"], BodyTexts(fixture));
    }

    [Fact]
    public void DeleteLast_RemovesATrailingTable()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "A" }, new { table = new[] { new[] { "a", "b" }, new[] { "c", "d" } } });
        RemoveBlankParagraph(fixture);
        fixture.Edit(new { delete = "last" });
        Assert.Empty(fixture.Read("word/document.xml").Descendants(W + "tbl"));
        Assert.Equal(["A"], BodyTexts(fixture));
    }

    // ----- Finding 9: a move's destination container is an intended change -----

    [Fact]
    public void Move_ParagraphIntoTableCell_IsNotCollateralDamage()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "A" }, new { table = new[] { new[] { "a", "b" } } }, new { p = "Z" });
        var cellParagraph = fixture.Read("word/document.xml").Descendants(W + "tc").First().Element(W + "p")!
            .Attribute(W14 + "paraId")!.Value;
        fixture.Edit(new { move = fixture.ParagraphId("Z"), after = cellParagraph });
        Assert.Equal(2, fixture.Read("word/document.xml").Descendants(W + "tc").First().Elements(W + "p").Count());
    }

    // ----- Finding 2: package kind follows the output extension -----

    [Fact]
    public void DotxTemplate_CreatesADocxWordCanOpen()
    {
        using var fixture = new EditFixture();
        var template = Path.ChangeExtension(fixture.Path, ".dotx");
        File.Copy(fixture.Path, template);
        SetMainContentType(template, PackageKind.TemplateMain);

        var output = Path.Combine(Path.GetDirectoryName(fixture.Path)!, "from-template.docx");
        var created = RunEdit(new { source = output, template, commands = new object[] { new { p = "Body" } } });
        Assert.True(created.Ok, Text(created));
        Assert.Equal(PackageKind.DocumentMain, MainContentType(output));

        var copy = Path.Combine(Path.GetDirectoryName(fixture.Path)!, "edited.docx");
        var edited = RunEdit(new { source = template, output = copy, commands = new object[] { new { p = "More" } } });
        Assert.True(edited.Ok, Text(edited));
        Assert.Equal(PackageKind.DocumentMain, MainContentType(copy));
        Assert.Equal(PackageKind.TemplateMain, MainContentType(template));
    }

    [Fact]
    public void MacroEnabledSource_CannotBeSavedAsDocx()
    {
        using var fixture = new EditFixture();
        var macro = Path.ChangeExtension(fixture.Path, ".docm");
        File.Copy(fixture.Path, macro);
        SetMainContentType(macro, PackageKind.MacroDocumentMain);
        var output = Path.ChangeExtension(fixture.Path, ".out.docx");

        var result = RunEdit(new { source = macro, output, commands = new object[] { new { p = "x" } } });
        Assert.False(result.Ok);
        Assert.Contains("INCOMPATIBLE_OUTPUT_TYPE", Text(result));
        Assert.False(File.Exists(output));
    }

    // ----- Findings 6, 7: destination checks in dry runs; empty batches -----

    [Fact]
    public void DryRunAndTemplateCreation_CheckTheOutputFolder()
    {
        using var fixture = new EditFixture();
        var missing = Path.Combine(Path.GetDirectoryName(fixture.Path)!, "no-such-folder", "out.docx");

        var dryRun = RunEdit(new { source = fixture.Path, output = missing, dry_run = true, commands = new object[] { new { p = "x" } } });
        Assert.False(dryRun.Ok);
        Assert.Contains("OUTPUT_DIRECTORY_NOT_FOUND", Text(dryRun));

        var created = RunEdit(new { source = missing, template = "blank", commands = new object[] { new { p = "x" } } });
        Assert.False(created.Ok);
        Assert.Contains("OUTPUT_DIRECTORY_NOT_FOUND", Text(created));
    }

    [Fact]
    public void EmptyCommandList_IsRejectedAndCreatesNothing()
    {
        using var fixture = new EditFixture();
        var output = Path.Combine(Path.GetDirectoryName(fixture.Path)!, "never.docx");
        var result = RunEdit(new { source = output, template = "blank", commands = Array.Empty<object>() });
        Assert.False(result.Ok);
        Assert.Contains("empty", Text(result));
        Assert.False(File.Exists(output));
        fixture.EditFails("empty");
    }

    // ----- Finding 8: removed headers/footers leave nothing behind -----

    [Fact]
    public void RemoveHeaderAndFooter_DeletesTheirParts()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { set_header = "default", content = "Secret header" }, new { set_footer = "default", content = "Footer" });
        Assert.True(fixture.HasPart("word/header1.xml"));
        fixture.Edit(new { remove_header = "default" }, new { remove_footer = "default" });

        Assert.False(fixture.HasPart("word/header1.xml"));
        Assert.False(fixture.HasPart("word/footer1.xml"));
        var overrides = fixture.Read("[Content_Types].xml").Root!.Elements(ContentTypesNs + "Override")
            .Select(o => o.Attribute("PartName")!.Value).ToList();
        Assert.DoesNotContain(overrides, name => name.Contains("header") || name.Contains("footer"));
        Assert.DoesNotContain("header", fixture.Read("word/_rels/document.xml.rels").ToString());
    }

    // ----- Finding 11: corrupt and unsupported files -----

    [Fact]
    public void CorruptAndStrictFiles_GiveSpecificErrors()
    {
        using var fixture = new EditFixture();
        var notZip = Path.ChangeExtension(fixture.Path, ".notzip.docx");
        File.WriteAllText(notZip, "not a zip");
        Assert.Contains("DOCUMENT_CORRUPTION", Text(RunEdit(new { source = notZip, commands = new object[] { new { p = "x" } } })));

        var badXml = Path.ChangeExtension(fixture.Path, ".badxml.docx");
        File.Copy(fixture.Path, badXml);
        using (var archive = ZipFile.Open(badXml, ZipArchiveMode.Update))
        {
            archive.GetEntry("word/styles.xml")!.Delete();
            using var writer = new StreamWriter(archive.CreateEntry("word/styles.xml").Open());
            writer.Write("<w:styles");
        }
        var badXmlResult = Text(RunEdit(new { source = badXml, commands = new object[] { new { p = "x" } } }));
        Assert.Contains("DOCUMENT_CORRUPTION", badXmlResult);
        Assert.Contains("word/styles.xml", badXmlResult);

        var strict = Path.ChangeExtension(fixture.Path, ".strict.docx");
        File.Copy(fixture.Path, strict);
        using (var archive = ZipFile.Open(strict, ZipArchiveMode.Update))
        {
            archive.GetEntry("word/document.xml")!.Delete();
            using var writer = new StreamWriter(archive.CreateEntry("word/document.xml").Open());
            writer.Write("""<w:document xmlns:w="http://purl.oclc.org/ooxml/wordprocessingml/main"><w:body/></w:document>""");
        }
        Assert.Contains("UNSUPPORTED_FORMAT", Text(RunEdit(new { source = strict, commands = new object[] { new { p = "x" } } })));
    }

    // ----- Finding 12: XML-invalid characters are named -----

    [Fact]
    public void ControlCharacterInStyleName_IsAnInvalidCommand()
    {
        using var fixture = new EditFixture();
        var message = fixture.EditFails("U+0001", new { create_style = "Bad\u0001Name" });
        Assert.Contains("INVALID_COMMAND", message);
    }

    // ----- Finding 13 and (b): failed batches report the whole batch and failure details -----

    [Fact]
    public void FailedBatch_CountsCommandsNotRunAndShowsDetails()
    {
        using var fixture = ThreeParagraphs();
        var message = fixture.EditFails("1/4 commands failed, 3 not run",
            new { edit = "DEADBEEF", text = "x" }, new { p = "1" }, new { p = "2" }, new { p = "3" });
        Assert.Contains("[1]-[3] not run", message);
        Assert.Contains("explore()", message);          // suggestion
        Assert.Contains("requested_id: DEADBEEF", message); // context
    }

    // ----- (a): created IDs are every created paragraph/row, nothing else -----

    [Fact]
    public void CreatedIds_ListEveryParagraphAndNoRelationshipIds()
    {
        using var fixture = new EditFixture();
        var result = fixture.Edit(new { bullet = new[] { "one", "two", "three" } },
            new { add_hyperlink = "PREV", url = "https://example.com", text = "link" });
        var created = result.Split('\n').Single(line => line.StartsWith("Created IDs:"));
        foreach (var item in new[] { "one", "two", "three" })
            Assert.Contains(fixture.ParagraphId(item == "three" ? "threelink" : item), created);
        Assert.DoesNotContain("rId", created);
    }

    // ----- (c): new documents carry no template author or dates -----

    [Fact]
    public void TemplateCreation_ResetsCoreProperties()
    {
        using var fixture = new EditFixture();
        var output = Path.Combine(Path.GetDirectoryName(fixture.Path)!, "fresh.docx");
        Assert.True(RunEdit(new { source = output, template = "blank", commands = new object[] { new { p = "x" } } }).Ok);
        using var archive = ZipFile.OpenRead(output);
        using var stream = archive.GetEntry("docProps/core.xml")!.Open();
        var core = XDocument.Load(stream).Root!;
        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        XNamespace cp = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
        XNamespace dcterms = "http://purl.org/dc/terms/";
        Assert.Null(core.Element(dc + "creator"));
        Assert.Null(core.Element(cp + "lastModifiedBy"));
        Assert.Equal("1", core.Element(cp + "revision")?.Value);
        Assert.StartsWith(DateTime.UtcNow.ToString("yyyy-MM-dd"), core.Element(dcterms + "created")!.Value);
    }

    // ----- Finding 10: one size syntax everywhere -----

    [Fact]
    public void Sizes_UseOneSyntaxEverywhere()
    {
        using var fixture = ThreeParagraphs();
        var id = fixture.ParagraphId("A");
        fixture.EditFails("whole number of twips", new { edit = id, tabs = new[] { new { pos = "0.5" } } });
        fixture.EditFails("whole number of twips", new { add_after = id, bullet = new[] { "x" }, list_indent = "0.5" });
        fixture.Edit(new { edit_section = "document", margins = new { left = "96px" } });
        Assert.Equal("1440", fixture.Read("word/document.xml").Descendants(W + "pgMar").Single().Attribute(W + "left")?.Value);
        fixture.Edit(new { edit = id, tabs = new[] { new { pos = "25.4mm" } } });
        Assert.Equal("1440", fixture.Paragraph("A").Descendants(W + "tab").Single().Attribute(W + "pos")?.Value);
    }

    // ----- Finding 5: preserve_layout target-dependent checks -----

    [Fact]
    public void PreserveLayout_RejectsSectionBreakAndTableChangesByTarget()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "S1" }, new { p = "S2" }, new { table = new[] { new[] { "a" } } });
        var s1 = fixture.ParagraphId("S1");
        fixture.Edit(new { add_section_break = s1 });
        var row = fixture.RowIds()[0];

        foreach (var (command, expected) in new (object, string)[]
                 {
                     (new { delete = s1 }, "section break"),
                     (new { move = row, after = s1 }, "changes a table"),
                     (new { add_after = s1, bullet = new[] { "x" }, list_indent = "3in" }, "list_indent")
                 })
        {
            var result = RunEdit(new { source = fixture.Path, preserve_layout = true, commands = new[] { command } });
            Assert.False(result.Ok);
            Assert.Contains(expected, Text(result));
        }
    }

    // ----- Finding 14: MCP failures set isError; commands is an array -----

    [Fact]
    public void McpTools_FlagFailuresAndDescribeCommandsAsArray()
    {
        var failed = StrictArgumentsTool.MarkFailure(new CallToolResult
        {
            Content = [new TextContentBlock { Text = "✗ 1/1 commands failed" }]
        });
        Assert.True(failed.IsError);
        var ok = StrictArgumentsTool.MarkFailure(new CallToolResult
        {
            Content = [new TextContentBlock { Text = "✓ 1/1 commands applied" }]
        });
        Assert.NotEqual(true, ok.IsError); // The stable SDK omits the optional flag on success.

        var edit = StrictArgumentsTool.FromAssembly(typeof(Program).Assembly).Single(tool => tool.ProtocolTool.Name == "edit");
        var commands = edit.ProtocolTool.InputSchema.GetProperty("properties").GetProperty("commands");
        Assert.Equal("array", commands.GetProperty("type").GetString());
    }

    // ----- Finding 15: direct mode answers a malformed line and continues -----

    [Theory]
    [InlineData("{\"tool\":\"help\"}}", false)]
    [InlineData("{\"tool\":\"help\"}", false)]
    [InlineData("not json", false)]
    [InlineData("{\"tool\":", true)]
    [InlineData("{\"text\":\"}", true)]
    public void DirectMode_BuffersOnlyUnfinishedJson(string input, bool incomplete) =>
        Assert.Equal(incomplete, Program.IsIncompleteJson(input));

    // ----- Finding 16: out-of-range paragraph IDs -----

    [Fact]
    public void OutOfRangeParaIds_RequireRepairAndAreReplaced()
    {
        using var fixture = ThreeParagraphs();
        fixture.Rewrite("word/document.xml", document =>
            document.Descendants(W + "p").First(p => p.Value == "A").SetAttributeValue(W14 + "paraId", "FFFFFFFF"));

        fixture.EditFails("INVALID_PARA_IDS", new { edit = "FFFFFFFF", text = "x" });
        Assert.Contains("FFFFFFFF", ExploreOutline(fixture.Path));

        var repaired = fixture.Edit(new { repair_missing_ids = true });
        Assert.Contains("1 out-of-range", repaired);
        var newId = fixture.ParagraphId("A");
        Assert.True(WordIdGenerator.IsValidParaId(newId));
        fixture.Edit(new { edit = newId, text = "fixed" });
    }
}
