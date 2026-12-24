using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using DocuPatch.Parsing;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands.Table;

/// <summary>
/// Handles table cell merge and split operations.
/// </summary>
public class TableMergeCommands
{
    private readonly ILogger<TableMergeCommands> _logger;

    public TableMergeCommands(ILogger<TableMergeCommands> logger)
    {
        _logger = logger;
    }

    public void MergeCellsHorizontal(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.MergeCells);
        var row = context.GetTargetElement(targetId);
        // Element type validation handled centrally in CommandExecutor.ValidateTargetElementType

        var startIndex = command.Start ?? 0;
        var count = command.Count ?? 2;

        var cells = TableHelpers.GetRowCells(row);
        if (count < 2 || startIndex < 0 || startIndex > cells.Count - count)
            throw new InvalidCommandException($"Merge range {startIndex} to {startIndex + count - 1} out of bounds");

        foreach (var cell in cells.Skip(startIndex).Take(count))
        {
            if (cell.Element(Namespaces.W + "tcPr")?.Element(Namespaces.W + "vMerge") != null)
                throw new InvalidCommandException("Horizontal merging of vertically merged cells is not supported; split the vertical merge first");
            if (cell.Elements().Any(e => e.Name != Namespaces.W + "tcPr" &&
                e.Name != Namespaces.W + "p" && e.Name != Namespaces.W + "tbl" && e.Name != Namespaces.W + "sdt"))
                throw new InvalidCommandException("Cell contains unsupported block content; merge was not applied");
        }

        var firstCell = cells[startIndex];
        var tcPr = firstCell.Element(Namespaces.W + "tcPr") ?? new XElement(Namespaces.W + "tcPr");
        if (firstCell.Element(Namespaces.W + "tcPr") == null)
            firstCell.AddFirst(tcPr);

        // Calculate total grid span
        int totalSpan = 0;
        int totalWidth = 0;
        var widthType = TableHelpers.GetCellWidthType(firstCell);
        var sameWidthType = true;
        for (int i = 0; i < count; i++)
        {
            var cell = cells[startIndex + i];
            totalSpan += TableHelpers.GetGridSpan(cell);
            totalWidth += TableHelpers.GetCellWidth(cell);
            sameWidthType &= TableHelpers.GetCellWidthType(cell) == widthType;
        }

        // Set gridSpan on first cell
        TableHelpers.SetGridSpan(firstCell, totalSpan);

        // Update width: widths only add up when they share a unit (twips or fiftieths of a percent);
        // otherwise let Word size the merged cell from the grid.
        var tcW = tcPr.Element(Namespaces.W + "tcW");
        if (tcW != null)
        {
            tcW.SetAttributeValue(Namespaces.W + "w", sameWidthType ? totalWidth : 0);
            if (!sameWidthType) tcW.SetAttributeValue(Namespaces.W + "type", "auto");
        }

        // Merge content and remove other cells. Like Word, empty cells contribute nothing: only cells with
        // content are kept (in order), and an empty first cell gives way to the first non-empty cell.
        var contentMerged = 0;
        for (int i = 1; i < count; i++)
        {
            var cellToMerge = cells[startIndex + i];

            if (TableHelpers.IsCellEmpty(cellToMerge))
            {
                RemoveBlocksAndCleanup(cellToMerge, context);
            }
            else
            {
                if (TableHelpers.IsCellEmpty(firstCell))
                    RemoveBlocksAndCleanup(firstCell, context);

                // Move the actual blocks, keeping IDs and lookup references alive.
                var blocks = cellToMerge.Elements().Where(e => e.Name != Namespaces.W + "tcPr").ToList();
                foreach (var block in blocks)
                {
                    if (block.Descendants(Namespaces.W + "t").Any(t => !string.IsNullOrWhiteSpace(t.Value)))
                    {
                        contentMerged++;
                    }
                    block.Remove();
                    firstCell.Add(block);
                }
            }

            TableHelpers.RemoveCell(cellToMerge);
        }

        if (firstCell.Elements().LastOrDefault()?.Name != Namespaces.W + "p")
        {
            var (paraId, textId) = context.IdRegistry.GenerateParaIds();
            var trailingParagraph = new XElement(Namespaces.W + "p",
                new XAttribute(Namespaces.W14 + "paraId", paraId),
                new XAttribute(Namespaces.W14 + "textId", textId));
            firstCell.Add(trailingParagraph);
            context.Structure.AllElements[paraId] = (context.GetPartNameForElement(row), trailingParagraph);
        }

