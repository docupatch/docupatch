using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using DocuPatch.Parsing;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands.Table;

/// <summary>
/// Handles table row operations: add, delete, move, edit properties.
/// </summary>
public class TableRowCommands
{
    private readonly ILogger<TableRowCommands> _logger;

    public TableRowCommands(ILogger<TableRowCommands> logger)
    {
        _logger = logger;
    }

    public void AddRow(Command command, CommandContext context, CommandResult result)
    {
        var requestedPosition = command.AddRowBefore != null ? "before" : "after";
        var (targetId, resolvedPosition, cursorKey) = context.ResolveInsertionTarget(
            command.AddRow ?? command.AddRowBefore,
            requestedPosition,
            "add-row");
        var referenceRow = context.GetTargetElement(targetId);
        // Element type validation handled centrally in CommandExecutor.ValidateTargetElementType

        var table = referenceRow.Parent;
        if (table == null || table.Name.LocalName != "tbl")
            throw new InvalidCommandException($"Row {targetId} is not in a table");

        // Get cell contents
        var cells = command.Cells ?? Array.Empty<string>();
        if (Array.FindIndex(cells, cell => cell == null) is var nullCell and >= 0)
            throw new InvalidCommandException($"Row cell [{nullCell}] must be text, not null",
                "Use \"\" for an empty cell.");

        // Clone structure from reference row
        var refCells = TableHelpers.GetRowCells(referenceRow);
        // Values address physical cells; a merged cell is still one cell.
        var colCount = refCells.Count;
        if (cells.Length > colCount)
            throw new InvalidCommandException($"Expected at most {colCount} cell values for this row's merged-cell layout");

        var newRow = CreateTableRow(cells.ToList(), colCount, context, false, command, context.GetPartNameForElement(referenceRow));

        // Like Word's Insert Row Above/Below, the new row is a formatted copy of the anchor row:
        // its row properties (height, can't-split, header-row repeat, omitted edge columns),
        // row-level table property exceptions, each cell's properties (width, span, borders,
        // shading, margins, alignment), and each cell's first-paragraph and first-run formatting.
        if (TableHelpers.CopyRowProperties(referenceRow) is { } rowProperties)
            newRow.AddFirst(rowProperties);
        if (TableHelpers.CopyRowTablePropertyExceptions(referenceRow) is { } exceptions)
            newRow.AddFirst(exceptions);

        var newCells = TableHelpers.GetRowCells(newRow);
        for (int i = 0; i < Math.Min(refCells.Count, newCells.Count); i++)
        {
            if (TableHelpers.CopyCellProperties(refCells[i]) is { } cellProperties)
                newCells[i].Element(Namespaces.W + "tcPr")!.ReplaceWith(cellProperties);
            TableHelpers.InheritCellParagraphFormatting(refCells[i], newCells[i]);
        }

        // A row inserted inside a vertically merged region must continue that merge, otherwise
        // it splits the merged cell in two. The row below the insertion point tells us which grid
        // columns are merged across the insertion boundary.
        var rowBelow = resolvedPosition == "before"
            ? referenceRow
            : referenceRow.ElementsAfterSelf(Namespaces.W + "tr").FirstOrDefault();
        var continuedMerges = 0;
        if (rowBelow != null)
        {
            var newLayout = TableHelpers.GetCellGridLayout(newRow);
            foreach (var (belowCell, start, span) in TableHelpers.GetCellGridLayout(rowBelow))
            {
                if (!TableHelpers.IsVMergeContinuation(TableHelpers.GetVMerge(belowCell))) continue;
                var match = newLayout.FindIndex(c => c.Start == start && c.Span == span);
                if (match < 0)
                    throw new InvalidCommandException(
                        "The new row would split a vertically merged cell whose columns do not line up with the anchor row's cells",
                        "Anchor the new row on a row inside the merged region, or insert it outside the merge.");
                if (match < cells.Length && !string.IsNullOrEmpty(cells[match]))
                    throw new InvalidCommandException(
                        $"Cell {match} of the new row falls inside a vertically merged cell; its supplied value would be hidden",
                        "Leave that cell value empty, or insert the row outside the merged region.");
                OoxmlOrder.Set(TableHelpers.GetOrCreateCellProperties(newLayout[match].Cell),
                    new XElement(Namespaces.W + "vMerge"), OoxmlOrder.CellProperties);
                continuedMerges++;
            }
        }

        // Insert row
        if (resolvedPosition == "before")
            referenceRow.AddBeforeSelf(newRow);
        else
            referenceRow.AddAfterSelf(newRow);

        // Register new elements
        TableHelpers.RegisterTableElements(newRow, context.Structure, context);

        var newRowId = newRow.Attribute(Namespaces.W14 + "paraId")?.Value;
        result.CreatedId = newRowId;
        result.InsertionTargetId = cursorKey;
        var details = new List<string> { $"Added row {resolvedPosition} {targetId}, copying its formatting" };
        if (continuedMerges > 0)
            details.Add($"continues {continuedMerges} vertically merged cell(s)");
        if (referenceRow.Element(Namespaces.W + "trPr")?.Element(Namespaces.W + "tblHeader") != null)
            details.Add("the anchor is a header row, so the new row is a header row too (repeats on each page, header " +
                        "formatting); to add a data row, anchor on a data row instead");
        result.Details = string.Join(" - ", details);
        _logger.LogDebug("Added table row {NewRowId} {Position} {RefRowId}", newRowId, resolvedPosition, targetId);
    }

