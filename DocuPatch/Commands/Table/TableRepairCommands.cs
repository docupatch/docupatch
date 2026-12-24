using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands.Table;

/// <summary>
/// Handles table repair operations:
/// - fix_table_grid: Repair grid/span mismatches
/// - fix_orphaned_merges: Fix vMerge continuations without restarts
/// - redistribute_columns: Even out column widths
/// - clear_cell_merge: Remove merge from a cell
/// - edit_grid_column: Edit grid column width directly
/// </summary>
public class TableRepairCommands
{
    private readonly ILogger<TableRepairCommands> _logger;

    public TableRepairCommands(ILogger<TableRepairCommands> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Fixes grid/span mismatches by adjusting cell spans to match grid.
    /// If a row has fewer spans than grid columns, extends the last cell.
    /// If a row has more spans than grid columns, reduces the last spanning cell.
    /// </summary>
    public void FixTableGrid(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.FixTableGrid);
        var table = FindTableByRowId(context, targetId);
        var tableId = GetFirstRowId(table);

        var tblGrid = table.Element(Namespaces.W + "tblGrid");
        if (tblGrid == null)
        {
            throw new InvalidCommandException($"Table {tableId} has no grid definition");
        }

        var gridColCount = tblGrid.Elements(Namespaces.W + "gridCol").Count();
        var rows = table.Elements(Namespaces.W + "tr").ToList();
        var fixedRows = 0;
        var unresolvedRows = new List<string>();

        foreach (var row in rows)
        {
            var rowId = row.Attribute(Namespaces.W14 + "paraId")?.Value ?? "unknown";
            var cells = TableHelpers.GetRowCells(row);
            // Grid columns a row intentionally omits (gridBefore/gridAfter) count toward its width.
            var gridBefore = TableHelpers.GetGridBefore(row);
            var gridAfter = TableHelpers.GetGridAfter(row);
            var totalSpan = gridBefore + cells.Sum(c => TableHelpers.GetGridSpan(c)) + gridAfter;

            if (totalSpan == gridColCount) continue;

            if (totalSpan < gridColCount)
            {
                // Extend last cell's span
                var lastCell = cells.LastOrDefault();
                if (lastCell != null)
                {
                    var currentSpan = TableHelpers.GetGridSpan(lastCell);
                    var needed = gridColCount - totalSpan + currentSpan;
                    TableHelpers.SetGridSpan(lastCell, needed);
                    _logger.LogDebug("Row {RowId}: extended last cell span from {From} to {To}",
                        rowId, currentSpan, needed);
                    fixedRows++;
                }
                else
                {
                    unresolvedRows.Add(rowId);
                }
            }
            else
            {
                // Row has too many grid columns - shrink omitted trailing/leading columns, then spans
                var excess = totalSpan - gridColCount;
                var reduceAfter = Math.Min(gridAfter, excess);
                if (reduceAfter > 0) TableHelpers.SetRowGridOffset(row, "gridAfter", gridAfter - reduceAfter);
                excess -= reduceAfter;
                var reduceBefore = Math.Min(gridBefore, excess);
                if (reduceBefore > 0) TableHelpers.SetRowGridOffset(row, "gridBefore", gridBefore - reduceBefore);
                excess -= reduceBefore;
                for (int i = cells.Count - 1; i >= 0 && excess > 0; i--)
                {
                    var cell = cells[i];
                    var span = TableHelpers.GetGridSpan(cell);
                    if (span > 1)
                    {
                        var reduce = Math.Min(span - 1, excess);
                        TableHelpers.SetGridSpan(cell, span - reduce);
                        excess -= reduce;
                        _logger.LogDebug("Row {RowId}: reduced cell {Index} span from {From} to {To}",
                            rowId, i, span, span - reduce);
                    }
                }
                if (excess == 0) fixedRows++;
                else unresolvedRows.Add(rowId);
            }
        }

        context.Writer.MarkDirty(context.Structure, "document");
        result.ModifiedId = tableId;
        var details = fixedRows > 0
            ? $"Fixed {fixedRows} row(s) with grid/span mismatches"
            : unresolvedRows.Count == 0 ? "No grid/span mismatches found" : "No rows could be fixed";
        if (unresolvedRows.Count > 0)
            details += $"; {unresolvedRows.Count} row(s) still do not match the {gridColCount}-column grid " +
                $"({string.Join(", ", unresolvedRows)}) - they have more cells than grid columns or no cells. " +
                "Add grid columns (add_column) or delete/merge cells in those rows.";
        result.Details = details;
    }

