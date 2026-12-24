using System.Xml.Linq;
using DocuPatch.Commands;
using DocuPatch.Commands.List;
using DocuPatch.Commands.Style;
using DocuPatch.Commands.Table;
using DocuPatch.Engine.Revisions;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Engine;

/// <summary>
/// Routes and executes commands against a document.
/// Delegates actual command execution to specialized command handlers.
/// </summary>
public class CommandExecutor
{
    private readonly ILogger<CommandExecutor> _logger;
    private readonly DocumentReader _reader;
    private readonly DocumentWriter _writer;
    private readonly SafetyGuard _safetyGuard;
    private readonly IdRegistry _idRegistry;
    private readonly DocumentCache _cache;

    // Command handlers
    private readonly ParagraphCommands _paragraphCommands;
    private readonly HeaderFooterCommands _headerFooterCommands;
    private readonly ImageCommands _imageCommands;
    private readonly FormattingCommands _formattingCommands;
    private readonly BreakCommands _breakCommands;
    private readonly SectionCommands _sectionCommands;
    private readonly AnnotationCommands _annotationCommands;
    private readonly FieldCommands _fieldCommands;
    private readonly DocumentCommands _documentCommands;
    private readonly CopyCommands _copyCommands;

    // Style command handlers (specialized)
    private readonly StyleDefinitionCommands _styleDefinition;
    private readonly StyleApplicationCommands _styleApplication;

    // Table command handlers (specialized)
    private readonly TableCreationCommands _tableCreation;
    private readonly TableRowCommands _tableRow;
    private readonly TableColumnCommands _tableColumn;
    private readonly TableCellCommands _tableCell;
    private readonly TableMergeCommands _tableMerge;
    private readonly TablePropertyCommands _tableProperties;
    private readonly TableCaptionCommands _tableCaption;
    private readonly TableRepairCommands _tableRepair;

    // List command handlers (specialized)
    private readonly ListCreationCommands _listCreation;
    private readonly ListModificationCommands _listModification;
    private readonly ListDefinitionCommands _listDefinition;
    private readonly ListCleanupCommands _listCleanup;

    // Centralized element type validation: CommandType -> required element LocalName
    // Commands not in this dictionary don't require element type validation
    // (either they work on multiple types, create new elements, or don't target elements)
    private static readonly Dictionary<CommandType, string> ExpectedTargetElementTypes = new()
    {
        // Paragraph commands that require "p" element
        { CommandType.Edit, "p" },
        { CommandType.AddPageBreak, "p" },
        { CommandType.AddSectionBreak, "p" },
        { CommandType.AddBookmark, "p" },
        { CommandType.AddHyperlink, "p" },
        { CommandType.EditHyperlink, "p" },
        { CommandType.DeleteHyperlink, "p" },
        { CommandType.AddMath, "p" },
        { CommandType.AddField, "p" },
        { CommandType.AddPlaceholder, "p" },
        { CommandType.AddComment, "p" },
        { CommandType.AddFootnote, "p" },
        { CommandType.AddEndnote, "p" },
        { CommandType.DeleteComment, "p" },
        { CommandType.DeleteFootnote, "p" },
        { CommandType.DeleteEndnote, "p" },
        { CommandType.AddImage, "p" },
        { CommandType.MoveImage, "p" },
        // Table row commands that require "tr" element
        // (includes cell commands that extract row ID from "ROW_ID[N]" format)
        { CommandType.AddRow, "tr" },
        { CommandType.DeleteRow, "tr" },
        { CommandType.DeleteTable, "tr" },
        { CommandType.MoveRow, "tr" },
        { CommandType.EditRow, "tr" },
        { CommandType.EditCell, "tr" },
        { CommandType.SplitCell, "tr" },
        { CommandType.MergeCells, "tr" },
        { CommandType.MergeRows, "tr" },
    };

    // Track PREV token across commands
    private string? _prevId;

    // Why PREV names nothing after the element it named was deleted (see CommandContext.PrevLost).
    private string? _prevLost;

    // preserve_layout for the current batch (target-dependent checks run per command)
    private bool _preserveLayout;

    // Author to record this batch's changes under, or null for an ordinary edit.
    private string? _trackAuthor;
    
    // Track last list item ID for continue_from: "PREV" on list commands
    private string? _prevListItemId;
    
    // Track direction-aware insertion cursors for sequential add commands.
    // The key includes both the requested direction and target so add_before/add_after
    // sequences cannot interfere with each other. The value is the last created ID.
    private readonly Dictionary<string, string> _insertionAnchorOverrides = new();

    public CommandExecutor(
        ILogger<CommandExecutor> logger,
        DocumentReader reader,
        DocumentWriter writer,
        SafetyGuard safetyGuard,
        IdRegistry idRegistry,
        DocumentCache cache,
        ParagraphCommands paragraphCommands,
        HeaderFooterCommands headerFooterCommands,
        ImageCommands imageCommands,
        FormattingCommands formattingCommands,
        BreakCommands breakCommands,
        SectionCommands sectionCommands,
        AnnotationCommands annotationCommands,
        FieldCommands fieldCommands,
        DocumentCommands documentCommands,
        CopyCommands copyCommands,
        // Style handlers
        StyleDefinitionCommands styleDefinition,
        StyleApplicationCommands styleApplication,
        // Table handlers
        TableCreationCommands tableCreation,
        TableRowCommands tableRow,
        TableColumnCommands tableColumn,
        TableCellCommands tableCell,
        TableMergeCommands tableMerge,
        TablePropertyCommands tableProperties,
        TableCaptionCommands tableCaption,
        TableRepairCommands tableRepair,
        // List handlers
        ListCreationCommands listCreation,
        ListModificationCommands listModification,
        ListDefinitionCommands listDefinition,
        ListCleanupCommands listCleanup)
    {
        _logger = logger;
        _reader = reader;
        _writer = writer;
        _safetyGuard = safetyGuard;
        _idRegistry = idRegistry;
        _cache = cache;
        _paragraphCommands = paragraphCommands;
        _headerFooterCommands = headerFooterCommands;
        _imageCommands = imageCommands;
        _formattingCommands = formattingCommands;
        _breakCommands = breakCommands;
        _sectionCommands = sectionCommands;
        _annotationCommands = annotationCommands;
        _fieldCommands = fieldCommands;
        _documentCommands = documentCommands;
        _copyCommands = copyCommands;
        // Style handlers
        _styleDefinition = styleDefinition;
        _styleApplication = styleApplication;
        // Table handlers
        _tableCreation = tableCreation;
        _tableRow = tableRow;
        _tableColumn = tableColumn;
        _tableCell = tableCell;
        _tableMerge = tableMerge;
        _tableProperties = tableProperties;
        _tableCaption = tableCaption;
        _tableRepair = tableRepair;
        // List handlers
        _listCreation = listCreation;
        _listModification = listModification;
        _listDefinition = listDefinition;
        _listCleanup = listCleanup;
    }

    /// <summary>
    /// Executes a list of commands against the document.
    /// </summary>
    /// <param name="structure">The document structure to modify</param>
    /// <param name="commands">List of commands to execute</param>
    /// <param name="dryRun">If true, validate but don't save</param>
    /// <param name="outputPath">If specified, save to this path instead of source path</param>
    /// <param name="preserveLayout">If true, also reject commands whose layout effect depends on their target
    /// (deleting or moving a section break, a table, or a table row)</param>
    /// <param name="trackAuthor">If set, save the batch as tracked changes by this author</param>
    public EditResult Execute(DocumentStructure structure, IList<Command> commands, bool dryRun = false, string? outputPath = null,
        bool preserveLayout = false, string? trackAuthor = null)
    {
        try
        {
            _preserveLayout = preserveLayout;
            _trackAuthor = trackAuthor;
            return ExecuteBatch(structure, commands, dryRun, outputPath);
        }
        catch
        {
            // Commands may have changed the cached structure before the unexpected failure; the next call
            // must reload the document from disk rather than save those partial changes.
            _cache.Invalidate(structure.FilePath);
            throw;
        }
        finally
        {
            // A template placeholder belongs only to the batch that created the document. Leaving
            // the ID on the cached structure would let a later batch's add delete real content.
            structure.TemplatePlaceholderId = null;
        }
    }

    /// <summary>Unused paragraph IDs for the document loaded last.</summary>
    public (string ParaId, string TextId) NewParagraphIds() => _idRegistry.GenerateParaIds();

