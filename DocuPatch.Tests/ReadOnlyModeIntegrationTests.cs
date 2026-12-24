using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

public class ReadOnlyModeIntegrationTests
{
    [Fact]
    public void TrackChangesEnabled_ExploreSucceedsAndEditFailsAfterCacheHit()
    {
        var tempDirectory = CreateTempDirectory();

        try
        {
            var documentPath = CopyBlankDocument(tempDirectory, "track-enabled.docx");
            UpdateXmlPart(documentPath, "word/settings.xml", settings =>
            {
                settings.Root!.AddFirst(new XElement(Namespaces.W + "trackRevisions"));
            });

            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();

            var explore = runner.Execute(CreateRequest("explore", new
            {
                source = documentPath,
                view = "full"
            }));

            Assert.True(explore.Ok, explore.ErrorInfo?.Message);
            Assert.Contains("READ-ONLY", explore.Result);
            Assert.Contains("Track Changes is enabled", explore.Result);

            // The explore call populated the path-only cache. Editing must still recheck access.
            var edit = runner.Execute(CreateRequest("edit", new
            {
                source = documentPath,
                commands = new[] { new { p = "Attempted edit" } }
            }));

            Assert.False(edit.Ok);
            Assert.Contains("TRACK_CHANGES_ENABLED", edit.Result);

            var repair = runner.Execute(CreateRequest("edit", new
            {
                source = documentPath,
                commands = new[] { new { repair_missing_ids = true } }
            }));

            Assert.False(repair.Ok);
            Assert.Contains("TRACK_CHANGES_ENABLED", repair.Result);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void TrackedRevisions_ExploreUsesCurrentViewAndEditFails()
    {
        var tempDirectory = CreateTempDirectory();

        try
        {
            var documentPath = CopyBlankDocument(tempDirectory, "revisions.docx");
            UpdateXmlPart(documentPath, "word/document.xml", document =>
            {
                var paragraph = document.Descendants(Namespaces.W + "p").First();
                paragraph.Add(
                    new XElement(Namespaces.W + "r",
                        new XElement(Namespaces.W + "t", "Kept text. ")),
                    new XElement(Namespaces.W + "del",
                        new XAttribute(Namespaces.W + "id", "1"),
                        new XElement(Namespaces.W + "r",
                            new XElement(Namespaces.W + "delText", "Deleted text."))),
                    new XElement(Namespaces.W + "ins",
                        new XAttribute(Namespaces.W + "id", "2"),
                        new XElement(Namespaces.W + "r",
                            new XElement(Namespaces.W + "t", "Inserted text."))));
            });

            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();

            var explore = runner.Execute(CreateRequest("explore", new
            {
                source = documentPath,
                view = "full"
            }));

            Assert.True(explore.Ok, explore.ErrorInfo?.Message);
            Assert.Contains("Tracked revisions were found (del, ins)", explore.Result);
            Assert.Contains("Kept text.", explore.Result);
            Assert.Contains("Inserted text.", explore.Result);
            Assert.DoesNotContain("Deleted text.", explore.Result);

            var edit = runner.Execute(CreateRequest("edit", new
            {
                source = documentPath,
                commands = new[] { new { p = "Attempted edit" } }
            }));

            Assert.False(edit.Ok);
            Assert.Contains("TRACKED_CHANGES_PRESENT", edit.Result);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void GlobalReadOnlyMode_WarnsOnExploreAndRejectsAllEdits()
    {
        var tempDirectory = CreateTempDirectory();

        try
        {
            var documentPath = CopyBlankDocument(tempDirectory, "clean.docx");
            using var services = Program.BuildDirectServices(readOnly: true);
            var runner = services.GetRequiredService<DirectRunner>();

            var explore = runner.Execute(CreateRequest("explore", new
            {
                source = documentPath,
                view = "outline"
            }));

            Assert.True(explore.Ok, explore.ErrorInfo?.Message);
            Assert.Contains("global read-only mode", explore.Result);

            var edit = runner.Execute(CreateRequest("edit", new
            {
                source = documentPath,
                commands = Array.Empty<object>()
            }));

            Assert.False(edit.Ok);
            Assert.Contains("READ_ONLY_MODE", edit.Result);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"docupatch-read-only-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string CopyBlankDocument(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), path);
        return path;
    }

    private static string CreateRequest(string tool, object parameters)
    {
        return JsonSerializer.Serialize(new { tool, @params = parameters });
    }

    private static void UpdateXmlPart(string documentPath, string partName, Action<XDocument> update)
    {
        using var archive = ZipFile.Open(documentPath, ZipArchiveMode.Update);
        var entry = archive.GetEntry(partName) ?? throw new InvalidOperationException($"Missing {partName}");

        XDocument document;
        using (var stream = entry.Open())
        {
            document = XDocument.Load(stream, LoadOptions.PreserveWhitespace);
        }

        update(document);
        entry.Delete();
        entry = archive.CreateEntry(partName, CompressionLevel.Optimal);
        using var output = entry.Open();
        document.Save(output);
    }
}
