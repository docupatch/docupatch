using System.ComponentModel;
using System.Text.Json;
using DocuPatch.Engine;
using DocuPatch.Engine.Revisions;
using DocuPatch.Exceptions;
using DocuPatch.Import;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace DocuPatch.Tools;

/// <summary>
/// MCP Tool: edit
/// Make changes to a Word document.
/// </summary>
[McpServerToolType]
public class EditTool
{
    private readonly ILogger<EditTool> _logger;
    private readonly DocumentReader _reader;
    private readonly DocumentWriter _writer;
    private readonly CommandExecutor _executor;
    private readonly CommandValidator _validator;
    private readonly DocumentIdRepairer _idRepairer;
    private readonly DocumentCache _cache;
    private readonly DocuPatchOptions _options;
    private readonly DocumentOperationCoordinator _operationCoordinator;
    private readonly MarkdownImportPlanner _markdownImportPlanner;

    public EditTool(
        ILogger<EditTool> logger,
        DocumentReader reader,
        DocumentWriter writer,
        CommandExecutor executor,
        CommandValidator validator,
        DocumentIdRepairer idRepairer,
        DocumentCache cache,
        DocuPatchOptions options,
        DocumentOperationCoordinator operationCoordinator,
        MarkdownImportPlanner markdownImportPlanner)
    {
        _logger = logger;
        _reader = reader;
        _writer = writer;
        _executor = executor;
        _validator = validator;
        _idRepairer = idRepairer;
        _cache = cache;
        _options = options;
        _operationCoordinator = operationCoordinator;
        _markdownImportPlanner = markdownImportPlanner;
    }

