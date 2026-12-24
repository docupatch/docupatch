using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using Xunit;

namespace DocuPatch.Tests;

/// <summary>
/// Tests for the TemplateInspector: conflicting placeholder paths, inferred-list schema (anyOf),
/// data-decided lists, and sample values. Builds minimal .docx packages in a temp directory.
/// The error code is read from <c>DocuPatchException.ErrorCode</c>.
/// </summary>
public sealed class TemplateInspectorReviewTests : IDisposable
{
    private const string WNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private readonly string _dir = Directory.CreateTempSubdirectory("inspector-tests-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort */ } }

    private static string Para(string text) => $"<w:p><w:r><w:t xml:space=\"preserve\">{text}</w:t></w:r></w:p>";

    private static string Row(string text) => $"<w:tr><w:tc>{Para(text)}</w:tc></w:tr>";

    private string Make(string bodyXml)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".docx");
        using var stream = new FileStream(path, FileMode.CreateNew);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        void Add(string name, string content)
        {
            var entry = zip.CreateEntry(name);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(content);
        }

        Add("[Content_Types].xml",
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
            "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
            "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
            "<Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/></Types>");
        Add("_rels/.rels",
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/></Relationships>");
        Add("word/document.xml",
            $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><w:document xmlns:w=\"{WNs}\"><w:body>{bodyXml}</w:body></w:document>");
        return path;
    }

    // Each argument is its own table row (its own repeating-row candidate).
    private static string TableOf(params string[] rows) => "<w:tbl>" + string.Concat(rows.Select(Row)) + "</w:tbl>";

    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();

    // ---- conflicting paths -------------------------------------------------------------------------

    [Theory]
    [InlineData("{{client}}", "{{client.name}}")]
    [InlineData("{{client.name}}", "{{client}}")]
    public void ValueAndObjectOfSameNameFailBeforeExport(string first, string second)
    {
        var path = Make(Para(first) + Para(second));
        var ex = Assert.Throws<DocuPatchException>(() => TemplateInspector.Inspect(path));
        Assert.Equal("TEMPLATE_SYNTAX_ERROR", ex.ErrorCode);
        Assert.Contains("client", ex.Message);
    }

    [Fact]
    public void DeeperConflictIsReported()
    {
        var path = Make(Para("{{a.b.c}}") + Para("{{a.b}}"));
        var ex = Assert.Throws<DocuPatchException>(() => TemplateInspector.Inspect(path));
        Assert.Equal("TEMPLATE_SYNTAX_ERROR", ex.ErrorCode);
        Assert.Contains("a.b", ex.Message);
    }

    [Fact]
    public void ConflictAcrossTableAndBodyIsReported()
    {
        var path = Make(Para("{{client}}") + TableOf("{{client.name}}"));
        var ex = Assert.Throws<DocuPatchException>(() => TemplateInspector.Inspect(path));
        Assert.Equal("TEMPLATE_SYNTAX_ERROR", ex.ErrorCode);
    }

    [Fact]
    public void SiblingsAndSharedPrefixTextAreNotConflicts()
    {
        var path = Make(Para("{{client_name}} {{client.name}}x") +
                        Para("{{clientx}} {{client.name}} {{client.address}}"));
        var result = Parse(TemplateInspector.Inspect(path));
        var names = result["fields"]!.AsArray().Select(f => f!["name"]!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { "client_name", "client.name", "clientx", "client.address" }, names);
    }

    [Fact]
    public void MalformedPlaceholderIsASyntaxError()
    {
        var path = Make(Para("Hello {{first name}} and {{ok}}"));
        var ex = Assert.Throws<DocuPatchException>(() => TemplateInspector.Inspect(path));
        Assert.Equal("TEMPLATE_SYNTAX_ERROR", ex.ErrorCode);
    }

    [Fact]
    public void TemplateWithoutPlaceholdersIsRefused()
    {
        var path = Make(Para("Nothing to fill here"));
        var ex = Assert.Throws<DocuPatchException>(() => TemplateInspector.Inspect(path));
        Assert.Equal("NO_PLACEHOLDERS", ex.ErrorCode);
    }

    // ---- inferred lists ----------------------------------------------------------------------------

    [Fact]
    public void InferredListSchemaAcceptsArrayOrObject()
    {
        var path = Make(TableOf("{{items.name}}", "{{items.qty}}"));
        var result = Parse(TemplateInspector.Inspect(path));
        var items = result["schema"]!["properties"]!["items"]!;
        Assert.Null(items["type"]);
        var anyOf = items["anyOf"]!.AsArray();
        Assert.Equal(2, anyOf.Count);
        Assert.Equal("array", anyOf[0]!["type"]!.GetValue<string>());
        Assert.Equal("object", anyOf[0]!["items"]!["type"]!.GetValue<string>());
        Assert.Equal("object", anyOf[1]!["type"]!.GetValue<string>());
        Assert.Contains("AMBIGUOUS", items["description"]!.GetValue<string>());
        Assert.Contains("AMBIGUOUS", result["schema"]!["description"]!.GetValue<string>());
    }

    [Fact]
    public void InferredListFieldsAreFlagged()
    {
        var path = Make(TableOf("{{items.name}}", "{{items.qty}}"));
        var result = Parse(TemplateInspector.Inspect(path));
        foreach (var field in result["fields"]!.AsArray())
        {
            Assert.Equal("items", field!["list"]!.GetValue<string>());
            Assert.Equal("list-item-field", field["kind"]!.GetValue<string>());
            Assert.Equal("inferred from table rows", field["listSource"]!.GetValue<string>());
            Assert.StartsWith("Ambiguous", field["note"]!.GetValue<string>());
        }
    }

