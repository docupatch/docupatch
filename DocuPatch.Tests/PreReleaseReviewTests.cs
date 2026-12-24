using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

/// <summary>Regression tests for the pre-release review: hostile packages, main part names, touching table copies, and scale.</summary>
public class PreReleaseReviewTests
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace W14 = Namespaces.W14;

    private static List<string> BlockNames(EditFixture fixture) => fixture.Read("word/document.xml").Root!.Element(W + "body")!
        .Elements().Select(e => e.Name.LocalName).Where(name => name is "p" or "tbl").ToList();

    private static void AssertNoTouchingTables(EditFixture fixture)
    {
        var names = BlockNames(fixture);
        Assert.DoesNotContain(names.Zip(names.Skip(1)), pair => pair is ("tbl", "tbl"));
    }

    private static EditFixture WithTable(out string row)
    {
        var fixture = new EditFixture();
        fixture.Edit(new { p = "Intro", after = "last" }, new { table = new[] { new[] { "A", "B" } }, after = "PREV" });
        row = fixture.RowIds()[0];
        return fixture;
    }

    [Fact]
    public void CopiedTables_StaySeparateFromEachOtherAndTheOriginal()
    {
        using var fixture = WithTable(out var row);
        var result = fixture.Edit(new { copy = row, after = row, count = 3 });
        Assert.Contains("keep adjacent tables separate", result);
        Assert.Equal(4, BlockNames(fixture).Count(name => name == "tbl"));
        AssertNoTouchingTables(fixture);
    }

    [Fact]
    public void TableCopiedBeforeATable_StaysSeparate()
    {
        using var fixture = WithTable(out var row);
        fixture.Edit(new { copy = row, before = row });
        Assert.Equal(2, BlockNames(fixture).Count(name => name == "tbl"));
        AssertNoTouchingTables(fixture);
    }

    [Fact]
    public void TableCopiedBetweenParagraphs_GetsNoSeparator()
    {
        using var fixture = WithTable(out var row);
        fixture.Edit(new { p = "One", after = row }, new { p = "Two", after = "PREV" });
        var before = BlockNames(fixture).Count;
        var one = fixture.Read("word/document.xml").Descendants(W + "p").Single(p => p.Value == "One").Attribute(W14 + "paraId")!.Value;
        fixture.Edit(new { copy = row, after = one });
        Assert.Equal(before + 1, BlockNames(fixture).Count);
    }

    [Fact]
    public void CommentReferringToItself_IsRefusedInsteadOfRecursingForever()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Reviewed", after = "last" });
        var id = fixture.Read("word/document.xml").Descendants(W + "p").Single(p => p.Value == "Reviewed").Attribute(W14 + "paraId")!.Value;
        fixture.Edit(new { add_comment = id, text = "note", author = "Reviewer" });
        fixture.Rewrite("word/comments.xml", xml =>
        {
            var comment = xml.Descendants(W + "comment").Single();
            comment.Element(W + "p")!.Add(new XElement(W + "r", new XElement(W + "commentReference",
                new XAttribute(W + "id", comment.Attribute(W + "id")!.Value))));
        });
        fixture.EditFails("cannot be copied", new { copy = id, after = id });
    }

    [Fact]
    public void DeeplyNestedDocument_IsRefusedQuickly()
    {
        using var fixture = new EditFixture();
        const int depth = 100_000;
        ReplaceEntry(fixture.Path, "word/document.xml", stream =>
        {
            using var writer = new StreamWriter(stream);
            writer.Write($"<w:document xmlns:w=\"{W}\"><w:body>");
            for (var i = 0; i < depth; i++) writer.Write("<w:sdt>");
            for (var i = 0; i < depth; i++) writer.Write("</w:sdt>");
            writer.Write("</w:body></w:document>");
        });
        var watch = Stopwatch.StartNew();
        Assert.Contains("DOCUMENT_LIMIT_EXCEEDED", fixture.ExploreRaw());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"Took {watch.Elapsed}");
    }

    [Theory]
    [InlineData("explore")]
    [InlineData("repair")]
    [InlineData("template")]
    public void OversizedXmlPart_IsRefusedByEveryTool(string tool)
    {
        using var fixture = new EditFixture();
        ReplaceEntry(fixture.Path, "word/styles.xml", stream =>
        {
            var block = new byte[1024 * 1024];
            Array.Fill(block, (byte)' ');
            for (var i = 0; i <= PackageXml.MaxPartBytes / block.Length; i++) stream.Write(block);
        });
        using var services = Program.BuildDirectServices();
        object request = tool switch
        {
            "explore" => new { tool, @params = new { source = fixture.Path } },
            "repair" => new { tool = "edit", @params = new { source = fixture.Path, commands = new[] { new { repair_missing_ids = true } } } },
            _ => new { tool, @params = new { action = "inspect", source = fixture.Path } }
        };
        var response = services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(request));
        Assert.False(response.Ok);
        Assert.Contains("DOCUMENT_LIMIT_EXCEEDED", response.ErrorInfo?.Code + response.Result);
    }

    [Fact]
    public void EntryUnderstatingItsSize_IsNeverReadPastTheDeclaredSize()
    {
        const int real = 3_456_789, declared = 1000;
        using var package = new MemoryStream();
        using (var archive = new ZipArchive(package, ZipArchiveMode.Create, leaveOpen: true))
        using (var stream = archive.CreateEntry("word/document.xml").Open())
            stream.Write(new byte[real]);
        var bytes = package.ToArray();
        var pattern = BitConverter.GetBytes(real);
        for (var i = 0; i + 4 <= bytes.Length; i++)
            if (bytes.AsSpan(i, 4).SequenceEqual(pattern)) BitConverter.GetBytes(declared).CopyTo(bytes, i);

        using var forged = new ZipArchive(new MemoryStream(bytes));
        Assert.Equal(declared, forged.Entries[0].Length);
        using var content = forged.Entries[0].Open();
        long read = 0;
        try
        {
            var buffer = new byte[81920];
            for (int count; (count = content.Read(buffer)) > 0;) read += count;
        }
        catch (InvalidDataException) { }
        Assert.True(read <= declared, $"Read {read} bytes");
    }

    [Fact]
    public void DocumentTypeDeclaration_IsRefused()
    {
        using var fixture = new EditFixture();
        ReplaceEntry(fixture.Path, "word/document.xml", stream => stream.Write(Encoding.UTF8.GetBytes(
            $"<!DOCTYPE x [<!ENTITY e \"expanded\">]><w:document xmlns:w=\"{W}\"><w:body><w:p><w:r><w:t>&e;</w:t></w:r></w:p></w:body></w:document>")));
        Assert.Contains("DOCUMENT_CORRUPTION", fixture.ExploreRaw());
    }

    [Fact]
    public void MainPartWithAnotherName_IsExploredEditedAndKept()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Original {{name}}", after = "last" });
        RenameMainPart(fixture.Path, "word/document2.xml");

        Assert.Contains("Original", fixture.Explore());
        var id = fixture.Read("word/document2.xml").Descendants(W + "p").Single(p => p.Value.StartsWith("Original")).Attribute(W14 + "paraId")!.Value;
        fixture.Edit(new { edit = id, find = "Original", replace_with = "Changed" },
            new { set_header = "default", content = "Header text" },
            new { add_comment = id, text = "note", author = "Reviewer" });
        Assert.Contains("Changed", fixture.Explore());
        Assert.Contains("Header text", fixture.Explore());
        Assert.False(fixture.HasPart("word/document.xml"));
        Assert.False(fixture.HasPart("word/_rels/document.xml.rels"));
        var overrides = fixture.Read("[Content_Types].xml").Root!.Elements().Select(e => e.Attribute("PartName")?.Value).ToList();
        Assert.Single(overrides, "/word/document2.xml");
        Assert.DoesNotContain("/word/document.xml", overrides);

        var output = Path.Combine(Path.GetDirectoryName(fixture.Path)!, "filled.docx");
        using var services = Program.BuildDirectServices();
        var filled = services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(new
        {
            tool = "template", @params = new { action = "fill", source = fixture.Path, data = new { name = "Ada" }, output }
        }));
        Assert.True(filled.Ok, filled.Result);
        using var archive = ZipFile.OpenRead(output);
        Assert.Null(archive.GetEntry("word/document.xml"));
        Assert.Contains("Changed Ada", PackageXml.Load(archive.GetEntry("word/document2.xml")!).Root!.Value);
    }

    [Fact]
    public void AddressableDescendants_KeepsOrderAndScalesWithManySiblings()
    {
        var root = new XElement(W + "body",
            Enumerable.Range(0, 60_000).Select(i => new XElement(W + "p", new XAttribute("n", i))),
            new XElement(Namespaces.Mc + "Fallback", new XElement(W + "p", new XAttribute("n", -1))));
        var watch = Stopwatch.StartNew();
        var order = DocumentReader.AddressableDescendants(root).Skip(1).Select(e => (int)e.Attribute("n")!).ToList();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"Took {watch.Elapsed}");
        Assert.Equal(Enumerable.Range(0, 60_000), order);
    }

    [Theory]
    [InlineData("--help", "Usage: DocuPatch")]
    [InlineData("-h", "\"tool\":\"help\"")]
    [InlineData("--version", ".")]
    public async Task HelpAndVersion_PrintAndExit(string argument, string expected)
    {
        var host = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "DocuPatch.exe" : "DocuPatch");
        if (!File.Exists(host)) return;
        // Standard input stays open: a server would wait on it, so exiting proves none was started.
        using var process = Process.Start(new ProcessStartInfo(host, argument)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false
        })!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, process.ExitCode);
            Assert.Contains(expected, output);
            Assert.DoesNotContain("+", output.Split('\n')[0]);
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }

    private static void ReplaceEntry(string path, string name, Action<Stream> write)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Update);
        archive.GetEntry(name)!.Delete();
        using var stream = archive.CreateEntry(name).Open();
        write(stream);
    }

    private static void RenameMainPart(string path, string newName)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Update);
        void Move(string from, string to, Func<string, string> change)
        {
            string text;
            using (var reader = new StreamReader(archive.GetEntry(from)!.Open())) text = reader.ReadToEnd();
            archive.GetEntry(from)!.Delete();
            using var writer = new StreamWriter(archive.CreateEntry(to).Open());
            writer.Write(change(text));
        }
        string Renamed(string text) => text.Replace("word/document.xml", newName);
        Move("word/document.xml", newName, text => text);
        Move("word/_rels/document.xml.rels", PackagePaths.Relationships(newName), text => text);
        Move("[Content_Types].xml", "[Content_Types].xml", Renamed);
        Move("_rels/.rels", "_rels/.rels", Renamed);
    }
}