    /// <summary>
    /// Edit a Word document.
    /// </summary>
    /// <param name="source">Path to the DOCX file (or new file if template provided)</param>
    /// <param name="commands">Array of edit commands as JSON</param>
    /// <param name="output">Output path (optional, defaults to source)</param>
    /// <param name="template">Template name: 'blank' or path to template DOCX</param>
    /// <param name="dryRun">Validate without saving</param>
    /// <param name="preserveLayout">Reject commands that explicitly alter layout or formatting</param>
    /// <returns>Result summary in Markdown format</returns>
    [McpServerTool(Name = "edit")]
    [Description(@"Edit a Word document using a list of commands.
Use help() to see available commands or help(command=""add_row"") for schemas.
Common commands: h1, p, bullet, numbered, table, edit, delete, add_after, copy, add_row, merge_cells.
Before working with lists, read help(command=""lists""): Word's list styles, list definitions, and indent precedence explain most unexpected list results.
Repeated add_after on one ID keeps command order only within a single edit call. Separate calls reverse: each inserts directly after the ID, so send the inserts together or target the last created ID.
A successful result confirms command execution, protected-element checks, and package-integrity checks. It does not verify rendered appearance or full OOXML schema conformance.")]
    public string Edit(
        [Description("Path to DOCX file (existing or new if template set)")] string source,
        [Description("Array of edit commands (see tool description for format)")] JsonElement commands,
        [Description("Output path (optional)")] string? output = null,
        [Description("Template: 'blank' or path to template DOCX")] string? template = null,
        [Description("Validate without saving")] bool dryRun = false,
        [Description("Reject explicit layout and formatting changes; content edits may still repaginate")] bool preserveLayout = false,
        [Description("Force reload from disk, clearing any cached state (as in explore)")] bool refresh = false,
        [Description("Allow replacing an existing file at output (a different file from source)")] bool overwrite = false,
        [Description("Record the edits as Word tracked changes, beside any pending ones. Required for documents with pending changes")] bool trackChanges = false,
        [Description("Name shown on tracked changes and new comments (default DocuPatch)")] string? author = null)
    {
        var result = EditInternal(source, commands, output, template, dryRun, preserveLayout, refresh, overwrite, trackChanges, author);
        return result.ToMarkdown();
    }

    /// <summary>
    /// Internal edit method that returns the EditResult object.
    /// Used by DirectRunner for JSON output mode.
    /// </summary>
    public EditResult EditWithResult(string source, JsonElement commands, string? output = null, 
        string? template = null, bool dryRun = false, bool preserveLayout = false, bool refresh = false, bool overwrite = false,
        bool trackChanges = false, string? author = null)
    {
        return EditInternal(source, commands, output, template, dryRun, preserveLayout, refresh, overwrite, trackChanges, author);
    }

    private EditResult EditInternal(string source, JsonElement commands, string? output, 
        string? template, bool dryRun, bool preserveLayout, bool refresh, bool overwrite, bool trackChanges, string? author)
    {
        return _operationCoordinator.Execute(
            () => EditInternalCore(source, commands, output, template, dryRun, preserveLayout, refresh, overwrite, trackChanges, author));
    }

    private EditResult EditInternalCore(string source, JsonElement commands, string? output,
        string? template, bool dryRun, bool preserveLayout, bool refresh, bool overwrite, bool trackChanges, string? author)
    {
        try
        {
            var commandCount = commands.ValueKind == JsonValueKind.Array ? commands.GetArrayLength() : 0;
            _logger.LogInformation("[STAGE] Edit.Start: source={Source}, commands={CommandCount}, template={Template}, dryRun={DryRun}, preserveLayout={PreserveLayout}",
                source, commandCount, template ?? "none", dryRun, preserveLayout);

            // Validate inputs
            if (string.IsNullOrWhiteSpace(source))
            {
                throw new InvalidCommandException("Source path is required");
            }

            if (_options.ReadOnly)
            {
                throw new ReadOnlyModeException();
            }

            FillTool.RequireValidPath(source, "source");
            FillTool.RequireValidPath(output, "output");
            FillTool.RequireValidPath(template, "template");

            if (author != null)
            {
                if (string.IsNullOrWhiteSpace(author)) throw new InvalidCommandException("author must not be blank");
                RunBuilder.ValidateText(author, "Author");
            }
            if (trackChanges && template != null)
                throw new InvalidCommandException(
                    "trackChanges cannot be combined with template: a new document has nothing to track changes against",
                    "Create the document first, then edit it with trackChanges: true.");

            // An output path that names another existing file replaces it only when asked, as fill does.
            if (output != null && !overwrite && template == null && FileVersion.Capture(output).Exists &&
                !FileVersion.SamePath(output, source))
            {
                throw new DocuPatchException(
                    $"Output already exists: {Path.GetFullPath(output)}",
                    "OUTPUT_EXISTS",
                    "Choose a new output path, or pass \"overwrite\": true to replace it. Nothing was changed.");
            }

            if (refresh)
            {
                _logger.LogInformation("[STAGE] Edit.Refresh: invalidating cache for {Source}", source);
                _cache.Invalidate(source);
                if (output != null) _cache.Invalidate(output);
            }

            if (commands.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidCommandException(
                    "Commands must be an array",
                    "Provide commands as a JSON array: [{...}, {...}]");
            }

            if (commands.GetArrayLength() == 0)
            {
                throw new InvalidCommandException(
                    "Commands array is empty; there is nothing to apply",
                    "Provide at least one command, e.g. [{\"p\": \"First paragraph\"}]. " +
                    "A new document from a template is created only together with the commands that fill it. Nothing was changed.");
            }

            // Validate command keys before any processing (per REWRITE_PLAN.md section 1.6)
            _logger.LogDebug("[STAGE] Edit.Validate: validating command keys");
            _validator.ValidateCommands(commands);
            if (preserveLayout)
            {
                _logger.LogDebug("[STAGE] Edit.Validate: validating preserve-layout guard");
                _validator.ValidatePreserveLayout(commands);
            }

            _logger.LogDebug("[STAGE] Edit.ParseCommands: parsing JSON to command objects");
            var commandList = ParseCommands(commands);
            if (author != null)
                foreach (var command in commandList.Where(c => c.AddComment != null || c.ReplyComment != null)) command.Author ??= author;
            _logger.LogDebug("[STAGE] Edit.ParseCommands: parsed {Count} commands", commandList.Count);

            if (commandList.Any(command => command.GetCommandType() == CommandType.RepairMissingIds))
            {
                _reader.EnsureEditableSource(source);
                return RepairMissingIds(source, output, template, dryRun, commandList);
            }

            if (commandList.Any(IsResolveCommand))
                return ResolveChanges(source, output, template, dryRun, commandList);

            // Load or create document
            _logger.LogDebug("[STAGE] Edit.LoadDocument: loading source");
            DocumentStructure structure;
            string? createdPath = null;
            FileVersion? createdVersion = null;
            var keepCreatedDocument = false;
            try
            {
                if (!string.IsNullOrEmpty(template))
                {
                    var sourcePath = Path.GetFullPath(source);
                    var finalOutputPath = Path.GetFullPath(output ?? source);
                    if (File.Exists(sourcePath))
                    {
                        throw new InvalidCommandException(
                            $"Cannot create document from template because target already exists: {sourcePath}",
                            "Choose a new source/output path. Template creation will not overwrite existing documents.");
                    }

                    if (!FileVersion.SamePath(finalOutputPath, sourcePath) && File.Exists(finalOutputPath))
                    {
                        throw new InvalidCommandException(
                            $"Cannot create document from template because output already exists: {finalOutputPath}",
                            "Choose a new output path. Template creation will not overwrite existing documents.");
                    }

                    // Create the copy directly at the final destination so no untouched template
                    // copy is left at `source` when a separate output path is requested.
                    var templatePath = ResolveTemplatePath(template);
                    structure = _reader.CreateFromTemplate(templatePath, finalOutputPath);
                    createdPath = finalOutputPath;
                    createdVersion = FileVersion.Capture(finalOutputPath);
                    _logger.LogInformation("[STAGE] Edit.LoadDocument: created from template={Template}", templatePath);
                }
                else
                {
                    structure = _reader.Load(source, trackChanges ? DocumentAccessMode.Tracked : DocumentAccessMode.Editable);
                    _logger.LogDebug("[STAGE] Edit.LoadDocument: loaded {Count} elements", structure.AllElements.Count);
                }

                // import_markdown is a planning layer only. Expand it into the existing,
                // proven edit commands before the normal safety and execution pipeline.
                commandList = _markdownImportPlanner.ExpandImports(commandList, structure);
                _logger.LogInformation("[STAGE] Edit.Plan: executing {Count} primitive commands", commandList.Count);

                // Execute commands
                _logger.LogInformation("[STAGE] Edit.Execute: executing {Count} commands", commandList.Count);
                var result = _executor.Execute(structure, commandList, dryRun, createdPath != null ? null : output, preserveLayout,
                    trackChanges ? author ?? "DocuPatch" : null);
                _logger.LogInformation("[STAGE] Edit.Execute: {Succeeded} succeeded, {Failed} failed",
                    result.Succeeded.Count, result.Failed.Count);

                if (dryRun)
                {
                    _logger.LogInformation("[STAGE] Edit.DryRun: complete, {Succeeded} succeeded, {Failed} failed (not saved)",
                        result.Succeeded.Count, result.Failed.Count);
                }

                // Keep a newly created document only when this batch durably saved it.
                keepCreatedDocument = result.Saved && !dryRun;

                _logger.LogInformation("[STAGE] Edit.Complete: {Succeeded} succeeded, {Failed} failed, saved={Saved}",
                    result.Succeeded.Count, result.Failed.Count, result.Saved);

                return result;
            }
            finally
            {
                // Dry runs, failed batches, and exceptions must not strand the template copy;
                // otherwise a retry fails with "target already exists".
                if (createdPath != null && !keepCreatedDocument)
                {
                    RemoveCreatedDocument(createdPath, createdVersion);
                }
            }
        }
        catch (DocuPatchException ex)
        {
            _logger.LogError(ex, "[STAGE] Edit.Error: [{ErrorCode}] {Error}", ex.ErrorCode, ex.Message);
            return new EditResult
            {
                Error = ex.Message, ErrorCode = ex.ErrorCode, ErrorSuggestion = ex.Suggestion, ErrorContext = ex.Context
            };
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "[STAGE] Edit.Error: [JSON_PARSE_ERROR] {Error}", ex.Message);
            return new EditResult { Error = $"Invalid command JSON: {ex.Message}", ErrorCode = "JSON_PARSE_ERROR" };
        }
        catch (InvalidOperationException ex) when (JsonTypeMismatch.Describe(ex) is { } mismatch)
        {
            _logger.LogError(ex, "[STAGE] Edit.Error: [INVALID_COMMAND] {Error}", mismatch);
            return new EditResult { Error = mismatch, ErrorCode = "INVALID_COMMAND", ErrorSuggestion = JsonTypeMismatch.Suggestion };
        }
        catch (Exception ex) when (FileLockedException.From(ex, output, source) is { } locked)
        {
            _logger.LogWarning("[STAGE] Edit.Error: [FILE_LOCKED] {Error}", locked.Message);
            return new EditResult
            {
                Error = locked.Message, ErrorCode = locked.ErrorCode, ErrorSuggestion = locked.Suggestion, ErrorContext = locked.Context
            };
        }
        catch (UnauthorizedAccessException ex)
        {
            var denied = FillTool.AccessDenied(ex,
                "Check that the document can be read and that the output folder can be written to. Nothing was changed.");
            _logger.LogWarning("[STAGE] Edit.Error: [ACCESS_DENIED] {Error}", denied.Message);
            return new EditResult { Error = denied.Message, ErrorCode = denied.ErrorCode, ErrorSuggestion = denied.Suggestion };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[STAGE] Edit.Error: [INTERNAL_ERROR]");
            return new EditResult { Error = ex.Message, ErrorCode = "INTERNAL_ERROR" };
        }
    }

    private static bool IsResolveCommand(Command command) =>
        command.GetCommandType() is CommandType.AcceptChanges or CommandType.RejectChanges;

    /// <summary>
    /// accept_changes and reject_changes work on the pending changes themselves, which other commands never see,
    /// so they run as a batch of their own.
    /// </summary>
    private EditResult ResolveChanges(string source, string? output, string? template, bool dryRun, IReadOnlyList<Command> commands)
    {
        if (template != null || !commands.All(IsResolveCommand))
            throw new InvalidCommandException(
                "accept_changes and reject_changes cannot be combined with other commands or a template",
                "Accept or reject first, then edit in a second call. Nothing was changed.");

        var structure = _reader.Load(source, DocumentAccessMode.Tracked);
        var destination = Path.GetFullPath(output ?? source);
        try
        {
            FileVersion.RequireUsableDestination(destination);
            var version = FileVersion.SamePath(destination, structure.FilePath) ? structure.SourceVersion : FileVersion.Capture(destination);
            var result = new EditResult { TotalCommands = commands.Count };
            var resolution = new RevisionResolution(structure);
            for (var i = 0; i < commands.Count; i++)
            {
                var type = commands[i].GetCommandType();
                var accept = type == CommandType.AcceptChanges;
                var count = resolution.Resolve(accept, accept ? commands[i].AcceptChanges : commands[i].RejectChanges, commands[i].Author);
                result.Succeeded.Add(new CommandResult
                {
                    Index = i, CommandType = type, Success = true, ElementType = "document",
                    Details = $"{(accept ? "Accepted" : "Rejected")} {count} change{(count == 1 ? "" : "s")}"
                });
            }
            resolution.CleanUp(_executor.NewParagraphIds);
            _writer.Save(structure, destination, version, validateOnly: dryRun, validationResult: result);
            result.Saved = !dryRun;
            if (!dryRun) result.OutputPath = destination;
            result.DocumentState = string.Join("; ", result.Succeeded.Select(c => c.Details));
            return result;
        }
        finally
        {
            // The structure held revision markup, never the clean view a later call expects.
            _cache.Invalidate(source);
            _cache.Invalidate(destination);
        }
    }

    private EditResult RepairMissingIds(
        string source,
        string? output,
        string? template,
        bool dryRun,
        IReadOnlyList<Command> commands)
    {
        if (commands.Count != 1)
        {
            throw new InvalidCommandException(
                "repair_missing_ids must be the only command in its edit batch",
                "Run the repair first, then explore the repaired document before making targeted edits.");
        }

        if (commands[0].RepairMissingIds != true)
        {
            throw new InvalidCommandException("repair_missing_ids must be true");
        }

        if (!string.IsNullOrEmpty(template))
        {
            throw new InvalidCommandException(
                "repair_missing_ids cannot be combined with template creation",
                "Repair the template document first, then create from it.");
        }

        var sourcePath = Path.GetFullPath(source);
        if (!File.Exists(sourcePath))
        {
            throw new DocumentNotFoundException(sourcePath);
        }

        var targetPath = Path.GetFullPath(output ?? source);
        FileVersion.RequireUsableDestination(targetPath);
        _logger.LogInformation(
            "[STAGE] Edit.RepairMissingIds: source={Source}, output={Output}, dryRun={DryRun}",
            sourcePath,
            targetPath,
            dryRun);

        var targetVersion = FileVersion.Capture(targetPath);
        var sourceBytes = File.ReadAllBytes(sourcePath);
        var sourceVersion = FileVersion.FromBytes(sourceBytes);
        if (FileVersion.SamePath(sourcePath, targetPath)) targetVersion.RequireMatch(sourceVersion, sourcePath);
        var outcome = _idRepairer.Repair(sourceBytes, targetPath);
        var commandResult = new CommandResult
        {
            Index = 0,
            CommandType = CommandType.RepairMissingIds,
            Success = true,
            ElementType = "document",
            Details = outcome.HasChanges
                ? $"Added IDs: {outcome.ParagraphIdsAdded} paragraph, {outcome.RowIdsAdded} row, " +
                  $"{outcome.TextIdsAdded} text; replaced {outcome.DuplicateIdsReplaced} duplicate and " +
                  $"{outcome.InvalidIdsReplaced} out-of-range paragraph/row IDs; " +
                  $"modified {outcome.ModifiedParts.Count} parts"
                : "No missing Word IDs found and no duplicate or out-of-range IDs; document unchanged"
        };

        var result = new EditResult
        {
            Saved = false,
            DocumentState = commandResult.Details
        };
        result.Succeeded.Add(commandResult);

        if (dryRun)
        {
            return result;
        }

        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!outcome.HasChanges)
        {
            if (!FileVersion.SamePath(sourcePath, targetPath))
            {
                using var sourceLock = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                sourceVersion.RequireMatch(FileVersion.FromStream(sourceLock), sourcePath);
                AddRecoveryWarning(result,
                    DocumentIdRepairer.WriteAtomically(outcome.PackageBytes, targetPath, targetVersion));
                _cache.Invalidate(targetPath);
            }

            result.Saved = true;
            result.OutputPath = targetPath;
            return result;
        }

        using var repairSourceLock = FileVersion.SamePath(sourcePath, targetPath) ? null
            : new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (repairSourceLock != null) sourceVersion.RequireMatch(FileVersion.FromStream(repairSourceLock), sourcePath);
        AddRecoveryWarning(result, DocumentIdRepairer.WriteAtomically(outcome.PackageBytes, targetPath, targetVersion));
        _cache.Invalidate(sourcePath);
        if (!string.Equals(sourcePath, targetPath, pathComparison))
        {
            _cache.Invalidate(targetPath);
        }

        result.Saved = true;
        result.OutputPath = targetPath;
        return result;
    }

