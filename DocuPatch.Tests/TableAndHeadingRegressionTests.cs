using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

public class TableAndHeadingRegressionTests
{
    [Fact]
    public void EditCell_AcceptsDocumentedValignAndLegacyAlias()
    {
        var tempDirectory = CreateTempDirectory();
        try
        {
            var documentPath = CopyBlankDocument(tempDirectory, "valign.docx");
            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();

            AssertSuccessful(runner.Execute(CreateEditRequest(documentPath,
                new Dictionary<string, object?>
                {
                    ["table"] = new[] { new[] { "Cell" } }
                })));

            var rowId = LoadDocument(documentPath).Descendants(Namespaces.W + "tr").Single()
                .Attribute(Namespaces.W14 + "paraId")!.Value;

            AssertSuccessful(runner.Execute(CreateEditRequest(documentPath,
                new Dictionary<string, object?>
                {
                    ["edit_cell"] = $"{rowId}[0]",
                    ["valign"] = "center"
                })));
            Assert.Equal("center", GetOnlyCellVerticalAlignment(documentPath));

            AssertSuccessful(runner.Execute(CreateEditRequest(documentPath,
                new Dictionary<string, object?>
                {
                    ["edit_cell"] = $"{rowId}[0]",
                    ["v_align"] = "bottom"
                })));
            Assert.Equal("bottom", GetOnlyCellVerticalAlignment(documentPath));
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void AddRow_RepeatedAnchorPreservesOrderAndInheritsCellParagraphStyles()
    {
        var tempDirectory = CreateTempDirectory();
        try
        {
            var documentPath = CopyBlankDocument(tempDirectory, "rows.docx");
            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();

            AssertSuccessful(runner.Execute(CreateEditRequest(documentPath,
                new Dictionary<string, object?> { ["create_style"] = "TableText", ["based_on"] = "Normal" },
                new Dictionary<string, object?> { ["table"] = new[] { new[] { "Anchor A", "Anchor B" } } })));

            var document = LoadDocument(documentPath);
            var anchorRow = document.Descendants(Namespaces.W + "tr").Single();
            var anchorRowId = anchorRow.Attribute(Namespaces.W14 + "paraId")!.Value;
            var anchorParagraphIds = anchorRow.Elements(Namespaces.W + "tc")
                .Select(cell => cell.Element(Namespaces.W + "p")!
                    .Attribute(Namespaces.W14 + "paraId")!.Value)
                .ToArray();

            AssertSuccessful(runner.Execute(CreateEditRequest(documentPath,
                new Dictionary<string, object?> { ["edit"] = anchorParagraphIds[0], ["style"] = "TableText" },
                new Dictionary<string, object?> { ["edit"] = anchorParagraphIds[1], ["style"] = "TableText" })));

            AssertSuccessful(runner.Execute(CreateEditRequest(documentPath,
                new Dictionary<string, object?> { ["add_row"] = anchorRowId, ["cells"] = new[] { "90%", "A" } },
                new Dictionary<string, object?> { ["add_row"] = anchorRowId, ["cells"] = new[] { "IFC", "B" } },
                new Dictionary<string, object?> { ["add_row"] = anchorRowId, ["cells"] = new[] { "Record Documents", "C" } })));

            var rows = LoadDocument(documentPath).Descendants(Namespaces.W + "tr").ToList();
            Assert.Equal(
                new[] { "Anchor A", "90%", "IFC", "Record Documents" },
                rows.Select(row => string.Concat(row.Elements(Namespaces.W + "tc").First()
                    .Descendants(Namespaces.W + "t").Select(text => text.Value))));

            var addedCellStyles = rows.Skip(1)
                .SelectMany(row => row.Elements(Namespaces.W + "tc"))
                .Select(cell => cell.Element(Namespaces.W + "p")?
                    .Element(Namespaces.W + "pPr")?
                    .Element(Namespaces.W + "pStyle")?
                    .Attribute(Namespaces.W + "val")?.Value);
            Assert.All(addedCellStyles, style => Assert.Equal("TableText", style));
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void HeadingCommands_RelyOnStyleOutlineLevelWithoutDiagnosticWarning()
    {
        var tempDirectory = CreateTempDirectory();
        try
        {
            var documentPath = CopyBlankDocument(tempDirectory, "headings.docx");
            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();

            AssertSuccessful(runner.Execute(CreateEditRequest(documentPath,
                new Dictionary<string, object?> { ["h1"] = "Heading One" },
                new Dictionary<string, object?> { ["h2"] = "Heading Two" },
                new Dictionary<string, object?> { ["h3"] = "Heading Three" })));

            var headingParagraphs = LoadDocument(documentPath).Descendants(Namespaces.W + "p")
                .Where(paragraph => paragraph.Element(Namespaces.W + "pPr")?
                    .Element(Namespaces.W + "pStyle")?
                    .Attribute(Namespaces.W + "val")?.Value.StartsWith("Heading", StringComparison.Ordinal) == true)
                .ToList();
            Assert.Equal(3, headingParagraphs.Count);
            Assert.All(headingParagraphs, paragraph =>
                Assert.Null(paragraph.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "outlineLvl")));

            var exploreRequest = JsonSerializer.Serialize(new
            {
                tool = "explore",
                @params = new { source = documentPath, view = "styles", refresh = true }
            });
            var exploreResponse = runner.Execute(exploreRequest);
            Assert.True(exploreResponse.Ok, exploreResponse.ErrorInfo?.Message);
            Assert.DoesNotContain("Direct Formatting Detected", exploreResponse.Result, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void TableStyle_ResolvesDisplayNameAndRejectsMissingStyleAtomically()
    {
        var tempDirectory = CreateTempDirectory();
        try
        {
            var documentPath = CopyBlankDocument(tempDirectory, "table-style.docx");
            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();

            AssertSuccessful(runner.Execute(CreateEditRequest(documentPath,
                new Dictionary<string, object?>
                {
                    ["table"] = new[] { new[] { "Cell" } },
                    ["style"] = "Normal Table"
                })));

            var document = LoadDocument(documentPath);
            Assert.Equal("TableNormal", document.Descendants(Namespaces.W + "tblStyle").Single()
                .Attribute(Namespaces.W + "val")?.Value);

            var rowId = document.Descendants(Namespaces.W + "tr").Single()
                .Attribute(Namespaces.W14 + "paraId")!.Value;
            var before = File.ReadAllBytes(documentPath);
            var missingStyleResponse = runner.Execute(CreateEditRequest(documentPath,
                new Dictionary<string, object?>
                {
                    ["edit_table"] = rowId,
                    ["style"] = "No Such Table Style"
                }));

            Assert.False(missingStyleResponse.Ok);
            Assert.Contains("STYLE_NOT_FOUND", missingStyleResponse.Result, StringComparison.Ordinal);
            Assert.Equal(before, File.ReadAllBytes(documentPath));

            var createDocumentPath = CopyBlankDocument(tempDirectory, "missing-create-style.docx");
            var createBefore = File.ReadAllBytes(createDocumentPath);
            var missingCreateStyleResponse = runner.Execute(CreateEditRequest(createDocumentPath,
                new Dictionary<string, object?>
                {
                    ["table"] = new[] { new[] { "Cell" } },
                    ["style"] = "No Such Table Style"
                }));

            Assert.False(missingCreateStyleResponse.Ok);
            Assert.Contains("STYLE_NOT_FOUND", missingCreateStyleResponse.Result, StringComparison.Ordinal);
            Assert.Equal(createBefore, File.ReadAllBytes(createDocumentPath));
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    private static string CreateEditRequest(string documentPath, params object[] commands) =>
        JsonSerializer.Serialize(new { tool = "edit", @params = new { source = documentPath, commands } });

    private static void AssertSuccessful(DirectResponse response) =>
        Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"docupatch-table-heading-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string CopyBlankDocument(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), path);
        return path;
    }

    private static XDocument LoadDocument(string documentPath)
    {
        using var archive = ZipFile.OpenRead(documentPath);
        using var stream = archive.GetEntry("word/document.xml")!.Open();
        return XDocument.Load(stream);
    }

    private static string? GetOnlyCellVerticalAlignment(string documentPath) =>
        LoadDocument(documentPath).Descendants(Namespaces.W + "tc").Single()
            .Element(Namespaces.W + "tcPr")?
            .Element(Namespaces.W + "vAlign")?
            .Attribute(Namespaces.W + "val")?.Value;
}
