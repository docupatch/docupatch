using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using DocuPatch.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

public class RepairCommandIntegrationTests
{
    [Fact]
    public void Repair_AddsOnlyMissingIdsToOutputAndMakesDocumentExplorable()
    {
        var tempDirectory = CreateTempDirectory();

        try
        {
            var sourcePath = Path.Combine(tempDirectory, "source.docx");
            var outputPath = Path.Combine(tempDirectory, "repaired.docx");
            CreatePartiallyMissingIdDocument(sourcePath);
            var originalBytes = File.ReadAllBytes(sourcePath);

            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();

            var beforeRepair = runner.Execute(CreateRequest("explore", new
            {
                source = sourcePath,
                view = "targets"
            }));
            Assert.False(beforeRepair.Ok);
            Assert.Contains("MISSING_PARA_IDS", beforeRepair.Result);

            var repair = runner.Execute(CreateRequest("edit", new
            {
                source = sourcePath,
                output = outputPath,
                commands = new[] { new { repair_missing_ids = true } }
            }));

            Assert.True(repair.Ok, repair.ErrorInfo?.Message);
            Assert.Contains("Added IDs: 3 paragraph, 1 row, 4 text", repair.Result);
            Assert.True(File.Exists(outputPath));
            Assert.Equal(originalBytes, File.ReadAllBytes(sourcePath));

            using (var archive = ZipFile.OpenRead(outputPath))
            {
                var mainDocument = LoadXml(archive, "word/document.xml");
                var headerDocument = LoadXml(archive, "word/header1.xml");
                var addressableElements = mainDocument.Descendants()
                    .Concat(headerDocument.Descendants())
                    .Where(IsAddressable)
                    .ToList();

                Assert.Equal("138579FB", mainDocument.Descendants(Namespaces.W + "p").First()
                    .Attribute(Namespaces.W14 + "paraId")?.Value);
                Assert.All(addressableElements, element =>
                {
                    AssertWordId(element.Attribute(Namespaces.W14 + "paraId")?.Value);
                    AssertWordId(element.Attribute(Namespaces.W14 + "textId")?.Value);
                });

                AssertCompatibilityNamespace(mainDocument);
                AssertCompatibilityNamespace(headerDocument);
            }

            var afterRepair = runner.Execute(CreateRequest("explore", new
            {
                source = outputPath,
                view = "targets"
            }));
            Assert.True(afterRepair.Ok, afterRepair.ErrorInfo?.Message);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void Repair_DryRunDoesNotWriteChanges()
    {
        var tempDirectory = CreateTempDirectory();

        try
        {
            var sourcePath = Path.Combine(tempDirectory, "source.docx");
            CreatePartiallyMissingIdDocument(sourcePath);
            var originalBytes = File.ReadAllBytes(sourcePath);

            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();
            var response = runner.Execute(CreateRequest("edit", new
            {
                source = sourcePath,
                commands = new[] { new { repair_missing_ids = true } },
                dry_run = true
            }));

            Assert.True(response.Ok, response.ErrorInfo?.Message);
            Assert.Contains("Added IDs: 3 paragraph", response.Result);
            Assert.Contains("dry run", response.Result, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(originalBytes, File.ReadAllBytes(sourcePath));
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void Repair_NoMissingIdsLeavesDocumentByteForByteUnchanged()
    {
        var tempDirectory = CreateTempDirectory();

        try
        {
            var sourcePath = Path.Combine(tempDirectory, "source.docx");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), sourcePath);
            var originalBytes = File.ReadAllBytes(sourcePath);

            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();
            var response = runner.Execute(CreateRequest("edit", new
            {
                source = sourcePath,
                commands = new[] { new { repair_missing_ids = true } }
            }));

            Assert.True(response.Ok, response.ErrorInfo?.Message);
            Assert.Contains("No missing Word IDs found", response.Result);
            Assert.Equal(originalBytes, File.ReadAllBytes(sourcePath));
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void Repair_InvalidPackageDoesNotReplaceExistingOutput()
    {
        var tempDirectory = CreateTempDirectory();

        try
        {
            var sourcePath = Path.Combine(tempDirectory, "invalid.docx");
            var outputPath = Path.Combine(tempDirectory, "existing.docx");
            File.WriteAllText(sourcePath, "not a DOCX package");
            File.WriteAllText(outputPath, "keep me");

            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();
            var response = runner.Execute(CreateRequest("edit", new
            {
                source = sourcePath,
                output = outputPath,
                overwrite = true,
                commands = new[] { new { repair_missing_ids = true } }
            }));

            Assert.False(response.Ok);
            Assert.Contains("DOCUMENT_CORRUPTION", response.Result);
            Assert.Equal("keep me", File.ReadAllText(outputPath));
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"docupatch-repair-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string CreateRequest(string tool, object parameters)
    {
        return JsonSerializer.Serialize(new { tool, @params = parameters });
    }

    private static void CreatePartiallyMissingIdDocument(string path)
    {
        File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), path);

        using var archive = ZipFile.Open(path, ZipArchiveMode.Update);
        var document = LoadXml(archive, "word/document.xml");
        var body = document.Root!.Element(Namespaces.W + "body")!;
        var sectionProperties = body.Element(Namespaces.W + "sectPr")!;

        var missingParagraph = new XElement(Namespaces.W + "p",
            new XElement(Namespaces.W + "r",
                new XElement(Namespaces.W + "t", "Missing paragraph IDs")));
        var missingTable = new XElement(Namespaces.W + "tbl",
            new XElement(Namespaces.W + "tblPr"),
            new XElement(Namespaces.W + "tblGrid",
                new XElement(Namespaces.W + "gridCol", new XAttribute(Namespaces.W + "w", "2400"))),
            new XElement(Namespaces.W + "tr",
                new XElement(Namespaces.W + "tc",
                    new XElement(Namespaces.W + "tcPr"),
                    new XElement(Namespaces.W + "p",
                        new XElement(Namespaces.W + "r",
                            new XElement(Namespaces.W + "t", "Missing row and cell IDs"))))));
        sectionProperties.AddBeforeSelf(missingParagraph, missingTable);
        ReplaceXml(archive, "word/document.xml", document);

        var header = new XDocument(
            new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(Namespaces.W + "hdr",
                new XAttribute(XNamespace.Xmlns + "w", Namespaces.W.NamespaceName),
                new XElement(Namespaces.W + "p",
                    new XElement(Namespaces.W + "r",
                        new XElement(Namespaces.W + "t", "Missing header IDs")))));
        ReplaceXml(archive, "word/header1.xml", header);
    }

    private static XDocument LoadXml(ZipArchive archive, string partName)
    {
        var entry = archive.GetEntry(partName)!;
        using var stream = entry.Open();
        return XDocument.Load(stream, LoadOptions.PreserveWhitespace);
    }

    private static void ReplaceXml(ZipArchive archive, string partName, XDocument document)
    {
        archive.GetEntry(partName)?.Delete();
        var entry = archive.CreateEntry(partName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        var settings = new XmlWriterSettings
        {
            Encoding = new System.Text.UTF8Encoding(false),
            OmitXmlDeclaration = false,
            Indent = false
        };
        using var writer = XmlWriter.Create(stream, settings);
        document.Save(writer);
    }

    private static bool IsAddressable(XElement element)
    {
        return element.Name == Namespaces.W + "p" || element.Name == Namespaces.W + "tr";
    }

    private static void AssertWordId(string? value)
    {
        Assert.NotNull(value);
        Assert.Matches("^[0-9A-F]{8}$", value!);
        var parsed = uint.Parse(value!, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        Assert.InRange(parsed, 1u, 0x7FFFFFFFu);
    }

    private static void AssertCompatibilityNamespace(XDocument document)
    {
        var root = document.Root!;
        Assert.Equal(
            Namespaces.W14.NamespaceName,
            root.GetNamespaceOfPrefix("w14")?.NamespaceName);
        Assert.Contains(
            "w14",
            (root.Attribute(Namespaces.Mc + "Ignorable")?.Value ?? string.Empty)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
