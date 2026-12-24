using System.Text.Json;
using DocuPatch.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

/// <summary>
/// Direct-mode "template" tool (the fourth MCP tool): inspect and export, plus the action routing around
/// them. Fill behaviour itself is covered by <see cref="TemplateFillTests"/>.
/// </summary>
public class TemplateToolTests
{
    private static string Request(object parameters) =>
        JsonSerializer.Serialize(new { tool = "template", @params = parameters });

    private static string TemplateWithTableRow(string path)
    {
        FillTemplateBuilder.Create(path,
            FillTemplateBuilder.Paragraph("10000001", "Dear {{client.name}}, dated {{date}}") +
            FillTemplateBuilder.SingleRowTable("10000002", "10000003", "{{items.description}} {{items.qty}}"));
        return path;
    }

    private static string BrokenTemplate(string path)
    {
        FillTemplateBuilder.Create(path, FillTemplateBuilder.Paragraph("10000001", "Hello {{first name}} and {{ok}"));
        return path;
    }

    [Fact]
    public void Inspect_ListsFieldsSchemaAndExample_AndNeverTouchesTheTemplate()
    {
        using var temp = new TempDir();
        var template = TemplateWithTableRow(temp.File("t.docx"));
        var before = File.ReadAllBytes(template);

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();
        var response = runner.Execute(Request(new { action = "inspect", source = template }));

        Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);
        Assert.Equal("template", response.Metadata!.Tool);
        Assert.Equal(before, File.ReadAllBytes(template));

