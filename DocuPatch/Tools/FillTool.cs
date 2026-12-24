using System.Text;
using System.Text.Json;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Tools;

/// <summary>
/// Fill a Word template's {{placeholders}} from JSON data into a new output file.
/// The template is only read. Every problem is reported before anything is written, and the output is
/// published atomically, so a failed fill never leaves a partial file. Not an MCP tool itself: the
/// MCP/direct "template" tool (fill and validate actions) calls it, and direct mode also offers the
/// "fill" alias.
/// </summary>
public sealed class FillTool
{
    private readonly ILogger<FillTool> _logger;
    private readonly DocumentReader _reader;
    private readonly DocumentCache _cache;
    private readonly DocuPatchOptions _options;
    private readonly DocumentOperationCoordinator _operationCoordinator;
    private readonly TemplateFiller _filler;

    public FillTool(
        ILogger<FillTool> logger,
        DocumentReader reader,
        DocumentCache cache,
        DocuPatchOptions options,
        DocumentOperationCoordinator operationCoordinator,
        TemplateFiller filler)
    {
        _logger = logger;
        _reader = reader;
        _cache = cache;
        _options = options;
        _operationCoordinator = operationCoordinator;
        _filler = filler;
    }

    /// <param name="source">Template .docx/.dotx (read only)</param>
    /// <param name="output">New document path; must differ from the template</param>
    /// <param name="data">Inline JSON object (give this or <paramref name="dataFile"/>)</param>
    /// <param name="dataFile">Path to a UTF-8 JSON file holding the data object</param>
    /// <param name="overwrite">Replace an existing output file (never the template)</param>
    /// <param name="dryRun">Check template and data; write nothing</param>
    public TemplateFillResult Fill(string source, string output, JsonElement? data, string? dataFile,
        bool overwrite = false, bool dryRun = false)
    {
        try
        {
            return _operationCoordinator.Execute(() => FillCore(source, output, data, dataFile, overwrite, dryRun));
        }
        catch (UnauthorizedAccessException ex)
        {
            throw AccessDenied(ex);
        }
    }

    /// <summary>Rejects a path no file system can name (a NUL character) before it reaches a file API.</summary>
    internal static void RequireValidPath(string? path, string parameter)
    {
        if (path == null || !path.Contains('\0')) return;
        throw new InvalidCommandException(
            $"'{parameter}' contains a NUL character, which a file path cannot hold",
            "Fix the path and retry. Nothing was written.");
    }

    /// <summary>A file the process may not read or write, reported as such rather than as an internal error.</summary>
    internal static DocuPatchException AccessDenied(UnauthorizedAccessException ex,
        string suggestion = "Check that the template and data file can be read and that the output folder can be written to. Nothing was written.") =>
        new($"Permission denied: {ex.Message}", "ACCESS_DENIED", ex, suggestion);

    private TemplateFillResult FillCore(string source, string output, JsonElement? data, string? dataFile,
        bool overwrite, bool dryRun)
    {
        if (_options.ReadOnly) throw new ReadOnlyModeException();

        if (string.IsNullOrWhiteSpace(source)) throw new InvalidCommandException("'source' (the template path) is required");
        if (string.IsNullOrWhiteSpace(output)) throw new InvalidCommandException("'output' (the new document path) is required");
        RequireValidPath(source, "source");
        RequireValidPath(output, "output");
        RequireValidPath(dataFile, "dataFile");

        var sourcePath = Path.GetFullPath(source);
        var outputPath = Path.GetFullPath(output);
        if (PackageKind.MainContentTypeFor(outputPath) == null)
        {
            var extension = Path.GetExtension(outputPath);
            throw new DocuPatchException(
                $"Fill writes a Word document, so the output must end in .docx, .dotx, .docm or .dotm, not {(extension.Length == 0 ? "no extension" : extension)}: {outputPath}",
                "INCOMPATIBLE_OUTPUT_TYPE",
                "Give an output path such as letter.docx. Nothing was written.");
        }

        _logger.LogInformation("[STAGE] Fill.Start: source={Source}, output={Output}, dryRun={DryRun}", sourcePath, outputPath, dryRun);

        if (!File.Exists(sourcePath)) throw new DocumentNotFoundException(sourcePath);

        if (FileVersion.SamePath(sourcePath, outputPath))
        {
            throw new DocuPatchException(
                $"Output must be a different file from the template: {outputPath}",
                "OUTPUT_IS_SOURCE",
                "Give a new output path; fill never changes the template. Nothing was written.");
        }

        FileVersion.RequireUsableDestination(outputPath);
        var outputVersion = FileVersion.Capture(outputPath);
        if (outputVersion.Exists && !overwrite)
        {
            throw new DocuPatchException(
                $"Output already exists: {outputPath}",
                "OUTPUT_EXISTS",
                "Choose a new output path, or pass \"overwrite\": true to replace it. Nothing was written.");
        }

        var dataObject = LoadData(data, dataFile);

        // Same preflight as repair: templates with tracked changes or Track Changes on are refused.
        _reader.EnsureEditableSource(sourcePath);

        byte[] sourceBytes;
        using (var sourceStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var buffer = new MemoryStream())
        {
            sourceStream.CopyTo(buffer);
            sourceBytes = buffer.ToArray();
        }

        var outcome = _filler.Fill(sourceBytes, dataObject, outputPath, DateTime.UtcNow);
        var result = new TemplateFillResult
        {
            Source = sourcePath,
            OutputPath = outputPath,
            DryRun = dryRun,
            PlaceholdersFilled = outcome.PlaceholdersFilled,
            RepeatedRows = outcome.RepeatedRows.ToList(),
            TablesRemoved = outcome.TablesRemoved,
            ModifiedParts = outcome.ModifiedParts.ToList(),
            UnusedDataKeys = outcome.UnusedDataKeys.ToList()
        };

        if (dryRun)
        {
            _logger.LogInformation("[STAGE] Fill.DryRun: {Count} placeholders matched; nothing written", outcome.PlaceholdersFilled);
            return result;
        }

        var recoveryPath = DocumentIdRepairer.WriteAtomically(outcome.PackageBytes, outputPath, outputVersion);
        if (recoveryPath != null) result.Warnings.Add(FileVersion.RecoveryWarning(recoveryPath));
        _cache.Invalidate(outputPath);
        result.Saved = true;

        _logger.LogInformation("[STAGE] Fill.Complete: output={Output}, placeholders={Count}", outputPath, outcome.PlaceholdersFilled);
        return result;
    }

