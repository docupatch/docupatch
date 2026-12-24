using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

/// <summary>
/// Regressions from the template feature review: inspect examples that always fill, lists nested in
/// layout tables, empty lists in headers/notes/text boxes, notes and annotations in repeated or removed
/// rows, every problem of a row reported, non-Word outputs, macro-enabled templates, invalid text in the
/// data, file permission errors, the problem list in direct-mode errors, the exported runners and help.
/// </summary>
public sealed class TemplateReviewFixTests : IDisposable
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace W15 = Namespaces.W15;
    private static readonly XNamespace Rels = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace ContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";

    private const string VmlTextBoxStart =
        "<w:p><w:r><w:pict><v:shape xmlns:v=\"urn:schemas-microsoft-com:vml\"><v:textbox><w:txbxContent>";
    private const string VmlTextBoxEnd = "</w:txbxContent></v:textbox></v:shape></w:pict></w:r></w:p>";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "docupatch-template-review-" + Guid.NewGuid().ToString("N"));
    private readonly ServiceProvider _services;
    private readonly DirectRunner _runner;

    public TemplateReviewFixTests()
    {
        Directory.CreateDirectory(_dir);
        _services = Program.BuildDirectServices();
        _runner = _services.GetRequiredService<DirectRunner>();
    }

    public void Dispose()
    {
        _services.Dispose();
        try
        {
            if (!OperatingSystem.IsWindows())
                foreach (var entry in Directory.EnumerateFileSystemEntries(_dir, "*", SearchOption.AllDirectories).Append(_dir))
                    File.SetUnixFileMode(entry, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    #region Inspect examples always fill

    public static TheoryData<string, string> Templates() => new()
    {
        { "list reused next to another dotted name", Table(Row(P("{{items.name}}"), P("{{items.qty}}"))) + P("Summary") +
                                                     Table(Row(P("Lines: {{items.qty}}"), P("Vendor: {{vendor.name}}"))) },
        { "two dotted names in the first row", Table(Row(P("Vendor: {{vendor.name}}"), P("{{items.qty}}"))) + Table(Row(P("{{items.name}}"))) },
        { "two earlier lists meet in a row", Table(Row(P("{{a.x}}"))) + Table(Row(P("{{b.y}}"))) + Table(Row(P("{{a.z}}"), P("{{b.w}}"))) },
        { "later row uses a name already an object", Table(Row(P("{{items.qty}}"), P("{{vendor.name}}"))) + Table(Row(P("{{vendor.city}}"))) },
        { "existing list next to another existing list", Table(Row(P("{{vendor.city}}"))) + Table(Row(P("{{items.qty}}"))) +
                                                        Table(Row(P("{{items.name}}"), P("{{vendor.name}}"))) },
        { "list table nested in a layout table", Table(Row(P("Client: {{client.name}}") +
                                                     Table(Row(P("Item"), P("Qty")), Row(P("{{items.name}}"), P("{{items.qty}}"))) + P(""))) },
        { "nested table before the outer row's text", Table(Row(Table(Row(P("{{items.name}}"))) + P("Client: {{client.name}}"))) },
        { "nested table using the outer row's list", Table(Row(P("{{items.name}}") + Table(Row(P("{{items.qty}}"))) + P(""))) },
        { "body object and table rows", P("Dear {{client.name}}") + Table(Row(P("{{client.city}}"), P("{{lines.text}}"))) },
        { "plain values and a list of values", P("{{date}}") + Table(Row(P("{{tags}}"))) },
    };

    [Theory]
    [MemberData(nameof(Templates))]
    public void InspectExample_AlwaysPassesValidate(string name, string body)
    {
        var template = Build($"{Slug(name)}.docx", body);
        AssertExampleFills(template);
    }

    [Fact]
    public void InspectExample_StatementTemplate_PassesValidate()
    {
        var template = Path.Combine(_dir, "statement.docx");
        FillTemplateBuilder.CreateStatement(template);
        AssertExampleFills(template);
    }

    [Fact]
    public void Inspect_ListReusedNextToAnotherDottedName_KeepsTheOtherNameAnObject()
    {
        var template = Build("t5.docx", Table(Row(P("{{items.name}}"), P("{{items.qty}}"))) + P("Summary") +
                                        Table(Row(P("Lines: {{items.qty}}"), P("Vendor: {{vendor.name}}"))));

        using var inspect = Inspect(template);
        var example = inspect.RootElement.GetProperty("example");
        Assert.Equal(JsonValueKind.Array, example.GetProperty("items").ValueKind);
        Assert.Equal(JsonValueKind.Object, example.GetProperty("vendor").ValueKind);
        var vendor = inspect.RootElement.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == "vendor.name");
        Assert.Equal("value", vendor.GetProperty("kind").GetString());
    }

    private void AssertExampleFills(string template)
    {
        using var inspect = Inspect(template);
        var validate = Execute(new { action = "validate", source = template, data = inspect.RootElement.GetProperty("example") });
        Assert.True(validate.Ok, validate.ErrorInfo?.Message);
    }

    #endregion

    #region Lists nested in a layout table

    [Fact]
    public void NestedListInLayoutTable_InspectKeepsTheOuterRowAnObject_AndFillReportsAClearError()
    {
        var template = Build("nested.docx", Table(Row(P("Client: {{client.name}}") +
                                                      Table(Row(P("{{items.name}}"), P("{{items.qty}}"))) + P(""))));

        using (var inspect = Inspect(template))
        {
            var root = inspect.RootElement;
            Assert.Equal("object", root.GetProperty("schema").GetProperty("properties").GetProperty("client").GetProperty("type").GetString());
            Assert.Equal("items", root.GetProperty("fields").EnumerateArray()
                .Single(f => f.GetProperty("name").GetString() == "items.qty").GetProperty("list").GetString());
            Assert.Contains("a list inside a repeated row is not supported", root.GetProperty("schema").GetProperty("description").GetString());
        }

        // With the outer row really a list, the fill refuses it with the actual reason.
        var response = Execute(new
        {
            action = "validate", source = template,
            data = new { client = new[] { new { name = "C" } }, items = new[] { new { name = "a", qty = 1 } } }
        });
        Assert.False(response.Ok);
        Assert.Equal("INVALID_TEMPLATE_DATA", response.ErrorInfo!.Code);
        Assert.Contains("refers to the list 'items' inside a table row that repeats over 'client'", response.ErrorInfo.Message);
        Assert.Contains("a list inside a repeated row is not supported", response.ErrorInfo.Message);
        Assert.DoesNotContain("must be in a table row", response.ErrorInfo.Message);

        // The object form fills: the outer row stays, the inner row repeats.
        var output = Path.Combine(_dir, "nested-out.docx");
        var fill = Execute(new
        {
            action = "fill", source = template, output,
            data = new { client = new { name = "C" }, items = new[] { new { name = "a", qty = 1 }, new { name = "b", qty = 2 } } }
        });
        Assert.True(fill.Ok, fill.ErrorInfo?.Message);
        var rows = TemplateFillTests.ReadPart(output, "word/document.xml").Descendants(W + "tr").ToList();
        Assert.Equal(3, rows.Count); // the outer row and two item rows
    }

    #endregion

    #region Empty lists

    [Fact]
    public void EmptyList_LeavesAParagraphInHeadersNotesAndTextBoxesWhoseOnlyContentWasTheTable()
    {
        var template = Build("containers.docx",
            P("Intro") + VmlTextBoxStart + Table(Row(P("{{boxes.v}}"))) + VmlTextBoxEnd +
            "<w:p><w:r><w:t>See note</w:t></w:r><w:r><w:footnoteReference w:id=\"2\"/></w:r></w:p>",
            header: Table(Row(P("{{heads.v}}"))), footer: P("Footer"));
        AddFootnotes(template, "<w:footnote w:id=\"2\">" + Table(Row(P("{{notes.v}}"))) + "</w:footnote>");

        var output = Path.Combine(_dir, "containers-out.docx");
        var response = Execute(new
        {
            action = "fill", source = template, output,
            data = new { boxes = Array.Empty<object>(), heads = Array.Empty<object>(), notes = Array.Empty<object>() }
        });

        Assert.True(response.Ok, response.ErrorInfo?.Message);
        var header = TemplateFillTests.ReadPart(output, "word/header1.xml").Root!;
        Assert.Empty(header.Descendants(W + "tbl"));
        Assert.Single(header.Elements(W + "p"));
        var textBox = TemplateFillTests.ReadPart(output, "word/document.xml").Descendants(W + "txbxContent").Single();
        Assert.Single(textBox.Elements(W + "p"));
        var note = TemplateFillTests.ReadPart(output, "word/footnotes.xml").Root!.Elements(W + "footnote")
            .Single(n => n.Attribute(W + "id")!.Value == "2");
        Assert.Single(note.Elements(W + "p"));
    }

    [Fact]
    public void EmptyList_KeepsRangesThatOnlyPartlyOverlapTheRemovedRow()
    {
        // Bookmark "Lines" starts before the table and ends in the row; comment 3 starts in the row and is
        // referenced after the table. As in Word, both keep the text outside the row.
        var template = Build("annotations.docx",
            "<w:p><w:bookmarkStart w:id=\"5\" w:name=\"Lines\"/><w:r><w:t>Before</w:t></w:r></w:p>" +
            "<w:p><w:bookmarkStart w:id=\"6\" w:name=\"Kept\"/><w:r><w:t>Kept</w:t></w:r><w:bookmarkEnd w:id=\"6\"/></w:p>" +
            Table(Row(
                "<w:p><w:commentRangeStart w:id=\"3\"/><w:r><w:t>{{items.name}}</w:t></w:r><w:bookmarkEnd w:id=\"5\"/>" +
                "<w:r><w:footnoteReference w:id=\"2\"/></w:r></w:p>")) +
            "<w:p><w:r><w:t>After</w:t></w:r><w:commentRangeEnd w:id=\"3\"/><w:r><w:commentReference w:id=\"3\"/></w:r></w:p>");
        AddFootnotes(template, "<w:footnote w:id=\"2\">" + P("Source: {{items.source}}") + "</w:footnote>");
        AddComments(template, "0A0A0A0A");

        var output = Path.Combine(_dir, "annotations-out.docx");
        var response = Execute(new { action = "fill", source = template, output, data = new { items = Array.Empty<object>() } });

        Assert.True(response.Ok, response.ErrorInfo?.Message);
        var document = TemplateFillTests.ReadPart(output, "word/document.xml");
        Assert.Equal(["Lines", "Kept"], document.Descendants(W + "bookmarkStart").Select(b => b.Attribute(W + "name")!.Value));
        Assert.Equal(["6", "5"], document.Descendants(W + "bookmarkEnd").Select(b => b.Attribute(W + "id")!.Value));
        var start = document.Descendants(W + "commentRangeStart").Single();
        Assert.True(start.IsBefore(document.Descendants(W + "t").Single(t => t.Value == "After")));
        Assert.Single(document.Descendants(W + "commentRangeEnd"));
        Assert.Single(TemplateFillTests.ReadPart(output, "word/comments.xml").Root!.Elements(W + "comment"));
        // The footnote was referenced only from the removed row.
        Assert.DoesNotContain(TemplateFillTests.ReadPart(output, "word/footnotes.xml").Root!.Elements(W + "footnote"),
            n => n.Attribute(W + "id")!.Value == "2");
    }

    [Fact]
    public void EmptyList_RemovesACommentReferencedFromTheRemovedRow()
    {
        var template = Build("comment-in-row.docx",
            "<w:p><w:commentRangeStart w:id=\"3\"/><w:r><w:t>Before</w:t></w:r></w:p>" +
            Table(Row("<w:p><w:r><w:t>{{items.name}}</w:t></w:r><w:commentRangeEnd w:id=\"3\"/>" +
                      "<w:r><w:commentReference w:id=\"3\"/></w:r></w:p>")) +
            "<w:p><w:r><w:t>After</w:t></w:r></w:p>");
        AddComments(template, "0A0A0A0A");

        var output = Path.Combine(_dir, "comment-in-row-out.docx");
        var response = Execute(new { action = "fill", source = template, output, data = new { items = Array.Empty<object>() } });

        Assert.True(response.Ok, response.ErrorInfo?.Message);
        var document = TemplateFillTests.ReadPart(output, "word/document.xml");
        Assert.DoesNotContain(document.Descendants(), e => e.Name.LocalName.StartsWith("comment", StringComparison.Ordinal));
        Assert.Empty(TemplateFillTests.ReadPart(output, "word/comments.xml").Root!.Elements(W + "comment"));
        Assert.Empty(TemplateFillTests.ReadPart(output, "word/commentsExtended.xml").Root!.Elements(W15 + "commentEx"));
    }

    #endregion

    #region Notes in repeated rows

    [Fact]
    public void RepeatedRow_GivesEachCopyItsOwnFilledNote()
    {
        var template = Build("notes.docx", Table(Row(
            "<w:p><w:r><w:t>{{items.name}}</w:t></w:r><w:r><w:footnoteReference w:id=\"2\"/></w:r></w:p>")));
        AddFootnotes(template, "<w:footnote w:id=\"2\">" + P("Source: {{items.source}}") + "</w:footnote>");

        var output = Path.Combine(_dir, "notes-out.docx");
        var response = Execute(new
        {
            action = "fill", source = template, output,
            data = new { items = new[] { new { name = "A", source = "S1" }, new { name = "B", source = "S2" } } }
        });

        Assert.True(response.Ok, response.ErrorInfo?.Message);
        var references = TemplateFillTests.ReadPart(output, "word/document.xml").Descendants(W + "footnoteReference")
            .Select(r => r.Attribute(W + "id")!.Value).ToList();
        Assert.Equal(2, references.Distinct().Count());
        var notes = TemplateFillTests.ReadPart(output, "word/footnotes.xml").Root!.Elements(W + "footnote")
            .ToDictionary(n => n.Attribute(W + "id")!.Value, n => string.Concat(n.Descendants(W + "t").Select(t => t.Value)));
        Assert.Equal(["Source: S1", "Source: S2"], references.Select(id => notes[id]));
    }

    [Fact]
    public void EmptyList_DeletesANoteReferencedOnlyFromTheRemovedRow()
    {
        var template = Build("notes-empty.docx", Table(Row(
            "<w:p><w:r><w:t>{{items.name}}</w:t></w:r><w:r><w:footnoteReference w:id=\"2\"/></w:r></w:p>")) +
            "<w:p><w:r><w:t>Shared</w:t></w:r><w:r><w:footnoteReference w:id=\"3\"/></w:r></w:p>" +
            Table(Row("<w:p><w:r><w:t>{{items.name}}</w:t></w:r><w:r><w:footnoteReference w:id=\"3\"/></w:r></w:p>")));
        AddFootnotes(template, "<w:footnote w:id=\"2\">" + P("Row only") + "</w:footnote>" +
                               "<w:footnote w:id=\"3\">" + P("Shared") + "</w:footnote>");

        var output = Path.Combine(_dir, "notes-empty-out.docx");
        var response = Execute(new { action = "fill", source = template, output, data = new { items = Array.Empty<object>() } });

        Assert.True(response.Ok, response.ErrorInfo?.Message);
        Assert.Equal(["-1", "0", "3"], TemplateFillTests.ReadPart(output, "word/footnotes.xml").Root!.Elements(W + "footnote")
            .Select(n => n.Attribute(W + "id")!.Value));
    }

    #endregion

    #region Problems reported together, data and outputs

    [Fact]
    public void RowWithTwoLists_StillReportsItsOtherProblems()
    {
        var template = Build("two-lists.docx",
            Table(Row(P("{{a.x}} {{b.y}}"), P("{{missing}} {{bad name}}"))) + P("{{other}}"));

        var response = Execute(new
        {
            action = "validate", source = template,
            data = new { a = new[] { new { x = 1 } }, b = new[] { new { y = 2 } }, other = "o" }
        });

        Assert.False(response.Ok);
        Assert.Equal("TEMPLATE_SYNTAX_ERROR", response.ErrorInfo!.Code);
        var problems = response.ErrorInfo.Problems!;
        Assert.Equal(3, problems.Count);
        Assert.Contains(problems, p => p.Contains("uses more than one list ('a', 'b')", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("syntax: malformed placeholder \"{{bad name}}\"", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("missing: {{missing}} needs 'missing'", StringComparison.Ordinal));
    }

    [Fact]
    public void LoneSurrogateInData_IsInvalidData_NotAnInternalError()
    {
        var template = Build("surrogate.docx", P("Hello {{name}}"));
        var dataFile = Path.Combine(_dir, "data.json");
        File.WriteAllText(dataFile, "{\"name\": \"\\ud800\"}");

        var value = Execute(new { action = "validate", source = template, dataFile });
        Assert.Equal("INVALID_TEMPLATE_DATA", value.ErrorInfo?.Code);
        Assert.Contains("{{name}}: the value is not valid text: it contains an unpaired surrogate", value.ErrorInfo!.Message);

        // A key that is not valid text breaks every lookup in its object, so it is refused up front.
        string WithBadKey(string action) => "{\"tool\":\"template\",\"params\":{\"action\":\"" + action + "\",\"source\":" +
                                            JsonSerializer.Serialize(template) + ",\"data\":{\"name\":\"ok\",\"x\":[{\"\\udc00\":1}]}}}";
        foreach (var action in new[] { "validate", "inspect" })
        {
            var key = _runner.Execute(WithBadKey(action));
            Assert.Equal("INVALID_TEMPLATE_DATA", key.ErrorInfo?.Code);
            Assert.Contains("a key that is not valid text", key.ErrorInfo!.Message);
        }
    }

    [Fact]
    public void ValidateWithoutOutput_AcceptsAMacroEnabledTemplate()
    {
        var template = Build("macro.docx", P("Hello {{name}}"));
        var macro = Path.ChangeExtension(template, ".docm");
        File.Move(template, macro);
        using (var archive = ZipFile.Open(macro, ZipArchiveMode.Update))
        {
            var types = Load(archive, "[Content_Types].xml");
            types.Root!.Elements(ContentTypes + "Override").Single(o => o.Attribute("PartName")!.Value == "/word/document.xml")
                .SetAttributeValue("ContentType", PackageKind.MacroDocumentMain);
            Save(archive, "[Content_Types].xml", types);
        }

        var response = Execute(new { action = "validate", source = macro, data = new { name = "Ada" } });

        Assert.True(response.Ok, response.ErrorInfo?.Message);
    }

    [Theory]
    [InlineData("fill")]
    [InlineData("validate")]
    public void NonWordOutput_IsRefused(string action)
    {
        var template = Build("plain.docx", P("Hello {{name}}"));
        var output = Path.Combine(_dir, "out.txt");

        var response = Execute(new { action, source = template, output, data = new { name = "Ada" } });

        Assert.False(response.Ok);
        Assert.Equal("INCOMPATIBLE_OUTPUT_TYPE", response.ErrorInfo!.Code);
        Assert.Contains(".docx, .dotx, .docm or .dotm", response.ErrorInfo.Message);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void PlaceholderCount_CountsATextBoxOnce()
    {
        const string content = "<w:p><w:r><w:t>TB {{tb}}</w:t></w:r></w:p>";
        var template = Build("textbox.docx",
            "<w:p><w:r><mc:AlternateContent><mc:Choice Requires=\"wps\"><w:drawing>" +
            "<wp:anchor xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\"><wp:docPr id=\"5\" name=\"tb\"/>" +
            "<a:graphic xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"><a:graphicData>" +
            "<wps:wsp xmlns:wps=\"http://schemas.microsoft.com/office/word/2010/wordprocessingShape\"><wps:txbx><w:txbxContent>" + content +
            "</w:txbxContent></wps:txbx></wps:wsp></a:graphicData></a:graphic></wp:anchor></w:drawing></mc:Choice>" +
            "<mc:Fallback><w:pict><v:shape xmlns:v=\"urn:schemas-microsoft-com:vml\"><v:textbox><w:txbxContent>" + content +
            "</w:txbxContent></v:textbox></v:shape></w:pict></mc:Fallback></mc:AlternateContent></w:r></w:p>" +
            Table(Row(P("{{items.v}}"))));

        _runner.JsonOutputMode = true;
        var response = Execute(new { action = "validate", source = template, data = new { tb = "x", items = new[] { new { v = 1 }, new { v = 2 } } } });

        Assert.True(response.Ok, response.ErrorInfo?.Message);
        Assert.Equal(3, response.StructuredResult!.Value.GetProperty("placeholders_filled").GetInt32()); // 1 text box + 2 rows
        _runner.JsonOutputMode = false;
        using var inspect = Inspect(template);
        Assert.Equal(1, inspect.RootElement.GetProperty("fields").EnumerateArray()
            .Single(f => f.GetProperty("name").GetString() == "tb").GetProperty("occurrences").GetInt32());
    }

    [Fact]
    public void McpFill_NamesTheDataFileParameterAsDeclared()
    {
        var tool = ActivatorUtilities.CreateInstance<TemplateTool>(_services);
        var template = Build("mcp.docx", P("Hello {{name}}"));

        var result = tool.Template("fill", template, output: Path.Combine(_dir, "mcp-out.docx"));

        Assert.Contains("'dataFile'", result);
        Assert.DoesNotContain("data_file", result);
    }

    #endregion

    #region File permissions and paths

    [Fact]
    public void UnreadableFilesAndReadOnlyFolders_AreAccessDenied_NotInternalErrors()
    {
        if (OperatingSystem.IsWindows()) return; // Unix permission bits
        var template = Build("locked.docx", P("Hello {{name}}"));
        var data = Path.Combine(_dir, "locked.json");
        File.WriteAllText(data, "{\"name\":\"Ada\"}");
        var readOnly = Path.Combine(_dir, "read-only");
        Directory.CreateDirectory(readOnly);

        File.SetUnixFileMode(readOnly, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        if (CanWrite(readOnly)) return; // running with privileges that ignore permissions
        var output = Execute(new { action = "fill", source = template, output = Path.Combine(readOnly, "o.docx"), dataFile = data });
        Assert.Equal("ACCESS_DENIED", output.ErrorInfo?.Code);

        File.SetUnixFileMode(data, UnixFileMode.None);
        var dataResponse = Execute(new { action = "validate", source = template, dataFile = data });
        Assert.Equal("ACCESS_DENIED", dataResponse.ErrorInfo?.Code);

        File.SetUnixFileMode(template, UnixFileMode.None);
        Assert.Equal("ACCESS_DENIED", Execute(new { action = "inspect", source = template }).ErrorInfo?.Code);
        Assert.Equal("ACCESS_DENIED", Execute(new { action = "validate", source = template, data = new { name = "Ada" } }).ErrorInfo?.Code);
        Assert.Equal("ACCESS_DENIED", _runner.Execute(Request("fill", new { source = template, output = Path.Combine(_dir, "o.docx"), data = new { name = "Ada" } })).ErrorInfo?.Code);
        Assert.Contains("ACCESS_DENIED",
            ActivatorUtilities.CreateInstance<TemplateTool>(_services).Template("inspect", template));
    }

    [Fact]
    public void NulInAPath_IsAnInvalidCommand()
    {
        var template = Build("nul.docx", P("Hello {{name}}"));

        var response = Execute(new { action = "fill", source = template, output = Path.Combine(_dir, "a\0b.docx"), data = new { name = "Ada" } });

        Assert.Equal("INVALID_COMMAND", response.ErrorInfo?.Code);
        Assert.Contains("'output' contains a NUL character", response.ErrorInfo!.Message);
    }

    private static bool CanWrite(string directory)
    {
        try
        {
            File.WriteAllText(Path.Combine(directory, "probe"), "");
            File.Delete(Path.Combine(directory, "probe"));
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    #endregion

    #region Direct-mode problems, exported runners, help

    [Fact]
    public void DirectError_CarriesTheProblemList_AndOnlyWhenThereIsOne()
    {
        var template = Build("problems.docx", P("Dear {{client.name}}, {{date}}"));

        var response = Execute(new { action = "validate", source = template, data = new { client = new { name = "A" } } });
        var other = Execute(new { action = "inspect", source = Path.Combine(_dir, "nope.docx") });

        Assert.Equal(["missing: {{date}} needs 'date' (body, paragraph \"Dear {{client.name}}, {{date}}\")"], response.ErrorInfo!.Problems);
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        Assert.Contains("\"problems\"", JsonSerializer.Serialize(response, options));
        Assert.DoesNotContain("\"problems\"", JsonSerializer.Serialize(other, options));
    }

    [Fact]
    public void Export_RunnersStartWithTheirShebang_AreExecutable_AndTheReadmeMatchesThem()
    {
        var template = Build("kit.docx", P("Dear {{client.name}}, {{date}}"));
        var kit = Path.Combine(_dir, "kit");

        Assert.True(Execute(new { action = "export", source = template, output = kit }).Ok);

        foreach (var runner in new[] { "generate.py", "generate.ps1" })
        {
            var path = Path.Combine(kit, runner);
            Assert.Equal("#!"u8.ToArray(), File.ReadAllBytes(path)[..2]);
            if (!OperatingSystem.IsWindows())
                Assert.True(File.GetUnixFileMode(path).HasFlag(UnixFileMode.UserExecute), runner);
        }

        var readme = File.ReadAllText(Path.Combine(kit, "README.md"));
        Assert.DoesNotContain("does not print local paths", readme);
        Assert.Contains("can name the files involved", readme);
    }

    [Fact]
    public async Task Export_PythonRunner_ListsMissingFieldsFromTheReply()
    {
        var host = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "DocuPatch.exe" : "DocuPatch");
        var python = FindOnPath(OperatingSystem.IsWindows() ? "python.exe" : "python3");
        if (!File.Exists(host) || python == null) return;

        var template = Build("kit.docx", P("Dear {{client.name}}, {{date}} {{ref}}"));
        var kit = Path.Combine(_dir, "kit");
        Assert.True(Execute(new { action = "export", source = template, output = kit }).Ok);
        var data = Path.Combine(_dir, "data.json");
        File.WriteAllText(data, "{\"client\": {\"name\": \"A\"}}");

        var start = new ProcessStartInfo(python) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var argument in new[] { Path.Combine(kit, "generate.py"), "--docupatch", host, data, Path.Combine(_dir, "out.docx") })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await stdout;

        Assert.Equal(1, process.ExitCode);
        Assert.Contains("missing fields: date, ref", stderr);
    }

    private static string? FindOnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
        .Select(directory => Path.Combine(directory, name)).FirstOrDefault(File.Exists);

    [Theory]
    [InlineData("template")]
    [InlineData("fill")]
    public void Help_HasATemplateTopic(string topic)
    {
        var help = new HelpTool(Microsoft.Extensions.Logging.Abstractions.NullLogger<HelpTool>.Instance).GetHelp(topic);

        Assert.StartsWith("### Tool: template", help);
    }

    [Fact]
    public void Help_TemplateExamplesRun()
    {
        var help = new HelpTool(Microsoft.Extensions.Logging.Abstractions.NullLogger<HelpTool>.Instance).GetHelp("template");
        var examples = Regex.Match(help, "```text\\r?\\n(.*?)```", RegexOptions.Singleline).Groups[1].Value
            .Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith('{')).ToList();
        Assert.Equal(4, examples.Count);

        var template = Build("letter.docx", P("Dear {{client.name}}") + Table(Row(P("{{items.qty}}"))));
        File.WriteAllText(Path.Combine(_dir, "data.json"), "{\"client\": {\"name\": \"Ada\"}, \"items\": [{\"qty\": 1}]}");
        string Quoted(string name) => JsonSerializer.Serialize(Path.Combine(_dir, name));
        foreach (var example in examples)
        {
            var request = example
                .Replace("\"letter.docx\"", Quoted("letter.docx"))
                .Replace("\"data.json\"", Quoted("data.json"))
                .Replace("\"out.docx\"", Quoted("out.docx"))
                .Replace("\"letter-kit\"", Quoted("letter-kit"));
            var response = _runner.Execute(request);
            Assert.True(response.Ok, $"{example}: {response.ErrorInfo?.Message}");
        }
    }

    #endregion

    #region Helpers

    private DirectResponse Execute(object parameters) => _runner.Execute(Request("template", parameters));

    private static string Request(string tool, object parameters) =>
        JsonSerializer.Serialize(new Dictionary<string, object> { ["tool"] = tool, ["params"] = parameters });

    private JsonDocument Inspect(string template)
    {
        var response = Execute(new { action = "inspect", source = template });
        Assert.True(response.Ok, response.ErrorInfo?.Message);
        return JsonDocument.Parse(response.Result!);
    }

    private static string P(string text) =>
        $"<w:p><w:r><w:t xml:space=\"preserve\">{System.Security.SecurityElement.Escape(text)}</w:t></w:r></w:p>";

    private static string Row(params string[] cells) =>
        "<w:tr>" + string.Concat(cells.Select(cell => $"<w:tc>{cell}</w:tc>")) + "</w:tr>";

    private static string Table(params string[] rows) =>
        "<w:tbl><w:tblPr/><w:tblGrid><w:gridCol w:w=\"4000\"/></w:tblGrid>" + string.Concat(rows) + "</w:tbl>";

    private static string Slug(string name) => Regex.Replace(name, "[^a-z0-9]+", "-");

    private string Build(string name, string body, string? header = null, string? footer = null)
    {
        var path = Path.Combine(_dir, name);
        FillTemplateBuilder.Create(path, body, header, footer);
        return path;
    }

    private static void AddFootnotes(string path, string notes) =>
        AddPart(path, "word/footnotes.xml", Namespaces.ContentTypes.Footnotes, Namespaces.RelationshipTypes.Footnotes,
            "<w:footnotes xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\">" +
            "<w:footnote w:type=\"separator\" w:id=\"-1\"><w:p><w:r><w:separator/></w:r></w:p></w:footnote>" +
            "<w:footnote w:type=\"continuationSeparator\" w:id=\"0\"><w:p><w:r><w:continuationSeparator/></w:r></w:p></w:footnote>" +
            notes + "</w:footnotes>");

    /// <summary>One comment (id 3) whose paragraph has <paramref name="paraId"/>, and its commentsExtended entry.</summary>
    private static void AddComments(string path, string paraId)
    {
        AddPart(path, "word/comments.xml", Namespaces.ContentTypes.Comments, Namespaces.RelationshipTypes.Comments,
            "<w:comments xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" xmlns:w14=\"http://schemas.microsoft.com/office/word/2010/wordml\">" +
            $"<w:comment w:id=\"3\" w:author=\"R\"><w:p w14:paraId=\"{paraId}\" w14:textId=\"77777777\"><w:r><w:t>Check</w:t></w:r></w:p></w:comment></w:comments>");
        AddPart(path, "word/commentsExtended.xml", "application/vnd.openxmlformats-officedocument.wordprocessingml.commentsExtended+xml",
            Namespaces.RelationshipTypes.CommentsExtended,
            $"<w15:commentsEx xmlns:w15=\"{Namespaces.W15.NamespaceName}\"><w15:commentEx w15:paraId=\"{paraId}\" w15:done=\"0\"/></w15:commentsEx>");
    }

    private static void AddPart(string path, string partName, string contentType, string relationshipType, string xml)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Update);
        Save(archive, partName, XDocument.Parse(xml, LoadOptions.PreserveWhitespace));

        var types = Load(archive, "[Content_Types].xml");
        types.Root!.Add(new XElement(ContentTypes + "Override",
            new XAttribute("PartName", "/" + partName), new XAttribute("ContentType", contentType)));
        Save(archive, "[Content_Types].xml", types);

        var relationships = Load(archive, "word/_rels/document.xml.rels");
        relationships.Root!.Add(new XElement(Rels + "Relationship",
            new XAttribute("Id", "rIdReview" + relationships.Root.Elements().Count()),
            new XAttribute("Type", relationshipType), new XAttribute("Target", partName["word/".Length..])));
        Save(archive, "word/_rels/document.xml.rels", relationships);
    }

    private static XDocument Load(ZipArchive archive, string part)
    {
        using var stream = archive.GetEntry(part)!.Open();
        return XDocument.Load(stream, LoadOptions.PreserveWhitespace);
    }

    private static void Save(ZipArchive archive, string part, XDocument document)
    {
        archive.GetEntry(part)?.Delete();
        using var stream = archive.CreateEntry(part, CompressionLevel.Optimal).Open();
        using var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
        document.Save(writer);
    }

    #endregion
}
