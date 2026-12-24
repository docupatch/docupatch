using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Import;
using DocuPatch.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

/// <summary>Regression tests for the last review before the first public release.</summary>
public class ReleaseHardeningTests
{
    private static readonly XNamespace W = Namespaces.W;

    private static DirectResponse Run(string tool, object parameters)
    {
        using var services = Program.BuildDirectServices();
        return services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(new { tool, @params = parameters }));
    }

    private static string Folder(EditFixture fixture) => Path.GetDirectoryName(fixture.Path)!;

    /// <summary>Renames a ZIP entry, optionally replacing text in the given parts.</summary>
    private static void Rename(string path, string from, string to, params (string Part, string Old, string New)[] replacements)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Update);
        Copy(from, to, text => text);
        foreach (var (part, old, @new) in replacements)
            Copy(part, part, text => { Assert.Contains(old, text); return text.Replace(old, @new); });

        void Copy(string source, string target, Func<string, string> change)
        {
            string text;
            using (var reader = new StreamReader(archive.GetEntry(source)!.Open())) text = reader.ReadToEnd();
            archive.GetEntry(source)!.Delete();
            using var writer = new StreamWriter(archive.CreateEntry(target).Open());
            writer.Write(change(text));
        }
    }

    private static List<string> EntryNames(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        return archive.Entries.Select(entry => entry.FullName).ToList();
    }

    private static string EntryText(string path, string name)
    {
        using var archive = ZipFile.OpenRead(path);
        using var reader = new StreamReader(archive.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }

    [Fact]
    public void Fill_ThroughALinkedFolder_NeverOverwritesItsTemplate()
    {
        using var fixture = new EditFixture();
        var real = Directory.CreateDirectory(Path.Combine(Folder(fixture), "real")).FullName;
        var link = Path.Combine(Folder(fixture), "alias");
        try { Directory.CreateSymbolicLink(link, real); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; } // Windows without the link privilege
        fixture.Edit(new { p = "Hello {{name}}", after = "last" });
        var template = Path.Combine(real, "t.docx");
        File.Copy(fixture.Path, template);
        var before = File.ReadAllBytes(template);

        var response = Run("template", new
        {
            action = "fill", source = template, output = Path.Combine(link, "t.docx"), data = new { name = "Ada" }, overwrite = true
        });

        Assert.Equal("OUTPUT_IS_SOURCE", response.ErrorInfo?.Code);
        Assert.Equal(before, File.ReadAllBytes(template));
        Assert.False(FileVersion.SamePath(template, Path.Combine(link, "other.docx")));
    }

    [Fact]
    public void PartStoredWithDifferentCase_IsReplacedNotDuplicated()
    {
        using var fixture = new EditFixture();
        Rename(fixture.Path, "word/styles.xml", "word/Styles.xml");
        fixture.Edit(new { create_style = "Note", bold = true }, new { p = "Text", style = "Note", after = "last" });
        var names = EntryNames(fixture.Path);
        Assert.Single(names, name => name.Equals("word/styles.xml", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Note", EntryText(fixture.Path, "word/Styles.xml"));
    }

    [Fact]
    public void HeaderStoredPercentEncoded_IsFoundAndEditedInPlace()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { set_header = "default", content = "Company" });
        var header = EntryNames(fixture.Path).Single(name => name.StartsWith("word/header"));
        var file = Path.GetFileName(header);
        Rename(fixture.Path, header, "word/my%20header.xml",
            ("word/_rels/document.xml.rels", file, "my%20header.xml"), ("[Content_Types].xml", header, "word/my%20header.xml"));
        Assert.Contains("Company", fixture.Explore());
        fixture.Edit(new { set_header = "default", content = "Changed" });
        Assert.Single(EntryNames(fixture.Path), name => name.Contains("header") && !name.Contains(".rels"));
        Assert.Contains("Changed", EntryText(fixture.Path, "word/my%20header.xml"));
    }

    [Fact]
    public void Repair_FollowsTheOutputType()
    {
        using var fixture = new EditFixture();
        fixture.Rewrite("word/document.xml", xml => xml.Descendants(W + "p").Attributes(Namespaces.W14 + "paraId").Remove());
        var template = Path.Combine(Folder(fixture), "t.dotx");
        Assert.True(fixture.TryEditWith(new { output = template }, new { repair_missing_ids = true }).Ok);
        Assert.Contains("template.main+xml", EntryText(template, "[Content_Types].xml"));

        // Nothing left to repair, but the copy still has to become a document.
        var document = Path.Combine(Folder(fixture), "d.docx");
        Assert.True(Run("edit", new { source = template, output = document, commands = new[] { new { repair_missing_ids = true } } }).Ok);
        Assert.DoesNotContain("template.main+xml", EntryText(document, "[Content_Types].xml"));
    }

    [Fact]
    public void SectionTypeWithoutValue_DoesNotBlockEdits()
    {
        using var fixture = new EditFixture();
        fixture.Rewrite("word/document.xml", xml => xml.Descendants(W + "sectPr").Last().AddFirst(new XElement(W + "type")));
        fixture.Edit(new { p = "Added", after = "last" });
    }

    [Fact]
    public void CoreProperties_AreFoundThroughTheirRelationship()
    {
        using var fixture = new EditFixture();
        const string stored = "package/services/metadata/core-properties/abc.psmdcp";
        Rename(fixture.Path, "docProps/core.xml", stored,
            ("_rels/.rels", "docProps/core.xml", stored), ("[Content_Types].xml", "docProps/core.xml", stored));
        fixture.Edit(new { set_metadata = new { title = "Quarterly" } });
        Assert.DoesNotContain("docProps/core.xml", EntryNames(fixture.Path));
        Assert.Contains("Quarterly", EntryText(fixture.Path, stored));
    }

    [Fact]
    public void DocumentTypeDeclaration_IsNamedInTheError()
    {
        using var fixture = new EditFixture();
        var xml = EntryText(fixture.Path, "word/document.xml");
        var at = xml.IndexOf("<w:document", StringComparison.Ordinal);
        using (var archive = ZipFile.Open(fixture.Path, ZipArchiveMode.Update))
        {
            archive.GetEntry("word/document.xml")!.Delete();
            using var writer = new StreamWriter(archive.CreateEntry("word/document.xml").Open());
            writer.Write(xml.Insert(at, "<!DOCTYPE x [<!ENTITY a SYSTEM \"file:///etc/hostname\">]>"));
        }
        Assert.Contains("document type declaration", fixture.ExploreRaw());
    }

    [Fact]
    public void RelationshipTargetThatIsNotAUri_NamesNoPart() =>
        Assert.Equal("http://[bad", PackagePaths.Resolve("word/document.xml", "http://[bad"));

    [Theory]
    [InlineData("--readonly")]
    [InlineData("--read-only=true")]
    [InlineData("--Read-Only")]
    [InlineData("read-only")]
    public void MistypedOption_IsReported(string option) => Assert.Equal(option, Program.UnknownOption(["--direct", option]));

    [Fact]
    public void KnownOptionsAndHostSettings_AreAccepted() =>
        Assert.Null(Program.UnknownOption(["-r", "--read-only", "-d", "--direct", "-j", "--json-output", "--Logging:LogLevel:Default=Debug"]));

    [Fact]
    public void ToolErrors_FillErrorInfo()
    {
        var explore = Run("explore", new { source = "no-such-file.docx" });
        Assert.False(explore.Ok);
        Assert.Equal("DOCUMENT_NOT_FOUND", explore.ErrorInfo?.Code);
        Assert.Contains("no-such-file.docx", explore.ErrorInfo!.Message);

        using var fixture = new EditFixture();
        var edit = fixture.TryEdit(new { edit = "ABCDEF01", text = "x" });
        Assert.Equal("ELEMENT_NOT_FOUND", edit.ErrorInfo?.Code);
    }

    [Theory]
    [InlineData("""{"source":"a"}""", "Missing required argument: 'commands'")]
    [InlineData("""{"source":"a","commands":[],"dryRun":"true"}""", "'dryRun' must be true or false, not a JSON string")]
    [InlineData("""{"source":"a","commands":[],"dryRun":null}""", "'dryRun' must be true or false, not null")]
    [InlineData("""{"source":5,"commands":[]}""", "'source' must be a JSON string, not a JSON number")]
    [InlineData("""{"source":"a","commands":[],"dryRun":true,"output":null}""", null)]
    public void InvalidMcpArguments_AreExplained(string arguments, string? expected)
    {
        var edit = StrictArgumentsTool.FromAssembly(typeof(Program).Assembly).Single(tool => tool.ProtocolTool.Name == "edit");
        var problem = StrictArgumentsTool.DescribeInvalidArguments(
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments)!, edit.ProtocolTool.InputSchema);
        if (expected == null) Assert.Null(problem);
        else Assert.Contains(expected, problem);
    }

    [Theory]
    [InlineData("{{items.name}}", "{{items.price.amount}}")]
    [InlineData("{{items.price.amount}}", "{{items.name}}")]
    [InlineData("{{items.price.amount}}", "{{items.price.unit.code}}")]
    public void NestedItemField_IsOneList_AndTheExampleFills(string first, string second)
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { first, second } }, after = "last" });
        var inspected = Run("template", new { action = "inspect", source = fixture.Path });
        Assert.True(inspected.Ok, inspected.Result);
        Assert.DoesNotContain("CONFLICT", inspected.Result);
        using var parsed = JsonDocument.Parse(inspected.StructuredResult?.GetRawText() ?? inspected.Result!);
        var filled = Run("template", new
        {
            action = "fill", source = fixture.Path, output = Path.Combine(Folder(fixture), "out.docx"),
            data = parsed.RootElement.GetProperty("example")
        });
        Assert.True(filled.Ok, filled.ErrorInfo?.Message);
    }

    [Fact]
    public void FilesThatAreNotUtf8_AreRefused()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "{{a}}", after = "last" });
        var data = Path.Combine(Folder(fixture), "data.json");
        File.WriteAllBytes(data, Encoding.Latin1.GetBytes("{\"a\":\"é\"}"));
        var output = Path.Combine(Folder(fixture), "out.docx");
        var fill = Run("template", new { action = "fill", source = fixture.Path, data_file = data, output });
        Assert.Equal("INVALID_TEMPLATE_DATA", fill.ErrorInfo?.Code);
        Assert.False(File.Exists(output));

        var markdown = Path.Combine(Folder(fixture), "m.md");
        File.WriteAllBytes(markdown, Encoding.Latin1.GetBytes("José paid £5"));
        fixture.EditFails("not UTF-8", new { import_markdown = markdown });
        File.WriteAllText(markdown, "José paid £5", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        fixture.Edit(new { import_markdown = markdown });
        Assert.Contains("José paid £5", fixture.Explore());
    }

    [Fact]
    public void ListItemsSeparatedByBlankLines_StayOneNestedList()
    {
        var list = Assert.Single(MarkdownBlockParser.Parse("- a\n\n  - b\n\n- c"));
        Assert.Equal([0, 1, 0], list.Items.Select(item => item.Level));
        Assert.Equal(3, Assert.Single(MarkdownBlockParser.Parse("1. a\n\n2. b\n\n3. c")).Items.Count);
        Assert.Equal([MarkdownBlockKind.BulletList, MarkdownBlockKind.NumberedList, MarkdownBlockKind.Paragraph],
            MarkdownBlockParser.Parse("- a\n\n1. b\n\ntext").Select(block => block.Kind));
    }

    [Theory]
    [InlineData("> a\n> - b", "line 2")]
    [InlineData("> intro\n> # head", "line 2")]
    [InlineData("- item one\n---\nafter", "line 2")]
    [InlineData("> quoted\n---", "line 2")]
    [InlineData("- a\n-\n- c", "Empty list items are not supported at line 2")]
    [InlineData("| a | b |\n|---|---|\n| 1 | 2 |\n| 3 |", "line 4")]
    public void MarkdownThatWouldBeMisread_FailsAtItsLine(string markdown, string expected) =>
        Assert.Contains(expected, Assert.Throws<InvalidCommandException>(() => MarkdownBlockParser.Parse(markdown)).Message);

    [Fact]
    public void WrappedLines_StayInTheirParagraphOrHeading()
    {
        Assert.Equal("We started in 1986. It was great", Assert.Single(MarkdownBlockParser.Parse("We started in\n1986. It was great")).Text);
        Assert.Equal("We started in 1986. It was great", Assert.Single(MarkdownBlockParser.Parse("> We started in\n> 1986. It was great")).Text);
        var heading = Assert.Single(MarkdownBlockParser.Parse("A long\ntitle\n---"));
        Assert.Equal((MarkdownBlockKind.Heading, 2, "A long title"), (heading.Kind, heading.Level, heading.Text));
    }

    // ---- delete, move, copy, PREV ----

    private static string Id(EditFixture fixture, string text, string part = "word/document.xml") =>
        fixture.Read(part).Descendants(W + "p").Single(p => p.Value == text).Attribute(Namespaces.W14 + "paraId")!.Value;

    private static EditFixture WithTables(params string[][][] tables)
    {
        var fixture = new EditFixture();
        foreach (var table in tables)
            fixture.Edit(new { p = "before " + table[0][0], after = "last" }, new { table, after = "last" });
        fixture.Edit(new { p = "End", after = "last" });
        return fixture;
    }

    /// <summary>The first row's ID of each table, wherever its rows sit.</summary>
    private static List<string> TableIds(EditFixture fixture) => fixture.Read("word/document.xml").Descendants(W + "tbl")
        .Select(table => table.Descendants(W + "tr").First().Attribute(Namespaces.W14 + "paraId")!.Value).ToList();

    /// <summary>Wraps every row of the first table in one content control, as a repeating section does.</summary>
    private static void WrapRows(EditFixture fixture, int skip = 0) => fixture.Rewrite("word/document.xml", xml =>
    {
        var rows = xml.Descendants(W + "tbl").First().Elements(W + "tr").Skip(skip).ToList();
        var content = new XElement(W + "sdtContent");
        rows[0].AddBeforeSelf(new XElement(W + "sdt", new XElement(W + "sdtPr", new XElement(W + "id", new XAttribute(W + "val", 77))), content));
        foreach (var row in rows) { row.Remove(); content.Add(row); }
    });

    [Fact]
    public void Delete_OfAMergedRow_KeepsTheMergedText()
    {
        using var fixture = WithTables([["A", "B"], ["1", "2"], ["3", "4"]]);
        var row = fixture.RowIds()[0];
        fixture.Edit(new { merge_rows = row, column = 0, count = 2 }, new { delete = row });
        var table = fixture.Read("word/document.xml").Descendants(W + "tbl").Single();
        Assert.Equal(2, table.Elements(W + "tr").Count());
        Assert.StartsWith("A1", table.Value);
        Assert.Empty(table.Descendants(W + "vMerge"));
    }

    [Theory]
    [InlineData("footnote")]
    [InlineData("endnote")]
    [InlineData("comment")]
    public void Delete_OfAnAnnotatedParagraph_RemovesTheAnnotationText(string kind)
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Start", after = "last" }, new { p = "Confidential", after = "last" }, new { p = "End", after = "last" });
        var id = Id(fixture, "Confidential");
        fixture.Edit(new Dictionary<string, object> { ["add_" + kind] = id, ["text"] = "secret detail" });
        Assert.Contains("secret detail", EntryText(fixture.Path, $"word/{kind}s.xml"));
        fixture.Edit(new { delete = id });
        Assert.DoesNotContain("secret detail", EntryText(fixture.Path, $"word/{kind}s.xml"));
    }

    [Theory]
    [InlineData("One")]
    [InlineData("Three")]
    public void Delete_AtTheEdgeOfACommentRange_KeepsTheRangeWhole(string deleted)
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "One", after = "last" }, new { p = "Two", after = "last" }, new { p = "Three", after = "last" }, new { p = "End", after = "last" });
        fixture.Edit(new { add_comment = Id(fixture, "One"), text = "note" });
        fixture.Rewrite("word/document.xml", xml =>
        {
            var last = xml.Descendants(W + "p").Single(p => p.Value == "Three");
            var end = xml.Descendants(W + "commentRangeEnd").Single();
            var reference = xml.Descendants(W + "commentReference").Single().Parent!;
            end.Remove(); reference.Remove();
            last.Add(end, reference);
        });
        fixture.Edit(new { delete = Id(fixture, deleted) });
        var body = fixture.Read("word/document.xml");
        Assert.Single(body.Descendants(W + "commentRangeStart"));
        Assert.Single(body.Descendants(W + "commentRangeEnd"));
        Assert.Single(body.Descendants(W + "commentReference"));
        Assert.Contains("note", EntryText(fixture.Path, "word/comments.xml"));
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("delete_row")]
    [InlineData("delete_table")]
    public void TableWithItsRowsInAContentControl_CanBeDeleted(string command)
    {
        using var fixture = WithTables([["s1", "s2"]]);
        WrapRows(fixture);
        fixture.Edit(new Dictionary<string, object> { [command] = TableIds(fixture)[0] });
        Assert.Empty(fixture.Read("word/document.xml").Descendants(W + "tbl"));
        Assert.Empty(fixture.Read("word/document.xml").Descendants(W + "sdt"));
    }

    [Fact]
    public void TableWithSomeRowsInAContentControl_CanBeDeletedCopiedAndMoved()
    {
        using var fixture = WithTables([["h1", "h2"], ["r1", "r2"], ["r3", "r4"]]);
        WrapRows(fixture, skip: 1);
        var first = fixture.RowIds()[0];
        fixture.Edit(new { move = first, after = Id(fixture, "End") });
        fixture.Edit(new { copy = first, after = Id(fixture, "End") });
        Assert.Equal(2, fixture.Read("word/document.xml").Descendants(W + "tbl").Count());
        fixture.Edit(new { delete_table = first });
        Assert.Equal("h1h2r1r2r3r4", fixture.Read("word/document.xml").Descendants(W + "tbl").Single().Value);
    }

    [Fact]
    public void CopyAndMove_OfATableWhoseRowsAreAllInAContentControl_Work()
    {
        using var fixture = WithTables([["s1", "s2"]]);
        WrapRows(fixture);
        fixture.Edit(new { copy = TableIds(fixture)[0], after = Id(fixture, "End") });
        Assert.Equal(2, fixture.Read("word/document.xml").Descendants(W + "tbl").Count());
        fixture.Edit(new { move = TableIds(fixture)[0], after = Id(fixture, "End") });
        Assert.Equal(2, fixture.Read("word/document.xml").Descendants(W + "tbl").Count());
    }

    [Fact]
    public void MovedTable_StaysSeparateFromItsNewNeighbour()
    {
        using var fixture = WithTables([["a", "b"]], [["c", "d"]]);
        var rows = TableIds(fixture);
        Assert.Contains("keep adjacent tables separate", fixture.Edit(new { move = rows[0], after = rows[1] }));
        var names = fixture.Read("word/document.xml").Root!.Element(W + "body")!.Elements().Select(e => e.Name.LocalName).ToList();
        Assert.DoesNotContain(names.Zip(names.Skip(1)), pair => pair is ("tbl", "tbl"));
        Assert.Contains("now touch", fixture.Edit(new { delete = fixture.Read("word/document.xml").Descendants(W + "tbl").First()
            .ElementsAfterSelf(W + "p").First().Attribute(Namespaces.W14 + "paraId")!.Value }));
    }

    [Fact]
    public void DeletingAFootersOnlyParagraph_LeavesAnEmptyOne()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { set_footer = "default", content = "Company" });
        var part = EntryNames(fixture.Path).Single(name => name.StartsWith("word/footer"));
        fixture.Edit(new { delete = Id(fixture, "Company", part) });
        Assert.Equal("", Assert.Single(fixture.Read(part).Descendants(W + "p")).Value);
    }

    [Fact]
    public void Prev_FollowsContentPlacedInAHeader_ButNotHeaderCreation()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Body", after = "last" }, new { set_header = "default", content = "Head" }, new { p = "Still body", after = "PREV" });
        Assert.Equal("Still body", fixture.Read("word/document.xml").Descendants(W + "p").Last().Value);
        var part = EntryNames(fixture.Path).Single(name => name.StartsWith("word/header"));
        fixture.Edit(new { add_after = Id(fixture, "Head", part), p = "Second" }, new { p = "Third", after = "PREV" }, new { edit = "PREV", text = "Fourth" });
        Assert.Equal(["Head", "Second", "Fourth"], fixture.Read(part).Descendants(W + "p").Select(p => p.Value));
        Assert.DoesNotContain("Fourth", EntryText(fixture.Path, "word/document.xml"));
    }

    [Fact]
    public void DeletedRow_TakesItsPictureOutOfTheFile()
    {
        using var fixture = WithTables([["a", "b"], ["c", "d"]]);
        var image = Path.Combine(Folder(fixture), "pixel.png");
        File.WriteAllBytes(image, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j3ioAAAAASUVORK5CYII="));
        fixture.Edit(new { add_image = Id(fixture, "c"), file = image });
        Assert.Contains(EntryNames(fixture.Path), name => name.StartsWith("word/media/"));
        fixture.Edit(new { delete_row = fixture.RowIds()[1] });
        Assert.DoesNotContain(EntryNames(fixture.Path), name => name.StartsWith("word/media/"));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("\\\\server\\share")]
    [InlineData("data:text/html,x")]
    public void UnsafeLinkTargets_AreRefused(string url)
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Text", after = "last" });
        fixture.EditFails("Link target is not allowed", new { add_hyperlink = Id(fixture, "Text"), url, text = "x" });
        foreach (var good in new[] { "https://example.com/é?a=b c", "mailto:a@example.com", "tel:+1555", "folder/file.docx", "#top" })
            DocumentWriter.RequireSafeLinkTarget(good);
    }

    [Fact]
    public void UnpairedSurrogate_IsAnInvalidCommand()
    {
        using var fixture = new EditFixture();
        using var services = Program.BuildDirectServices();
        var response = services.GetRequiredService<DirectRunner>().Execute(
            "{\"tool\":\"edit\",\"params\":{\"source\":" + JsonSerializer.Serialize(fixture.Path) + ",\"commands\":[{\"p\":\"a\\ud800b\"}]}}");
        Assert.False(response.Ok);
        Assert.DoesNotContain("INTERNAL_ERROR", JsonSerializer.Serialize(response));
    }

    [Fact]
    public void NotesInsideTextBoxes_AreRefused()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Host", after = "last" }, new { p = "Noted", after = "last" });
        XNamespace v = "urn:schemas-microsoft-com:vml";
        fixture.Rewrite("word/document.xml", xml => xml.Descendants(W + "p").Single(p => p.Value == "Host").Add(
            new XElement(W + "r", new XElement(W + "pict", new XElement(v + "shape", new XElement(v + "textbox",
                new XElement(W + "txbxContent", new XElement(W + "p", new XAttribute(Namespaces.W14 + "paraId", "24000002"),
                    new XAttribute(Namespaces.W14 + "textId", "77777777"), new XElement(W + "r", new XElement(W + "t", "Boxed"))))))))));
        fixture.EditFails("cannot be added inside a text box", new { add_footnote = "24000002", text = "n" });
        fixture.EditFails("cannot be added inside a text box", new { add_endnote = "24000002", text = "n" });
    }
}