    /// <summary>
    /// Removes the document this edit created from a template, but only while it still holds what was
    /// created: a file another program wrote at that path in the meantime is not ours to delete.
    /// </summary>
    private void RemoveCreatedDocument(string path, FileVersion? createdVersion)
    {
        _cache.Invalidate(path);
        try
        {
            if (createdVersion != null && FileVersion.Capture(path) == createdVersion)
            {
                File.Delete(path);
                _logger.LogDebug("[STAGE] Edit.Cleanup: removed unsaved template document {Path}", path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[STAGE] Edit.Cleanup: failed to remove template document {Path}", path);
        }
    }

    private static void AddRecoveryWarning(EditResult result, string? recoveryPath)
    {
        if (recoveryPath != null)
            result.Warnings.Add(FileVersion.RecoveryWarning(recoveryPath));
    }

    /// <summary>
    /// Resolves template path from name or path.
    /// </summary>
    private string ResolveTemplatePath(string template)
    {
        if (template.Equals("blank", StringComparison.OrdinalIgnoreCase))
        {
            // Look for blank.docx in Templates folder
            var appDir = AppContext.BaseDirectory;
            var templatePath = Path.Combine(appDir, "Templates", "blank.docx");

            if (!File.Exists(templatePath))
            {
                // Try relative to working directory
                templatePath = Path.Combine("Templates", "blank.docx");
            }

            if (!File.Exists(templatePath))
            {
                throw new DocumentNotFoundException(templatePath);
            }

            return templatePath;
        }

        // Treat as path
        if (!File.Exists(template))
        {
            throw new DocumentNotFoundException(template);
        }

        return template;
    }

    /// <summary>
    /// Parses JSON commands into Command objects.
    /// </summary>
    private List<Command> ParseCommands(JsonElement commandsJson)
    {
        var commands = new List<Command>();

        foreach (var element in commandsJson.EnumerateArray())
        {
            try
            {
                var command = Command.FromJson(element);
                
                // Validate command has recognizable operation
                if (command.GetCommandType() == CommandType.Unknown)
                {
                    throw new InvalidCommandException(
                        "Command has no recognizable operation",
                        "Include a command key like 'edit', 'add_after', 'delete', 'h1', 'p', etc.");
                }

                commands.Add(command);
            }
            catch (JsonException ex)
            {
                throw new InvalidCommandException(
                    $"Failed to parse command: {ex.Message}",
                    "Ensure command is a valid JSON object");
            }
        }

        return commands;
    }
}