    private static JsonElement LoadData(JsonElement? data, string? dataFile)
    {
        if (data.HasValue == (dataFile != null))
        {
            throw new InvalidCommandException(
                "Give exactly one of 'data' (an inline JSON object) or 'dataFile' (a path to a JSON file)",
                "Nothing was written.");
        }

        if (data is { } inline)
        {
            if (inline.ValueKind != JsonValueKind.Object)
                throw new InvalidCommandException("'data' must be a JSON object; to read a file use 'dataFile'");
            return inline;
        }

        var path = Path.GetFullPath(dataFile!);
        if (!File.Exists(path))
        {
            throw new DocuPatchException($"Data file not found: {path}", "DATA_FILE_NOT_FOUND",
                "Check the 'dataFile' path. Nothing was written.");
        }

        try
        {
            using var document = JsonDocument.Parse(Utf8Text.Read(path));
            return document.RootElement.Clone();
        }
        catch (DecoderFallbackException ex)
        {
            throw new DocuPatchException($"Data file is not UTF-8 text: {path}", "INVALID_TEMPLATE_DATA", ex,
                "Save the file as UTF-8 and retry. Nothing was written.");
        }
        catch (JsonException ex)
        {
            throw new DocuPatchException($"Data file is not valid JSON: {path}: {ex.Message}", "INVALID_TEMPLATE_DATA",
                "Fix the JSON (no comments or trailing commas). Nothing was written.");
        }
    }
}

/// <summary>Result of a fill, as text for direct mode or JSON with --json-output.</summary>
public sealed class TemplateFillResult
{
    public bool Saved { get; set; }
    public bool DryRun { get; set; }
    public string Source { get; set; } = string.Empty;
    public string OutputPath { get; set; } = string.Empty;
    public int PlaceholdersFilled { get; set; }
    public List<TemplateRepeatedRow> RepeatedRows { get; set; } = new();
    public int TablesRemoved { get; set; }
    public List<string> ModifiedParts { get; set; } = new();
    public List<string> UnusedDataKeys { get; set; } = new();
    public List<string> Warnings { get; set; } = new();

    public string ToText()
    {
        var builder = new StringBuilder();
        builder.AppendLine(DryRun
            ? "✓ Dry run: template and data match. Nothing was written."
            : $"✓ Filled template into {OutputPath}");
        builder.AppendLine($"  Placeholders filled: {PlaceholdersFilled} (parts: {string.Join(", ", ModifiedParts)})");
        foreach (var row in RepeatedRows)
        {
            builder.AppendLine($"  Repeated row: '{row.List}' -> {row.Rows} row(s) in {row.Part}");
        }

        if (TablesRemoved > 0) builder.AppendLine($"  Tables removed (empty list): {TablesRemoved}");
        if (UnusedDataKeys.Count > 0) builder.AppendLine($"  Unused data keys: {string.Join(", ", UnusedDataKeys)}");
        foreach (var warning in Warnings) builder.AppendLine($"  ⚠ {warning}");
        builder.AppendLine($"  Template unchanged: {Source}");
        return builder.ToString();
    }
}