    private EditResult ExecuteBatch(DocumentStructure structure, IList<Command> commands, bool dryRun, string? outputPath)
    {
        // Refuse an unusable destination before any work, so nothing is changed or left behind. Dry
        // runs check it too: a dry run must not pass where the real save would fail.
        var destination = Path.GetFullPath(outputPath ?? structure.FilePath);
        FileVersion.RequireUsableDestination(destination);
        PackageKind.RequireCompatibleOutput(structure.MainContentType, destination);

        // Capture output state before commands can download images or perform other work.
        var outputVersion = FileVersion.SamePath(outputPath ?? structure.FilePath, structure.FilePath)
            ? structure.SourceVersion ?? FileVersion.Capture(structure.FilePath)
            : FileVersion.Capture(outputPath!);
        var result = new EditResult { TotalCommands = commands.Count };
        _prevId = null;
        _prevLost = null;
        _prevListItemId = null;
        _insertionAnchorOverrides.Clear();

        _logger.LogInformation("[STAGE] CommandExecutor.Start: {Count} commands", commands.Count);

        // Collect all target IDs for fingerprinting
        _logger.LogDebug("[STAGE] CommandExecutor.CollectTargets: analyzing commands");
        var targetIds = CollectTargetIds(commands, structure);

        // The template placeholder is NOT pre-excluded from fingerprinting: it stays protected
        // unless a command targets it, and its fingerprint is dropped only at the moment it is
        // actually removed (CommandContext.RemoveTemplatePlaceholder).
        var placeholderSnapshot = CapturePlaceholderSnapshot(structure);

        _logger.LogDebug("[STAGE] CommandExecutor.CollectTargets: {Count} target IDs", targetIds.Count);

        // Record table-structure oddities that already exist so the save-time backstop only
        // rejects violations introduced by this batch.
        var preExistingViolations = StructuralInvariants.Collect(structure.ContentParts().Select(part => part.Content));
        var preExistingFieldOrphans = FieldStructure.CollectOrphans(structure.ContentParts().Select(part => part.Content));

        // Begin edit session (fingerprint non-targeted elements)
        _logger.LogDebug("[STAGE] CommandExecutor.BeginSession: fingerprinting non-targets");
        var session = _safetyGuard.BeginEdit(structure, targetIds);
        var tracked = _trackAuthor == null ? null : TrackedEdit.Begin(structure, _trackAuthor);

        // Process each command
        for (int i = 0; i < commands.Count; i++)
        {
            var command = commands[i];
            var cmdResult = new CommandResult
            {
                Index = i,
                CommandType = command.GetCommandType()
            };

            try
            {
                // Resolve PREV before routing
                // Where PREV goes if this command deletes the element it names.
                var (prevFallbackId, prevFallbackLost) = PrevFallback(structure, _prevId);
                var context = new CommandContext
                {
                    Structure = structure,
                    Session = session,
                    PrevId = _prevId,
                    PrevLost = _prevLost,
                    PrevListItemId = _prevListItemId,
                    InsertionAnchorOverrides = _insertionAnchorOverrides,
                    Reader = _reader,
                    Writer = _writer,
                    IdRegistry = _idRegistry
                };

                if (_preserveLayout) RequireLayoutPreserved(command, context);
                UnprotectRuntimeTargets(command, context);
                ReleasePlaceholderIfTargeted(command, context);
                RouteAndExecute(command, context, cmdResult);
                ReleasePlaceholderIfModified(structure, placeholderSnapshot);
                cmdResult.Success = true;
                result.Succeeded.Add(cmdResult);

                // The batch's created-ID summary lists every paragraph and row the command created
                // (all items of a list, all rows of a table), never relationship, bookmark, or
                // annotation identifiers.
                var createdElementIds = cmdResult.CreatedIds.Count > 0 ? cmdResult.CreatedIds
                    : cmdResult.CreatedId != null ? [cmdResult.CreatedId] : new List<string>();
                result.CreatedIds.AddRange(createdElementIds.Where(id =>
                    structure.AllElements.TryGetValue(id, out var createdElement) &&
                    (createdElement.Element.Name == Namespaces.W + "p" || createdElement.Element.Name == Namespaces.W + "tr")));

                if (cmdResult.CreatedId != null)
                {
                    // Content placed next to a header, footer, or note paragraph moves PREV there. Creating a
                    // header, a note, or a comment does not: the next body command still continues in the body.
                    if (!cmdResult.DoesNotAffectPrev &&
                        structure.AllElements.TryGetValue(cmdResult.LastListItemId ?? cmdResult.CreatedId, out var created) &&
                        (created.Part == "document" || cmdResult.InsertionTargetId != null ||
                         (_prevId != null && structure.AllElements.TryGetValue(_prevId, out var previous) && previous.Part == created.Part)) &&
                        (created.Element.Name == Namespaces.W + "p" || created.Element.Name == Namespaces.W + "tr"))
                    {
                        // For multi-item lists, PREV should be the last item, not the first
                        // LastListItemId is set when a list creates multiple items
                        _prevId = cmdResult.LastListItemId ?? cmdResult.CreatedId;
                        _prevLost = null;
                    }
                    
                    // Track last list item for continue_from support
                    if (cmdResult.LastListItemId != null)
                    {
                        _prevListItemId = cmdResult.LastListItemId;
                    }
                    
                }
                else if (cmdResult.NewPrevId != null)
                {
                    // Delete operations can specify what PREV should become
                    _prevId = cmdResult.NewPrevId;
                    _prevLost = null;
                }

                // Whatever deleted the element PREV named (delete, delete_row, delete_table, a column
                // removal that took the table), PREV moves to the content before it. A stale ID here
                // would fail the next command with an ID the caller never sent.
                if (_prevId != null && !IsAttached(structure, _prevId))
                {
                    var fallbackUsable = prevFallbackId != null && IsAttached(structure, prevFallbackId);
                    _prevLost = fallbackUsable ? null : prevFallbackLost ?? $"gone:{_prevId}";
                    _prevId = fallbackUsable ? prevFallbackId : null;
                }
                if (_prevListItemId != null && !IsAttached(structure, _prevListItemId))
                    _prevListItemId = null;

                // Advance a direction-aware add or move cursor. Later operations in
                // the same sequence append after this element and retain command order.
                if (cmdResult.InsertionTargetId != null)
                {
                    var newAnchor = cmdResult.LastListItemId ?? cmdResult.CreatedId ?? cmdResult.ModifiedId;
                    if (newAnchor != null)
                        _insertionAnchorOverrides[cmdResult.InsertionTargetId] = newAnchor;
                }

                PruneStaleInsertionCursors(structure, cmdResult);
            }
            catch (DocuPatchException ex)
            {
                cmdResult.Success = false;
                cmdResult.Error = ex.Message;
                cmdResult.ErrorCode = ex.ErrorCode;
                cmdResult.Suggestion = ex.Suggestion;
                cmdResult.ErrorContext = ex.Context;
                result.Failed.Add(cmdResult);
                _logger.LogWarning("[STAGE] CommandExecutor.CommandFailed: index={Index}, code={Code}, error={Error}", 
                    i, ex.ErrorCode, ex.Message);

                // Batches are atomic by default: stop at the first failed command.
                break;
            }
            catch (InvalidOperationException ex) when (JsonTypeMismatch.Describe(ex) is { } mismatch)
            {
                cmdResult.Success = false;
                cmdResult.Error = mismatch;
                cmdResult.ErrorCode = "INVALID_COMMAND";
                cmdResult.Suggestion = JsonTypeMismatch.Suggestion;
                result.Failed.Add(cmdResult);
                _logger.LogWarning("[STAGE] CommandExecutor.CommandFailed: index={Index}, code=INVALID_COMMAND, error={Error}", i, mismatch);
                break;
            }
            catch (Exception ex)
            {
                cmdResult.Success = false;
                cmdResult.Error = $"Unexpected error: {ex.Message}";
                cmdResult.ErrorCode = "INTERNAL_ERROR";
                cmdResult.Suggestion = "This is a DocuPatch bug; please report the command. Nothing was saved.";
                result.Failed.Add(cmdResult);
                _logger.LogError(ex, "[STAGE] CommandExecutor.CommandFailed: index={Index}, code=INTERNAL_ERROR", i);

                // Batches are atomic by default: stop at the first failed command.
                break;
            }
        }

        // Do not save failed batches. In-memory structures may have been partially
        // mutated before the failure, so invalidate cache to force the next call to
        // reload the unchanged on-disk document. This comes before the collateral-damage
        // check: a command that failed partway can leave changes the check would report,
        // hiding the command's own error, and nothing from a failed batch is saved anyway.
        if (result.Failed.Count > 0)
        {
            result.Saved = false;
            result.DocumentState = $"{result.CreatedIds.Count} added, " +
                $"{result.Succeeded.Count(c => c.ModifiedId != null)} modified, " +
                $"{result.Succeeded.Count(c => c.DeletedId != null)} deleted (not saved)";
            _cache.Invalidate(structure.FilePath);
            _logger.LogWarning("[STAGE] CommandExecutor.FailedBatch: not saved; invalidated cache for {Path}", structure.FilePath);
            return result;
        }

        // Validate no collateral damage
        _logger.LogDebug("[STAGE] CommandExecutor.ValidateSafety: checking {Count} fingerprints", session.Fingerprints.Count);
        try
        {
            result.ProtectedElementsValid = false;
            _safetyGuard.ValidateNoCollateralDamage(structure, session);
            result.ProtectedElementsValid = true;
            result.ProtectedElements = session.Fingerprints.Count;
            _logger.LogDebug("[STAGE] CommandExecutor.ValidateSafety: all elements verified");
        }
        catch (CollateralDamageException ex)
        {
            _logger.LogError("[STAGE] CommandExecutor.CollateralDamage: {Element} was modified unexpectedly", ex.AffectedId);
            result.Error = ex.Message;
            result.ErrorCode = ex.ErrorCode;
            result.Saved = false;

            // Invalidate cache: the in-memory DocumentStructure has been mutated
            // by executed commands but not saved. Without invalidation, subsequent
            // calls would reuse the corrupted structure, causing cascading
            // ELEMENT_DETACHED errors on every future edit attempt.
            _cache.Invalidate(structure.FilePath);
            _logger.LogWarning("[STAGE] CommandExecutor.CollateralDamage: invalidated cache for {Path}", structure.FilePath);

            return result;
        }

        // Save if any commands succeeded (unless dry run)
        if (result.Succeeded.Count > 0)
        {
            // Rebuild sections and element lookup so the cached structure
            // includes IDs for newly inserted/deleted elements
            // Use output path if specified, otherwise save to source
            var savePath = outputPath ?? structure.FilePath;
            try
            {
                BuiltInStyles.EnsureReferencedStyles(structure);
                _reader.RebuildAfterEdit(structure);
                ValidateStructuralInvariants(structure, preExistingViolations);
                ValidateFieldStructure(structure, preExistingFieldOrphans);
                if (tracked != null)
                {
                    var removedBookmarks = commands.Select(c => c.DeleteBookmark).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
                    result.TrackedChanges = tracked.Apply(session.RemovedCommentIds, removedBookmarks, _idRegistry.GenerateParaId);
                }
                _writer.Save(structure, savePath, outputVersion, validateOnly: dryRun, validationResult: result);
                if (tracked != null)
                {
                    // The structure now holds revision markup, not the clean view later calls expect.
                    _cache.Invalidate(structure.FilePath);
                    _cache.Invalidate(savePath);
                }
            }
            catch (Exception ex)
            {
                _cache.Invalidate(structure.FilePath);
                if (savePath != structure.FilePath)
                {
                    _cache.Invalidate(savePath);
                }
                _logger.LogError(ex, "[STAGE] CommandExecutor.SaveFailed: path={Path}", savePath);
                var failure = ex as DocuPatchException ?? FileLockedException.From(ex, savePath, structure.FilePath);
                result.Error = failure?.Message ?? ex.Message;
                result.ErrorCode = failure?.ErrorCode ?? "INTERNAL_ERROR";
                result.ErrorSuggestion = failure?.Suggestion;
                result.ErrorContext = failure?.Context;
                return result;
            }
            result.Saved = !dryRun;
            if (!dryRun) result.OutputPath = savePath;
        }
        if (dryRun)
        {
            result.Saved = false;
            _cache.Invalidate(structure.FilePath);
            _logger.LogDebug("[STAGE] CommandExecutor.DryRun: skipping save and invalidating cache");
        }

        result.DocumentState = $"{result.CreatedIds.Count} added, " +
            $"{result.Succeeded.Count(c => c.ModifiedId != null)} modified, " +
            $"{result.Succeeded.Count(c => c.DeletedId != null)} deleted";

        _logger.LogInformation("[STAGE] CommandExecutor.Complete: {Succeeded} succeeded, {Failed} failed",
            result.Succeeded.Count, result.Failed.Count);

        return result;
    }

    /// <summary>
    /// An insertion cursor remembers the last element a run of adds or moves placed for one target, so
    /// the next command with that target continues after it. The cursor stops describing "the place
    /// next to the target" once its element or its target is deleted, or is moved somewhere else by a
    /// later command; such cursors are dropped so the next command goes back to the target itself.
    /// </summary>
    private void PruneStaleInsertionCursors(DocumentStructure structure, CommandResult cmdResult)
    {
        if (_insertionAnchorOverrides.Count == 0)
            return;

        var movedId = cmdResult.CommandType is CommandType.Move or CommandType.MoveRow ? cmdResult.ModifiedId : null;
        foreach (var (key, anchorId) in _insertionAnchorOverrides.ToList())
        {
            // The cursor this command just advanced is current by definition.
            if (key == cmdResult.InsertionTargetId)
                continue;

            // Key = scope:position:target (see CommandContext.ResolveInsertionTarget).
            var target = key.Split(':', 3)[^1];
            var bracketIndex = target.IndexOf('[');
            if (bracketIndex > 0) target = target[..bracketIndex];

            var stale = !IsAttached(structure, anchorId)
                || (!IsTargetAlias(target) && !IsAttached(structure, target))
                || (movedId != null && (anchorId == movedId || target == movedId));
            if (stale)
                _insertionAnchorOverrides.Remove(key);
        }
    }