        using var json = JsonDocument.Parse(response.Result!);
        var root = json.RootElement;
        var names = root.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()).ToList();
        Assert.Equal(new[] { "client.name", "date", "items.description", "items.qty" }, names);

        // A dotted name used only in a table row is inferred to be a list, and flagged as ambiguous.
        var qty = root.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == "items.qty");
        Assert.Equal("items", qty.GetProperty("list").GetString());
        Assert.Equal("inferred from table rows", qty.GetProperty("listSource").GetString());
        Assert.Contains("AMBIGUOUS", root.GetProperty("schema").GetProperty("description").GetString());

        // The inferred list's schema accepts an array of items OR a single object (anyOf).
        var schema = root.GetProperty("schema");
        var itemsSchema = schema.GetProperty("properties").GetProperty("items");
        Assert.False(itemsSchema.TryGetProperty("type", out _));
        Assert.Contains("AMBIGUOUS", itemsSchema.GetProperty("description").GetString());
        var branches = itemsSchema.GetProperty("anyOf").EnumerateArray().ToList();
        Assert.Equal(2, branches.Count);
        Assert.Equal("array", branches[0].GetProperty("type").GetString());
        Assert.Equal("object", branches[0].GetProperty("items").GetProperty("type").GetString());
        Assert.Equal("object", branches[1].GetProperty("type").GetString());
        Assert.True(branches[1].GetProperty("properties").TryGetProperty("qty", out _));
        Assert.Equal(JsonValueKind.Object, schema.GetProperty("properties").GetProperty("client").ValueKind);

        // An inferred list's example has one item.
        var example = root.GetProperty("example");
        Assert.Equal(1, example.GetProperty("items").GetArrayLength());
        Assert.True(example.GetProperty("client").TryGetProperty("name", out _));
    }

    [Fact]
    public void Inspect_ExampleFillsTheTemplateItDescribes()
    {
        using var temp = new TempDir();
        var template = TemplateWithTableRow(temp.File("t.docx"));
        var data = temp.File("example.json");
        var output = temp.File("out.docx");

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();
        var inspect = runner.Execute(Request(new { action = "inspect", source = template }));
        using (var json = JsonDocument.Parse(inspect.Result!))
            File.WriteAllText(data, json.RootElement.GetProperty("example").GetRawText());

        var validate = runner.Execute(Request(new { action = "validate", source = template, data_file = data }));
        Assert.True(validate.Ok, validate.ErrorInfo?.Message ?? validate.Result);
        Assert.False(File.Exists(output));

        var fill = runner.Execute(Request(new { action = "fill", source = template, data_file = data, output }));
        Assert.True(fill.Ok, fill.ErrorInfo?.Message ?? fill.Result);
        Assert.True(File.Exists(output));
    }

    [Fact]
    public void Inspect_InlineDataIsAShapeHint_ArraysMakeAPlainList_AndValuesAreNeverDisclosed()
    {
        using var temp = new TempDir();
        var template = TemplateWithTableRow(temp.File("t.docx"));
        var before = File.ReadAllBytes(template);

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();
        var response = runner.Execute(Request(new
        {
            action = "inspect",
            source = template,
            data = new
            {
                client = new { name = "Zebra Corporation" },
                date = "1999-12-31",
                items = new[] { new { description = "Widget Prime", qty = 987654 } }
            }
        }));

        Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);
        Assert.Equal(before, File.ReadAllBytes(template));

        // None of the supplied values reaches the result (schema, example, fields).
        foreach (var secret in new[] { "Zebra", "Corporation", "1999-12-31", "Widget Prime", "987654" })
            Assert.DoesNotContain(secret, response.Result!);

        using var json = JsonDocument.Parse(response.Result!);
        var root = json.RootElement;

        // The array in the hint decides: a plain list, not the ambiguous anyOf.
        var itemsSchema = root.GetProperty("schema").GetProperty("properties").GetProperty("items");
        Assert.Equal("array", itemsSchema.GetProperty("type").GetString());
        Assert.False(itemsSchema.TryGetProperty("anyOf", out _));
        Assert.DoesNotContain("AMBIGUOUS", root.GetProperty("schema").GetProperty("description").GetString());

        var qty = root.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == "items.qty");
        Assert.Equal("items", qty.GetProperty("list").GetString());
        Assert.Equal("fill data", qty.GetProperty("listSource").GetString());

        Assert.Equal(2, root.GetProperty("example").GetProperty("items").GetArrayLength());
    }

    [Fact]
    public void Inspect_InlineDataObjectInsteadOfArray_MakesThatNameAPlainObject()
    {
        using var temp = new TempDir();
        var template = TemplateWithTableRow(temp.File("t.docx"));

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();
        var response = runner.Execute(Request(new
        {
            action = "inspect",
            source = template,
            data = new { items = new { description = "Secret gadget", qty = 424242 } }
        }));

        Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);
        Assert.DoesNotContain("Secret gadget", response.Result!);
        Assert.DoesNotContain("424242", response.Result!);

        using var json = JsonDocument.Parse(response.Result!);
        var root = json.RootElement;
        var itemsSchema = root.GetProperty("schema").GetProperty("properties").GetProperty("items");
        Assert.Equal("object", itemsSchema.GetProperty("type").GetString());
        Assert.False(itemsSchema.TryGetProperty("anyOf", out _));
        Assert.Equal(JsonValueKind.Object, root.GetProperty("example").GetProperty("items").ValueKind);
        Assert.All(root.GetProperty("fields").EnumerateArray().Where(f => f.GetProperty("name").GetString()!.StartsWith("items.")),
            f => Assert.Equal(JsonValueKind.Null, f.GetProperty("list").ValueKind));
    }

    [Fact]
    public void Inspect_SyntaxErrorsAndMissingTemplate_AreReported()
    {
        using var temp = new TempDir();
        var broken = BrokenTemplate(temp.File("broken.docx"));

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();

        var syntax = runner.Execute(Request(new { action = "inspect", source = broken }));
        Assert.False(syntax.Ok);
        Assert.Equal("TEMPLATE_SYNTAX_ERROR", syntax.ErrorInfo?.Code);

        var missing = runner.Execute(Request(new { action = "inspect", source = temp.File("nope.docx") }));
        Assert.False(missing.Ok);
        Assert.NotNull(missing.ErrorInfo);
    }

    [Theory]
    [InlineData("{\"action\":\"inspect\",\"source\":\"t.docx\",\"output\":\"o\"}", "'output' is not used by template action 'inspect'")]
    [InlineData("{\"action\":\"inspect\",\"source\":\"t.docx\",\"data_file\":\"d.json\"}", "is not used by template action 'inspect'")]
    [InlineData("{\"action\":\"inspect\",\"source\":\"t.docx\",\"overwrite\":true}", "'overwrite' is not used by template action 'inspect'")]
    [InlineData("{\"action\":\"inspect\",\"source\":\"t.docx\",\"dry_run\":true}", "'dryRun' is not used by template action 'inspect'")]
    [InlineData("{\"action\":\"inspect\",\"source\":\"t.docx\",\"data\":[]}", "'data' must be a JSON object")]
    [InlineData("{\"action\":\"inspect\",\"source\":\"t.docx\",\"data\":null}", "'data' must be a JSON object")]
    [InlineData("{\"action\":\"export\",\"source\":\"t.docx\",\"output\":\"o\",\"data\":{}}", "is not used by template action 'export'")]
    [InlineData("{\"action\":\"export\",\"source\":\"t.docx\",\"output\":\"o\",\"overwrite\":true}", "is not used by template action 'export'")]
    [InlineData("{\"action\":\"validate\",\"source\":\"t.docx\",\"data\":{},\"dryRun\":true}", "is not used by template action 'validate'")]
    [InlineData("{\"action\":\"explode\",\"source\":\"t.docx\"}", "Unknown template action 'explode'")]
    [InlineData("{\"action\":\"fill\",\"source\":\"t.docx\"}", "exactly one of 'data'")]
    [InlineData("{\"action\":\"validate\",\"source\":\"t.docx\"}", "exactly one of 'data'")]
    [InlineData("{\"action\":\"inspect\",\"source\":\"t.docx\",\"model\":\"x\"}", "Unknown key 'model'")]
    public void Template_RejectsBadRequestsBeforeTouchingFiles(string parameters, string expectedMessage)
    {
        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();

        var response = runner.Execute("{\"tool\":\"template\",\"params\":" + parameters + "}");

        Assert.False(response.Ok);
        Assert.Equal("INVALID_COMMAND", response.ErrorInfo?.Code);
        Assert.Contains(expectedMessage, response.ErrorInfo?.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Export_WritesSelfContainedFolder_WithoutChangingTheTemplate()
    {
        using var temp = new TempDir();
        var template = TemplateWithTableRow(temp.File("t.docx"));
        var before = File.ReadAllBytes(template);
        var folder = temp.File("exported");

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();
        var response = runner.Execute(Request(new { action = "export", source = template, output = folder }));

        Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);
        Assert.Contains(folder, response.Result);
        Assert.Equal(before, File.ReadAllBytes(template));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(folder, "template.docx")));
        Assert.Equal(
            new[] { "README.md", "example.json", "generate.ps1", "generate.py", "schema.json", "template.docx" },
            Directory.GetFiles(folder).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToArray());

        using (JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "schema.json")))) { }
        using (JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "example.json")))) { }
        var readme = File.ReadAllText(Path.Combine(folder, "README.md"));
        Assert.Contains("- client.name", readme);
        Assert.Contains("- items.qty", readme);
        Assert.Contains("\"tool\": \"fill\"", File.ReadAllText(Path.Combine(folder, "generate.py")));

        // The exported schema and example are the inferred-list ones: anyOf, one item.
        using (var exportedSchema = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "schema.json"))))
            Assert.True(exportedSchema.RootElement.GetProperty("properties").GetProperty("items").TryGetProperty("anyOf", out _));
        using (var exportedExample = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "example.json"))))
            Assert.Equal(1, exportedExample.RootElement.GetProperty("items").GetArrayLength());

        // No staging folder left behind next to the output.
        Assert.Equal([folder], Directory.GetDirectories(temp.Path));
    }

    [Fact]
    public void Export_RefusesExistingDirectoryEvenIfEmpty_AndExistingFile_AndNothingIsWritten()
    {
        using var temp = new TempDir();
        var template = TemplateWithTableRow(temp.File("t.docx"));
        var busy = temp.File("busy");
        Directory.CreateDirectory(busy);
        File.WriteAllText(Path.Combine(busy, "keep.txt"), "x");
        var empty = temp.File("empty");
        Directory.CreateDirectory(empty);
        var file = temp.File("afile");
        File.WriteAllText(file, "x");

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();

        foreach (var target in new[] { busy, empty, file })
        {
            var refused = runner.Execute(Request(new { action = "export", source = template, output = target }));
            Assert.False(refused.Ok);
            Assert.Equal("EXPORT_OUTPUT_NOT_FRESH", refused.ErrorInfo?.Code);

            // A dry run applies the same refusal.
            var refusedDry = runner.Execute(Request(new { action = "export", source = template, output = target, dry_run = true }));
            Assert.False(refusedDry.Ok);
            Assert.Equal("EXPORT_OUTPUT_NOT_FRESH", refusedDry.ErrorInfo?.Code);
        }

        Assert.Equal("x", File.ReadAllText(Path.Combine(busy, "keep.txt")));
        Assert.Single(Directory.GetFileSystemEntries(busy));
        Assert.Empty(Directory.GetFileSystemEntries(empty));
        Assert.Equal("x", File.ReadAllText(file));

        // Nothing (including a staging folder) appeared next to the refused outputs.
        Assert.Equal(
            new[] { busy, empty },
            Directory.GetDirectories(temp.Path).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Export_MissingParent_IsReported()
    {
        using var temp = new TempDir();
        var template = TemplateWithTableRow(temp.File("t.docx"));

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();

        var target = Path.Combine(temp.Path, "no", "such");
        foreach (var dryRun in new[] { false, true })
        {
            var missingParent = runner.Execute(Request(new { action = "export", source = template, output = target, dry_run = dryRun }));
            Assert.False(missingParent.Ok);
            Assert.Equal("EXPORT_PARENT_MISSING", missingParent.ErrorInfo?.Code);
        }

        Assert.False(Directory.Exists(Path.Combine(temp.Path, "no")));
    }

    [Fact]
    public void Export_DryRun_ChecksTheTemplateAndWritesNothing()
    {
        using var temp = new TempDir();
        var template = TemplateWithTableRow(temp.File("t.docx"));
        var fresh = temp.File("fresh");

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();

        var dry = runner.Execute(Request(new { action = "export", source = template, output = fresh, dry_run = true }));
        Assert.True(dry.Ok, dry.ErrorInfo?.Message ?? dry.Result);
        Assert.Contains("Dry run", dry.Result);
        Assert.False(Directory.Exists(fresh));
        Assert.Equal(new[] { template }, Directory.GetFileSystemEntries(temp.Path));
    }

    [Fact]
    public void Export_DryRunOfAnInvalidTemplate_FailsLikeTheRealExport_AndWritesNothing()
    {
        using var temp = new TempDir();
        var broken = BrokenTemplate(temp.File("broken.docx"));
        var fresh = temp.File("fresh");

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();

        var dry = runner.Execute(Request(new { action = "export", source = broken, output = fresh, dry_run = true }));
        Assert.False(dry.Ok);
        Assert.Equal("TEMPLATE_SYNTAX_ERROR", dry.ErrorInfo?.Code);
        Assert.False(Directory.Exists(fresh));

        var real = runner.Execute(Request(new { action = "export", source = broken, output = fresh }));
        Assert.False(real.Ok);
        Assert.Equal("TEMPLATE_SYNTAX_ERROR", real.ErrorInfo?.Code);
        Assert.False(Directory.Exists(fresh));

        // Neither run left a staging folder behind.
        Assert.Equal(new[] { broken }, Directory.GetFileSystemEntries(temp.Path));
    }

    [Fact]
    public void ReadOnlyMode_RefusesExport_ButInspectStillWorks()
    {
        using var temp = new TempDir();
        var template = TemplateWithTableRow(temp.File("t.docx"));
        var folder = temp.File("exported");

        using var services = Program.BuildDirectServices(readOnly: true);
        var runner = services.GetRequiredService<DirectRunner>();

        var export = runner.Execute(Request(new { action = "export", source = template, output = folder }));
        Assert.False(export.Ok);
        Assert.Equal("READ_ONLY_MODE", export.ErrorInfo?.Code);
        Assert.False(Directory.Exists(folder));

        Assert.True(runner.Execute(Request(new { action = "inspect", source = template })).Ok);
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "docupatch-template-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }
        public string File(string name) => System.IO.Path.Combine(Path, name);

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }
}
