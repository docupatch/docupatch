using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using DocuPatch.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

public class LaunchExampleTests
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace W14 = Namespaces.W14;
    private static string Fixture(string example, string name) => Path.Combine(AppContext.BaseDirectory, "examples", example, name);

    [Theory]
    [InlineData("contract-amendment")]
    [InlineData("annual-report")]
    public void PublishedExample_PreflightsAndPreservesUntargetedStructure(string example)
    {
        var directory = Directory.CreateTempSubdirectory("docupatch-example-").FullName;
        try
        {
            var source = Path.Combine(directory, "before.docx");
            var output = Path.Combine(directory, "after.docx");
            File.Copy(Fixture(example, "before.docx"), source);
            var original = File.ReadAllBytes(source);
            var request = Request(example, source, output);
            var expected = JsonNode.Parse(File.ReadAllText(Fixture(example, "expected.json")))!;
            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();

            request["params"]!["dryRun"] = true;
            var dryRun = runner.Execute(request.ToJsonString());
            Assert.True(dryRun.Ok, dryRun.Result);
            Assert.Contains("Package-integrity checks: passed", dryRun.Result);
            Assert.False(File.Exists(output));
            Assert.Equal(original, File.ReadAllBytes(source));

            request["params"]!["dryRun"] = false;
            var edited = runner.Execute(request.ToJsonString());
            Assert.True(edited.Ok, edited.Result);
            Assert.Contains("Protected-element checks: passed", edited.Result);
            Assert.Contains("Package-integrity checks: passed", edited.Result);
            Assert.Equal(original, File.ReadAllBytes(source));

            var beforeParts = Parts(source);
            var afterParts = Parts(output);
            Assert.Equal(beforeParts.Keys.Order(), afterParts.Keys.Order());
            // Styles, numbering, headers, footers, notes, relationships and metadata stay intact.
            foreach (var part in beforeParts.Keys.Where(p => p is not ("word/document.xml" or "docProps/core.xml")))
                Assert.Equal(beforeParts[part], afterParts[part]);
            // The save records itself (last-modified date, revision count); every other property is kept.
            XNamespace cp = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
            XNamespace dcterms = "http://purl.org/dc/terms/";
            var coreBefore = ReadXml(source, "docProps/core.xml");
            var coreAfter = ReadXml(output, "docProps/core.xml");
            Assert.NotEqual(coreBefore.Root!.Element(dcterms + "modified")?.Value, coreAfter.Root!.Element(dcterms + "modified")?.Value);
            foreach (var core in new[] { coreBefore, coreAfter })
            {
                core.Root!.Elements(dcterms + "modified").Remove();
                core.Root!.Elements(cp + "revision").Remove();
            }
            Assert.True(XNode.DeepEquals(coreBefore, coreAfter), "Document properties other than the save stamp changed");

            var before = ReadXml(source, "word/document.xml");
            var after = ReadXml(output, "word/document.xml");
            var permitted = new XDocument(before);
            var beforeIds = WithIds(before);
            var afterIds = WithIds(after);
            var permittedIds = WithIds(permitted);
            Assert.Equal(beforeIds.Keys.Order(), afterIds.Keys.Order());

            foreach (var entry in expected["replacements"]!.AsArray())
            {
                var paragraph = afterIds[entry!["id"]!.GetValue<string>()];
                Assert.Contains(entry["contains"]!.GetValue<string>(), Text(paragraph));
                if (entry["bold"] is { } bold)
                    Assert.Contains(paragraph.Elements(W + "r"), r => Text(r).Contains(bold.GetValue<string>(), StringComparison.Ordinal) && r.Element(W + "rPr")?.Element(W + "b") != null);
            }
            foreach (var idNode in expected["changedParagraphs"]!.AsArray())
            {
                var id = idNode!.GetValue<string>();
                var oldParagraph = beforeIds[id];
                var newParagraph = afterIds[id];
                Assert.True(XNode.DeepEquals(oldParagraph.Element(W + "pPr"), newParagraph.Element(W + "pPr")), $"Paragraph formatting changed: {id}");
                Assert.Equal(oldParagraph.Elements(W + "r").Select(RunProperties), newParagraph.Elements(W + "r").Select(RunProperties));
                permittedIds[id].ReplaceWith(new XElement(newParagraph));
            }
            foreach (var entry in expected["changedCells"]!.AsArray())
            {
                var target = entry!["target"]!.GetValue<string>();
                var split = target.IndexOf('[');
                var row = permittedIds[target[..split]];
                var column = int.Parse(target[(split + 1)..^1]);
                var cell = row.Elements(W + "tc").ElementAt(column);
                cell.Element(W + "tcPr")!.Element(W + "shd")!.SetAttributeValue(W + "fill", entry["shading"]!.GetValue<string>());
            }
            // Compare the entire body after admitting only the requested paragraphs and shading.
            // This also protects table grids/merges, section geometry, bookmarks and REF fields.
            Assert.True(XNode.DeepEquals(permitted, after), "Unexpected body structure or formatting change");
            Assert.Equal(expected["sections"]!.GetValue<int>(), after.Descendants(W + "sectPr").Count());
            Assert.Equal(expected["tables"]!.GetValue<int>(), after.Descendants(W + "tbl").Count());
            Assert.True(XNode.DeepEquals(ReadXml(Fixture(example, "after.docx"), "word/document.xml"), after), "Output differs from the visually reviewed fixture");

            if (example == "annual-report")
            {
                Assert.NotEmpty(before.Descendants(W + "gridSpan"));
                Assert.NotEmpty(before.Descendants(W + "vMerge"));
                Assert.Contains("word/footnotes.xml", beforeParts.Keys);
                Assert.Contains(before.Descendants(W + "pgSz"), size => size.Attribute(W + "orient")?.Value == "landscape");
            }
            else
            {
                Assert.Contains(before.Descendants(W + "instrText"), field => field.Value.Contains("REF AcceptanceClause", StringComparison.Ordinal));
                Assert.True(request["params"]!["preserveLayout"]!.GetValue<bool>());
            }

            using var reopened = Program.BuildDirectServices();
            var explored = reopened.GetRequiredService<DirectRunner>().Execute(new JsonObject
            {
                ["tool"] = "explore", ["params"] = new JsonObject { ["source"] = output, ["view"] = "targets" }
            }.ToJsonString());
            Assert.True(explored.Ok, explored.Result);
            Assert.Contains(expected["bookmark"]!.GetValue<string>(), explored.Result);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("contract-amendment", false)]
    [InlineData("contract-amendment", true)]
    [InlineData("annual-report", false)]
    [InlineData("annual-report", true)]
    public void PublishedExample_LaterFailurePublishesNoneOfTheBatch(string example, bool existingOutput)
    {
        var directory = Directory.CreateTempSubdirectory("docupatch-example-failure-").FullName;
        try
        {
            var source = Path.Combine(directory, "before.docx");
            var output = Path.Combine(directory, "after.docx");
            File.Copy(Fixture(example, "before.docx"), source);
            if (existingOutput) File.Copy(Fixture(example, "after.docx"), output);
            var original = File.ReadAllBytes(source);
            var existing = existingOutput ? File.ReadAllBytes(output) : null;
            var request = Request(example, source, output);
            // An existing output is replaced only when asked; the failed batch must still leave it untouched.
            if (existingOutput) request["params"]!["overwrite"] = true;
            var commands = request["params"]!["commands"]!.AsArray();
            var target = commands[0]!["edit"]!.GetValue<string>();
            commands.Add(new JsonObject
            {
                ["edit"] = target, ["find"] = "This phrase is deliberately absent", ["replace_with"] = "Never saved"
            });
            using var services = Program.BuildDirectServices();
            var result = services.GetRequiredService<DirectRunner>().Execute(request.ToJsonString());
            Assert.False(result.Ok);
            Assert.Contains("TEXT_NOT_FOUND", result.Result);
            Assert.Equal(original, File.ReadAllBytes(source));
            if (existingOutput) Assert.Equal(existing, File.ReadAllBytes(output));
            else Assert.False(File.Exists(output));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static string RunProperties(XElement run) => run.Element(W + "rPr")?.ToString() ?? "";

    private static JsonNode Request(string example, string source, string output)
    {
        var request = JsonNode.Parse(File.ReadAllText(Fixture(example, "edit.json")))!;
        request["params"]!["source"] = source;
        request["params"]!["output"] = output;
        return request;
    }

    private static Dictionary<string, byte[]> Parts(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        return archive.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var stream = e.Open();
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            return bytes.ToArray();
        });
    }

    private static XDocument ReadXml(string path, string part)
    {
        using var archive = ZipFile.OpenRead(path);
        using var stream = archive.GetEntry(part)!.Open();
        return XDocument.Load(stream);
    }

    private static Dictionary<string, XElement> WithIds(XDocument document) => document.Descendants()
        .Where(e => e.Attribute(W14 + "paraId") != null)
        .ToDictionary(e => e.Attribute(W14 + "paraId")!.Value);

    private static string Text(XElement element) => string.Concat(element.Descendants(W + "t").Select(t => t.Value));
}