    [Fact]
    public void InferredListExampleHasOneItem()
    {
        var path = Make(TableOf("{{items.name}}", "{{items.qty}}"));
        var result = Parse(TemplateInspector.Inspect(path));
        Assert.Single(result["example"]!["items"]!.AsArray());
    }

    [Fact]
    public void DataDecidedListStaysPlainArray()
    {
        var path = Make(TableOf("{{items.name}}", "{{items.qty}}"));
        var result = Parse(TemplateInspector.Inspect(path, "{\"items\":[{\"name\":\"a\",\"qty\":1}]}"));
        var items = result["schema"]!["properties"]!["items"]!;
        Assert.Null(items["anyOf"]);
        Assert.Equal("array", items["type"]!.GetValue<string>());
        Assert.DoesNotContain("AMBIGUOUS", result["schema"]!["description"]!.GetValue<string>());
        Assert.Equal(2, result["example"]!["items"]!.AsArray().Count);
        foreach (var field in result["fields"]!.AsArray())
            Assert.Equal("fill data", field!["listSource"]!.GetValue<string>());
    }

    [Fact]
    public void DataValuesAreNeverCopiedIntoTheResult()
    {
        var path = Make(TableOf("{{items.name}}", "{{items.qty}}") + Para("{{client.name}}"));
        var json = TemplateInspector.Inspect(path,
            "{\"client\":{\"name\":\"Zebra Corporation\"},\"items\":[{\"name\":\"Widget Prime\",\"qty\":987654}]}");
        foreach (var secret in new[] { "Zebra", "Widget Prime", "987654" })
            Assert.DoesNotContain(secret, json);
    }

    [Fact]
    public void DataObjectMakesPlainObject()
    {
        var path = Make(TableOf("{{client.name}}", "{{client.address}}"));
        var result = Parse(TemplateInspector.Inspect(path, "{\"client\":{\"name\":\"a\",\"address\":\"b\"}}"));
        Assert.Equal("object", result["schema"]!["properties"]!["client"]!["type"]!.GetValue<string>());
        Assert.IsType<JsonObject>(result["example"]!["client"]);
    }

    [Fact]
    public void DataObjectOverridesTableRowInference()
    {
        var path = Make(TableOf("{{items.name}}", "{{items.qty}}"));
        var result = Parse(TemplateInspector.Inspect(path, "{\"items\":{\"name\":\"a\",\"qty\":1}}"));
        var items = result["schema"]!["properties"]!["items"]!;
        Assert.Null(items["anyOf"]);
        Assert.Equal("object", items["type"]!.GetValue<string>());
        Assert.IsType<JsonObject>(result["example"]!["items"]);
    }

    [Fact]
    public void BodyUseKeepsObjectEvenWithoutData()
    {
        var path = Make(Para("{{client.name}}") + TableOf("{{client.address}}"));
        var result = Parse(TemplateInspector.Inspect(path));
        Assert.Equal("object", result["schema"]!["properties"]!["client"]!["type"]!.GetValue<string>());
        Assert.IsType<JsonObject>(result["example"]!["client"]);
    }

    [Fact]
    public void InvalidOrNonObjectDataIsRefused()
    {
        var path = Make(Para("{{client.name}}"));

        var notJson = Assert.Throws<DocuPatchException>(() => TemplateInspector.Inspect(path, "{not json"));
        Assert.Equal("INVALID_TEMPLATE_DATA", notJson.ErrorCode);

        var notObject = Assert.Throws<DocuPatchException>(() => TemplateInspector.Inspect(path, "[1,2]"));
        Assert.Equal("INVALID_TEMPLATE_DATA", notObject.ErrorCode);
    }

    // ---- sample values -----------------------------------------------------------------------------

    private static JsonNode Example(string path, string name)
    {
        var result = Parse(TemplateInspector.Inspect(path));
        return result["example"]![name]!;
    }

    [Fact]
    public void CamelCaseNamesAreSplitIntoWords()
    {
        var path = Make(Para("{{clientName}}"));
        Assert.Equal("Sample client name", Example(path, "clientName").GetValue<string>());
    }

    [Theory]
    [InlineData("account_number")]
    [InlineData("candidate")]
    [InlineData("update_note")]
    [InlineData("syntax")]
    [InlineData("separate")]
    [InlineData("coffee")]
    public void SubstringLookalikesAreText(string name)
    {
        var path = Make(Para("{{" + name + "}}"));
        var value = Example(path, name);
        Assert.StartsWith("Sample ", value.GetValue<string>());
    }

    [Theory]
    [InlineData("due_date", "2026-01-15")]
    [InlineData("startDate", "2026-01-15")]
    [InlineData("email", "name1@example.com")]
    [InlineData("phone_number", "555-0100")]
    public void RealKindsStillGetTypedSamples(string name, string expected)
    {
        var path = Make(Para("{{" + name + "}}"));
        Assert.Equal(expected, Example(path, name).GetValue<string>());
    }

    [Fact]
    public void NumbersAndMoneyAreNumbers()
    {
        var path = Make(Para("{{qty}} {{unitPrice}} {{total}}"));
        var result = Parse(TemplateInspector.Inspect(path));
        Assert.Equal(1, result["example"]!["qty"]!.GetValue<int>());
        Assert.Equal(100.5m, result["example"]!["unitPrice"]!.GetValue<decimal>());
        Assert.Equal(100.5m, result["example"]!["total"]!.GetValue<decimal>());
    }
}