    /// <summary>
    /// Fixes orphaned vMerge continuations (cells with vMerge but no restart above).
    /// Converts orphaned continuations to restart cells.
    /// </summary>
    public void FixOrphanedMerges(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.FixOrphanedMerges);
        var table = FindTableByRowId(context, targetId);
        var tableId = GetFirstRowId(table);

        var rows = table.Elements(Namespaces.W + "tr").ToList();
        var gridColCount = GetGridColumnCount(table);
        
        // Track where vertical merges start: gridColumn -> rowIndex
        var vMergeStarts = new Dictionary<int, int>();
        var fixedCount = 0;

        for (int rowIdx = 0; rowIdx < rows.Count; rowIdx++)
        {
            var row = rows[rowIdx];
            var cells = TableHelpers.GetRowCells(row);
            var gridPos = TableHelpers.GetGridBefore(row);

            // Merges cannot continue through grid columns this row does not cover.
            var coveredStarts = TableHelpers.GetCellGridLayout(row).Select(c => c.Start).ToHashSet();
            foreach (var start in vMergeStarts.Keys.Where(k => !coveredStarts.Contains(k)).ToList())
                vMergeStarts.Remove(start);

            for (int cellIdx = 0; cellIdx < cells.Count; cellIdx++)
            {
                var cell = cells[cellIdx];
                var span = TableHelpers.GetGridSpan(cell);
                var vMerge = GetVMergeElement(cell);

                if (vMerge != null)
                {
                    if (TableHelpers.IsVMergeRestart(vMerge))
                    {
                        // Mark this column as having an active merge
                        vMergeStarts[gridPos] = rowIdx;
                    }
                    else
                    {
                        // Continuation cell - check if there's a restart above
                        if (!vMergeStarts.ContainsKey(gridPos))
                        {
                            // Orphaned! Convert to restart
                            vMerge.SetAttributeValue(Namespaces.W + "val", "restart");
                            vMergeStarts[gridPos] = rowIdx;
                            fixedCount++;
                            _logger.LogDebug("Fixed orphaned vMerge at row {Row}, cell {Cell}", rowIdx, cellIdx);
                        }
                    }
                }
                else
                {
                    // No vMerge - clear any active merge for this column
                    vMergeStarts.Remove(gridPos);
                }

                gridPos += span;
            }
        }

