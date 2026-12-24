using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands.Table;

/// <summary>
/// Handles table column operations: add and delete columns.
/// </summary>
public class TableColumnCommands
{
    private readonly ILogger<TableColumnCommands> _logger;

    public TableColumnCommands(ILogger<TableColumnCommands> logger)
    {
        _logger = logger;
    }

    public void AddColumn(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.AddColumn);
        var refElement = context.GetTargetElement(targetId);

        // Find the table
        XElement table;
        if (refElement.Name.LocalName == "tr")
        {
            table = refElement.Parent!;
        }
        else
        {
            // Walk up to find table
            table = refElement.Ancestors(Namespaces.W + "tbl").FirstOrDefault()
                ?? throw new InvalidCommandException($"Element {targetId} is not in a table");
        }

        var afterIndex = command.Index ?? -1; // -1 means append at end
        var headerText = CommandHelpers.GetTextAsString(command.Text);
        
        // Get cells array if provided (for populating all rows)
        string[]? cellsArray = null;
        if (command.Cells != null)
        {
            cellsArray = command.Cells;
        }

        var grid = TableHelpers.RequireGrid(table, targetId);
        var gridCols = grid.Elements(Namespaces.W + "gridCol").ToList();
        var rows = table.Elements(Namespaces.W + "tr").ToList();
        if (afterIndex < -1 || afterIndex >= gridCols.Count)
            throw new InvalidCommandException($"Column index must be -1 (append) or 0-{gridCols.Count - 1}");
        if (cellsArray?.Length > rows.Count)
            throw new InvalidCommandException($"Expected at most {rows.Count} column values, one per row");
        if (cellsArray != null && command.Text != null)
            throw new InvalidCommandException("Specify cells or text for a new column, not both");

        // Determine insert position
        int insertGridIndex = afterIndex >= 0 ? afterIndex + 1 : gridCols.Count;

        // Plan every row before mutating so a rejected row leaves the table untouched.
        var plans = new List<(XElement Row, string Content, string Action, XElement? Cell)>();
        for (int rowIdx = 0; rowIdx < rows.Count; rowIdx++)
        {
            var row = rows[rowIdx];
            // Priority: cells array > text (header only) > empty
            string content;
            if (cellsArray != null && rowIdx < cellsArray.Length)
            {
                content = cellsArray[rowIdx];
            }
            else if (rowIdx == 0)
            {
                content = headerText;
            }
            else
            {
                content = "";
            }
            var rowCells = TableHelpers.GetRowCells(row);
            var gridBefore = TableHelpers.GetGridBefore(row);
            var cellsEnd = gridBefore + rowCells.Sum(TableHelpers.GetGridSpan);

            // Inserting strictly inside the row's omitted leading or trailing grid columns widens that gap.
            if (insertGridIndex < gridBefore || insertGridIndex > cellsEnd)
            {
                if (!string.IsNullOrEmpty(content))
                    throw new InvalidCommandException($"Column insertion falls inside the omitted grid columns of row {rowIdx}; its supplied value would be lost",
                        "Leave that row's column value empty.");
                plans.Add((row, content, insertGridIndex < gridBefore ? "gridBefore" : "gridAfter", null));
                continue;
            }

            int actualCellIndex = TableHelpers.FindCellIndexForGridColumn(rowCells, insertGridIndex, gridBefore);
            if (actualCellIndex < rowCells.Count)
            {
                var targetCell = rowCells[actualCellIndex];
                var span = TableHelpers.GetGridSpan(targetCell);

                if (span > 1 && TableHelpers.IsInsertWithinSpan(rowCells, actualCellIndex, insertGridIndex, gridBefore))
                {
                    if (!string.IsNullOrEmpty(content))
                        throw new InvalidCommandException($"Column insertion falls inside a merged cell in row {rowIdx}; its supplied value would be lost",
                            "Split the cell first or leave that row's column value empty.");
                    plans.Add((row, content, "expand", targetCell));
                }
                else
                {
                    plans.Add((row, content, "before", targetCell));
                }
            }
            else
            {
                plans.Add((row, content, "append", null));
            }
        }