        result.ModifiedId = targetId;
        if (contentMerged > 0)
        {
            result.Details = $"Merged {count} cells at index {startIndex} - appended {contentMerged} paragraph(s) with content";
        }
        else
        {
            result.Details = $"Merged {count} cells starting at index {startIndex}";
        }
        _logger.LogDebug("Merged {Count} cells horizontally in row {RowId}", count, targetId);
    }

    public void MergeCellsVertical(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.MergeRows);
        var startRow = context.GetTargetElement(targetId);
        // Element type validation handled centrally in CommandExecutor.ValidateTargetElementType

        var table = startRow.Parent!;
        var rows = table.Elements(Namespaces.W + "tr").ToList();
        var startRowIndex = rows.IndexOf(startRow);

        // `column` is a grid column (honoring gridSpan and gridBefore), not a physical cell index.
        var columnIndex = command.Column ?? 0;
        var count = command.Count ?? 2;

        if (count < 2)
            throw new InvalidCommandException("merge_rows count must be at least 2");
        if (startRowIndex < 0 || startRowIndex + count > rows.Count)
            throw new InvalidCommandException($"Merge would extend beyond table bounds");

        // Resolve and validate every cell before mutating anything.
        var (_, firstCell) = TableHelpers.FindCellAtGridColumn(rows[startRowIndex], columnIndex);
        if (firstCell == null)
            throw new InvalidCommandException($"No cell at grid column {columnIndex} in row {targetId}");
        var firstLayout = TableHelpers.GetCellGridLayout(rows[startRowIndex]).Single(c => c.Cell == firstCell);

        var continuationCells = new List<XElement>();
        for (int i = 1; i < count; i++)
        {
            var row = rows[startRowIndex + i];
            var rowId = row.Attribute(Namespaces.W14 + "paraId")?.Value ?? "unknown";
            var (_, cell) = TableHelpers.FindCellAtGridColumn(row, columnIndex);
            if (cell == null)
                throw new InvalidCommandException($"Row {rowId} has no cell at grid column {columnIndex}; the merge would be disconnected");
            var layout = TableHelpers.GetCellGridLayout(row).Single(c => c.Cell == cell);
            if (layout.Start != firstLayout.Start || layout.Span != firstLayout.Span)
                throw new InvalidCommandException(
                    $"The cell at grid column {columnIndex} in row {rowId} covers different grid columns than the first row's cell",
                    "Vertically merged cells must have the same horizontal span; adjust merge_cells/split_cell first.");
            continuationCells.Add(cell);
        }

        // An existing vertical merge in this column must lie entirely inside the new one; merging part of it
        // would silently split it.
        var endRowIndex = startRowIndex + count - 1;
        for (var r = startRowIndex; r <= endRowIndex; r++)
        {
            var (first, last) = TableHelpers.GetVerticalMergeExtent(rows, r, firstLayout.Start, firstLayout.Span);
            if (first >= startRowIndex && last <= endRowIndex) continue;
            var unionStart = Math.Min(first, startRowIndex);
            var unionCount = Math.Max(last, endRowIndex) - unionStart + 1;
            var unionRowId = rows[unionStart].Attribute(Namespaces.W14 + "paraId")?.Value ?? "unknown";
            throw new InvalidCommandException(
                $"The cell at grid column {columnIndex} is already vertically merged across rows {first + 1}-{last + 1}, " +
                $"which only partly overlaps the requested rows {startRowIndex + 1}-{endRowIndex + 1}",
                $"Merge the whole region instead: {{\"merge_rows\": \"{unionRowId}\", \"column\": {columnIndex}, \"count\": {unionCount}}}, " +
                "or clear the existing merge first (clear_cell_merge).");
        }

        var partName = context.GetPartNameForElement(startRow);

        // First cell: vMerge="restart"
        OoxmlOrder.Set(TableHelpers.GetOrCreateCellProperties(firstCell),
            new XElement(Namespaces.W + "vMerge", new XAttribute(Namespaces.W + "val", "restart")),
            OoxmlOrder.CellProperties);

        // Like Word, the merged cell keeps the content of every merged cell: continuation content is moved
        // (not deleted) into the restart cell in order, so IDs, annotation references, nested tables,
        // and content controls survive. Empty placeholder paragraphs are dropped.
        var movedCells = 0;
        foreach (var cell in continuationCells)
        {
            // Continuation cells: vMerge (no val = continue)
            OoxmlOrder.Set(TableHelpers.GetOrCreateCellProperties(cell),
                new XElement(Namespaces.W + "vMerge"), OoxmlOrder.CellProperties);

            if (TableHelpers.IsCellEmpty(cell))
                continue;

            if (TableHelpers.IsCellEmpty(firstCell))
                RemoveBlocksAndCleanup(firstCell, context);

            foreach (var block in cell.Elements().Where(e => e.Name != Namespaces.W + "tcPr").ToList())
            {
                block.Remove();
                firstCell.Add(block);
            }
            movedCells++;
        }

        // Every cell must end with a paragraph; a continuation cell keeps one empty paragraph.
        foreach (var cell in continuationCells)
        {
            if (cell.Elements(Namespaces.W + "p").Count() > 1)
            {
                foreach (var extra in cell.Elements(Namespaces.W + "p").Skip(1).ToList())
                {
                    var ids = new List<string>();
                    TableHelpers.CollectParaIds(extra, ids);
                    extra.Remove();
                    foreach (var id in ids)
                    {
                        context.Structure.AllElements.Remove(id);
                        context.Session.DeletedIds.Add(id);
                    }
                }
            }
            TableHelpers.EnsureEndsWithParagraph(cell, context, partName);
        }
        TableHelpers.EnsureEndsWithParagraph(firstCell, context, partName);

        result.ModifiedId = targetId;
        if (movedCells > 0)
        {
            result.Details = $"Merged {count} rows at grid column {columnIndex} - moved content from {movedCells} cell(s) into the merged cell";
        }
        else
        {
            result.Details = $"Merged {count} rows vertically at grid column {columnIndex}";
        }
        _logger.LogDebug("Merged {Count} cells vertically in column {Column}", count, columnIndex);
    }

    /// <summary>Removes all block content of a cell, recording the removed IDs as deleted.</summary>
    private static void RemoveBlocksAndCleanup(XElement cell, CommandContext context)
    {
        foreach (var block in cell.Elements().Where(e => e.Name != Namespaces.W + "tcPr").ToList())
        {
            var ids = new List<string>();
            TableHelpers.CollectParaIds(block, ids);
            block.Remove();
            foreach (var id in ids)
            {
                context.Structure.AllElements.Remove(id);
                context.Session.DeletedIds.Add(id);
            }
        }
    }

    public void SplitCell(Command command, CommandContext context, CommandResult result)
    {
        var cellRef = command.SplitCell!;
        var (rowId, cellIndex) = TableHelpers.ParseCellReference(cellRef, context);

        var row = context.GetTargetElement(rowId);
        // Element type validation: SplitCell uses cell reference format, row validation happens via ParseCellReference

        var cells = TableHelpers.GetRowCells(row);
        if (cellIndex < 0 || cellIndex >= cells.Count)
            throw new InvalidCommandException($"Cell index {cellIndex} out of range");

        var cell = cells[cellIndex];
        // Splitting one row of a vertically merged cell would leave the other rows' cells spanning the old
        // columns, breaking the merge geometry (Word then cannot address the rows).
        if (TableHelpers.GetVMerge(cell) != null)
            throw new InvalidCommandException(
                $"Cell {cellRef} is part of a vertically merged cell; splitting it would break the merge",
                "Clear the vertical merge first (clear_cell_merge on the cell), split the cells of each row, then merge_rows again if needed.");
        var tcPr = cell.Element(Namespaces.W + "tcPr");
        var currentSpan = TableHelpers.GetGridSpan(cell);
        var splitCount = command.Count ?? 2;

        if (splitCount < 2)
            throw new InvalidCommandException("split_cell count must be at least 2");
        if (currentSpan < splitCount)
            throw new InvalidCommandException($"Cannot split cell with gridSpan {currentSpan} into {splitCount} cells");

        var cellWidth = TableHelpers.GetCellWidth(cell);
        var newWidth = cellWidth / splitCount;
        // New cells keep the original's unit, so a percentage width splits into percentages.
        var widthType = TableHelpers.GetCellWidthType(cell);

        // Calculate how many grid columns each resulting cell should span
        var spanPerCell = currentSpan / splitCount;
        var extraSpan = currentSpan % splitCount; // Remainder goes to first cell

        // Set span on original cell (first cell gets any remainder)
        var firstCellSpan = spanPerCell + extraSpan;
        if (firstCellSpan > 1)
        {
            TableHelpers.SetGridSpan(cell, firstCellSpan);
        }
        else
        {
            tcPr?.Element(Namespaces.W + "gridSpan")?.Remove();
        }

        // Set new width
        if (tcPr != null)
        {
            var tcW = tcPr.Element(Namespaces.W + "tcW");
            if (tcW != null)
            {
                tcW.SetAttributeValue(Namespaces.W + "w", newWidth);
            }
        }

        // Create new cells (each gets spanPerCell grid columns)
        for (int i = 1; i < splitCount; i++)
        {
            var newCell = TableHelpers.CreateTableCell("", context, null, command);
            var newTcPr = newCell.Element(Namespaces.W + "tcPr");
            if (newTcPr != null)
            {
                OoxmlOrder.Set(newTcPr, new XElement(Namespaces.W + "tcW",
                    new XAttribute(Namespaces.W + "w", newWidth),
                    new XAttribute(Namespaces.W + "type", widthType)), OoxmlOrder.CellProperties);

                // Set grid span if each new cell spans multiple grid columns
                if (spanPerCell > 1)
                {
                    TableHelpers.SetGridSpan(newCell, spanPerCell);
                }
            }

            cell.AddAfterSelf(newCell);
            TableHelpers.RegisterTableElements(newCell, context.Structure, context);
        }

        result.ModifiedId = rowId;
        result.Details = $"Split cell {cellRef} into {splitCount} cells";
        _logger.LogDebug("Split cell {CellRef} into {Count} cells", cellRef, splitCount);
    }
}