        context.Writer.MarkDirty(context.Structure, "document");
        result.ModifiedId = tableId;
        result.Details = fixedCount > 0 
            ? $"Fixed {fixedCount} orphaned vMerge continuation(s)" 
            : "No orphaned vMerge continuations found";
    }

    /// <summary>
    /// Redistributes column widths evenly across the table grid.
    /// </summary>
    public void RedistributeColumns(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.RedistributeColumns);
        var table = FindTableByRowId(context, targetId);
        var tableId = GetFirstRowId(table);

        var tblGrid = table.Element(Namespaces.W + "tblGrid");
        if (tblGrid == null)
        {
            throw new InvalidCommandException($"Table {tableId} has no grid definition");
        }

        var gridCols = tblGrid.Elements(Namespaces.W + "gridCol").ToList();
        if (gridCols.Count == 0)
        {
            throw new InvalidCommandException($"Table {tableId} has no grid columns");
        }

        var method = command.Method?.ToLowerInvariant() ?? "equal";
        if (method is not ("equal" or "proportional"))
            throw new InvalidCommandException("redistribute_columns method must be 'equal' or 'proportional'");
        var oldWidths = gridCols.Select(c => int.TryParse(c.Attribute(Namespaces.W + "w")?.Value, out var w) ? w : 0).ToArray();
        var oldTotal = oldWidths.Sum(w => (long)Math.Max(0, w));
        if (oldTotal > int.MaxValue)
            throw new InvalidCommandException("Table grid width is too large");
        var totalWidth = command.Width != null ? ParseRedistributionWidth(command.Width)
            : oldTotal > 0 ? (int)oldTotal : 8640;
        if (totalWidth < gridCols.Count)
            throw new InvalidCommandException("Table width must allow at least one twip per column");
        if (method == "proportional" && oldWidths.Any(w => w <= 0))
            throw new InvalidCommandException("Proportional redistribution requires positive existing grid widths",
                "Use method:'equal' to initialize missing column widths.");

        var weights = method == "equal" ? oldWidths.Select(_ => 1m).ToArray() : oldWidths.Select(w => (decimal)w).ToArray();
        var weightTotal = weights.Sum();
        var exact = weights.Select(w => totalWidth * w / weightTotal).ToArray();
        var widths = exact.Select(w => (int)decimal.Floor(w)).ToArray();
        foreach (var i in Enumerable.Range(0, widths.Length).OrderByDescending(i => exact[i] - widths[i])
                     .Take(totalWidth - widths.Sum()))
            widths[i]++;
        if (widths.Any(w => w == 0))
            throw new InvalidCommandException("Requested width would collapse a column; use a larger width or method:'equal'");

        // Plan all cell updates before mutation, accounting for merged cells and omitted grid columns.
        var updates = new List<(XElement Owner, string Property, int Width)>();
        foreach (var row in table.Elements(Namespaces.W + "tr"))
        {
            var trPr = row.Element(Namespaces.W + "trPr");
            int Offset(string name) => int.TryParse(trPr?.Element(Namespaces.W + name)?.Attribute(Namespaces.W + "val")?.Value, out var n) ? n : 0;
            var before = Offset("gridBefore");
            var after = Offset("gridAfter");
            var cells = TableHelpers.GetRowCells(row);
            var spans = cells.Select(TableHelpers.GetGridSpan).ToArray();
            if (before < 0 || after < 0 || spans.Any(s => s <= 0)
                || before + (long)after + spans.Sum(s => (long)s) != widths.Length)
                throw new InvalidCommandException("Table row spans do not match its grid; repair the grid before redistributing columns");
            var position = before;
            for (var i = 0; i < cells.Count; i++)
            {
                updates.Add((cells[i], "tcW", widths.Skip(position).Take(spans[i]).Sum()));
                position += spans[i];
            }
            if (before > 0 || trPr?.Element(Namespaces.W + "wBefore") != null)
                updates.Add((row, "wBefore", widths.Take(before).Sum()));
            if (after > 0 || trPr?.Element(Namespaces.W + "wAfter") != null)
                updates.Add((row, "wAfter", widths.Skip(position).Sum()));
        }

        for (var i = 0; i < widths.Length; i++)
            gridCols[i].SetAttributeValue(Namespaces.W + "w", widths[i]);
        foreach (var (owner, property, width) in updates)
            SetPreferredWidth(owner, property, width);
        if (command.Width != null) SetPreferredWidth(table, "tblW", totalWidth);

        context.Writer.MarkDirty(context.Structure, context.GetPartNameForElement(table));
        result.ModifiedId = tableId;
        result.Details = $"Redistributed {gridCols.Count} columns ({method}, {totalWidth / 1440.0:0.00}\" total); synchronized cell widths";
    }

    private static int ParseRedistributionWidth(string width)
    {
        var twips = WordUnits.ParseTwips(width, "redistribution width", allowNegative: true);
        if (twips <= 0)
            throw new InvalidCommandException("Redistribution width must be positive and within Word's supported integer range");
        return twips;
    }

    private static void SetPreferredWidth(XElement owner, string property, int width)
    {
        var (properties, order) = owner.Name.LocalName switch
        {
            "tc" => (TableHelpers.GetOrCreateCellProperties(owner), OoxmlOrder.CellProperties),
            "tr" => (TableHelpers.GetOrCreateRowProperties(owner), OoxmlOrder.RowProperties),
            _ => (owner.Element(Namespaces.W + "tblPr") ?? CreateTableProperties(owner), OoxmlOrder.TableProperties)
        };
        var element = OoxmlOrder.GetOrAdd(properties, property, order);
        element.SetAttributeValue(Namespaces.W + "w", width);
        element.SetAttributeValue(Namespaces.W + "type", "dxa");
    }

    private static XElement CreateTableProperties(XElement table)
    {
        var tblPr = new XElement(Namespaces.W + "tblPr");
        table.AddFirst(tblPr);
        return tblPr;
    }

    /// <summary>
    /// Clears merge properties from a cell (both horizontal gridSpan and vertical vMerge).
    /// </summary>
    public void ClearCellMerge(Command command, CommandContext context, CommandResult result)
    {
        var cellRef = command.ClearCellMerge!;
        var (rowId, cellIndex) = TableHelpers.ParseCellReference(cellRef, context);

        var row = context.GetTargetElement(rowId);
        if (row.Name.LocalName != "tr")
            throw new InvalidCommandException($"Element {rowId} is not a table row");

        var cells = TableHelpers.GetRowCells(row);
        if (cellIndex < 0 || cellIndex >= cells.Count)
            throw new InvalidCommandException($"Cell index {cellIndex} out of range");

        // Like Word's Split Cells on a merged cell, clearing a merge restores the original cells: every row
        // of a vertical merge is unmerged (clearing only one row would orphan or re-attach the others), and
        // a cell spanning N grid columns becomes N cells, one per grid column.
        var table = row.Parent!;
        var rows = table.Elements(Namespaces.W + "tr").ToList();
        var rowIndex = rows.IndexOf(row);
        var (_, start, span) = TableHelpers.GetCellGridLayout(row)[cellIndex];
        var (firstRow, lastRow) = TableHelpers.GetVerticalMergeExtent(rows, rowIndex, start, span);
        var gridWidths = table.Element(Namespaces.W + "tblGrid")?.Elements(Namespaces.W + "gridCol")
            .Select(c => int.TryParse(c.Attribute(Namespaces.W + "w")?.Value, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var w) ? w : 0).ToList() ?? new List<int>();
        var partName = context.GetPartNameForElement(row);

        var changes = new List<string>();
        if (lastRow > firstRow)
            changes.Add($"unmerged rows {firstRow + 1}-{lastRow + 1} vertically");
        if (span > 1)
            changes.Add($"split gridSpan {span} into {span} cells{(lastRow > firstRow ? " in each row" : "")}");

        for (var r = firstRow; r <= lastRow; r++)
        {
            var regionCell = TableHelpers.CellAtGridRange(rows[r], start, span)!;
            if (r != rowIndex) context.ReleaseFromSafetyCheck(rows[r]);
            TableHelpers.GetVMerge(regionCell)?.Remove();
            if (span > 1)
                SplitIntoGridColumns(regionCell, start, span, gridWidths, context, partName);
        }

        context.Writer.MarkDirty(context.Structure, partName);
        result.ModifiedId = rowId;
        result.Details = changes.Count > 0 
            ? $"Cleared merge from {cellRef}: {string.Join(", ", changes)}"
            : $"Cell {cellRef} had no merge properties";
    }

    /// <summary>
    /// Splits a cell spanning <paramref name="span"/> grid columns into one cell per grid column. The original
    /// cell keeps its content; the new cells copy its formatting and get an empty paragraph.
    /// </summary>
    private static void SplitIntoGridColumns(XElement cell, int start, int span, List<int> gridWidths,
        CommandContext context, string partName)
    {
        XElement WidthFor(int column) => column < gridWidths.Count && gridWidths[column] > 0
            ? new XElement(Namespaces.W + "tcW", new XAttribute(Namespaces.W + "w", gridWidths[column]),
                new XAttribute(Namespaces.W + "type", "dxa"))
            : new XElement(Namespaces.W + "tcW", new XAttribute(Namespaces.W + "w", 0),
                new XAttribute(Namespaces.W + "type", "auto"));

        var tcPr = TableHelpers.GetOrCreateCellProperties(cell);
        tcPr.Element(Namespaces.W + "gridSpan")?.Remove();
        OoxmlOrder.Set(tcPr, WidthFor(start), OoxmlOrder.CellProperties);

        var anchor = cell;
        for (var column = start + 1; column < start + span; column++)
        {
            var newTcPr = new XElement(tcPr);
            OoxmlOrder.Set(newTcPr, WidthFor(column), OoxmlOrder.CellProperties);
            var paragraph = TableHelpers.CreateEmptyParagraph(context);
            var newCell = new XElement(Namespaces.W + "tc", newTcPr, paragraph);
            anchor.AddAfterSelf(newCell);
            anchor = newCell;
            context.Structure.AllElements[paragraph.Attribute(Namespaces.W14 + "paraId")!.Value] = (partName, paragraph);
        }
    }

    /// <summary>
    /// Edits a grid column width directly.
    /// </summary>
    public void EditGridColumn(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.EditGridColumn);
        var table = FindTableByRowId(context, targetId);
        var tableId = GetFirstRowId(table);

        var gridIndex = command.GridColumn 
            ?? throw new InvalidCommandException("edit_grid_column requires 'grid_column' index");
        var newWidth = command.GridWidth 
            ?? throw new InvalidCommandException("edit_grid_column requires 'grid_width'");

        var tblGrid = table.Element(Namespaces.W + "tblGrid");
        if (tblGrid == null)
        {
            throw new InvalidCommandException($"Table {tableId} has no grid definition");
        }

        var gridCols = tblGrid.Elements(Namespaces.W + "gridCol").ToList();
        if (gridIndex < 0 || gridIndex >= gridCols.Count)
        {
            throw new InvalidCommandException(
                $"Grid column index {gridIndex} out of range (0-{gridCols.Count - 1})");
        }

        var widthTwips = TableHelpers.ParseTwips(newWidth, "grid_width");
        if (widthTwips <= 0)
            throw new InvalidCommandException($"grid_width '{newWidth}' must be greater than zero");
        var oldWidth = int.TryParse(gridCols[gridIndex].Attribute(Namespaces.W + "w")?.Value,
            System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var old) ? old : 0;
        gridCols[gridIndex].SetAttributeValue(Namespaces.W + "w", widthTwips);

        context.Writer.MarkDirty(context.Structure, "document");
        result.ModifiedId = tableId;
        result.Details = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"Grid column {gridIndex}: {oldWidth / 1440.0:0.00}\" → {widthTwips / 1440.0:0.00}\"");
    }

    #region Helper Methods

    private XElement FindTableByRowId(CommandContext context, string rowId)
    {
        var row = context.GetTargetElement(rowId);
        
        if (row.Name.LocalName == "tr")
        {
            return row.Parent ?? throw new InvalidCommandException($"Row {rowId} has no parent table");
        }

        // Maybe they passed a cell reference, walk up
        var table = row.Ancestors(Namespaces.W + "tbl").FirstOrDefault();
        if (table != null) return table;

        throw new InvalidCommandException($"Element {rowId} is not in a table");
    }

    private string GetFirstRowId(XElement table)
    {
        return table.Elements(Namespaces.W + "tr")
            .FirstOrDefault()?
            .Attribute(Namespaces.W14 + "paraId")?.Value ?? "no-id";
    }

    private int GetGridColumnCount(XElement table)
    {
        var tblGrid = table.Element(Namespaces.W + "tblGrid");
        return tblGrid?.Elements(Namespaces.W + "gridCol").Count() ?? 0;
    }

    private XElement? GetVMergeElement(XElement cell)
    {
        return cell.Element(Namespaces.W + "tcPr")?.Element(Namespaces.W + "vMerge");
    }

    #endregion
}