        // Add new gridCol
        var refWidth = gridCols.FirstOrDefault()?.Attribute(Namespaces.W + "w")?.Value ?? "1440";
        var newGridCol = new XElement(Namespaces.W + "gridCol",
            new XAttribute(Namespaces.W + "w", refWidth));

        if (insertGridIndex < gridCols.Count)
            gridCols[insertGridIndex].AddBeforeSelf(newGridCol);
        else
            grid.Add(newGridCol);

        // Add cell to each row
        var spansExpanded = 0;
        var cellsAdded = 0;
        foreach (var (row, content, action, targetCell) in plans)
        {
            switch (action)
            {
                case "gridBefore":
                case "gridAfter":
                    TableHelpers.SetRowGridOffset(row, action,
                        (action == "gridBefore" ? TableHelpers.GetGridBefore(row) : TableHelpers.GetGridAfter(row)) + 1);
                    spansExpanded++;
                    break;
                case "expand":
                    TableHelpers.SetGridSpan(targetCell!, TableHelpers.GetGridSpan(targetCell!) + 1);
                    spansExpanded++;
                    break;
                default:
                    var newCell = TableHelpers.CreateTableCell(content, context, null, command, context.GetPartNameForElement(refElement));
                    // Like Word's Insert Column Right, the new cell takes its left neighbor's borders,
                    // shading and paragraph formatting (Word leaves no-wrap, margins and vertical
                    // alignment behind). A row whose first cell is the insertion point copies the cell
                    // to the right instead.
                    var neighbor = action == "before"
                        ? targetCell!.ElementsBeforeSelf(Namespaces.W + "tc").LastOrDefault() ?? targetCell
                        : TableHelpers.GetRowCells(row).LastOrDefault();
                    if (neighbor != null)
                    {
                        var neighborProperties = neighbor.Element(Namespaces.W + "tcPr");
                        var newProperties = newCell.Element(Namespaces.W + "tcPr")!;
                        foreach (var name in new[] { "tcBorders", "shd" })
                            if (TableHelpers.CopyPropertiesExcept(neighborProperties?.Element(Namespaces.W + name)) is { } copied)
                                OoxmlOrder.Set(newProperties, copied, OoxmlOrder.CellProperties);
                        TableHelpers.InheritCellParagraphFormatting(neighbor, newCell);
                    }
                    if (action == "before") targetCell!.AddBeforeSelf(newCell);
                    else row.Add(newCell);
                    TableHelpers.RegisterTableElements(newCell, context.Structure, context);
                    cellsAdded++;
                    break;
            }
        }

        // Validate table structure after column operation
        TableHelpers.ValidateTableStructure(table);

