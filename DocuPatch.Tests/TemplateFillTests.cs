using System.IO.Compression;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using DocuPatch.Engine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocuPatch.Tests;

/// <summary>
/// Direct-mode "fill": {{placeholders}} from JSON, split runs, headers/footers, repeated table rows,
/// strict errors with nothing written, and an output that DocuPatch itself can reopen and edit.
/// </summary>
public class TemplateFillTests
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace W14 = Namespaces.W14;

    #region Happy path on a Word package

    [Fact]
    public void Fill_StatementTemplate_FillsBodyHeaderFooterAndRepeatsFormattedRows()
    {
        using var temp = new TempDirectory();
        var template = temp.File("statement-template.docx");
        var dataFile = temp.File("data.json");
        var output = temp.File("statement.docx");
        FillTemplateBuilder.CreateStatement(template);
        File.WriteAllText(dataFile, FillTemplateBuilder.StatementData);
        var templateBytes = File.ReadAllBytes(template);

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();
        var response = runner.Execute(Fill(new { source = template, data_file = dataFile, output }));

        Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);
        Assert.Contains("Repeated row: 'items' -> 3 row(s)", response.Result);
        Assert.Contains("Template unchanged", response.Result);
        Assert.Equal(templateBytes, File.ReadAllBytes(template));

        FillTemplateBuilder.AssertFilledStatement(output);

        // Reopen with DocuPatch itself: explore works and an (unsaved) edit accepts the IDs as unique.
        var explore = runner.Execute(Request("explore", new { source = output, view = "full" }));
        Assert.True(explore.Ok, explore.ErrorInfo?.Message ?? explore.Result);
        Assert.Contains("Northwind Traders", explore.Result);
        Assert.Contains("Support (hours)", explore.Result);
        var edit = runner.Execute(Request("edit", new { source = output, commands = new[] { new { p = "check" } }, dry_run = true }));
        Assert.True(edit.Ok, edit.ErrorInfo?.Message ?? edit.Result);
    }

    [Fact]
    public void Fill_InlineData_JsonOutputReturnsStructuredResultAndUnusedKeys()
    {
        using var temp = new TempDirectory();
        var template = temp.File("t.docx");
        var output = temp.File("out.docx");
        FillTemplateBuilder.Create(template, FillTemplateBuilder.Paragraph("10000001", "Hello {{name}}"));

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();
        runner.JsonOutputMode = true;
        var response = runner.Execute(Fill(new { source = template, output, data = new { name = "Ada", spare = 1 } }));

        Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);
        var result = response.StructuredResult!.Value;
        Assert.True(result.GetProperty("saved").GetBoolean());
        Assert.Equal(1, result.GetProperty("placeholders_filled").GetInt32());
        Assert.Equal("spare", result.GetProperty("unused_data_keys")[0].GetString());
        Assert.Equal("Hello Ada", BodyParagraphTexts(output).Single());
    }

    [Fact]
    public void Fill_ListOfPlainValues_RepeatsRowPerValue()
    {
        using var temp = new TempDirectory();
        var template = temp.File("t.docx");
        var output = temp.File("out.docx");
        FillTemplateBuilder.Create(template, FillTemplateBuilder.SingleRowTable("20000001", "10000001", "Tag: {{tags}}"));

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();
        var response = runner.Execute(Fill(new { source = template, output, data = new { tags = new[] { "alpha", "beta" } } }));

        Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);
        var rows = ReadPart(output, "word/document.xml").Descendants(W + "tr").ToList();
        Assert.Equal(["Tag: alpha", "Tag: beta"], rows.Select(RowText));
        Assert.Equal(2, rows.Select(r => r.Attribute(W14 + "paraId")!.Value).Distinct().Count());
    }

    [Fact]
    public void Fill_EmptyList_RemovesPrototypeRowButKeepsOtherRows()
    {
        using var temp = new TempDirectory();
        var template = temp.File("t.docx");
        var output = temp.File("out.docx");
        FillTemplateBuilder.CreateStatement(template);
        var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(FillTemplateBuilder.StatementData)!;
        data["items"] = JsonSerializer.SerializeToElement(Array.Empty<object>());

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();
        var response = runner.Execute(Fill(new { source = template, output, data }));

        Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);
        Assert.Contains("-> 0 row(s)", response.Result);
        var rows = ReadPart(output, "word/document.xml").Descendants(W + "tr").Select(RowText).ToList();
        Assert.Equal(["Description|Qty|Amount", "Total||$4,950.00"], rows);
    }

    [Fact]
    public void Fill_EmptyList_RemovesTableThatHasNoOtherRows()
    {
        using var temp = new TempDirectory();
        var template = temp.File("t.docx");
        var output = temp.File("out.docx");
        FillTemplateBuilder.Create(template,
            FillTemplateBuilder.Paragraph("10000001", "Before") +
            FillTemplateBuilder.SingleRowTable("20000001", "10000002", "{{items.name}}") +
            FillTemplateBuilder.Paragraph("10000003", "After"));

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();
        var response = runner.Execute(Fill(new { source = template, output, data = new { items = Array.Empty<object>() } }));

        Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);
        Assert.Contains("Tables removed (empty list): 1", response.Result);
        Assert.Empty(ReadPart(output, "word/document.xml").Descendants(W + "tbl"));
        Assert.Equal(["Before", "After"], BodyParagraphTexts(output));
        Assert.True(runner.Execute(Request("explore", new { source = output, view = "targets" })).Ok);
    }

    [Fact]
    public void Fill_MultilineAndTabValues_BecomeBreaksAndTabsInTheSameRun()
    {
        using var temp = new TempDirectory();
        var template = temp.File("t.docx");
        var output = temp.File("out.docx");
        FillTemplateBuilder.Create(template,
            "<w:p w14:paraId=\"10000001\"><w:r><w:rPr><w:b/></w:rPr><w:t>{{lines}}</w:t></w:r></w:p>");

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();
        var response = runner.Execute(Fill(new { source = template, output, data = new { lines = "one\r\ntwo\tthree" } }));

        Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);
        var run = ReadPart(output, "word/document.xml").Descendants(W + "r").Single();
        Assert.NotNull(run.Element(W + "rPr")?.Element(W + "b"));
        Assert.Equal(["t", "br", "t", "tab", "t"], run.Elements().Where(e => e.Name != W + "rPr").Select(e => e.Name.LocalName));
        Assert.Equal("one\ntwo\tthree", BodyParagraphTexts(output).Single());
    }

    [Fact]
    public void Fill_ExistingOutput_RequiresOverwriteAndNeverTouchesTemplate()
    {
        using var temp = new TempDirectory();
        var template = temp.File("t.docx");
        var output = temp.File("out.docx");
        FillTemplateBuilder.Create(template, FillTemplateBuilder.Paragraph("10000001", "Hello {{name}}"));
        File.WriteAllText(output, "previous");

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();

        var refused = runner.Execute(Fill(new { source = template, output, data = new { name = "Ada" } }));
        Assert.False(refused.Ok);
        Assert.Equal("OUTPUT_EXISTS", refused.ErrorInfo?.Code);
        Assert.Equal("previous", File.ReadAllText(output));

        var replaced = runner.Execute(Fill(new { source = template, output, data = new { name = "Ada" }, overwrite = true }));
        Assert.True(replaced.Ok, replaced.ErrorInfo?.Message ?? replaced.Result);
        Assert.Equal("Hello Ada", BodyParagraphTexts(output).Single());

        var sameFile = runner.Execute(Fill(new { source = template, output = template, data = new { name = "Ada" }, overwrite = true }));
        Assert.False(sameFile.Ok);
        Assert.Equal("OUTPUT_IS_SOURCE", sameFile.ErrorInfo?.Code);
        Assert.Contains("Hello {{name}}", BodyParagraphTexts(template));
    }

    [Fact]
    public void Fill_DryRun_ChecksEverythingAndWritesNothing()
    {
        using var temp = new TempDirectory();
        var template = temp.File("t.docx");
        var output = temp.File("out.docx");
        FillTemplateBuilder.CreateStatement(template);

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();
        var data = JsonSerializer.Deserialize<JsonElement>(FillTemplateBuilder.StatementData);
        var response = runner.Execute(Fill(new { source = template, output, data, dryRun = true }));

        Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);
        Assert.Contains("Dry run", response.Result);
        Assert.False(File.Exists(output));
    }

    #endregion

    #region Strict errors: nothing is written

    [Fact]
    public void Fill_MissingData_ReportsEveryGapAndWritesNothing()
    {
        using var temp = new TempDirectory();
        var template = temp.File("statement-template.docx");
        var dataFile = temp.File("data.json");
        var output = temp.File("statement.docx");
        FillTemplateBuilder.CreateStatement(template);
        File.WriteAllText(dataFile, FillTemplateBuilder.StatementDataWithGaps);
        var templateBytes = File.ReadAllBytes(template);

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();
        var response = runner.Execute(Fill(new { source = template, data_file = dataFile, output }));

        Assert.False(response.Ok);
        Assert.Equal("MISSING_TEMPLATE_DATA", response.ErrorInfo?.Code);
        var message = response.ErrorInfo!.Message;
        Assert.Contains("Nothing was written", message);
        Assert.Contains("{{client.contact}} needs 'client.contact'", message);
        Assert.Contains("{{items.amount}} needs 'items[1].amount'", message);
        Assert.Contains("{{date}} needs 'date'", message); // null counts as missing
        Assert.Contains("{{company.name}} needs 'company.name'", message);
        Assert.Contains("header (word/header1.xml)", message);
        Assert.Contains("{{reference}} needs 'reference'", message);
        Assert.Contains("footer (word/footer1.xml)", message);

        Assert.False(File.Exists(output));
        Assert.Equal(templateBytes, File.ReadAllBytes(template));
        Assert.Equal(2, Directory.GetFiles(temp.Path).Length); // no temp or partial files left behind
    }

    [Fact]
    public void Fill_MalformedPlaceholders_AreSyntaxErrors()
    {
        using var temp = new TempDirectory();
        var template = temp.File("t.docx");
        var output = temp.File("out.docx");
        FillTemplateBuilder.Create(template,
            FillTemplateBuilder.Paragraph("10000001", "Hi {{ client name }} and {{client.name}") +
            FillTemplateBuilder.Paragraph("10000002", "Stray name}} here"));

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();
        var response = runner.Execute(Fill(new { source = template, output, data = new { client = new { name = "A" } } }));

        Assert.False(response.Ok);
        Assert.Equal("TEMPLATE_SYNTAX_ERROR", response.ErrorInfo?.Code);
        Assert.Contains("malformed placeholder \"{{ client name }}\"", response.ErrorInfo!.Message);
        Assert.Contains("unclosed placeholder \"{{client.name}\"", response.ErrorInfo.Message);
        Assert.Contains("stray \"}}\"", response.ErrorInfo.Message);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void Fill_ListOutsideTableRowAndObjectValues_AreInvalidData()
    {
        using var temp = new TempDirectory();
        var template = temp.File("t.docx");
        var output = temp.File("out.docx");
        FillTemplateBuilder.Create(template,
            FillTemplateBuilder.Paragraph("10000001", "Item: {{items.name}}") +
            FillTemplateBuilder.Paragraph("10000002", "Client: {{client}}"));

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();
        var response = runner.Execute(Fill(new
        {
            source = template,
            output,
            data = new { items = new[] { new { name = "x" } }, client = new { name = "A" } }
        }));

        Assert.False(response.Ok);
        Assert.Equal("INVALID_TEMPLATE_DATA", response.ErrorInfo?.Code);
        Assert.Contains("{{items.name}} refers to a list", response.ErrorInfo!.Message);
        Assert.Contains("'client' is an object", response.ErrorInfo.Message);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void Fill_TemplateWithoutPlaceholders_IsRefused()
    {
        using var temp = new TempDirectory();
        var template = temp.File("t.docx");
        var output = temp.File("out.docx");
        FillTemplateBuilder.Create(template, FillTemplateBuilder.Paragraph("10000001", "Plain text only"));

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();
        var response = runner.Execute(Fill(new { source = template, output, data = new { name = "A" } }));

        Assert.False(response.Ok);
        Assert.Equal("NO_PLACEHOLDERS", response.ErrorInfo?.Code);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void Fill_ReadOnlyMode_IsRefused()
    {
        using var temp = new TempDirectory();
        var template = temp.File("t.docx");
        var output = temp.File("out.docx");
        FillTemplateBuilder.Create(template, FillTemplateBuilder.Paragraph("10000001", "Hello {{name}}"));

        using var services = Program.BuildDirectServices(readOnly: true);
        var runner = services.GetRequiredService<DirectRunner>();
        var response = runner.Execute(Fill(new { source = template, output, data = new { name = "A" } }));

        Assert.False(response.Ok);
        Assert.Equal("READ_ONLY_MODE", response.ErrorInfo?.Code);
        Assert.False(File.Exists(output));
    }

    [Theory]
    [InlineData("{\"tool\":\"fill\",\"params\":{\"source\":\"t.docx\",\"data\":{}}}", "'output' parameter is required")]
    [InlineData("{\"tool\":\"fill\",\"params\":{\"source\":\"t.docx\",\"output\":\"o.docx\"}}", "exactly one of 'data'")]
    [InlineData("{\"tool\":\"fill\",\"params\":{\"source\":\"t.docx\",\"output\":\"o.docx\",\"data\":{},\"data_file\":\"d.json\"}}", "exactly one of 'data'")]
    [InlineData("{\"tool\":\"fill\",\"params\":{\"source\":\"t.docx\",\"output\":\"o.docx\",\"data\":\"d.json\"}}", "'data' must be a JSON object")]
    [InlineData("{\"tool\":\"fill\",\"params\":{\"source\":\"t.docx\",\"output\":\"o.docx\",\"data_file\":\"a\",\"dataFile\":\"b\"}}", "same parameter")]
    [InlineData("{\"tool\":\"fill\",\"params\":{\"source\":\"t.docx\",\"output\":\"o.docx\",\"data\":{},\"overwrite\":\"yes\"}}", "'overwrite' must be a boolean")]
    [InlineData("{\"tool\":\"fill\",\"params\":{\"source\":\"t.docx\",\"output\":\"o.docx\",\"data\":{},\"model\":\"x\"}}", "Unknown key 'model'")]
    public void Fill_RejectsMalformedRequestsBeforeTouchingFiles(string request, string expectedMessage)
    {
        var runner = new DirectRunner(NullLogger<DirectRunner>.Instance, null!, null!, null!, null!);

        var response = runner.Execute(request);

        Assert.False(response.Ok);
        Assert.Equal("INVALID_COMMAND", response.ErrorInfo?.Code);
        Assert.Contains(expectedMessage, response.ErrorInfo?.Message, StringComparison.OrdinalIgnoreCase);
    }

    #endregion

    #region Review samples

    /// <summary>
    /// Writes a real template, its data, the filled document and the strict-error response to
    /// $DOCUPATCH_FILL_SAMPLE_DIR for manual review in Word. Does nothing when the variable is unset.
    /// </summary>
    [Fact]
    public void WritesReviewSamples_WhenSampleDirectoryIsSet()
    {
        var directory = Environment.GetEnvironmentVariable("DOCUPATCH_FILL_SAMPLE_DIR");
        if (string.IsNullOrWhiteSpace(directory)) return;

        Directory.CreateDirectory(directory);
        string Sample(string name)
        {
            var path = System.IO.Path.Combine(directory, name);
            if (File.Exists(path)) File.Delete(path);
            return path;
        }

        var template = Sample("statement-template.docx");
        var data = Sample("statement-data.json");
        var gaps = Sample("statement-data-missing.json");
        var output = Sample("statement-filled.docx");
        var refused = Sample("statement-missing-SHOULD-NOT-EXIST.docx");
        FillTemplateBuilder.CreateStatement(template);
        File.WriteAllText(data, FillTemplateBuilder.StatementData);
        File.WriteAllText(gaps, FillTemplateBuilder.StatementDataWithGaps);

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        var filled = runner.Execute(Fill(new { source = template, data_file = data, output }));
        File.WriteAllText(Sample("fill-response.json"), JsonSerializer.Serialize(filled, options));
        Assert.True(filled.Ok, filled.ErrorInfo?.Message ?? filled.Result);
        FillTemplateBuilder.AssertFilledStatement(output);

        var missing = runner.Execute(Fill(new { source = template, data_file = gaps, output = refused }));
        File.WriteAllText(Sample("fill-missing-response.json"), JsonSerializer.Serialize(missing, options));
        Assert.Equal("MISSING_TEMPLATE_DATA", missing.ErrorInfo?.Code);
        Assert.False(File.Exists(refused));

        var explore = runner.Execute(Request("explore", new { source = output, view = "full" }));
        File.WriteAllText(Sample("explore-filled.txt"), explore.Result ?? explore.ErrorInfo?.Message ?? "");
        Assert.True(explore.Ok);
    }

    #endregion

    #region Helpers

    private static string Fill(object parameters) => Request("fill", parameters);

    private static string Request(string tool, object parameters) =>
        JsonSerializer.Serialize(new Dictionary<string, object> { ["tool"] = tool, ["params"] = parameters });

    internal static XDocument ReadPart(string path, string part)
    {
        using var archive = ZipFile.OpenRead(path);
        using var stream = archive.GetEntry(part)!.Open();
        return XDocument.Load(stream, LoadOptions.PreserveWhitespace);
    }

    internal static string ParagraphText(XElement paragraph) => string.Concat(paragraph.Descendants()
        .Where(e => e.Ancestors(W + "p").First() == paragraph)
        .Select(e => e.Name == W + "t" ? e.Value : e.Name == W + "br" ? "\n" : e.Name == W + "tab" ? "\t" : ""));

    internal static string RowText(XElement row) =>
        string.Join("|", row.Elements(W + "tc").Select(tc => string.Join("\n", tc.Elements(W + "p").Select(ParagraphText))));

    private static List<string> BodyParagraphTexts(string path) =>
        ReadPart(path, "word/document.xml").Root!.Element(W + "body")!.Elements(W + "p").Select(ParagraphText).ToList();

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "docupatch-fill-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }
        public string File(string name) => System.IO.Path.Combine(Path, name);
        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }

    #endregion
}

/// <summary>Builds fill templates from the repository's Word-made blank.docx.</summary>
internal static class FillTemplateBuilder
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace W14 = Namespaces.W14;
    private static readonly XNamespace Rels = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace ContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";

    private const string NamespaceDeclarations =
        "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" " +
        "xmlns:w14=\"http://schemas.microsoft.com/office/word/2010/wordml\" " +
        "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" " +
        "xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\"";

    public const string StatementData = """
        {
          "company": { "name": "Example Co." },
          "client": {
            "name": "Northwind Traders",
            "contact": "Ms. Rivera",
            "address": "12 Harbor Way\nSuite 400\nPortland, OR 97201"
          },
          "date": "15 December 2026",
          "reference": "ST-2026-0142",
          "items": [
            { "description": "Discovery workshop", "qty": 2, "amount": "$1,800.00" },
            { "description": "Implementation & testing <phase 1>", "qty": 1, "amount": "$2,400.00" },
            { "description": "Support (hours)", "qty": 5, "amount": "$750.00" }
          ],
          "total": "$4,950.00",
          "notes": "Literal braces stay literal: {{not_a_field}}"
        }
        """;

    /// <summary>No company, no client.contact, no reference, date null, and item 2 without an amount.</summary>
    public const string StatementDataWithGaps = """
        {
          "client": { "name": "Northwind Traders", "address": "12 Harbor Way" },
          "date": null,
          "items": [
            { "description": "Discovery workshop", "qty": 2, "amount": "$1,800.00" },
            { "description": "Implementation", "qty": 1 }
          ],
          "total": "$1,800.00",
          "notes": "n/a"
        }
        """;

    public static string Paragraph(string paraId, string text) =>
        $"<w:p w14:paraId=\"{paraId}\" w14:textId=\"{paraId}\"><w:r><w:t xml:space=\"preserve\">{System.Security.SecurityElement.Escape(text)}</w:t></w:r></w:p>";

    public static string SingleRowTable(string rowId, string paraId, string text) =>
        "<w:tbl><w:tblPr><w:tblW w:w=\"0\" w:type=\"auto\"/></w:tblPr><w:tblGrid><w:gridCol w:w=\"4000\"/></w:tblGrid>" +
        $"<w:tr w14:paraId=\"{rowId}\" w14:textId=\"{rowId}\"><w:tc><w:tcPr><w:tcW w:w=\"4000\" w:type=\"dxa\"/></w:tcPr>" +
        Paragraph(paraId, text) + "</w:tc></w:tr></w:tbl>";

    /// <summary>
    /// A statement letter: formatted heading, a placeholder split over four runs with spelling marks,
    /// a styled inline value, a multi-line address, a table with a shaded header row, a formatted
    /// prototype row (one placeholder split over two runs, a bookmark), a total row, a header and a
    /// footer with a PAGE field.
    /// </summary>
    public static void CreateStatement(string path)
    {
        const string headerCell = "<w:tc><w:tcPr><w:tcW w:w=\"{0}\" w:type=\"dxa\"/><w:shd w:val=\"clear\" w:color=\"auto\" w:fill=\"1F4E79\"/></w:tcPr>" +
                                  "<w:p w14:paraId=\"{1}\" w14:textId=\"{1}\"><w:r><w:rPr><w:b/><w:color w:val=\"FFFFFF\"/></w:rPr><w:t>{2}</w:t></w:r></w:p></w:tc>";
        const string itemShading = "<w:shd w:val=\"clear\" w:color=\"auto\" w:fill=\"F2F2F2\"/>";

        var body =
            "<w:p w14:paraId=\"10000001\" w14:textId=\"10000001\">" +
            "<w:r><w:rPr><w:b/><w:color w:val=\"1F4E79\"/><w:sz w:val=\"32\"/></w:rPr><w:t xml:space=\"preserve\">Statement for </w:t></w:r>" +
            "<w:r><w:rPr><w:b/><w:color w:val=\"1F4E79\"/><w:sz w:val=\"32\"/></w:rPr><w:t>{{client.name}}</w:t></w:r></w:p>" +

            "<w:p w14:paraId=\"10000002\" w14:textId=\"10000002\">" +
            "<w:r><w:t xml:space=\"preserve\">Dear </w:t></w:r>" +
            "<w:r w:rsidR=\"00A1B2C3\"><w:t>{{</w:t></w:r>" +
            "<w:proofErr w:type=\"spellStart\"/>" +
            "<w:r w:rsidR=\"00D4E5F6\"><w:rPr><w:b/><w:i/></w:rPr><w:t>client.</w:t></w:r>" +
            "<w:r w:rsidR=\"00D4E5F7\"><w:rPr><w:b/><w:i/></w:rPr><w:t>contact</w:t></w:r>" +
            "<w:proofErr w:type=\"spellEnd\"/>" +
            "<w:r><w:t>}},</w:t></w:r></w:p>" +

            "<w:p w14:paraId=\"10000003\" w14:textId=\"10000003\">" +
            "<w:r><w:t xml:space=\"preserve\">Date: {{date}} | Reference: </w:t></w:r>" +
            "<w:r><w:rPr><w:rFonts w:ascii=\"Consolas\" w:hAnsi=\"Consolas\"/><w:color w:val=\"C00000\"/></w:rPr><w:t>{{ reference }}</w:t></w:r></w:p>" +

            "<w:p w14:paraId=\"10000004\" w14:textId=\"10000004\"><w:r><w:t>{{client.address}}</w:t></w:r></w:p>" +

            "<w:tbl><w:tblPr><w:tblW w:w=\"5000\" w:type=\"pct\"/><w:tblBorders>" +
            "<w:top w:val=\"single\" w:sz=\"4\" w:space=\"0\" w:color=\"808080\"/>" +
            "<w:bottom w:val=\"single\" w:sz=\"4\" w:space=\"0\" w:color=\"808080\"/>" +
            "<w:insideH w:val=\"single\" w:sz=\"4\" w:space=\"0\" w:color=\"BFBFBF\"/></w:tblBorders>" +
            "<w:tblLook w:val=\"04A0\" w:firstRow=\"1\" w:lastRow=\"0\" w:firstColumn=\"1\" w:lastColumn=\"0\" w:noHBand=\"0\" w:noVBand=\"1\"/></w:tblPr>" +
            "<w:tblGrid><w:gridCol w:w=\"5400\"/><w:gridCol w:w=\"1200\"/><w:gridCol w:w=\"2400\"/></w:tblGrid>" +

            "<w:tr w14:paraId=\"20000001\" w14:textId=\"20000001\"><w:trPr><w:tblHeader/></w:trPr>" +
            string.Format(headerCell, 5400, "10000011", "Description") +
            string.Format(headerCell, 1200, "10000012", "Qty") +
            string.Format(headerCell, 2400, "10000013", "Amount") + "</w:tr>" +

            "<w:tr w14:paraId=\"20000002\" w14:textId=\"20000002\"><w:trPr><w:cantSplit/></w:trPr>" +
            $"<w:tc><w:tcPr><w:tcW w:w=\"5400\" w:type=\"dxa\"/>{itemShading}</w:tcPr>" +
            "<w:p w14:paraId=\"10000021\" w14:textId=\"10000021\"><w:r><w:rPr><w:i/></w:rPr><w:t>{{items.description}}</w:t></w:r></w:p></w:tc>" +
            $"<w:tc><w:tcPr><w:tcW w:w=\"1200\" w:type=\"dxa\"/>{itemShading}</w:tcPr>" +
            "<w:p w14:paraId=\"10000022\" w14:textId=\"10000022\"><w:pPr><w:jc w:val=\"right\"/></w:pPr>" +
            "<w:r><w:t>{{items.</w:t></w:r><w:r><w:t>qty}}</w:t></w:r></w:p></w:tc>" +
            $"<w:tc><w:tcPr><w:tcW w:w=\"2400\" w:type=\"dxa\"/>{itemShading}</w:tcPr>" +
            "<w:p w14:paraId=\"10000023\" w14:textId=\"10000023\"><w:pPr><w:jc w:val=\"right\"/></w:pPr>" +
            "<w:bookmarkStart w:id=\"7\" w:name=\"FirstAmount\"/>" +
            "<w:r><w:rPr><w:color w:val=\"2E7D32\"/></w:rPr><w:t>{{items.amount}}</w:t></w:r>" +
            "<w:bookmarkEnd w:id=\"7\"/></w:p></w:tc></w:tr>" +

            "<w:tr w14:paraId=\"20000003\" w14:textId=\"20000003\">" +
            "<w:tc><w:tcPr><w:tcW w:w=\"5400\" w:type=\"dxa\"/></w:tcPr><w:p w14:paraId=\"10000031\" w14:textId=\"10000031\"><w:r><w:rPr><w:b/></w:rPr><w:t>Total</w:t></w:r></w:p></w:tc>" +
            "<w:tc><w:tcPr><w:tcW w:w=\"1200\" w:type=\"dxa\"/></w:tcPr><w:p w14:paraId=\"10000032\" w14:textId=\"10000032\"/></w:tc>" +
            "<w:tc><w:tcPr><w:tcW w:w=\"2400\" w:type=\"dxa\"/></w:tcPr><w:p w14:paraId=\"10000033\" w14:textId=\"10000033\"><w:pPr><w:jc w:val=\"right\"/></w:pPr>" +
            "<w:r><w:rPr><w:b/></w:rPr><w:t>{{total}}</w:t></w:r></w:p></w:tc></w:tr></w:tbl>" +

            "<w:p w14:paraId=\"10000005\" w14:textId=\"10000005\"><w:r><w:t xml:space=\"preserve\">Notes: {{notes}}</w:t></w:r></w:p>";

        var header =
            "<w:p w14:paraId=\"30000001\" w14:textId=\"30000001\"><w:pPr><w:jc w:val=\"right\"/></w:pPr>" +
            "<w:r><w:rPr><w:color w:val=\"7F7F7F\"/><w:sz w:val=\"18\"/></w:rPr><w:t xml:space=\"preserve\">{{company.name}} – Confidential</w:t></w:r></w:p>";

        var footer =
            "<w:p w14:paraId=\"30000002\" w14:textId=\"30000002\">" +
            "<w:r><w:t xml:space=\"preserve\">Ref {{reference}} · Page </w:t></w:r>" +
            "<w:r><w:fldChar w:fldCharType=\"begin\"/></w:r>" +
            "<w:r><w:instrText xml:space=\"preserve\"> PAGE </w:instrText></w:r>" +
            "<w:r><w:fldChar w:fldCharType=\"separate\"/></w:r>" +
            "<w:r><w:t>1</w:t></w:r>" +
            "<w:r><w:fldChar w:fldCharType=\"end\"/></w:r></w:p>";

        Create(path, body, header, footer);
    }

    /// <summary>Checks a statement filled from <see cref="StatementData"/>, reopening the saved package.</summary>
    public static void AssertFilledStatement(string output)
    {
        var document = TemplateFillTests.ReadPart(output, "word/document.xml");
        var body = document.Root!.Element(W + "body")!;
        var paragraphs = body.Elements(W + "p").ToList();
        var texts = paragraphs.Select(TemplateFillTests.ParagraphText).ToList();

        Assert.Equal("Statement for Northwind Traders", texts[0]);

        // Split over four runs: the value keeps the formatting of the run that held the name (bold italic);
        // the emptied "{{" run and "contact" run are gone; spelling marks stay harmlessly.
        Assert.Equal("Dear Ms. Rivera,", texts[1]);
        var valueRun = paragraphs[1].Elements(W + "r").Single(r => r.Value == "Ms. Rivera");
        Assert.NotNull(valueRun.Element(W + "rPr")?.Element(W + "b"));
        Assert.NotNull(valueRun.Element(W + "rPr")?.Element(W + "i"));
        Assert.Equal(3, paragraphs[1].Elements(W + "r").Count());

        Assert.Equal("Date: 15 December 2026 | Reference: ST-2026-0142", texts[2]);
        var referenceRun = paragraphs[2].Elements(W + "r").Single(r => r.Value == "ST-2026-0142");
        Assert.Equal("Consolas", referenceRun.Element(W + "rPr")!.Element(W + "rFonts")!.Attribute(W + "ascii")!.Value);
        Assert.Equal("C00000", referenceRun.Element(W + "rPr")!.Element(W + "color")!.Attribute(W + "val")!.Value);

        Assert.Equal("12 Harbor Way\nSuite 400\nPortland, OR 97201", texts[3]);
        Assert.Equal(2, paragraphs[3].Descendants(W + "br").Count());

        Assert.Equal("Notes: Literal braces stay literal: {{not_a_field}}", texts[4]);

        var rows = body.Element(W + "tbl")!.Elements(W + "tr").ToList();
        Assert.Equal(
            [
                "Description|Qty|Amount",
                "Discovery workshop|2|$1,800.00",
                "Implementation & testing <phase 1>|1|$2,400.00",
                "Support (hours)|5|$750.00",
                "Total||$4,950.00"
            ],
            rows.Select(TemplateFillTests.RowText));

        foreach (var row in rows.Skip(1).Take(3))
        {
            Assert.NotNull(row.Element(W + "trPr")?.Element(W + "cantSplit"));
            var cells = row.Elements(W + "tc").ToList();
            Assert.All(cells, cell => Assert.Equal("F2F2F2",
                cell.Element(W + "tcPr")!.Element(W + "shd")!.Attribute(W + "fill")!.Value));
            Assert.NotNull(cells[0].Descendants(W + "r").Single().Element(W + "rPr")?.Element(W + "i"));
            Assert.Equal("right", cells[1].Element(W + "p")!.Element(W + "pPr")!.Element(W + "jc")!.Attribute(W + "val")!.Value);
            Assert.Equal("2E7D32", cells[2].Descendants(W + "r").Single()
                .Element(W + "rPr")!.Element(W + "color")!.Attribute(W + "val")!.Value);
        }

        // First copy keeps the prototype's IDs and bookmark; later copies get fresh, valid, unique IDs.
        Assert.Equal("20000002", rows[1].Attribute(W14 + "paraId")!.Value);
        Assert.Single(document.Descendants(W + "bookmarkStart"));
        Assert.Single(document.Descendants(W + "bookmarkEnd"));
        var paraIds = document.Descendants()
            .Select(e => e.Attribute(W14 + "paraId")?.Value)
            .OfType<string>()
            .ToList();
        Assert.Equal(paraIds.Count, paraIds.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(paraIds, id => Assert.True(WordIdGenerator.IsValidParaId(id), id));

        Assert.DoesNotContain("{{", string.Concat(texts.Take(4)) + string.Concat(rows.Select(TemplateFillTests.RowText)));

        var header = TemplateFillTests.ReadPart(output, "word/header1.xml");
        var headerParagraph = header.Descendants(W + "p").Single();
        Assert.Equal("Example Co. – Confidential", TemplateFillTests.ParagraphText(headerParagraph));
        Assert.Equal("7F7F7F", headerParagraph.Descendants(W + "color").Single().Attribute(W + "val")!.Value);

        var footer = TemplateFillTests.ReadPart(output, "word/footer1.xml");
        var footerParagraph = footer.Descendants(W + "p").Single();
        Assert.Equal("Ref ST-2026-0142 · Page 1", TemplateFillTests.ParagraphText(footerParagraph));
        Assert.Equal(3, footerParagraph.Descendants(W + "fldChar").Count());
        Assert.Equal(" PAGE ", footerParagraph.Descendants(W + "instrText").Single().Value);

        using var archive = ZipFile.OpenRead(output);
        var contentTypes = XDocument.Load(archive.GetEntry("[Content_Types].xml")!.Open());
        Assert.Contains(contentTypes.Root!.Elements(ContentTypes + "Override"), o =>
            o.Attribute("PartName")?.Value == "/word/document.xml" &&
            o.Attribute("ContentType")?.Value == PackageKind.DocumentMain);
    }

    /// <summary>
    /// Copies blank.docx, replaces the body (keeping its section properties) and, when given, installs a
    /// default header and footer as word/header1.xml and word/footer1.xml.
    /// </summary>
    public static void Create(string path, string bodyXml, string? headerXml = null, string? footerXml = null)
    {
        File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), path);

        using var archive = ZipFile.Open(path, ZipArchiveMode.Update);
        var document = Load(archive, "word/document.xml");
        var body = document.Root!.Element(W + "body")!;
        var sectionProperties = body.Element(W + "sectPr")!;
        foreach (var child in body.Elements().Where(e => e != sectionProperties).ToList()) child.Remove();
        sectionProperties.AddBeforeSelf(Fragment(bodyXml));
        sectionProperties.Elements()
            .Where(e => e.Name == W + "headerReference" || e.Name == W + "footerReference")
            .Remove();

        if (headerXml != null && footerXml != null)
        {
            var relationships = Load(archive, "word/_rels/document.xml.rels");
            relationships.Root!.Elements(Rels + "Relationship")
                .Where(r => r.Attribute("Type")!.Value.EndsWith("/header", StringComparison.Ordinal) ||
                            r.Attribute("Type")!.Value.EndsWith("/footer", StringComparison.Ordinal))
                .Remove();
            relationships.Root.Add(
                new XElement(Rels + "Relationship", new XAttribute("Id", "rIdFillHeader"),
                    new XAttribute("Type", Namespaces.RelationshipTypes.Header), new XAttribute("Target", "header1.xml")),
                new XElement(Rels + "Relationship", new XAttribute("Id", "rIdFillFooter"),
                    new XAttribute("Type", Namespaces.RelationshipTypes.Footer), new XAttribute("Target", "footer1.xml")));
            Save(archive, "word/_rels/document.xml.rels", relationships);

            var contentTypes = Load(archive, "[Content_Types].xml");
            contentTypes.Root!.Elements(ContentTypes + "Override")
                .Where(o => o.Attribute("PartName")?.Value is "/word/header1.xml" or "/word/footer1.xml")
                .Remove();
            contentTypes.Root.Add(
                new XElement(ContentTypes + "Override", new XAttribute("PartName", "/word/header1.xml"),
                    new XAttribute("ContentType", Namespaces.ContentTypes.Header)),
                new XElement(ContentTypes + "Override", new XAttribute("PartName", "/word/footer1.xml"),
                    new XAttribute("ContentType", Namespaces.ContentTypes.Footer)));
            Save(archive, "[Content_Types].xml", contentTypes);

            Save(archive, "word/header1.xml", XDocument.Parse(
                $"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><w:hdr {NamespaceDeclarations} mc:Ignorable=\"w14\">{headerXml}</w:hdr>",
                LoadOptions.PreserveWhitespace));
            Save(archive, "word/footer1.xml", XDocument.Parse(
                $"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><w:ftr {NamespaceDeclarations} mc:Ignorable=\"w14\">{footerXml}</w:ftr>",
                LoadOptions.PreserveWhitespace));

            sectionProperties.AddFirst(
                new XElement(W + "headerReference", new XAttribute(W + "type", "default"),
                    new XAttribute(Namespaces.R + "id", "rIdFillHeader")),
                new XElement(W + "footerReference", new XAttribute(W + "type", "default"),
                    new XAttribute(Namespaces.R + "id", "rIdFillFooter")));
        }

        Save(archive, "word/document.xml", document);
    }

    private static IEnumerable<XElement> Fragment(string xml) =>
        XElement.Parse($"<root {NamespaceDeclarations}>{xml}</root>", LoadOptions.PreserveWhitespace).Elements().ToList();

    private static XDocument Load(ZipArchive archive, string part)
    {
        using var stream = archive.GetEntry(part)!.Open();
        return XDocument.Load(stream, LoadOptions.PreserveWhitespace);
    }

    private static void Save(ZipArchive archive, string part, XDocument document)
    {
        archive.GetEntry(part)?.Delete();
        using var stream = archive.CreateEntry(part, CompressionLevel.Optimal).Open();
        using var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false) });
        document.Save(writer);
    }
}