    private static bool IsAttached(DocumentStructure structure, string id) =>
        structure.AllElements.TryGetValue(id, out var tuple) && tuple.Element.Document != null;

    /// <summary>
    /// The paragraph or table row before the element PREV names (a table counts as its first row, the
    /// ID a table is addressed by), for use if that element is deleted. When nothing precedes it, the
    /// second value says why PREV will name nothing: "start" for the first block of the body, where an
    /// insertion after PREV can still go to the start of the document, otherwise "gone:ID".
    /// </summary>
    private static (string? Id, string? Lost) PrevFallback(DocumentStructure structure, string? prevId)
    {
        if (prevId == null || !structure.AllElements.TryGetValue(prevId, out var entry))
            return (null, null);

        static bool IsBlock(XElement e) =>
            e.Name == Namespaces.W + "p" || e.Name == Namespaces.W + "tbl" || e.Name == Namespaces.W + "tr";

        for (var current = entry.Element; current != null; current = current.Parent)
        {
            if (current.ElementsBeforeSelf().LastOrDefault(IsBlock) is { } previous)
            {
                var addressable = previous.Name == Namespaces.W + "tbl" ? TableHelpers.GetTableRows(previous).FirstOrDefault() : previous;
                return (addressable?.Attribute(Namespaces.W14 + "paraId")?.Value, $"gone:{prevId}");
            }

            // A row's place is its table's; content controls are transparent. Anything else (a cell,
            // a header, a note) is a container whose start is not an addressable position.
            var parent = current.Parent;
            if (parent == null) break;
            if (parent.Name == Namespaces.W + "body")
                return (null, entry.Part == "document" ? "start" : $"gone:{prevId}");
            if (parent.Name != Namespaces.W + "tbl" && parent.Name != Namespaces.W + "sdtContent" &&
                parent.Name != Namespaces.W + "sdt")
                break;
        }
        return (null, $"gone:{prevId}");
    }

    /// <summary>
    /// Collects the IDs every command targets by explicit ID, before any command runs. Alias targets
    /// (PREV, first, last) depend on earlier commands, so they are resolved per command at run time by
    /// <see cref="UnprotectRuntimeTargets"/> instead of being guessed here.
    /// </summary>
    private HashSet<string> CollectTargetIds(IList<Command> commands, DocumentStructure structure)
    {
        var ids = new HashSet<string>();
        foreach (var command in commands)
            CollectCommandTargetIds(command, structure, ids, resolveAlias: null);
        return ids;
    }

    private static bool IsTargetAlias(string? target) => target is "PREV" or "first" or "last";

    /// <summary>
    /// Resolves a PREV/first/last alias to the ID of the element it addresses. A table resolves to
    /// all of its rows (the first row's ID is returned). Returns null when no resolver is available
    /// (the static pass) or the alias does not resolve.
    /// </summary>
    private static string? ResolveAliasTargetId(string alias, Func<string, XElement?>? resolveAlias, HashSet<string> ids)
    {
        if (resolveAlias?.Invoke(alias) is not { } element)
            return null;
        if (element.Name == Namespaces.W + "tbl")
        {
            string? firstRowId = null;
            foreach (var row in TableHelpers.GetTableRows(element))
            {
                if (row.Attribute(Namespaces.W14 + "paraId")?.Value is not { } rowId) continue;
                firstRowId ??= rowId;
                ids.Add(rowId);
            }
            return firstRowId;
        }
        return element.Attribute(Namespaces.W14 + "paraId")?.Value;
    }

    /// <summary>
    /// Just before a command runs, resolves the elements it really acts on (PREV, first, and last
    /// as they stand now, and a move's destination) and stops protecting them, their contents, and
    /// their ancestors. Without this, an alias target would stay fingerprinted and its intended
    /// change would be reported as collateral damage.
    /// </summary>
    private void UnprotectRuntimeTargets(Command command, CommandContext context)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        CollectCommandTargetIds(command, context.Structure, ids, alias => ResolveTargetElement(alias, context));
        foreach (var id in ids)
        {
            if (context.Structure.AllElements.TryGetValue(id, out var tuple))
                Unprotect(tuple.Element, context.Session, includeSelfAndContent: true);
        }

