using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

public class InsertionOrderingIntegrationTests
{
    [Fact]
    public void AddBefore_MixedContentPreservesCommandOrder()
    {
        var tempDirectory = CreateTempDirectory();
        try
        {
            var documentPath = CopyBlankDocument(tempDirectory, "before.docx");
            var anchorId = GetParagraphs(documentPath).Single().Id;
            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();

            var response = runner.Execute(CreateEditRequest(documentPath, new object[]
            {
                new Dictionary<string, object?> { ["add_before"] = anchorId, ["p"] = "One" },
                new Dictionary<string, object?> { ["add_before"] = anchorId, ["bullet"] = new[] { "Two" } },
                new Dictionary<string, object?> { ["add_before"] = anchorId, ["table"] = new[] { new[] { "Three" } } }
            }));

            Assert.True(response.Ok, response.ErrorInfo?.Message);
            Assert.Equal(new[] { "One", "Two", "Three", "" }, GetBodyBlockText(documentPath));
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void RepeatedFirstInsertionsPreserveCommandOrder()
    {
        var tempDirectory = CreateTempDirectory();
        try
        {
            var documentPath = CopyBlankDocument(tempDirectory, "first.docx");
            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();

            var response = runner.Execute(CreateEditRequest(documentPath, new object[]
            {
                new { p = "One", after = "first" },
                new { p = "Two", after = "first" }
            }));

            Assert.True(response.Ok, response.ErrorInfo?.Message);
            Assert.Equal(new[] { "One", "Two", "" }, GetBodyBlockText(documentPath));
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void RepeatedMoveAfterPreservesCommandOrder()
    {
        var tempDirectory = CreateTempDirectory();
        try
        {
            var documentPath = CopyBlankDocument(tempDirectory, "move.docx");
            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();

            var create = runner.Execute(CreateEditRequest(documentPath, new object[]
            {
                new { p = "Anchor" },
                new { p = "One" },
                new { p = "Two" }
            }));
            Assert.True(create.Ok, create.ErrorInfo?.Message);

            var paragraphs = GetParagraphs(documentPath).Where(item => item.Text.Length > 0).ToList();
            var anchor = paragraphs.Single(item => item.Text == "Anchor").Id;
            var one = paragraphs.Single(item => item.Text == "One").Id;
            var two = paragraphs.Single(item => item.Text == "Two").Id;

            var move = runner.Execute(CreateEditRequest(documentPath, new object[]
            {
                new { move = one, after = anchor },
                new { move = two, after = anchor }
            }));

            Assert.True(move.Ok, move.ErrorInfo?.Message);
            Assert.Equal(new[] { "", "Anchor", "One", "Two" }, GetBodyBlockText(documentPath));
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    private static string CreateEditRequest(string documentPath, object[] commands) =>
        JsonSerializer.Serialize(new { tool = "edit", @params = new { source = documentPath, commands } });

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"docupatch-order-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string CopyBlankDocument(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), path);
        return path;
    }

    private static List<(string Id, string Text)> GetParagraphs(string documentPath)
    {
        using var archive = ZipFile.OpenRead(documentPath);
        using var stream = archive.GetEntry("word/document.xml")!.Open();
        var document = XDocument.Load(stream);
        return document.Descendants(Namespaces.W + "p")
            .Select(paragraph => (
                paragraph.Attribute(Namespaces.W14 + "paraId")!.Value,
                string.Concat(paragraph.Descendants(Namespaces.W + "t").Select(text => text.Value))))
            .ToList();
    }

    private static string[] GetBodyBlockText(string documentPath)
    {
        using var archive = ZipFile.OpenRead(documentPath);
        using var stream = archive.GetEntry("word/document.xml")!.Open();
        var document = XDocument.Load(stream);
        var body = document.Descendants(Namespaces.W + "body").Single();
        return body.Elements()
            .Where(element => element.Name == Namespaces.W + "p" || element.Name == Namespaces.W + "tbl")
            .Select(element => string.Concat(element.Descendants(Namespaces.W + "t").Select(text => text.Value)))
            .ToArray();
    }
}