        // Build informative details
        if (spansExpanded > 0)
        {
            result.Details = $"Added column after index {afterIndex} - {cellsAdded} cells added, {spansExpanded} merged cells expanded";
        }
        else
        {
            result.Details = $"Added column after index {afterIndex}";
        }
        _logger.LogDebug("Added column to table");
    }

    public void DeleteColumn(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.DeleteColumn);
        var refElement = context.GetTargetElement(targetId);

        // Find the table
        XElement table;
        if (refElement.Name.LocalName == "tr")
        {
            table = refElement.Parent!;
        }
        else
        {
            table = refElement.Ancestors(Namespaces.W + "tbl").FirstOrDefault()
                ?? throw new InvalidCommandException($"Element {targetId} is not in a table");
        }

        var gridIndex = command.Index ?? throw new InvalidCommandException("DeleteColumn requires 'index'");

        var grid = TableHelpers.RequireGrid(table, targetId);
        var gridCols = grid.Elements(Namespaces.W + "gridCol").ToList();
        var rows = table.Elements(Namespaces.W + "tr").ToList();

        if (gridIndex < 0 || gridIndex >= gridCols.Count)
            throw new InvalidCommandException($"Column index {gridIndex} out of range (0-{gridCols.Count - 1})");

        // Deleting the only column removes the table, just as deleting its last row does.
        if (gridCols.Count == 1)
        {
            result.Before = $"[table: {rows.Count} rows × 1 column]";
            result.ChangeType = Models.ChangeType.Deleted;
            result.ElementType = "table";
            var tableAnnotationChanges = TableHelpers.RemoveTableAndCleanup(table, context);
            result.DeletedId = targetId;
            result.Details = $"Deleted column at index {gridIndex} - it was the table's only column, so the table was removed" +
                (tableAnnotationChanges != null ? $"; {tableAnnotationChanges}" : "");
            _logger.LogDebug("Deleted the only column; removed table via {TargetId}", targetId);
            return;
        }

        // Plan every row before mutating so a rejected row leaves the table untouched.
        var plans = new List<(XElement Row, XElement? Cell, string Action)>();
        foreach (var row in rows)
        {
            var cells = TableHelpers.GetRowCells(row);
            var gridBefore = TableHelpers.GetGridBefore(row);
            var (_, cell) = TableHelpers.FindCellAtGridColumn(cells, gridIndex, gridBefore);
            if (cell == null)
            {
                // The column lies in the row's omitted leading or trailing grid columns.
                plans.Add((row, null, gridIndex < gridBefore ? "gridBefore" : "gridAfter"));
                continue;
            }

            if (TableHelpers.GetGridSpan(cell) > 1)
            {
                plans.Add((row, cell, "narrow"));
                continue;
            }

            if (cells.Count == 1)
            {
                var rowId = row.Attribute(Namespaces.W14 + "paraId")?.Value ?? "unknown";
                throw new InvalidCommandException(
                    $"Deleting column {gridIndex} would leave row {rowId} without any cells",
                    "Delete that row first (delete_row), or merge its cell across another column before deleting this one.");
            }
            plans.Add((row, cell, "delete"));
        }

        // Ranges crossing the deleted cells move to their edge; comments and notes anchored only in them go too.
        var annotationChanges = AnnotationCleanup.PrepareRemoval(
            plans.Where(p => p.Action == "delete").Select(p => p.Cell!).ToList(), context);

        // Remove gridCol
        gridCols[gridIndex].Remove();

        // Remove cell from each row
        var spansReduced = 0;
        var cellsDeleted = 0;
        foreach (var (row, cell, action) in plans)
        {
            switch (action)
            {
                case "gridBefore":
                    TableHelpers.SetRowGridOffset(row, "gridBefore", TableHelpers.GetGridBefore(row) - 1);
                    spansReduced++;
                    break;
                case "gridAfter":
                    TableHelpers.SetRowGridOffset(row, "gridAfter", TableHelpers.GetGridAfter(row) - 1);
                    spansReduced++;
                    break;
                case "narrow":
                    TableHelpers.SetGridSpan(cell!, TableHelpers.GetGridSpan(cell!) - 1);
                    spansReduced++;
                    break;
                default:
                {
                    // Remove cell and its IDs (and an emptied content-control wrapper around it)
                    var idsToRemove = new List<string>();
                    TableHelpers.CollectParaIds(cell!, idsToRemove);

                    TableHelpers.RemoveCell(cell!);
                    cellsDeleted++;

                    foreach (var id in idsToRemove)
                    {
                        context.Structure.AllElements.Remove(id);
                        context.Session.DeletedIds.Add(id);
                    }
                    break;
                }
            }
        }

        // Validate table structure after column operation
        TableHelpers.ValidateTableStructure(table);

        // Build informative details
        if (spansReduced > 0)
        {
            result.Details = $"Deleted column at index {gridIndex} - {cellsDeleted} cells removed, {spansReduced} merged cells narrowed";
        }
        else
        {
            result.Details = $"Deleted column at index {gridIndex}";
        }
        if (annotationChanges != null)
            result.Details += $" - {annotationChanges}";
        _logger.LogDebug("Deleted column {Index} from table", gridIndex);
    }
}
