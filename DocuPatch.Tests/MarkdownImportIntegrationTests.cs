using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

public class MarkdownImportIntegrationTests
{
    [Fact]
    public void ImportMarkdown_ProfileExpandsThroughExistingHandlersInSourceOrder()
    {
        var tempDirectory = CreateTempDirectory();
        try
        {
            var documentPath = CopyBlankDocument(tempDirectory, "import.docx");
            var placeholderId = GetOnlyParagraphId(documentPath);
            AddBookmark(documentPath, placeholderId, "ReportBody");
            var markdownPath = Path.Combine(tempDirectory, "report.md");
            var profilePath = Path.Combine(tempDirectory, "report-profile.json");
            File.WriteAllText(markdownPath, """
# Report title

An **important** introduction.

- First item
- Second item

```text
**literal code** {PAGE}
```

| Name | Value |
| --- | --- |
| Alpha | 1 |
""");
            File.WriteAllText(profilePath, JsonSerializer.Serialize(new
            {
                version = 1,
                replace_target = "bookmark:ReportBody",
                styles = new Dictionary<string, string>
                {
                    ["heading.1"] = "Heading1",
                    ["paragraph"] = "Normal"
                }
            }));

            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();
            var request = JsonSerializer.Serialize(new
            {
                tool = "edit",
                @params = new
                {
                    source = documentPath,
                    commands = new[] { new { import_markdown = markdownPath, profile = profilePath } }
                }
            });

            var response = runner.Execute(request);

            Assert.True(response.Ok, response.ErrorInfo?.Message);
            using var archive = ZipFile.OpenRead(documentPath);
            using var stream = archive.GetEntry("word/document.xml")!.Open();
            var document = XDocument.Load(stream);
            var body = document.Descendants(Namespaces.W + "body").Single();
            var blocks = body.Elements()
                .Where(element => element.Name == Namespaces.W + "p" || element.Name == Namespaces.W + "tbl")
                .ToList();

            Assert.Equal(
                new[] { "Report title", "An important introduction.", "First item", "Second item", "**literal code** {PAGE}", "NameValueAlpha1" },
                blocks.Select(element => string.Concat(element.Descendants(Namespaces.W + "t").Select(text => text.Value))));
            Assert.Equal("Heading1", blocks[0].Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "pStyle")?.Attribute(Namespaces.W + "val")?.Value);
            Assert.Equal("Normal", blocks[1].Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "pStyle")?.Attribute(Namespaces.W + "val")?.Value);
            Assert.NotNull(blocks[1].Descendants(Namespaces.W + "b").SingleOrDefault());
            Assert.Empty(blocks[4].Descendants(Namespaces.W + "b"));
            Assert.Empty(blocks[4].Descendants(Namespaces.W + "fldChar"));
            Assert.DoesNotContain(document.Descendants(Namespaces.W + "p"), paragraph =>
                paragraph.Attribute(Namespaces.W14 + "paraId")?.Value == placeholderId);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void ImportMarkdown_MissingMappedStyleFailsWithoutChangingDocument()
    {
        var tempDirectory = CreateTempDirectory();
        try
        {
            var documentPath = CopyBlankDocument(tempDirectory, "missing-style.docx");
            var before = File.ReadAllBytes(documentPath);
            var markdownPath = Path.Combine(tempDirectory, "report.md");
            File.WriteAllText(markdownPath, "Paragraph");

            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();
            var request = JsonSerializer.Serialize(new
            {
                tool = "edit",
                @params = new
                {
                    source = documentPath,
                    commands = new[]
                    {
                        new
                        {
                            import_markdown = markdownPath,
                            profile = new
                            {
                                styles = new Dictionary<string, string> { ["paragraph"] = "DoesNotExist" }
                            }
                        }
                    }
                }
            });

            var response = runner.Execute(request);

            Assert.False(response.Ok);
            Assert.Contains("STYLE_NOT_FOUND", response.Result);
            Assert.Equal(before, File.ReadAllBytes(documentPath));
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void ImportMarkdown_DryRunLeavesDocumentUnchanged()
    {
        var tempDirectory = CreateTempDirectory();
        try
        {
            var documentPath = CopyBlankDocument(tempDirectory, "dry-run.docx");
            var before = File.ReadAllBytes(documentPath);
            var markdownPath = Path.Combine(tempDirectory, "report.md");
            File.WriteAllText(markdownPath, "# Planned\n\nContent");

            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();
            var request = JsonSerializer.Serialize(new
            {
                tool = "edit",
                @params = new
                {
                    source = documentPath,
                    dry_run = true,
                    commands = new[] { new { import_markdown = markdownPath } }
                }
            });

            var response = runner.Execute(request);

            Assert.True(response.Ok, response.ErrorInfo?.Message);
            Assert.Equal(before, File.ReadAllBytes(documentPath));
            Assert.Contains("2/2 commands applied", response.Result);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void ImportMarkdown_PlanningFailureRemovesNewTemplateCopy()
    {
        var tempDirectory = CreateTempDirectory();
        try
        {
            var documentPath = Path.Combine(tempDirectory, "not-created.docx");
            var missingMarkdownPath = Path.Combine(tempDirectory, "missing.md");
            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();
            var request = JsonSerializer.Serialize(new
            {
                tool = "edit",
                @params = new
                {
                    source = documentPath,
                    template = Path.Combine(AppContext.BaseDirectory, "blank.docx"),
                    commands = new[] { new { import_markdown = missingMarkdownPath } }
                }
            });

            var response = runner.Execute(request);

            Assert.False(response.Ok);
            Assert.False(File.Exists(documentPath));
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"docupatch-markdown-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string CopyBlankDocument(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), path);
        return path;
    }

    private static string GetOnlyParagraphId(string documentPath)
    {
        using var archive = ZipFile.OpenRead(documentPath);
        using var stream = archive.GetEntry("word/document.xml")!.Open();
        var document = XDocument.Load(stream);
        return document.Descendants(Namespaces.W + "p").Single()
            .Attribute(Namespaces.W14 + "paraId")!.Value;
    }

    private static void AddBookmark(string documentPath, string paragraphId, string bookmarkName)
    {
        using var archive = ZipFile.Open(documentPath, ZipArchiveMode.Update);
        var entry = archive.GetEntry("word/document.xml")!;
        XDocument document;
        using (var stream = entry.Open())
            document = XDocument.Load(stream);

        var paragraph = document.Descendants(Namespaces.W + "p")
            .Single(element => element.Attribute(Namespaces.W14 + "paraId")?.Value == paragraphId);
        paragraph.Add(
            new XElement(Namespaces.W + "bookmarkStart",
                new XAttribute(Namespaces.W + "id", "1"),
                new XAttribute(Namespaces.W + "name", bookmarkName)),
            new XElement(Namespaces.W + "bookmarkEnd",
                new XAttribute(Namespaces.W + "id", "1")));

        entry.Delete();
        var replacement = archive.CreateEntry("word/document.xml");
        using var output = replacement.Open();
        document.Save(output);
    }
}