        // A move changes the container it lands in (for example the row of a destination cell).
        if (command.GetCommandType() == CommandType.Move && (command.To ?? command.Before ?? command.After) is { } destination)
        {
            var (destinationId, _, _) = context.ResolveInsertionTarget(
                destination, command.Before != null ? "before" : "after", "move");
            if (ResolveTargetElement(destinationId, context) is { } destinationElement)
                Unprotect(destinationElement, context.Session, includeSelfAndContent: false);
        }
    }

    /// <summary>
    /// preserve_layout checks that depend on what a delete or move really targets (CommandValidator
    /// checks the rest from the JSON): deleting or moving a section-ending paragraph removes or moves
    /// its section break and page setup, and a table row ID addresses a row or a whole table, which
    /// delete_row, delete_table, and move_row would change and which preserve_layout rejects.
    /// </summary>
    private static void RequireLayoutPreserved(Command command, CommandContext context)
    {
        var type = command.GetCommandType();
        if (type is not (CommandType.Delete or CommandType.Move) || command.GetTargetId() is not { } targetSpec)
            return;
        if (ResolveTargetElement(targetSpec, context) is not { } target)
            return; // The handler reports the missing target.

        var operation = type == CommandType.Delete ? "delete" : "move";
        if (target.Name == Namespaces.W + "tbl" || target.Name == Namespaces.W + "tr")
            throw new InvalidCommandException(
                $"'{operation}' of '{targetSpec}' changes a table (a row ID addresses its row or whole table), which is not allowed when preserve_layout is true",
                "Edit the cell paragraphs instead, or run the table change in a separate edit with preserve_layout disabled.");
        if (target.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "sectPr") != null)
            throw new InvalidCommandException(
                $"'{operation}' of '{targetSpec}' would {(operation == "delete" ? "remove" : "move")} the section break it ends, with its page setup, which is not allowed when preserve_layout is true",
                "Edit the paragraph's text instead, or run the change in a separate edit with preserve_layout disabled.");
    }

    private static void Unprotect(XElement element, EditSession session, bool includeSelfAndContent)
    {
        var affected = includeSelfAndContent
            ? element.DescendantsAndSelf().Concat(element.Ancestors())
            : element.Ancestors();
        foreach (var node in affected)
        {
            if (node.Attribute(Namespaces.W14 + "paraId")?.Value is not { } id) continue;
            session.Fingerprints.Remove(id);
            session.TargetIds.Add(id);
        }
    }

    /// <summary>
    /// Adds the IDs one command intentionally changes. <paramref name="resolveAlias"/> resolves
    /// PREV/first/last against the current document; it is null for the batch-start pass, which
    /// skips aliases.
    /// </summary>
    private void CollectCommandTargetIds(Command command, DocumentStructure structure, HashSet<string> ids,
        Func<string, XElement?>? resolveAlias)
    {
        {
            var cmdType = command.GetCommandType();

            // copy only reads its source block and adds new content, so the source stays protected;
            // the handler releases the containers it inserts into (CommandContext.Unprotect).
            if (cmdType == CommandType.Copy)
                return;

            // Named/ranged annotations target their containing paragraphs, not their names.
            if (cmdType == CommandType.DeleteBookmark)
            {
                foreach (var (_, content) in structure.ContentParts())
                {
                    var starts = content.Descendants(Namespaces.W + "bookmarkStart").Where(e =>
                        string.Equals(e.Attribute(Namespaces.W + "name")?.Value, command.DeleteBookmark, StringComparison.OrdinalIgnoreCase)).ToList();
                    var bookmarkIds = starts.Select(e => e.Attribute(Namespaces.W + "id")?.Value).ToHashSet();
                    AddMarkerTargets(starts.Concat(content.Descendants(Namespaces.W + "bookmarkEnd")
                        .Where(e => bookmarkIds.Contains(e.Attribute(Namespaces.W + "id")?.Value))), ids);
                }
                return;
            }
            if (cmdType is CommandType.DeleteComment or CommandType.DeleteFootnote or CommandType.DeleteEndnote)
            {
                var kind = cmdType == CommandType.DeleteComment ? "comment"
                    : cmdType == CommandType.DeleteFootnote ? "footnote" : "endnote";
                var annotationTarget = command.GetTargetId();
                if (IsTargetAlias(annotationTarget))
                    annotationTarget = ResolveAliasTargetId(annotationTarget!, resolveAlias, ids);
                var referenceIds = structure.AllElements.Values
                    .Where(e => e.Element.Name == Namespaces.W + "p" && annotationTarget != null &&
                        e.Element.Attribute(Namespaces.W14 + "paraId")?.Value == annotationTarget)
                    .SelectMany(e => e.Element.Descendants(Namespaces.W + (kind + "Reference")))
                    .Select(e => e.Attribute(Namespaces.W + "id")?.Value)
                    .Where(id => !command.AnnotationId.HasValue || id == command.AnnotationId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToHashSet();
                foreach (var (_, content) in structure.ContentParts())
                {
                    foreach (var annotation in content.Descendants(Namespaces.W + kind)
                        .Where(e => referenceIds.Contains(e.Attribute(Namespaces.W + "id")?.Value)))
                        foreach (var element in annotation.Descendants())
                            if (element.Attribute(Namespaces.W14 + "paraId")?.Value is string elementId)
                                ids.Add(elementId);
                    if (cmdType == CommandType.DeleteComment)
                        AddMarkerTargets(content.Descendants().Where(e =>
                            (e.Name == Namespaces.W + "commentRangeStart" || e.Name == Namespaces.W + "commentRangeEnd" ||
                             e.Name == Namespaces.W + "commentReference") && referenceIds.Contains(e.Attribute(Namespaces.W + "id")?.Value)), ids);
                }
            }
            if (cmdType is CommandType.SetWatermark or CommandType.RemoveWatermark)
            {
                foreach (var part in structure.HeaderFooterParts.Values.Where(p => p.PartType == "header"))
                    AddMarkerTargets(part.Content.Descendants().Where(DocumentCommands.IsWatermarkShape), ids);
                if (cmdType == CommandType.SetWatermark)
                {
                    AddMarkerTargets(structure.Document.Descendants(Namespaces.W + "sectPr"), ids);

                    // The watermark run is hosted in the first top-level paragraph of every header
                    // the watermark is applied to: each header referenced by a body section.
                    var watermarkedHeaders = structure.Document.Descendants(Namespaces.W + "sectPr")
                        .Elements(Namespaces.W + "headerReference")
                        .Select(reference => reference.Attribute(Namespaces.R + "id")?.Value)
                        .OfType<string>()
                        .ToHashSet(StringComparer.Ordinal);
                    foreach (var part in structure.HeaderFooterParts.Values.Where(p =>
                                 p.PartType == "header" && watermarkedHeaders.Contains(p.RId)))
                    {
                        var hostId = part.Content.Root?.Elements(Namespaces.W + "p").FirstOrDefault()?
                            .Attribute(Namespaces.W14 + "paraId")?.Value;
                        if (hostId != null) ids.Add(hostId);
                    }
                }
            }
            
            // For header/footer commands, mark all elements in affected header/footer as targets
            if (cmdType == CommandType.SetHeader || cmdType == CommandType.RemoveHeader)
            {
                ExpandToHeaderFooterElements(command.SetHeader ?? command.RemoveHeader ?? "default", 
                    "header", command.Section, structure, ids);
            }
            else if (cmdType == CommandType.SetFooter || cmdType == CommandType.RemoveFooter)
            {
                ExpandToHeaderFooterElements(command.SetFooter ?? command.RemoveFooter ?? "default", 
                    "footer", command.Section, structure, ids);
            }
            
            // For bulk style operations, expand to include all paragraphs (or filtered by style)
            if (cmdType == CommandType.ClearDirectFormatting || cmdType == CommandType.NormalizeStyle
                || cmdType == CommandType.ChangeStyle)
            {
                ExpandToBulkStyleTargets(command, structure, ids, resolveAlias);
            }

            // Commands given a list of targets change each of them (a ROW_ID[N] cell reference changes its row).
            foreach (var listed in (cmdType == CommandType.ConvertStyle ? command.ConvertIds : null)
                     ?? (cmdType == CommandType.AddCheckbox ? command.CheckboxTargets : null) ?? [])
            {
                var bracket = listed.IndexOf('[');
                string? listedId = bracket > 0 ? listed[..bracket] : listed;
                if (IsTargetAlias(listedId))
                    listedId = ResolveAliasTargetId(listedId, resolveAlias, ids);
                if (listedId != null)
                    ids.Add(listedId);
            }

            // edit_table's valign, row_height and clear_cell_padding change every row of the table.
            if (cmdType == CommandType.EditTable && (command.EffectiveVAlign != null || command.RowHeight != null || command.ClearCellPadding == true)
                && command.EditTable is { } tableTarget)
            {
                var tableTargetId = IsTargetAlias(tableTarget) ? ResolveAliasTargetId(tableTarget, resolveAlias, ids) : tableTarget;
                if (tableTargetId != null && structure.AllElements.TryGetValue(tableTargetId, out var tableTargetElement)
                    && Commands.Table.TableHelpers.FindTable(tableTargetElement.Element) is { } editedTable)
                    AddParaIds(Commands.Table.TableHelpers.GetTableRows(editedTable), ids);
            }
            
            // For consolidate_lists, expand to include all paragraphs using source abstractNums
            if (cmdType == CommandType.ConsolidateLists)
            {
                ExpandToConsolidateListTargets(command, structure, ids);
            }
            
            // For remove_content_controls, expand to include all elements containing or affected by SDTs
            if (cmdType == CommandType.RemoveContentControls)
            {
                ExpandToContentControlTargets(structure, ids);
            }
            
            // For edit_lists_where with reassign_to, expand to include all matching paragraphs
            if (cmdType == CommandType.EditListsWhere && command.ReassignTo.HasValue)
            {
                ExpandToEditListsWhereTargets(command, structure, ids);
            }

            // Restarting style-linked numbering materializes the new numId on later
            // paragraphs in the same sequence, so those paragraphs are intentional targets.
            if (cmdType == CommandType.EditListItem && command.RestartNumbering == true
                && command.EditListItem != null)
            {
                var restartTarget = IsTargetAlias(command.EditListItem)
                    ? ResolveAliasTargetId(command.EditListItem, resolveAlias, ids)
                    : command.EditListItem;
                if (restartTarget != null)
                    ExpandToFollowingParagraphTargets(restartTarget, structure, ids);
            }

            // move_image also changes its destination paragraph.
            if (cmdType == CommandType.MoveImage && command.To is { } destination)
            {
                var destinationId = IsTargetAlias(destination)
                    ? ResolveAliasTargetId(destination, resolveAlias, ids)
                    : destination;
                if (destinationId != null) ids.Add(destinationId);
            }

            var targetSpec = command.GetTargetId();
            if (targetSpec == null)
                return;

            // Cell references like "ROW_ID[N]" target their row.
            var bracketIndex = targetSpec.IndexOf('[');
            var rowId = bracketIndex > 0 ? targetSpec[..bracketIndex] : targetSpec;
            if (IsTargetAlias(rowId))
            {
                if (ResolveAliasTargetId(rowId, resolveAlias, ids) is not { } resolved)
                    return;
                rowId = resolved;
            }
            ids.Add(rowId);

            // For table-wide operations (add_column, delete_column, delete_table), expand to include all rows
            if (cmdType == CommandType.AddColumn || cmdType == CommandType.DeleteColumn || cmdType == CommandType.DeleteTable
                || cmdType == CommandType.RedistributeColumns)
            {
                ExpandToAllTableRows(rowId, structure, ids);
            }

            // For vertical merge, expand to include all affected rows
            if (cmdType == CommandType.MergeRows)
            {
                ExpandToMergeRows(rowId, command.Count ?? 2, structure, ids);
            }

            // For row deletion, expand to include rows affected by vertical merge cleanup
            if (cmdType is CommandType.DeleteRow or CommandType.Delete)
            {
                ExpandToAffectedMergeRows(rowId, structure, ids);
            }

            // For table repair commands, expand to include all rows in the table
            // These commands may modify any row's cell properties (spans, merges)
            if (cmdType == CommandType.FixTableGrid || cmdType == CommandType.FixOrphanedMerges)
            {
                ExpandToAllTableRows(rowId, structure, ids);
            }
        }
    }

    /// <summary>Insertion commands that replace a blank template's placeholder paragraph.</summary>
    private static readonly HashSet<CommandType> PlaceholderConsumingCommands =
    [
        CommandType.Add, CommandType.AddParagraph, CommandType.AddHeading,
        CommandType.AddTable, CommandType.AddBulletList, CommandType.AddNumberedList
    ];

    private static string? CapturePlaceholderSnapshot(DocumentStructure structure)
    {
        var placeholderId = structure.TemplatePlaceholderId;
        if (placeholderId != null && structure.AllElements.TryGetValue(placeholderId, out var tuple))
            return tuple.Element.ToString(SaveOptions.DisableFormatting);

        structure.TemplatePlaceholderId = null;
        return null;
    }

    /// <summary>
    /// A command that targets the placeholder (edit "first", style, delete, ...) adopts it as
    /// user content, so it must no longer be removed by a later add.
    /// </summary>
    private void ReleasePlaceholderIfTargeted(Command command, CommandContext context)
    {
        var placeholderId = context.Structure.TemplatePlaceholderId;
        if (placeholderId == null || PlaceholderConsumingCommands.Contains(command.GetCommandType()))
            return;

        var targetSpec = command.GetTargetId();
        if (targetSpec == null)
            return;

        var target = ResolveTargetElement(targetSpec, context);
        if (target != null && target.Attribute(Namespaces.W14 + "paraId")?.Value == placeholderId)
        {
            context.Structure.TemplatePlaceholderId = null;
            _logger.LogDebug("[STAGE] CommandExecutor.Placeholder: {Id} targeted by {Type}; kept as content",
                placeholderId, command.GetCommandType());
        }
    }

    /// <summary>
    /// Any change to the placeholder (for example by a bulk style command) also adopts it.
    /// </summary>
    private static void ReleasePlaceholderIfModified(DocumentStructure structure, string? snapshot)
    {
        var placeholderId = structure.TemplatePlaceholderId;
        if (placeholderId == null)
            return;

        if (snapshot == null ||
            !structure.AllElements.TryGetValue(placeholderId, out var tuple) ||
            tuple.Element.Parent == null ||
            tuple.Element.ToString(SaveOptions.DisableFormatting) != snapshot)
        {
            structure.TemplatePlaceholderId = null;
        }
    }

    /// <summary>
    /// Save-time backstop: rejects table-structure violations and duplicate paragraph IDs that
    /// this batch introduced into a modified part. Oddities already present at batch start never
    /// block unrelated edits.
    /// </summary>
    private static void ValidateStructuralInvariants(DocumentStructure structure, ISet<StructuralViolation> preExisting)
    {
        if (structure.DuplicateParaIds.Count > 0)
        {
            throw new DocuPatchException(
                $"The edit would create duplicate paragraph/row IDs: {string.Join(", ", structure.DuplicateParaIds.Take(5))}",
                "INVALID_STRUCTURE",
                "No changes were saved. This indicates a DocuPatch bug; please report the command that caused it.");
        }

        var dirtyContent = structure.ContentParts()
            .Where(part => structure.DirtyParts.Contains(part.Part))
            .Select(part => part.Content);
        var introduced = StructuralInvariants.Collect(dirtyContent)
            .Where(violation => !preExisting.Contains(violation))
            .ToList();
        if (introduced.Count == 0)
            return;

        throw new DocuPatchException(
            "The edit would produce an invalid structure: " +
            string.Join("; ", introduced.Take(5).Select(violation => violation.Describe())) +
            (introduced.Count > 5 ? $"; and {introduced.Count - 5} more" : ""),
            "INVALID_STRUCTURE",
            "No changes were saved. Word would report the document as corrupt; try a different command " +
            "(for example, edit cell paragraphs by their own IDs rather than the row ID).");
    }

    /// <summary>
    /// Save-time backstop for complex fields that span paragraphs (a table of contents, for one):
    /// deleting or moving only some of their paragraphs leaves an orphan begin, separate, or end,
    /// and Word then shows raw field code text or drops the field. Deleting or moving all of a
    /// field's paragraphs in one batch keeps it whole and is allowed.
    /// </summary>
    private static void ValidateFieldStructure(DocumentStructure structure, ISet<XElement> preExisting)
    {
        var introduced = FieldStructure.CollectOrphans(structure.ContentParts()
                .Where(part => structure.DirtyParts.Contains(part.Part))
                .Select(part => part.Content))
            .Where(orphan => !preExisting.Contains(orphan))
            .ToList();
        if (introduced.Count == 0)
            return;

        throw new DocuPatchException(
            "The edit would break a field that spans several paragraphs (such as a table of contents): " +
            string.Join("; ", introduced.Take(5).Select(FieldStructure.Describe)) + " would be left without its partner",
            "INVALID_STRUCTURE",
            "No changes were saved. Delete or move all of the field's paragraphs, from the one holding its start to " +
            "the one holding its end, in the same batch, or change only text outside the field.");
    }

    private static void AddMarkerTargets(IEnumerable<XElement> markers, HashSet<string> ids)
    {
        foreach (var marker in markers)
        {
            var id = marker.AncestorsAndSelf(Namespaces.W + "p").FirstOrDefault()?.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (id != null) ids.Add(id);
        }
    }

    private static void ExpandToFollowingParagraphTargets(
        string targetId,
        DocumentStructure structure,
        HashSet<string> ids)
    {
        if (!structure.AllElements.TryGetValue(targetId, out var tuple)
            || tuple.Element.Name != Namespaces.W + "p")
        {
            return;
        }

        foreach (var paragraph in tuple.Element.Document?
            .Descendants(Namespaces.W + "p")
            .SkipWhile(paragraph => paragraph != tuple.Element)
            .Skip(1) ?? Enumerable.Empty<XElement>())
        {
            var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (paraId != null)
                ids.Add(paraId);
        }
    }

    private static void ExpandToAllParagraphTargets(DocumentStructure structure, HashSet<string> ids)
    {
        foreach (var (id, tuple) in structure.AllElements)
        {
            if (tuple.Element.Name == Namespaces.W + "p")
                ids.Add(id);
        }
    }

    /// <summary>
    /// Expands target set to include all rows in a table when given a row ID.
    /// This is needed for column operations which modify all rows.
    /// </summary>
    private void ExpandToAllTableRows(string rowId, DocumentStructure structure, HashSet<string> ids)
    {
        if (!structure.AllElements.TryGetValue(rowId, out var tuple))
            return;
            
        var element = tuple.Element;
        if (element.Name.LocalName != "tr")
            return;
            
        if (TableHelpers.FindTable(element) is not { } table)
            return;
            
        // Add all row IDs from this table
        foreach (var row in TableHelpers.GetTableRows(table))
        {
            var paraId = row.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (paraId != null)
            {
                ids.Add(paraId);
            }
        }
    }

    /// <summary>
    /// Expands target set to include all rows affected by a vertical merge.
    /// </summary>
    private void ExpandToMergeRows(string startRowId, int count, DocumentStructure structure, HashSet<string> ids)
    {
        if (!structure.AllElements.TryGetValue(startRowId, out var tuple))
            return;
            
        var element = tuple.Element;
        if (element.Name.LocalName != "tr")
            return;
            
        if (TableHelpers.FindTable(element) is not { } table)
            return;
            
        var rows = TableHelpers.GetTableRows(table);
        var startIndex = rows.IndexOf(element);
        if (startIndex < 0)
            return;
            
        // Add all row IDs that will be affected by the merge
        for (int i = 0; i < count && startIndex + i < rows.Count; i++)
        {
            var paraId = rows[startIndex + i].Attribute(Namespaces.W14 + "paraId")?.Value;
            if (paraId != null)
            {
                ids.Add(paraId);
            }
        }
    }

    /// <summary>
    /// Expands target set to include rows that may be affected by vertical merge cleanup
    /// when deleting a row. If the deleted row is part of a vertical merge, we may need
    /// to modify the restart row (if deleting a continuation) or the next row (if deleting
    /// the restart row).
    /// </summary>
    private void ExpandToAffectedMergeRows(string rowId, DocumentStructure structure, HashSet<string> ids)
    {
        if (!structure.AllElements.TryGetValue(rowId, out var tuple))
            return;
            
        var element = tuple.Element;
        if (element.Name.LocalName != "tr")
            return;
            
        if (TableHelpers.FindTable(element) is not { } table)
            return;
            
        var rows = TableHelpers.GetTableRows(table);
        var rowIndex = rows.IndexOf(element);
        if (rowIndex < 0)
            return;
            
        // Merges are matched by grid column (honoring gridSpan/gridBefore), as the delete_row handler does.
        foreach (var (cell, gridStart, _) in TableHelpers.GetCellGridLayout(element))
        {
            var vMerge = cell.Element(Namespaces.W + "tcPr")?.Element(Namespaces.W + "vMerge");
            if (vMerge == null)
                continue;

            var isRestart = TableHelpers.IsVMergeRestart(vMerge);

            if (isRestart)
            {
                // This row starts a vertical merge - next row may be modified
                if (rowIndex + 1 < rows.Count)
                {
                    var nextParaId = rows[rowIndex + 1].Attribute(Namespaces.W14 + "paraId")?.Value;
                    if (nextParaId != null)
                    {
                        ids.Add(nextParaId);
                    }
                }
            }
            else
            {
                // This is a continuation cell - the restart row may be modified
                for (int r = rowIndex - 1; r >= 0; r--)
                {
                    var aboveRow = rows[r];
                    var (_, aboveCell) = TableHelpers.FindCellAtGridColumn(aboveRow, gridStart);
                    var aboveMerge = aboveCell?.Element(Namespaces.W + "tcPr")?.Element(Namespaces.W + "vMerge");
                    if (TableHelpers.IsVMergeRestart(aboveMerge))
                    {
                        var restartParaId = aboveRow.Attribute(Namespaces.W14 + "paraId")?.Value;
                        if (restartParaId != null)
                        {
                            ids.Add(restartParaId);
                        }
                        break;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Expands target set to include all elements in the affected header or footer part.
    /// This is needed because set_header/set_footer clears existing content.
    /// </summary>
    private void ExpandToHeaderFooterElements(string type, string partType, int? section, DocumentStructure structure, HashSet<string> ids)
    {
        // Determine which section's sectPr to look at. Sections are numbered from the live document,
        // as the handler does: structure.Sections is only rebuilt at save, so it does not yet include
        // a section break added earlier in this batch.
        var body = structure.Document.Descendants(Namespaces.W + "body").First();
        var liveSections = SectionBreaks.AllSectionProperties(body);
        XElement? sectPr;
        if (section.HasValue && section.Value >= 1 && section.Value <= liveSections.Count)
        {
            sectPr = liveSections[section.Value - 1];
        }
        else
        {
            // Final section
            sectPr = body.Element(Namespaces.W + "sectPr");
        }
        
        if (sectPr == null)
            return;

        // Non-final section properties belong to the section-ending paragraph.
        // Changing a reference intentionally changes that paragraph's fingerprint.
        var sectionParagraph = sectPr.Ancestors(Namespaces.W + "p").FirstOrDefault();
        var sectionParagraphId = sectionParagraph?.Attribute(Namespaces.W14 + "paraId")?.Value;
        if (sectionParagraphId != null) ids.Add(sectionParagraphId);
            
        // Find the reference to the header/footer part
        var refElementName = partType == "header" 
            ? Namespaces.W + "headerReference" 
            : Namespaces.W + "footerReference";
            
        var partRef = sectPr.Elements(refElementName)
            .FirstOrDefault(r => r.Attribute(Namespaces.W + "type")?.Value == type);
            
        if (partRef == null)
            return;
            
        var rId = partRef.Attribute(Namespaces.R + "id")?.Value;
        if (rId == null)
            return;
            
        // Find the header/footer document from HeaderFooterParts
        var hfPart = structure.HeaderFooterParts.Values.FirstOrDefault(p => p.RId == rId);
        if (hfPart?.Content?.Root == null)
            return;
            
        // Add all elements with paraId from this part
        foreach (var element in hfPart.Content.Root.Descendants())
        {
            var paraId = element.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (paraId != null)
            {
                ids.Add(paraId);
            }
        }
    }

    /// <summary>
    /// Expands target set to include all paragraphs affected by bulk style operations.
    /// For "all" target or normalize_style, includes all paragraphs (optionally filtered by style).
    /// </summary>
    private static void AddParaIds(IEnumerable<XElement> elements, HashSet<string> ids)
    {
        foreach (var element in elements)
            if (element.Attribute(Namespaces.W14 + "paraId")?.Value is { } id)
                ids.Add(id);
    }

    private void ExpandToBulkStyleTargets(Command command, DocumentStructure structure, HashSet<string> ids,
        Func<string, XElement?>? resolveAlias = null)
    {
        var body = structure.Document?.Root?.Element(Namespaces.W + "body");
        if (body == null) return;

        var filterStyle = command.ChangeStyle ?? command.Style ?? command.NormalizeStyle;
        // The commands accept a display name ("heading 1") as well as an ID; paragraphs carry the ID.
        if (!string.IsNullOrEmpty(filterStyle) && structure.Styles != null
            && Commands.Style.StyleHelpers.FindStyleByIdOrName(structure.Styles, filterStyle) is { } filterStyleElement)
            filterStyle = filterStyleElement.Attribute(Namespaces.W + "styleId")?.Value ?? filterStyle;
        var isAllTarget = command.ClearDirectFormatting?.Equals("all", StringComparison.OrdinalIgnoreCase) == true
                       || command.NormalizeStyle != null || command.ChangeStyle != null;

        if (!isAllTarget) return;

        var paragraphs = body.Descendants(Namespaces.W + "p");
        if (command.ChangeStyle != null && command.InTable != null)
        {
            // Only the paragraphs of the named tables change; everything else stays protected.
            var tables = new List<XElement>();
            foreach (var tableId in command.InTable)
            {
                var element = IsTargetAlias(tableId) ? resolveAlias?.Invoke(tableId)
                    : structure.AllElements.TryGetValue(tableId, out var tuple) ? tuple.Element : null;
                if (element != null && Commands.Table.TableHelpers.FindTable(element) is { } table)
                    tables.Add(table);
            }
            paragraphs = tables.SelectMany(table => table.Descendants(Namespaces.W + "p"));
        }
        else if (command.ChangeStyle != null)
            paragraphs = paragraphs.Concat(structure.ContentParts().Where(part => part.Part != "document")
                .SelectMany(part => part.Content.Descendants(Namespaces.W + "p")));
        foreach (var para in paragraphs)
        {
            var paraId = para.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (paraId == null) continue;

            // Apply style filter if specified
            if (filterStyle != null)
            {
                var currentStyle = StyleDefaults.GetParagraphStyleId(para, structure.Styles);
                if (!currentStyle.Equals(filterStyle, StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            ids.Add(paraId);
        }
    }

    /// <summary>
    /// Expands target set to include all paragraphs that use the source abstractNums
    /// for consolidate_lists command.
    /// </summary>
    private void ExpandToConsolidateListTargets(Command command, DocumentStructure structure, HashSet<string> ids)
    {
        var sourceAbstractNumIds = command.FromAbstractNums;
        if (sourceAbstractNumIds == null || sourceAbstractNumIds.Length == 0)
            return;

        var numbering = structure.Numbering;
        if (numbering?.Root == null)
            return;

        // Build map of source abstractNumIds to their numIds
        var sourceNumIds = new HashSet<int>();
        foreach (var num in numbering.Root.Elements(Namespaces.W + "num"))
        {
            var abstractIdStr = num.Element(Namespaces.W + "abstractNumId")?.Attribute(Namespaces.W + "val")?.Value;
            if (abstractIdStr != null && int.TryParse(abstractIdStr, out var abstractId))
            {
                if (sourceAbstractNumIds.Contains(abstractId))
                {
                    var numIdStr = num.Attribute(Namespaces.W + "numId")?.Value;
                    if (numIdStr != null && int.TryParse(numIdStr, out var numId))
                    {
                        sourceNumIds.Add(numId);
                    }
                }
            }
        }

        // Find all paragraphs using these numIds
        foreach (var (paraId, entry) in structure.AllElements)
        {
            if (entry.Element.Name != Namespaces.W + "p") continue;

            var numIdStr = entry.Element.Element(Namespaces.W + "pPr")?
                .Element(Namespaces.W + "numPr")?
                .Element(Namespaces.W + "numId")?
                .Attribute(Namespaces.W + "val")?.Value;

            if (numIdStr != null && int.TryParse(numIdStr, out var numId))
            {
                if (sourceNumIds.Contains(numId))
                {
                    ids.Add(paraId);
                }
            }
        }
    }

    /// <summary>
    /// Expands target set to include all elements that contain or are affected by content controls (w:sdt).
    /// This includes all paragraphs and table rows that either contain SDT elements or are inside SDT elements.
    /// </summary>
    private void ExpandToContentControlTargets(DocumentStructure structure, HashSet<string> ids)
    {
        // Every content part: body, headers, footers, comments, footnotes, and endnotes.
        foreach (var (_, content) in structure.ContentParts())
        {
            var root = content.Root;
            if (root == null) continue;
            foreach (var sdt in root.Descendants(Namespaces.W + "sdt").ToList())
            {
                // Elements with a paraId that are ancestors or descendants of the SDT
                foreach (var element in sdt.Ancestors().TakeWhile(a => a != root).Concat(sdt.Descendants()))
                {
                    var paraId = element.Attribute(Namespaces.W14 + "paraId")?.Value;
                    if (paraId != null)
                        ids.Add(paraId);
                }
            }
        }
    }

    /// <summary>
    /// Expands target set to include all paragraphs matching the edit_lists_where filter for reassign_to.
    /// </summary>
    private void ExpandToEditListsWhereTargets(Command command, DocumentStructure structure, HashSet<string> ids)
    {
        var numbering = structure.Numbering;
        if (numbering?.Root == null)
            return;

        // Parse the filter from the command
        var filterObj = command.EditListsWhere;
        string? filterStyle = null;
        int? filterAbstractNumId = null;
        string? filterType = null;
        int? filterCurrentIndent = null;

        if (filterObj is System.Text.Json.JsonElement jsonEl && jsonEl.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            if (jsonEl.TryGetProperty("style", out var styleProp))
                filterStyle = styleProp.ValueKind == System.Text.Json.JsonValueKind.String ? styleProp.GetString()
                    : throw new InvalidCommandException("edit_lists_where 'style' must be a string");
            if (jsonEl.TryGetProperty("abstract_num_id", out var absNumProp))
                filterAbstractNumId = absNumProp.ValueKind == System.Text.Json.JsonValueKind.Number && absNumProp.TryGetInt32(out var absNum)
                    ? absNum
                    : throw new InvalidCommandException("edit_lists_where 'abstract_num_id' must be an integer");
            if (jsonEl.TryGetProperty("type", out var typeProp))
                filterType = typeProp.ValueKind == System.Text.Json.JsonValueKind.String ? typeProp.GetString()
                    : throw new InvalidCommandException("edit_lists_where 'type' must be a string");
            if (jsonEl.TryGetProperty("current_indent", out var indentProp))
                filterCurrentIndent = ParseFilterIndentTwips(indentProp);
        }

        // Build map of numId -> abstractNumId
        var numIdToAbstractNum = new Dictionary<int, int>();
        foreach (var num in numbering.Root.Elements(Namespaces.W + "num"))
        {
            var numIdStr = num.Attribute(Namespaces.W + "numId")?.Value;
            var absNumIdStr = num.Element(Namespaces.W + "abstractNumId")?.Attribute(Namespaces.W + "val")?.Value;
            if (numIdStr != null && absNumIdStr != null && 
                int.TryParse(numIdStr, out var numId) && int.TryParse(absNumIdStr, out var absNumId))
            {
                numIdToAbstractNum[numId] = absNumId;
            }
        }

        // Build map of abstractNumId -> isBullet
        var abstractNumIsBullet = new Dictionary<int, bool>();
        foreach (var abstractNum in numbering.Root.Elements(Namespaces.W + "abstractNum"))
        {
            var absNumIdStr = abstractNum.Attribute(Namespaces.W + "abstractNumId")?.Value;
            if (absNumIdStr != null && int.TryParse(absNumIdStr, out var absNumId))
            {
                var lvl0 = abstractNum.Elements(Namespaces.W + "lvl")
                    .FirstOrDefault(l => l.Attribute(Namespaces.W + "ilvl")?.Value == "0");
                var numFmt = lvl0?.Element(Namespaces.W + "numFmt")?.Attribute(Namespaces.W + "val")?.Value;
                abstractNumIsBullet[absNumId] = numFmt == "bullet";
            }
        }

        // Build map of abstractNumId -> level 0 indent
        var abstractNumIndent = new Dictionary<int, int>();
        foreach (var abstractNum in numbering.Root.Elements(Namespaces.W + "abstractNum"))
        {
            var absNumIdStr = abstractNum.Attribute(Namespaces.W + "abstractNumId")?.Value;
            if (absNumIdStr != null && int.TryParse(absNumIdStr, out var absNumId))
            {
                var lvl0 = abstractNum.Elements(Namespaces.W + "lvl")
                    .FirstOrDefault(l => l.Attribute(Namespaces.W + "ilvl")?.Value == "0");
                var ind = lvl0?.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "ind");
                var leftStr = ind?.Attribute(Namespaces.W + "left")?.Value;
                abstractNumIndent[absNumId] = leftStr != null && int.TryParse(leftStr, out var l) ? l : 720;
            }
        }

        // Find all paragraphs matching the filter
        foreach (var (paraId, entry) in structure.AllElements)
        {
            if (entry.Element.Name != Namespaces.W + "p") continue;

            var pPr = entry.Element.Element(Namespaces.W + "pPr");
            var numPr = pPr?.Element(Namespaces.W + "numPr");
            if (numPr == null) continue;

            var numIdStr = numPr.Element(Namespaces.W + "numId")?.Attribute(Namespaces.W + "val")?.Value;
            if (numIdStr == null || !int.TryParse(numIdStr, out var numId) || numId == 0) continue;

            var styleName = pPr?.Element(Namespaces.W + "pStyle")?.Attribute(Namespaces.W + "val")?.Value;

            // Apply filters
            if (filterStyle != null)
            {
                if (!string.Equals(styleName, filterStyle, StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            if (filterAbstractNumId.HasValue)
            {
                if (!numIdToAbstractNum.TryGetValue(numId, out var absNumId) || absNumId != filterAbstractNumId.Value)
                    continue;
            }

            if (filterType != null)
            {
                if (!numIdToAbstractNum.TryGetValue(numId, out var absNumId))
                    continue;
                if (!abstractNumIsBullet.TryGetValue(absNumId, out var isBullet))
                    continue;
                var wantsBullet = filterType.Equals("bullet", StringComparison.OrdinalIgnoreCase);
                if (isBullet != wantsBullet)
                    continue;
            }

            if (filterCurrentIndent.HasValue)
            {
                if (!numIdToAbstractNum.TryGetValue(numId, out var absNumId))
                    continue;
                if (!abstractNumIndent.TryGetValue(absNumId, out var currentIndent))
                    continue;
                if (Math.Abs(currentIndent - filterCurrentIndent.Value) > 20)
                    continue;
            }

            ids.Add(paraId);
        }
    }

    /// <summary>
    /// Parses the edit_lists_where current_indent filter to twips, independent of machine culture.
    /// Accepts the same forms as the list handler: "0.5in", "1.27cm", "12.7mm", "36pt", or raw twips.
    /// </summary>
    internal static int ParseFilterIndentTwips(System.Text.Json.JsonElement value)
    {
        if (value.ValueKind == System.Text.Json.JsonValueKind.Number && value.TryGetInt32(out var rawTwips))
            return rawTwips;
        if (value.ValueKind != System.Text.Json.JsonValueKind.String)
            throw new InvalidCommandException("edit_lists_where 'current_indent' must be a size string", $"Use {WordUnits.LengthSyntax}");

        return WordUnits.ParseTwips(value.GetString(), "edit_lists_where current_indent", allowNegative: true);
    }

    /// <summary>
    /// Routes a command to the appropriate handler based on command type.
    /// </summary>
    private void RouteAndExecute(Command command, CommandContext context, CommandResult result)
    {
        var commandType = command.GetCommandType();
        var originalTargetPart = GetOriginalTargetPart(command, context);

        // A color that names a theme color ("accent1", "text1 lighter 40%") becomes the theme's current hex
        // value plus a theme reference that the color writers add.
        ThemeColors.ResolveCommandColor(command, context.Structure);

        // Centralized element type validation - check before routing to handler
        ValidateTargetElementType(command, commandType, context);

        switch (commandType)
        {
            // Paragraph operations
            case CommandType.Edit:
                _paragraphCommands.Execute(command, context, result);
                if (FormattingCommands.HasFormattingProperties(command))
                {
                    _formattingCommands.ApplyFormattingProperties(command, context, result);
                }
                break;
            case CommandType.Add:
            case CommandType.Delete:
            case CommandType.Move:
            case CommandType.AddHeading:
            case CommandType.AddParagraph:
            case CommandType.AddPlaceholder:
            case CommandType.AddCheckbox:
                _paragraphCommands.Execute(command, context, result);
                break;
            case CommandType.Copy:
                _copyCommands.Execute(command, context, result);
                break;

            // Table operations - route to specialized handlers
            case CommandType.AddTable:
                _tableCreation.Execute(command, context, result);
                break;
            case CommandType.AddRow:
                _tableRow.AddRow(command, context, result);
                break;
            case CommandType.DeleteRow:
                _tableRow.DeleteRow(command, context, result);
                break;
            case CommandType.DeleteTable:
                _tableRow.DeleteTable(command, context, result);
                break;
            case CommandType.MoveRow:
                _tableRow.MoveRow(command, context, result);
                break;
            case CommandType.EditRow:
                _tableRow.EditRow(command, context, result);
                break;
            case CommandType.AddColumn:
                _tableColumn.AddColumn(command, context, result);
                break;
            case CommandType.DeleteColumn:
                _tableColumn.DeleteColumn(command, context, result);
                break;
            case CommandType.EditCell:
                _tableCell.EditCell(command, context, result);
                break;
            case CommandType.MergeCells:
                _tableMerge.MergeCellsHorizontal(command, context, result);
                break;
            case CommandType.MergeRows:
                _tableMerge.MergeCellsVertical(command, context, result);
                break;
            case CommandType.SplitCell:
                _tableMerge.SplitCell(command, context, result);
                break;
            case CommandType.EditTable:
                _tableProperties.EditTableProperties(command, context, result);
                break;
            case CommandType.AddCaption:
                _tableCaption.AddCaption(command, context, result);
                break;
            case CommandType.FixTableGrid:
                _tableRepair.FixTableGrid(command, context, result);
                break;
            case CommandType.FixOrphanedMerges:
                _tableRepair.FixOrphanedMerges(command, context, result);
                break;
            case CommandType.RedistributeColumns:
                _tableRepair.RedistributeColumns(command, context, result);
                break;
            case CommandType.ClearCellMerge:
                _tableRepair.ClearCellMerge(command, context, result);
                break;
            case CommandType.EditGridColumn:
                _tableRepair.EditGridColumn(command, context, result);
                break;

            // List creation operations
            case CommandType.AddBulletList:
                _listCreation.AddBulletList(command, context, result);
                break;
            case CommandType.AddNumberedList:
                _listCreation.AddNumberedList(command, context, result);
                break;

            // List modification operations
            case CommandType.RemoveList:
                _listModification.RemoveList(command, context, result);
                break;
            case CommandType.SetList:
                _listModification.SetList(command, context, result);
                break;
            case CommandType.EditListItem:
                _listModification.EditListItem(command, context, result);
                break;
            case CommandType.EditListLevel:
                _listModification.EditListLevel(command, context, result);
                break;
            case CommandType.MatchListIndent:
                _listModification.MatchListIndent(command, context, result);
                break;
            case CommandType.FixAllListIndents:
                _listModification.FixAllListIndents(command, context, result);
                break;

            // List definition operations
            case CommandType.EditAbstractNum:
                _listDefinition.EditAbstractNum(command, context, result);
                break;
            case CommandType.EditListsWhere:
                _listDefinition.EditListsWhere(command, context, result);
                break;

            // List cleanup operations
            case CommandType.NormalizeListHierarchy:
                _listCleanup.NormalizeListHierarchy(command, context, result);
                break;
            case CommandType.ReassignList:
                _listCleanup.ReassignList(command, context, result);
                break;
            case CommandType.DeleteAbstractNum:
                _listCleanup.DeleteAbstractNum(command, context, result);
                break;
            case CommandType.PruneUnusedLists:
                _listCleanup.PruneUnusedLists(command, context, result);
                break;
            case CommandType.ConsolidateLists:
                _listCleanup.ConsolidateLists(command, context, result);
                break;
            case CommandType.RenumberAbstractNums:
                _listCleanup.RenumberAbstractNums(command, context, result);
                break;
            case CommandType.CreateAbstractNum:
                _listCleanup.CreateAbstractNum(command, context, result);
                break;

            // Header/Footer operations
            case CommandType.SetHeader:
            case CommandType.SetFooter:
            case CommandType.RemoveHeader:
            case CommandType.RemoveFooter:
                _headerFooterCommands.Execute(command, context, result);
                break;

            // Image operations
            case CommandType.AddImage:
            case CommandType.DeleteImage:
            case CommandType.ReplaceImage:
            case CommandType.MoveImage:
                _imageCommands.Execute(command, context, result);
                break;

            // Page break operations
            case CommandType.AddPageBreak:
                _breakCommands.Execute(command, context, result);
                break;

            // Section operations
            case CommandType.AddSectionBreak:
            case CommandType.EditSection:
                _sectionCommands.Execute(command, context, result);
                break;

            // Annotation operations (comments, footnotes, endnotes)
            case CommandType.AddComment:
            case CommandType.AddFootnote:
            case CommandType.AddEndnote:
            case CommandType.DeleteComment:
            case CommandType.DeleteFootnote:
            case CommandType.DeleteEndnote:
            case CommandType.ReplyComment:
            case CommandType.ResolveComment:
                _annotationCommands.Execute(command, context, result);
                break;

            // Bookmark, hyperlink, and field operations
            case CommandType.AddBookmark:
            case CommandType.DeleteBookmark:
            case CommandType.AddHyperlink:
            case CommandType.EditHyperlink:
            case CommandType.DeleteHyperlink:
            case CommandType.AddMath:
            case CommandType.AddField:
            case CommandType.AddToc:
            case CommandType.AddSeq:
            case CommandType.UpdateFields:
                _fieldCommands.Execute(command, context, result);
                break;

            // Document-level operations (metadata, background, watermark)
            case CommandType.SetMetadata:
            case CommandType.SetThemeFonts:
            case CommandType.SetThemeColors:
            case CommandType.SetBackground:
            case CommandType.SetWatermark:
            case CommandType.RemoveWatermark:
            case CommandType.RemoveContentControls:
                _documentCommands.Execute(command, context, result);
                break;

            // Style definition operations
            case CommandType.CreateStyle:
            case CommandType.EditStyle:
            case CommandType.DeleteStyle:
                _styleDefinition.Execute(command, context, result);
                break;

            // Style application operations
            case CommandType.ChangeStyle:
            case CommandType.ConvertStyle:
            case CommandType.MatchStyle:
            case CommandType.ClearDirectFormatting:
            case CommandType.NormalizeStyle:
                _styleApplication.Execute(command, context, result);
                break;

            default:
                throw new InvalidCommandException($"Unknown command type: {commandType}");
        }

        // Mark the correct part as dirty based on where the modified element lives
        MarkAffectedPartDirty(context, result, originalTargetPart);
    }

    private static string? GetOriginalTargetPart(Command command, CommandContext context)
    {
        var targetId = command.GetTargetId();
        if (targetId == "PREV")
        {
            targetId = context.PrevId;
        }

        if (targetId == "first" || targetId == "last")
        {
            return "document";
        }

        var bracketIndex = targetId?.IndexOf('[') ?? -1;
        if (bracketIndex > 0)
        {
            targetId = targetId![..bracketIndex];
        }

        return targetId != null && context.Structure.AllElements.TryGetValue(targetId, out var tuple)
            ? tuple.Part
            : null;
    }

    /// <summary>
    /// Marks the correct part as dirty based on where the modified element resides.
    /// Uses the ModifiedId from the result to look up the part in AllElements.
    /// </summary>
    private void MarkAffectedPartDirty(
        CommandContext context,
        CommandResult result,
        string? originalTargetPart)
    {
        var affectedId = result.ModifiedId ?? result.CreatedId;
        var partName = originalTargetPart ?? "document";

        if (!string.IsNullOrEmpty(affectedId) &&
            context.Structure.AllElements.TryGetValue(affectedId, out var tuple))
        {
            partName = tuple.Part;
        }
        
        _writer.MarkDirty(context.Structure, partName);
    }

    /// <summary>
    /// Validates that the target element has the expected type for this command.
    /// This centralized check prevents corruption from targeting wrong element types.
    /// </summary>
    private void ValidateTargetElementType(Command command, CommandType commandType, CommandContext context)
    {
        ValidateTableRowLayout(command, commandType, context);

        // Only validate if this command type has an expected element type
        if (!ExpectedTargetElementTypes.TryGetValue(commandType, out var expectedType))
            return;

        var targetSpec = command.GetTargetId();
        if (targetSpec == null)
            return;

        // PREV/first/last are validated like explicit IDs: after a table, PREV is the table's
        // first row and "first"/"last" can be a w:tbl, which paragraph handlers would corrupt.
        // If the target does not resolve, let the command handler provide the proper error.
        var element = ResolveTargetElement(targetSpec, context);
        if (element == null)
            return;

        var actualType = element.Name.LocalName;
        if (actualType != expectedType)
        {
            var bracketIndex = targetSpec.IndexOf('[');
            var targetName = bracketIndex > 0 ? targetSpec[..bracketIndex] : targetSpec;
            var resolvedId = element.Attribute(Namespaces.W14 + "paraId")?.Value;
            var displayId = resolvedId != null && resolvedId != targetName ? $"{targetName} ({resolvedId})" : targetName;
            var commandName = GetCommandNameForError(commandType);
            var suggestion = GetSuggestionForMismatch(expectedType, actualType, resolvedId ?? targetName);
            if (targetName is "PREV" or "first" or "last")
                suggestion += $" '{targetName}' resolved to a '{actualType}'; target an explicit {(expectedType == "p" ? "paragraph" : "row")} ID instead.";

            throw new InvalidCommandException(
                $"Cannot execute {commandName} on '{displayId}': element is a '{actualType}', not a '{expectedType}'.",
                suggestion);
        }
    }

    // Commands that enumerate or restructure a table's rows and cells.
    private static readonly HashSet<CommandType> RowStructureCommands =
    [
        CommandType.AddRow, CommandType.MoveRow, CommandType.EditRow, CommandType.EditCell,
        CommandType.SplitCell, CommandType.MergeCells, CommandType.MergeRows, CommandType.AddColumn,
        CommandType.DeleteColumn, CommandType.RedistributeColumns, CommandType.FixTableGrid,
        CommandType.FixOrphanedMerges, CommandType.ClearCellMerge, CommandType.EditGridColumn
    ];

    /// <summary>
    /// Row and column commands address rows that are direct children of w:tbl. Rows wrapped in a
    /// content control or custom XML element (e.g. Word repeating sections) are shown by explore but
    /// would be skipped or misplaced by these commands, so such tables are rejected up front. Deleting a
    /// row or a table looks through the wrappers.
    /// </summary>
    private static void ValidateTableRowLayout(Command command, CommandType commandType, CommandContext context)
    {
        if (!RowStructureCommands.Contains(commandType)) return;
        var targetSpec = command.GetTargetId();
        if (targetSpec == null) return;
        var table = ResolveTargetElement(targetSpec, context)?.AncestorsAndSelf(Namespaces.W + "tbl").FirstOrDefault();
        if (table == null) return;

        var wrappedRows = table.Elements()
            .Where(e => e.Name == Namespaces.W + "sdt" || e.Name == Namespaces.W + "customXml")
            .Any(wrapper => wrapper.Descendants(Namespaces.W + "tr")
                .Any(row => row.Ancestors(Namespaces.W + "tbl").First() == table));
        if (wrappedRows)
            throw new InvalidCommandException(
                $"Cannot execute {GetCommandNameForError(commandType)}: the table has rows inside a content control (for example a repeating section)",
                "Edit the cell paragraphs directly with their paragraph IDs, or remove the content controls first with remove_content_controls");
    }

    /// <summary>
    /// Resolves a command target (explicit ID, ROW_ID[N] cell reference, PREV, first, or last)
    /// to the element the handler will act on, or null when it cannot be resolved.
    /// </summary>
    private static XElement? ResolveTargetElement(string targetSpec, CommandContext context)
    {
        var bracketIndex = targetSpec.IndexOf('[');
        var targetId = bracketIndex > 0 ? targetSpec[..bracketIndex] : targetSpec;

        if (targetId is "PREV" or "first" or "last")
        {
            // PREV names nothing once its element was deleted with nothing before it; the handler
            // decides whether that is the start of the document or an error.
            if (targetId == "PREV" && context.PrevId == null && context.PrevLost != null)
                return null;
            targetId = context.ResolveTargetId(targetId);
            if (targetId is "first" or "last")
            {
                try { return context.GetTargetElement(targetId); }
                catch (DocuPatchException) { return null; }
            }
        }

        return context.Structure.AllElements.TryGetValue(targetId, out var tuple) ? tuple.Element : null;
    }

    private static string GetCommandNameForError(CommandType commandType)
    {
        return commandType switch
        {
            CommandType.Edit => "edit",
            CommandType.AddPageBreak => "add_page_break",
            CommandType.AddSectionBreak => "add_section_break",
            CommandType.AddBookmark => "add_bookmark",
            CommandType.AddHyperlink => "add_hyperlink",
            CommandType.EditHyperlink => "edit_hyperlink",
            CommandType.DeleteHyperlink => "delete_hyperlink",
            CommandType.AddMath => "add_math",
            CommandType.AddField => "add_field",
            CommandType.AddPlaceholder => "add_placeholder",
            CommandType.AddCheckbox => "add_checkbox",
            CommandType.AddComment => "add_comment",
            CommandType.AddFootnote => "add_footnote",
            CommandType.AddEndnote => "add_endnote",
            CommandType.AddImage => "add_image",
            CommandType.MoveImage => "move_image",
            CommandType.DeleteRow => "delete_row",
            CommandType.MoveRow => "move_row",
            CommandType.EditRow => "edit_row",
            CommandType.MergeCells => "merge_cells",
            CommandType.MergeRows => "merge_rows",
            _ => commandType.ToString().ToLowerInvariant()
        };
    }

    private static string GetSuggestionForMismatch(string expected, string actual, string targetId)
    {
        // Paragraph commands targeting table rows
        if (expected == "p" && actual == "tr")
        {
            return $"'{targetId}' is a table row. Use explore(view=\"tables\") or explore(view=\"full\") to see paragraph IDs inside the row's cells, then use {{\"edit\": \"PARA_ID\", \"text\": \"...\"}} to edit cell content.";
        }
        // Table commands targeting paragraphs
        if (expected == "tr" && actual == "p")
        {
            return "This command requires a table row ID. Target a row within a table.";
        }
        return $"This command requires a '{expected}' element, but '{targetId}' is a '{actual}'.";
    }
}

/// <summary>
/// Context passed to command handlers.
/// </summary>
public class CommandContext
{
    public required DocumentStructure Structure { get; init; }
    public required EditSession Session { get; init; }
    public string? PrevId { get; init; }

    /// <summary>
    /// Set while <see cref="PrevId"/> is null because the element PREV named was deleted and nothing
    /// addressable precedes it: "start" when it was the first block of the body, else "gone:ID".
    /// </summary>
    public string? PrevLost { get; init; }
    public string? PrevListItemId { get; init; }

    private InvalidCommandException PrevHasNoTarget() => new(
        "PREV has nothing to refer to: the element it named" +
        (PrevLost?.StartsWith("gone:", StringComparison.Ordinal) == true ? $" ({PrevLost[5..]})" : "") +
        " was deleted earlier in this batch and nothing comes before it",
        "Use an element ID, \"first\", or \"last\" instead of PREV for this command.");
    
    /// <summary>
    /// Tracks direction-aware insertion cursors for sequential add commands.
    /// Key = direction plus original target, Value = last created insertion anchor.
    /// </summary>
    public required Dictionary<string, string> InsertionAnchorOverrides { get; init; }
    
    public required DocumentReader Reader { get; init; }
    public required DocumentWriter Writer { get; init; }
    public required IdRegistry IdRegistry { get; init; }

    /// <summary>
    /// Resolves target ID, handling PREV, first, last tokens.
    /// </summary>
    public string ResolveTargetId(string? targetSpec)
    {
        if (targetSpec == null)
            throw new InvalidCommandException("No target specified");

        if (targetSpec == "PREV")
        {
            if (PrevId == null && PrevLost != null)
                throw PrevHasNoTarget();
            if (PrevId == null)
                return "last";
            return PrevId;
        }

        if (targetSpec == "first" || targetSpec == "last")
            return targetSpec;

        return targetSpec;
    }
    
    /// <summary>
    /// Resolves an insertion target and effective direction. Once a sequence has
    /// created its first element, later elements always insert after the cursor. This
    /// preserves command order for add_after, add_before, and repeated insertion at first.
    /// Returns (resolved target, effective position, cursor key).
    /// </summary>
    public (string ResolvedId, string ResolvedPosition, string? CursorKey) ResolveInsertionTarget(
        string? targetSpec,
        string requestedPosition,
        string cursorScope = "add")
    {
        if (targetSpec == null)
            throw new InvalidCommandException("No target specified");

        if (requestedPosition != "before" && requestedPosition != "after")
            throw new InvalidCommandException("Insertion position must be 'before' or 'after'");

        // Handle PREV token - no override tracking needed
        if (targetSpec == "PREV")
        {
            // The element PREV named was the first thing in the document and is gone: "after PREV"
            // is the start of the document.
            if (PrevId == null && PrevLost == "start" && requestedPosition == "after")
                return ("first", "before", null);
            if (PrevId == null && PrevLost != null)
                throw PrevHasNoTarget();
            var resolved = PrevId ?? "last";
            return (resolved, requestedPosition, null); // PREV updates naturally
        }

        var cursorKey = $"{cursorScope}:{requestedPosition}:{targetSpec}";

        if (InsertionAnchorOverrides.TryGetValue(cursorKey, out var overrideId))
        {
            // The cursor is already in the requested region, so append after it.
            return (overrideId, "after", cursorKey);
        }

        return (targetSpec, requestedPosition, cursorKey);
    }
    
    /// <summary>
    /// Declares <paramref name="element"/> an intended target of the running command, for changes a
    /// handler only discovers while it runs: the element and the rows or cells containing it are no
    /// longer checked for unexpected modification.
    /// </summary>
    public void Unprotect(XElement element)
    {
        foreach (var node in element.AncestorsAndSelf())
        {
            if (node.Attribute(Namespaces.W14 + "paraId")?.Value is not { } id) continue;
            Session.Fingerprints.Remove(id);
            Session.TargetIds.Add(id);
        }
    }

    /// <summary>
    /// Resolves list continuation target, using PrevListItemId for PREV token.
    /// This enables intuitive continue_from: "PREV" behavior for lists.
    /// </summary>
    public string? ResolveListContinuation(string? continueFrom)
    {
        if (continueFrom == null)
            return null;
            
        if (continueFrom == "PREV")
        {
            // Use last list item if available, otherwise fall back to regular PREV
            return PrevListItemId ?? PrevId;
        }
        
        return continueFrom;
    }

    /// <summary>
    /// Gets the target element by ID.
    /// </summary>
    public XElement GetTargetElement(string targetId)
    {
        if (targetId == "first" || targetId == "last")
        {
            var body = Reader.GetBody(Structure);
            var children = body.Elements().Where(e =>
                e.Name == Namespaces.W + "p" || e.Name == Namespaces.W + "tbl").ToList();

            if (targetId == "first")
                return children.FirstOrDefault() ?? throw new InvalidCommandException("Document is empty");
            else
                return children.LastOrDefault() ?? throw new InvalidCommandException("Document is empty");
        }

        var element = Reader.FindByParaId(Structure, targetId);
        // An element removed earlier in this batch (for example a paragraph inside a deleted row) is
        // no longer part of the document; changing it would report success and save nothing.
        if (element == null || element.Document == null)
        {
            throw new ElementNotFoundException(targetId, IdRegistry.GetAllParaIds());
        }
        return element;
    }

    /// <summary>
    /// Removes the empty template placeholder paragraph if present. Called by insertion commands
    /// after adding content to a document created from a template in this batch. This is the
    /// single implementation; the paragraph, list, and table helpers delegate here.
    /// The placeholder is removed only while it is still attached to the body and still empty
    /// (the same test the reader used to detect it); otherwise it is kept as user content.
    /// Returns true when the placeholder was removed.
    /// </summary>
    public bool RemoveTemplatePlaceholder()
    {
        var placeholderId = Structure.TemplatePlaceholderId;
        if (placeholderId == null) return false;

        // Only ever attempt this once per batch.
        Structure.TemplatePlaceholderId = null;

        if (!Structure.AllElements.TryGetValue(placeholderId, out var tuple))
            return false;

        var element = tuple.Element;
        if (element.Parent?.Name != Namespaces.W + "body" ||
            element.Document != Structure.Document ||
            !DocumentReader.IsEmptyPlaceholderParagraph(element))
        {
            return false;
        }

        element.Remove();
        Structure.AllElements.Remove(placeholderId);

        // Exclude it from collateral-damage checks only now that it is actually removed.
        Session.Fingerprints.Remove(placeholderId);
        Session.DeletedIds.Add(placeholderId);
        return true;
    }

    /// <summary>
    /// Declares an intended side effect of the running command on an element outside its declared targets
    /// (for example, a bookmark start Word moves to the paragraph after a deleted row, or a later caption
    /// renumbered by add_caption): the element, its addressable ancestors, and its addressable descendants
    /// are excluded from the collateral-damage check. Call before removing an element.
    /// </summary>
    public void ReleaseFromSafetyCheck(XElement element)
    {
        foreach (var node in element.AncestorsAndSelf().Concat(element.Descendants()))
            if (node.Attribute(Namespaces.W14 + "paraId")?.Value is string id)
                Session.Fingerprints.Remove(id);
    }

    /// <summary>
    /// Gets the part name for an element based on its location in the document structure.
    /// Returns the part name from AllElements if the element is registered, otherwise
    /// determines the part by walking up the ancestor chain to find header/footer roots.
    /// </summary>
    public string GetPartNameForElement(XElement element)
    {
        // First check if the element has a paraId and is registered
        var paraId = element.Attribute(Namespaces.W14 + "paraId")?.Value;
        if (paraId != null && Structure.AllElements.TryGetValue(paraId, out var tuple))
        {
            return tuple.Part;
        }

        // Walk up ancestor chain to find root (hdr, ftr, or document)
        var current = element;
        while (current.Parent != null)
        {
            current = current.Parent;
        }

        // Check if root is a header or footer
        var rootName = current.Name.LocalName;
        if (rootName == "hdr")
        {
            // Find which header this belongs to by checking HeaderFooterParts
            foreach (var part in Structure.HeaderFooterParts.Values)
            {
                if (part.PartType == "header" && part.Content.Root == current)
                    return $"header:{part.RId}";
            }
            throw new InvalidOperationException($"Header element not found in HeaderFooterParts");
        }
        else if (rootName == "ftr")
        {
            // Find which footer this belongs to
            foreach (var part in Structure.HeaderFooterParts.Values)
            {
                if (part.PartType == "footer" && part.Content.Root == current)
                    return $"footer:{part.RId}";
            }
            throw new InvalidOperationException($"Footer element not found in HeaderFooterParts");
        }

        if (current == Structure.Comments?.Root) return "comments";
        if (current == Structure.Footnotes?.Root) return "footnotes";
        if (current == Structure.Endnotes?.Root) return "endnotes";
        return "document";
    }


}
