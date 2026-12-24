using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

public class FormattingEditIntegrationTests
{
    [Fact]
    public void Edit_AppliesDocumentedFormattingAlongsideTextReplacement()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"docupatch-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var documentPath = Path.Combine(tempDirectory, "format.docx");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), documentPath);

            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();
            var request = JsonSerializer.Serialize(new
            {
                tool = "edit",
                @params = new
                {
                    source = documentPath,
                    commands = new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["edit"] = "138579FB",
                            ["text"] = "Formatted",
                            ["bold"] = true,
                            ["small_caps"] = true,
                            ["keep_with_next"] = true,
                            ["borders"] = new { bottom = "single" },
                            ["shading"] = "#FFFF00",
                            ["indent"] = new Dictionary<string, object>
                            {
                                ["left"] = 0.5,
                                ["firstLine"] = 0.25
                            }
                        }
                    }
                }
            });

            var response = runner.Execute(request);

            Assert.True(response.Ok, response.ErrorInfo?.Message);

            using var archive = ZipFile.OpenRead(documentPath);
            using var stream = archive.GetEntry("word/document.xml")!.Open();
            var document = XDocument.Load(stream);
            var paragraph = document.Descendants(Namespaces.W + "p").Single();
            var properties = paragraph.Element(Namespaces.W + "pPr")!;

            Assert.Equal("720", properties.Element(Namespaces.W + "ind")?.Attribute(Namespaces.W + "left")?.Value);
            Assert.Equal("360", properties.Element(Namespaces.W + "ind")?.Attribute(Namespaces.W + "firstLine")?.Value);
            Assert.Equal("single", properties.Element(Namespaces.W + "pBdr")?.Element(Namespaces.W + "bottom")?.Attribute(Namespaces.W + "val")?.Value);
            Assert.Equal("FFFF00", properties.Element(Namespaces.W + "shd")?.Attribute(Namespaces.W + "fill")?.Value);
            Assert.NotNull(properties.Element(Namespaces.W + "keepNext"));
            Assert.NotNull(paragraph.Elements(Namespaces.W + "r").Descendants(Namespaces.W + "b").SingleOrDefault());
            Assert.NotNull(paragraph.Elements(Namespaces.W + "r").Descendants(Namespaces.W + "smallCaps").SingleOrDefault());
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }
}
