using System.ComponentModel;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace DocuPatch.Tools;

/// <summary>
/// MCP Tool: template
/// One tool for the {{placeholder}} template workflow: inspect, validate, fill, export.
/// Fill and validate reuse <see cref="FillTool"/> unchanged (validate is a dry-run fill); inspect and
/// export call the static TemplateInspector / TemplateExporter. No new template syntax.
/// </summary>
[McpServerToolType]
public class TemplateTool
{
    public static readonly string[] Actions = { "inspect", "validate", "fill", "export" };

    private const string DocxMainContentType =
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml";

    private static readonly JsonSerializerOptions SnakeCase = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    private readonly ILogger<TemplateTool> _logger;
    private readonly FillTool _fillTool;
    private readonly DocuPatchOptions _options;

    public TemplateTool(ILogger<TemplateTool> logger, FillTool fillTool, DocuPatchOptions options)
    {
        _logger = logger;
        _fillTool = fillTool;
        _options = options;
    }

    /// <param name="action">inspect | validate | fill | export</param>
    /// <param name="source">Template .docx/.dotx (read only); export needs a real .docx</param>
    /// <param name="data">Inline JSON object: values (fill, validate) or a shape hint (inspect)</param>
    /// <param name="dataFile">Path to a UTF-8 JSON file holding the values (fill, validate)</param>
    /// <param name="output">fill: new .docx/.dotx/.docm/.dotm path. export: NEW directory. validate: optional, checked only</param>
    /// <param name="overwrite">fill only: replace an existing output file</param>
    /// <param name="dryRun">fill: check only, write nothing. export: same checks as export, write nothing</param>
    [McpServerTool(Name = "template")]
    [Description(@"Work with a Word template that uses {{placeholder}} fields. The template is only ever read.
Actions:
- inspect: list the template's fields and return a JSON schema and example data. Needs source. Optional inline data is only a shape hint: which names are lists (arrays) and which are objects. Its values are never copied into the result.
- validate: check template and data together (same checks as fill) and write nothing. Needs source and data or dataFile.
- fill: write a new document from the template. Needs source, output, and data or dataFile. overwrite=true replaces an existing output file; dryRun=true checks only.
- export: write the template's parts into a NEW directory given as output (the directory must not exist yet; its parent must). The source must be a real .docx: the file extension must be .docx and the package must be a Word document (not a .dotx/.docm/.dotm renamed or not). dryRun=true runs the same checks and inspection and writes nothing.
Typical flow: inspect, build the data, validate, then fill.
Fill, validate and export are refused in read-only mode. Placeholder rules, lists and error codes: help(command=""template"").")]
    public string Template(
        [Description("inspect, validate, fill or export")] string action,
        [Description("Path to the template DOCX/DOTX (never modified); export needs a .docx")] string source,
        [Description("Inline JSON object: values (fill, validate) or a shape hint (inspect; values are not copied); or use dataFile")] JsonElement? data = null,
        [Description("Path to a UTF-8 JSON file of values (fill, validate); or use data")] string? dataFile = null,
        [Description("fill: new .docx/.dotx/.docm/.dotm path; validate: optional, checked only; export: NEW directory (must not exist)")] string? output = null,
        [Description("fill only: replace an existing output file (never the template)")] bool overwrite = false,
        [Description("fill: check only, write nothing; export: same checks and inspection, write nothing")] bool dryRun = false)
    {
        try
        {
            var result = Run(action, source, data, dataFile, output, overwrite, dryRun);
            return result is TemplateFillResult fill
                ? JsonSerializer.Serialize(fill, SnakeCase)
                : (string)result;
        }
        catch (DocuPatchException ex)
        {
            _logger.LogError(ex, "[STAGE] Template.Error: [{ErrorCode}] {Message}", ex.ErrorCode, ex.Message);
            return ErrorFormatter.Format(ex);
        }
        catch (Exception ex) when (FileLockedException.From(ex) is { } locked)
        {
            return ErrorFormatter.Format(locked);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[STAGE] Template.Error: [INTERNAL_ERROR]");
            return ErrorFormatter.Format(ex);
        }
    }

    /// <summary>
    /// Runs one action and returns a <see cref="TemplateFillResult"/> (fill, validate) or a string
    /// (inspect JSON, export summary). Throws on every problem; used directly by DirectRunner.
    /// </summary>
    public object Run(string action, string source, JsonElement? data, string? dataFile,
        string? output, bool overwrite = false, bool dryRun = false)
    {
        try
        {
            return RunAction(action, source, data, dataFile, output, overwrite, dryRun);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw FillTool.AccessDenied(ex);
        }
    }

    private object RunAction(string action, string source, JsonElement? data, string? dataFile,
        string? output, bool overwrite, bool dryRun)
    {
        var name = (action ?? string.Empty).Trim().ToLowerInvariant();
        if (!Actions.Contains(name))
        {
            throw new InvalidCommandException(
                $"Unknown template action '{action}'",
                $"Use one of: {string.Join(", ", Actions)}. Nothing was changed.");
        }

        if (string.IsNullOrWhiteSpace(source))
            throw new InvalidCommandException("'source' (the template path) is required", "Nothing was changed.");
        FillTool.RequireValidPath(source, "source");
        FillTool.RequireValidPath(output, "output");
        FillTool.RequireValidPath(dataFile, "dataFile");

        _logger.LogInformation("[STAGE] Template.Start: action={Action}, source={Source}, dryRun={DryRun}", name, source, dryRun);

        switch (name)
        {
            case "inspect":
                RejectUnused(name, "output", output != null);
                RejectUnused(name, "dataFile (inspect takes only inline 'data' as a shape hint)", dataFile != null);
                RejectUnused(name, "overwrite", overwrite);
                RejectUnused(name, "dryRun", dryRun);
                RequireSource(source);
                return TemplateInspector.Inspect(Path.GetFullPath(source), ShapeHint(data));

            case "validate":
                RejectUnused(name, "overwrite", overwrite);
                RejectUnused(name, "dryRun (validate never writes)", dryRun);
                // Dry run writes nothing; output is only a placeholder path when not supplied. It keeps the
                // template's kind, so a macro-enabled template is checked as one.
                var extension = PackageKind.MainContentTypeFor(source) != null ? Path.GetExtension(source) : ".docx";
                var probe = output ?? Path.Combine(Path.GetTempPath(), $"docupatch-validate-{Guid.NewGuid():N}{extension}");
                var validated = _fillTool.Fill(source, probe, data, dataFile, overwrite: output != null, dryRun: true);
                // A path we invented is not a result; do not report it.
                if (output == null) validated.OutputPath = string.Empty;
                return validated;

            case "fill":
                if (string.IsNullOrWhiteSpace(output))
                {
                    throw new InvalidCommandException(
                        "'output' (the new document path) is required for fill",
                        "Give a new .docx path, or use action \"validate\" to check without an output. Nothing was written.");
                }

                return _fillTool.Fill(source, output, data, dataFile, overwrite, dryRun);

            default: // export
                RejectUnused(name, "data/dataFile", data.HasValue || dataFile != null);
                RejectUnused(name, "overwrite (export never writes into an existing directory)", overwrite);
                return Export(source, output, dryRun);
        }
    }

    private string Export(string source, string? output, bool dryRun)
    {
        if (_options.ReadOnly) throw new ReadOnlyModeException();
        if (string.IsNullOrWhiteSpace(output))
        {
            throw new InvalidCommandException(
                "'output' (a new directory) is required for export",
                "Give a directory path that does not exist yet. Nothing was written.");
        }

        RequireSource(source);
        var sourcePath = Path.GetFullPath(source);
        var outputPath = Path.GetFullPath(output).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        RequireDocxPackage(sourcePath);

        if (File.Exists(outputPath))
        {
            throw new DocuPatchException($"Export output is a file, not a directory: {outputPath}",
                "EXPORT_OUTPUT_NOT_FRESH",
                "Give a directory path that does not exist yet. Nothing was written.");
        }

        if (Directory.Exists(outputPath))
        {
            throw new DocuPatchException($"Export directory already exists: {outputPath}",
                "EXPORT_OUTPUT_NOT_FRESH",
                "Export only creates a NEW directory, even if the existing one is empty. Choose a path that does not exist yet. Nothing was written.");
        }

        var parent = Path.GetDirectoryName(outputPath);
        if (string.IsNullOrEmpty(parent))
        {
            throw new InvalidCommandException(
                $"Export output must name a new folder inside an existing directory: {outputPath}",
                "Give a path such as /path/to/new-folder. Nothing was written.");
        }

        if (!Directory.Exists(parent))
        {
            throw new DocuPatchException($"Parent directory does not exist: {parent}",
                "EXPORT_PARENT_MISSING",
                "Create the parent directory first or choose another path. Nothing was written.");
        }

        if (dryRun)
        {
            // Same inspection the real export performs: syntax errors, tracked changes, etc. surface here too.
            TemplateInspector.Inspect(sourcePath);
            return $"✓ Dry run: template is exportable and the directory is new: {outputPath}. Nothing was written.";
        }

        _logger.LogInformation("[STAGE] Template.Export: source={Source}, output={Output}", sourcePath, outputPath);
        try
        {
            return TemplateExporter.Export(sourcePath, outputPath);
        }
        catch (DirectoryNotFoundException) when (!Directory.Exists(parent))
        {
            throw new DocuPatchException($"Parent directory does not exist: {parent}",
                "EXPORT_PARENT_MISSING",
                "Create the parent directory first or choose another path. Nothing was written.");
        }
        catch (FileNotFoundException) when (!File.Exists(sourcePath))
        {
            throw new DocumentNotFoundException(sourcePath);
        }
        catch (IOException ex) when (FileLockedException.From(ex) is null
                                     && (File.Exists(outputPath) || Directory.Exists(outputPath)))
        {
            // Something appeared at the output path between the check and the move.
            throw new DocuPatchException($"Export output already exists: {outputPath}",
                "EXPORT_OUTPUT_NOT_FRESH",
                "Choose a path that does not exist yet. Nothing was overwritten.");
        }
    }

    /// <summary>
    /// Export copies the source as template.docx, so it must really be a .docx: extension AND package.
    /// A .dotx would ship a template package under a .docx name; .docm/.dotm cannot be filled to .docx.
    /// </summary>
    private static void RequireDocxPackage(string sourcePath)
    {
        var extension = Path.GetExtension(sourcePath);
        if (!extension.Equals(".docx", StringComparison.OrdinalIgnoreCase))
        {
            var shown = extension.Length == 0 ? "(no extension)" : extension;
            throw new DocuPatchException(
                $"Export needs a .docx template; this source has the extension {shown}: {sourcePath}",
                "EXPORT_SOURCE_NOT_DOCX",
                "Open the template in Word, save it as a Word Document (*.docx) without macros, and export that copy. Nothing was written.");
        }

        string? contentType;
        try
        {
            contentType = ReadMainContentType(sourcePath);
        }
        catch (InvalidDataException ex)
        {
            throw new DocuPatchException(
                $"The source is not a valid Word package (.docx is a zip file): {sourcePath} ({ex.Message})",
                "EXPORT_SOURCE_NOT_DOCX",
                "Check the file opens in Word, or save a fresh .docx copy. Nothing was written.");
        }

        if (contentType == DocxMainContentType) return;

        var kind = contentType switch
        {
            "application/vnd.openxmlformats-officedocument.wordprocessingml.template.main+xml" => "a Word template (.dotx)",
            "application/vnd.ms-word.document.macroEnabled.main+xml" => "a macro-enabled document (.docm)",
            "application/vnd.ms-word.template.macroEnabledTemplate.main+xml" => "a macro-enabled template (.dotm)",
            null => "a package with no main document type",
            _ => $"a different package type ({contentType})"
        };
        throw new DocuPatchException(
            $"The file is named .docx but its package is {kind}: {sourcePath}",
            "EXPORT_SOURCE_NOT_DOCX",
            "Open it in Word and save it as a Word Document (*.docx) without macros, then export that copy. Nothing was written.");
    }

    /// <summary>The content type declared for the main document part in [Content_Types].xml, or null.</summary>
    private static string? ReadMainContentType(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        PackageXml.RequireWithinLimits(archive);
        var mainPart = PackageXml.RequireMainPart(archive, "Template package");
        var entry = archive.GetEntry("[Content_Types].xml")!;

        XDocument types;
        try
        {
            types = PackageXml.Load(entry);
        }
        catch (System.Xml.XmlException ex)
        {
            throw new InvalidDataException("[Content_Types].xml is not valid XML: " + ex.Message);
        }

        foreach (var element in types.Descendants())
        {
            if (element.Name.LocalName == "Override"
                && PackagePaths.SamePartName((string?)element.Attribute("PartName") ?? "", mainPart))
            {
                return (string?)element.Attribute("ContentType");
            }
        }

        return null;
    }

    /// <summary>
    /// Reduces inline data to its shape only: objects and arrays stay (arrays become empty, which is
    /// all the inspector needs to call a name a list), every value becomes 0 or null. Real values are
    /// never passed on, so none can reach the schema or example.
    /// </summary>
    private static string? ShapeHint(JsonElement? data)
    {
        if (!data.HasValue) return null;
        if (data.Value.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidCommandException("'data' must be a JSON object",
                "For inspect, give an object shaped like the real data (arrays for lists); its values are ignored.");
        }

        TemplateFiller.RequireValidKeys(data.Value);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            WriteShape(writer, data.Value);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteShape(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    WriteShape(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                writer.WriteEndArray();
                break;
            case JsonValueKind.Null:
                writer.WriteNullValue();
                break;
            default:
                writer.WriteNumberValue(0);
                break;
        }
    }

    private static void RequireSource(string source)
    {
        var path = Path.GetFullPath(source);
        if (!File.Exists(path)) throw new DocumentNotFoundException(path);
    }

    private static void RejectUnused(string action, string parameter, bool given)
    {
        if (!given) return;
        throw new InvalidCommandException(
            $"'{parameter}' is not used by template action '{action}'",
            "Remove it and retry. Nothing was changed.");
    }
}