    public void DeleteRow(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.DeleteRow);
        // Element type validation handled centrally in CommandExecutor.ValidateTargetElementType
        DeleteRow(context.GetTargetElement(targetId), targetId, context, result);
    }

    internal void DeleteRow(XElement row, string targetId, CommandContext context, CommandResult result)
    {
        // The row may sit in a content control inside the table.
        var table = TableHelpers.FindTable(row)
            ?? throw new InvalidCommandException($"Row {targetId} is not in a table");

        // Capture row content before deletion for diff display
        var cellContents = new List<string>();
        foreach (var cell in TableHelpers.GetRowCells(row))
        {
            var cellText = string.Join(" ", cell.Descendants(Namespaces.W + "t").Select(t => t.Value));
            if (!string.IsNullOrWhiteSpace(cellText))
                cellContents.Add(cellText);
        }
        result.Before = cellContents.Count > 0 ? $"[{string.Join(" | ", cellContents)}]" : "[empty row]";
        result.ChangeType = Models.ChangeType.Deleted;
        result.ElementType = "row";

        var rows = TableHelpers.GetTableRows(table);
        var rowIndex = rows.IndexOf(row);

        // Handle vertical merge transfers - returns count of content transfers
        var mergeTransfers = HandleVerticalMergeOnRowDelete(row, rows, rowIndex, context);

        // Ranges crossing the row move to its edge; comments and notes anchored only in it go with it.
        var annotationChanges = AnnotationCleanup.PrepareRemoval([row], context);

        // Collect IDs to remove from registry (content moved to the next row keeps its IDs)
        var idsToRemove = new List<string>();
        TableHelpers.CollectParaIds(row, idsToRemove);

        // Remove the row, a content control it leaves empty, and its links and images
        var releaseRelationships = TableHelpers.PrepareRelationshipRelease(row, context);
        var wrapper = row.Parent;
        row.Remove();
        CommandHelpers.RemoveEmptyContentControls(wrapper);
        releaseRelationships();

        // Remove from registry
        foreach (var id in idsToRemove)
        {
            context.Structure.AllElements.Remove(id);
            context.Session.DeletedIds.Add(id);
        }

        // Check if table is empty
        var tableRemoved = false;
        if (TableHelpers.GetTableRows(table).Count == 0)
        {
            TableHelpers.RemoveTableAndCleanup(table, context);
            tableRemoved = true;
            _logger.LogDebug("Removed empty table");
        }

        result.DeletedId = targetId;
        
        // Build details with merge transfer info
        var details = new List<string> { $"Deleted row {targetId}" };
        if (mergeTransfers > 0)
        {
            details.Add($"transferred {mergeTransfers} merged cell content(s) to next row");
        }
        if (annotationChanges != null)
        {
            details.Add(annotationChanges);
        }
        if (tableRemoved)
        {
            details.Add("removed empty table");
        }
        result.Details = string.Join(" - ", details);
        
        _logger.LogDebug("Deleted table row {RowId}", targetId);
    }

    public void DeleteTable(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.DeleteTable);
        var element = context.GetTargetElement(targetId);

        // The element can be a row or a paragraph inside a table
        var table = TableHelpers.FindTable(element)
            ?? throw new InvalidCommandException(
                $"Element {targetId} is not in a table",
                "Provide the ID of any row or paragraph inside the table to delete");
        DeleteTable(table, targetId, context, result);
    }

    internal void DeleteTable(XElement table, string targetId, CommandContext context, CommandResult result)
    {
        // Capture table summary before deletion
        var rows = TableHelpers.GetTableRows(table);
        var colCount = table.Element(Namespaces.W + "tblGrid")?.Elements(Namespaces.W + "gridCol").Count() ?? 0;
        result.Before = $"[table: {rows.Count} rows × {colCount} columns]";
        result.ChangeType = Models.ChangeType.Deleted;
        result.ElementType = "table";

        // Remove the table, its IDs, and keep a containing cell/header/footer ending in a paragraph
        var annotationChanges = TableHelpers.RemoveTableAndCleanup(table, context);

        result.DeletedId = targetId;
        result.Details = $"Deleted table ({rows.Count} rows × {colCount} columns)" +
            (annotationChanges != null ? $" - {annotationChanges}" : "");
        _logger.LogDebug("Deleted table with {RowCount} rows via {TargetId}", rows.Count, targetId);
    }

    public void MoveRow(Command command, CommandContext context, CommandResult result)
    {
        var sourceId = context.ResolveTargetId(command.MoveRow);
        var row = context.GetTargetElement(sourceId);
        // Element type validation handled centrally in CommandExecutor.ValidateTargetElementType

        var table = row.Parent;
        var requestedDestId = command.After ?? command.Before;
        if (requestedDestId == null)
            throw new InvalidCommandException("MoveRow requires 'after' or 'before' destination");

        var requestedPosition = command.Before != null ? "before" : "after";
        var (destId, resolvedPosition, cursorKey) = context.ResolveInsertionTarget(
            requestedDestId,
            requestedPosition,
            "move-row");

        var destRow = context.GetTargetElement(destId);
        if (destRow.Parent != table)
            throw new InvalidCommandException("Cannot move row to different table");

        // Moving rows into or out of vertically merged regions would break the restart/continue chains.
        if (TableHelpers.GetRowCells(row).Any(cell => TableHelpers.GetVMerge(cell) != null))
            throw new InvalidCommandException(
                $"Row {sourceId} is part of a vertically merged cell; moving it would break the merge",
                "Clear the vertical merge first (clear_cell_merge), then move the row.");
        if (destRow != row)
        {
            var rowBelow = resolvedPosition == "before"
                ? destRow
                : destRow.ElementsAfterSelf(Namespaces.W + "tr").FirstOrDefault(r => r != row);
            if (rowBelow != null && TableHelpers.GetRowCells(rowBelow)
                    .Any(cell => TableHelpers.IsVMergeContinuation(TableHelpers.GetVMerge(cell))))
                throw new InvalidCommandException(
                    "The destination is inside a vertically merged cell; moving a row there would split the merge",
                    "Choose a destination outside the merged region, or clear the merge first.");
        }

        // A row moved next to itself stays where it is. This is also what a repeated move resolves
        // to, because the destination's cursor already points at the row.
        if (destRow != row)
        {
            row.Remove();
            if (resolvedPosition == "before")
                destRow.AddBeforeSelf(row);
            else
                destRow.AddAfterSelf(row);
        }

        result.ModifiedId = sourceId;
        result.InsertionTargetId = cursorKey;
        result.Details = destRow != row ? $"Moved row {sourceId}" : $"Row {sourceId} is already in that position";
        _logger.LogDebug("Moved row {RowId}", sourceId);
    }

    public void EditRow(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.EditRow);
        var row = context.GetTargetElement(targetId);
        // Element type validation handled centrally in CommandExecutor.ValidateTargetElementType

        // Validate before mutating so an invalid value leaves the row untouched.
        int? heightTwips = command.Height != null ? TableHelpers.ParseTwips(command.Height, "row height") : null;
        var heightRule = TableHelpers.ParseHeightRule(command.HeightRule);
        var vAlign = command.EffectiveVAlign != null ? TableHelpers.ParseCellVerticalAlignment(command.EffectiveVAlign) : null;
        var fill = command.Shading != null ? TableHelpers.ParseShadingFill(command.Shading) : null;

        // trPr follows any tblPrEx (CT_Row order)
        var trPr = TableHelpers.GetOrCreateRowProperties(row);

        // Row height
        if (heightTwips.HasValue)
        {
            OoxmlOrder.Set(trPr, new XElement(Namespaces.W + "trHeight",
                new XAttribute(Namespaces.W + "val", heightTwips.Value),
                new XAttribute(Namespaces.W + "hRule", heightRule)), OoxmlOrder.RowProperties);
        }

        // Header row
        if (command.Header.HasValue)
        {
            trPr.Element(Namespaces.W + "tblHeader")?.Remove();
            if (command.Header.Value)
            {
                OoxmlOrder.Insert(trPr, new XElement(Namespaces.W + "tblHeader"), OoxmlOrder.RowProperties);
            }
        }

        // Can't split across pages
        if (command.CantSplit.HasValue)
        {
            trPr.Element(Namespaces.W + "cantSplit")?.Remove();
            if (command.CantSplit.Value)
            {
                OoxmlOrder.Insert(trPr, new XElement(Namespaces.W + "cantSplit"), OoxmlOrder.RowProperties);
            }
        }

        // Cell properties for every cell in the row
        var cellCount = 0;
        if (vAlign != null || fill != null)
        {
            foreach (var cell in TableHelpers.GetRowCells(row))
            {
                var tcPr = TableHelpers.GetOrCreateCellProperties(cell);
                if (vAlign != null) TableHelpers.SetCellVerticalAlignment(tcPr, vAlign);
                if (fill != null) TableHelpers.SetCellShading(tcPr, fill);
                cellCount++;
            }
        }

        result.ModifiedId = targetId;
        result.Details = $"Edited row properties for {targetId}" +
            (cellCount > 0 ? $"; set {(vAlign != null && fill != null ? "vertical alignment and shading" : vAlign != null ? "vertical alignment" : "shading")} on its {cellCount} cell(s)" : "");
        _logger.LogDebug("Edited row properties for {RowId}", targetId);
    }

    /// <summary>
    /// Handles vertical merge adjustments when a row is deleted. Continuation cells are recognized
    /// whether they omit w:val or spell out w:val="continue", and cells are matched by grid column
    /// (honoring gridSpan and gridBefore) rather than by physical cell index.
    /// Returns the count of content transfers made.
    /// </summary>
    private int HandleVerticalMergeOnRowDelete(XElement row, List<XElement> rows, int rowIndex, CommandContext context)
    {
        var transferCount = 0;

        XElement? CellAt(int r, int start, int span)
        {
            if (r < 0 || r >= rows.Count) return null;
            var match = TableHelpers.GetCellGridLayout(rows[r]).FirstOrDefault(c => c.Start == start && c.Span == span);
            return match.Cell;
        }

        foreach (var (cell, start, span) in TableHelpers.GetCellGridLayout(row))
        {
            var vMerge = TableHelpers.GetVMerge(cell);
            if (vMerge == null) continue;

            if (TableHelpers.IsVMergeRestart(vMerge))
            {
                // This row starts a vertical merge - hand the merged content to the next row.
                var nextCell = CellAt(rowIndex + 1, start, span);
                var nextVMerge = TableHelpers.GetVMerge(nextCell);
                if (nextCell == null || !TableHelpers.IsVMergeContinuation(nextVMerge)) continue;

                var hasMoreContinuations = TableHelpers.IsVMergeContinuation(TableHelpers.GetVMerge(CellAt(rowIndex + 2, start, span)));
                if (hasMoreContinuations)
                    nextVMerge!.SetAttributeValue(Namespaces.W + "val", "restart"); // Next row becomes the new start
                else
                    nextVMerge!.Remove(); // Only one continuation left - remove merge entirely

                if (TransferCellContent(cell, nextCell, context))
                    transferCount++;
            }
            else
            {
                // This is a continuation cell - find the restart above it through the continuation chain.
                var restartRowIndex = -1;
                for (var r = rowIndex - 1; r >= 0; r--)
                {
                    var aboveMerge = TableHelpers.GetVMerge(CellAt(r, start, span));
                    if (TableHelpers.IsVMergeRestart(aboveMerge)) { restartRowIndex = r; break; }
                    if (!TableHelpers.IsVMergeContinuation(aboveMerge)) break;
                }
                if (restartRowIndex < 0) continue;

                var hasOtherContinuations = rowIndex - restartRowIndex > 1 ||
                    TableHelpers.IsVMergeContinuation(TableHelpers.GetVMerge(CellAt(rowIndex + 1, start, span)));
                if (!hasOtherContinuations)
                {
                    // This was the only continuation - remove vMerge from restart row
                    TableHelpers.GetVMerge(CellAt(restartRowIndex, start, span))?.Remove();
                    _logger.LogDebug("Removed orphaned vMerge from restart cell at row index {Index}, grid column {Col}",
                        restartRowIndex, start);
                }
            }
        }

        return transferCount;
    }

    /// <summary>
    /// Moves the block content of a deleted restart cell into the cell that takes over the merge,
    /// preserving order, IDs, nested tables, and content controls. Empty placeholder paragraphs in the
    /// receiving cell are replaced. Returns whether any content was transferred.
    /// </summary>
    private static bool TransferCellContent(XElement source, XElement destination, CommandContext context)
    {
        if (TableHelpers.IsCellEmpty(source)) return false;

        var blocks = source.Elements().Where(e => e.Name != Namespaces.W + "tcPr").ToList();
        if (TableHelpers.IsCellEmpty(destination))
        {
            foreach (var placeholder in destination.Elements(Namespaces.W + "p").ToList())
            {
                var ids = new List<string>();
                TableHelpers.CollectParaIds(placeholder, ids);
                placeholder.Remove();
                foreach (var id in ids)
                {
                    context.Structure.AllElements.Remove(id);
                    context.Session.DeletedIds.Add(id);
                }
            }
        }

        var anchor = destination.Elements().FirstOrDefault(e => e.Name != Namespaces.W + "tcPr");
        foreach (var block in blocks)
        {
            block.Remove();
            if (anchor != null) anchor.AddBeforeSelf(block);
            else destination.Add(block);
        }

        TableHelpers.EnsureEndsWithParagraph(destination, context,
            context.GetPartNameForElement(destination.Ancestors(Namespaces.W + "tr").First()));
        return true;
    }

    private XElement CreateTableRow(List<string> cellContents, int expectedColCount, CommandContext context, bool isHeader, Command? command = null,
        string partUri = "document")
    {
        var (paraId, textId) = context.IdRegistry.GenerateParaIds();

        var row = new XElement(Namespaces.W + "tr",
            new XAttribute(Namespaces.W14 + "paraId", paraId),
            new XAttribute(Namespaces.W14 + "textId", textId));

        // Add row properties if header
        if (isHeader)
        {
            row.Add(new XElement(Namespaces.W + "trPr",
                new XElement(Namespaces.W + "tblHeader")));
        }

        // Create cells
        for (int i = 0; i < expectedColCount; i++)
        {
            var content = i < cellContents.Count ? cellContents[i] : "";
            var cell = TableHelpers.CreateTableCell(content, context, null, command, partUri);
            row.Add(cell);
        }

        return row;
    }
}
