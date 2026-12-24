using System.Text;
using System.Xml.Linq;
using DocuPatch.Commands.Table;
using DocuPatch.Engine;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Views;

/// <summary>
/// TablesView: Diagnostic view for table structures.
/// Shows grid columns, cell spans, merge states, and potential issues.
/// Essential for diagnosing table layout problems and understanding merge complexity.
/// </summary>
public class TablesView
{
    private readonly ILogger<TablesView>? _logger;
    private readonly TableStyleParser _styleParser;
    private const int TwipsPerInch = 1440;

    public TablesView(ILogger<TablesView>? logger = null)
    {
        _logger = logger;
        _styleParser = new TableStyleParser();
    }

    /// <summary>
    /// Limits the tables view to some rows, or switches it to one line per row. Any filter replaces the
    /// diagnostic sections with just the selected rows.
    /// </summary>
    public sealed record RowFilter(IReadOnlyList<string>? RowIds, int? From, int? To, string? Match, bool Compact)
    {
        public bool IsEmpty => RowIds == null && From == null && Match == null && !Compact;
    }

    /// <summary>Renders the tables view limited by <paramref name="filter"/> (all of it when the filter is empty).</summary>
    public string Render(DocumentStructure structure, string? targetId, RowFilter? filter)
    {
        if (filter == null || filter.IsEmpty)
            return Render(structure, targetId);

        var sb = new StringBuilder();
        sb.AppendLine("# Table Structures");
        sb.AppendLine();
        var tables = FindAllTables(structure);
        if (tables.Count == 0)
        {
            sb.AppendLine("*No tables in this document.*");
            return sb.ToString();
        }

        // Rows named by ID (a cell paragraph ID names its row).
        HashSet<XElement>? namedRows = null;
        if (filter.RowIds != null)
        {
            namedRows = new HashSet<XElement>();
            foreach (var id in filter.RowIds)
            {
                var row = tables.SelectMany(table => ViewBlocks.Rows(table))
                    .FirstOrDefault(r => r.Attribute(Namespaces.W14 + "paraId")?.Value == id
                        || r.Descendants(Namespaces.W + "p").Any(p => p.Attribute(Namespaces.W14 + "paraId")?.Value == id
                            && p.Ancestors(Namespaces.W + "tr").First() == r));
                if (row == null)
                    throw new Exceptions.ElementNotFoundException(id, tables.Select(GetFirstRowId));
                namedRows.Add(row);
            }
        }

        if (targetId != null)
        {
            var table = FindTableByTarget(tables, targetId);
            if (table == null)
                return Render(structure, targetId);
            tables = [table];
        }
        else if (namedRows != null)
        {
            tables = tables.Where(table => ViewBlocks.Rows(table).Any(namedRows.Contains)).ToList();
        }

        var shown = 0;
        foreach (var table in tables)
        {
            var rows = ViewBlocks.Rows(table).ToList();
            var selected = rows.Select((row, index) => (Row: row, Index: index))
                .Where(entry => (filter.From == null || (entry.Index >= filter.From && entry.Index <= filter.To))
                    && (namedRows == null || namedRows.Contains(entry.Row))
                    && (filter.Match == null || TableHelpers.GetRowCells(entry.Row)
                        .Any(cell => ViewText.GetContainerText(cell).Contains(filter.Match, StringComparison.OrdinalIgnoreCase))))
                .ToList();
            if (selected.Count == 0 && targetId == null)
                continue;

            var range = filter.From != null ? $", rows {filter.From}-{filter.To}" : "";
            var match = filter.Match != null ? $", containing \"{filter.Match}\"" : "";
            sb.AppendLine($"## Table `{GetFirstRowId(table)}` — {selected.Count} of {rows.Count} rows{range}{match}");
            sb.AppendLine();
            foreach (var (row, index) in selected)
            {
                if (filter.Compact) RenderCompactRow(sb, row, index);
                else RenderRow(sb, row, index);
            }
            if (filter.Compact) sb.AppendLine();
            shown += selected.Count;
        }

        if (shown == 0)
            sb.AppendLine("*No rows match.*");
        return sb.ToString();
    }

    /// <summary>One line per row: each cell's index, then the ID and text of each paragraph in it.</summary>
    private void RenderCompactRow(StringBuilder sb, XElement row, int rowIdx)
    {
        var rowId = row.Attribute(Namespaces.W14 + "paraId")?.Value ?? "no-id";
        var cells = TableHelpers.GetRowCells(row).Select((cell, index) =>
        {
            var blocks = ViewBlocks.Blocks(cell).Select(block => block.Name == Namespaces.W + "tbl"
                ? $"{GetFirstRowId(block)} (nested table)"
                : $"{block.Attribute(Namespaces.W14 + "paraId")?.Value ?? "no-id"} \"{GetCellText(block, 40)}\"");
            var merge = GetVMergeState(cell) == "continue" ? " ↑" : "";
            return $"[{index}]{merge} {string.Join(" + ", blocks)}";
        });
        sb.AppendLine($"Row {rowIdx} [{rowId}]: {string.Join(" | ", cells)}");
    }

    /// <summary>
    /// Renders a diagnostic view of all tables or a specific table in the document.
    /// </summary>
    /// <param name="structure">The document structure.</param>
    /// <param name="targetId">Optional: focus on a specific table (by first row ID).</param>
    public string Render(DocumentStructure structure, string? targetId = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Table Structures");
        sb.AppendLine();

        // Find all tables in document
        var tables = FindAllTables(structure);

        if (tables.Count == 0)
        {
            sb.AppendLine("*No tables in this document.*");
            return sb.ToString();
        }

        if (targetId != null)
        {
            // Find specific table by row ID, or by the ID of a paragraph in one of its cells
            var table = FindTableByTarget(tables, targetId);
            if (table == null)
            {
                sb.AppendLine($"*No table has a row or cell paragraph with ID '{targetId}'.*");
                sb.AppendLine();
                sb.AppendLine("Available tables:");
                foreach (var t in tables)
                {
                    var firstRowId = GetFirstRowId(t);
                    sb.AppendLine($"  - {firstRowId}");
                }
                return sb.ToString();
            }
            RenderTableDetail(sb, table, structure);
        }
        else
        {
            // Render summary of all tables
            RenderTablesSummary(sb, tables, structure);
            
            // Render diagnostics
            RenderDiagnostics(sb, tables);
        }

        return sb.ToString();
    }

    #region Summary View

    private void RenderTablesSummary(StringBuilder sb, List<XElement> tables, DocumentStructure structure)
    {
        sb.AppendLine("## Tables Overview");
        sb.AppendLine("(Structural preview - edit via commands)");
        sb.AppendLine();
        sb.AppendLine("| # | First Row ID | Rows | Grid Cols | Has Merges | Issues |");
        sb.AppendLine("|---|-------------|------|-----------|------------|--------|");

        for (int i = 0; i < tables.Count; i++)
        {
            var table = tables[i];
            var firstRowId = GetFirstRowId(table);
            var rows = ViewBlocks.Rows(table).ToList();
            var gridCols = GetGridColumnCount(table);
            var hasMerges = HasMergedCells(table);
            var issues = DetectTableIssues(table);
            var issueMarker = issues.Count > 0 ? $"⚠️ {issues.Count}" : "✓";
            // Rows in content controls are not row-command targets (see the table's detail view).
            var rowCount = ViewBlocks.HasWrappedRows(table) ? $"{rows.Count} (in content controls)" : $"{rows.Count}";

            sb.AppendLine($"| {i + 1} | `{firstRowId}` | {rowCount} | {gridCols} | {(hasMerges ? "Yes" : "No")} | {issueMarker} |");
        }

        sb.AppendLine();
        sb.AppendLine("*Use `explore(view=\"tables\", target=\"ROW_ID\")` for detailed grid/merge view.*");
        if (tables.Any(ViewBlocks.HasWrappedRows))
            sb.AppendLine("*Tables with rows in content controls accept only paragraph edits in their cells; row, cell, and column commands are rejected.*");
        sb.AppendLine();
    }

    #endregion

    #region Detail View

    private void RenderTableDetail(StringBuilder sb, XElement table, DocumentStructure structure)
    {
        var firstRowId = GetFirstRowId(table);
        sb.AppendLine($"## Table `{firstRowId}`");
        sb.AppendLine("(Structural preview - edit via commands)");
        sb.AppendLine();
        if (ViewBlocks.WrappedRowsNote(table) is { } wrappedNote)
        {
            sb.AppendLine($"**Note:** {wrappedNote}");
            sb.AppendLine();
        }

        // Table properties (including style name)
        var styleName = RenderTableProperties(sb, table);

        // Style defaults - show what the style provides
        RenderStyleDefaults(sb, structure, styleName);

        // Grid structure
        RenderGridStructure(sb, table);

        // Row-by-row with merge visualization
        RenderRowsWithMerges(sb, table);

        // Cell-level overrides (with comparison to style defaults)
        var styleInfo = styleName != null ? _styleParser.ParseTableStyle(structure.Styles, styleName) : null;
        RenderCellOverrides(sb, table, styleInfo);

        // Row-level overrides
        RenderRowOverrides(sb, table);

        // Issues for this table
        var issues = DetectTableIssues(table);
        if (issues.Count > 0)
        {
            sb.AppendLine("### Issues");
            sb.AppendLine();
            foreach (var issue in issues)
            {
                sb.AppendLine($"- ⚠️ {issue}");
            }
            sb.AppendLine();
        }

        // Edit hints
        RenderEditHints(sb, table);
    }

    /// <summary>
    /// Renders table properties and returns the style name (if any).
    /// </summary>
    private string? RenderTableProperties(StringBuilder sb, XElement table)
    {
        var tblPr = table.Element(Namespaces.W + "tblPr");
        if (tblPr == null)
        {
            sb.AppendLine("**Properties:** (none)");
            sb.AppendLine();
            return null;
        }

        sb.AppendLine("### Properties");
        sb.AppendLine();

        var style = tblPr.Element(Namespaces.W + "tblStyle")?.Attribute(Namespaces.W + "val")?.Value;
        if (style != null)
            sb.AppendLine($"- **Style:** `{style}`");
        else
            sb.AppendLine("- **Style:** (none)");

        var tblW = tblPr.Element(Namespaces.W + "tblW");
        if (tblW != null)
        {
            var w = tblW.Attribute(Namespaces.W + "w")?.Value;
            var type = tblW.Attribute(Namespaces.W + "type")?.Value ?? "dxa";
            var widthStr = FormatWidth(w, type);
            sb.AppendLine($"- **Width:** {widthStr}");
        }

        var jc = tblPr.Element(Namespaces.W + "jc")?.Attribute(Namespaces.W + "val")?.Value;
        if (jc != null)
            sb.AppendLine($"- **Alignment:** {jc}");

        var ind = tblPr.Element(Namespaces.W + "tblInd");
        if (ind != null)
        {
            var w = ind.Attribute(Namespaces.W + "w")?.Value;
            if (w != null && w != "0")
                sb.AppendLine($"- **Indent:** {TwipsToInches(w)}\"");
        }

        // tblLook flags - critical for understanding style application
        var tblLook = tblPr.Element(Namespaces.W + "tblLook");
        if (tblLook != null)
        {
            var lookFlags = new List<string>();
            
            if (tblLook.Attribute(Namespaces.W + "firstRow")?.Value == "1")
                lookFlags.Add("firstRow");
            if (tblLook.Attribute(Namespaces.W + "lastRow")?.Value == "1")
                lookFlags.Add("lastRow");
            if (tblLook.Attribute(Namespaces.W + "firstColumn")?.Value == "1")
                lookFlags.Add("firstColumn");
            if (tblLook.Attribute(Namespaces.W + "lastColumn")?.Value == "1")
                lookFlags.Add("lastColumn");
            if (tblLook.Attribute(Namespaces.W + "noHBand")?.Value == "0")
                lookFlags.Add("hBand");
            if (tblLook.Attribute(Namespaces.W + "noVBand")?.Value == "0")
                lookFlags.Add("vBand");

            if (lookFlags.Count > 0)
            {
                sb.AppendLine($"- **Look flags:** {string.Join(", ", lookFlags)}");
            }
        }

        // Check for direct border overrides at table level
        var tblBorders = tblPr.Element(Namespaces.W + "tblBorders");
        if (tblBorders != null)
        {
            var borderTypes = tblBorders.Elements()
                .Select(b => b.Name.LocalName)
                .ToList();
            if (borderTypes.Count > 0)
            {
                sb.AppendLine($"- **Direct borders:** {string.Join(", ", borderTypes)} *(overrides style)*");
            }
        }

        // Layout type (fixed vs auto)
        var layout = tblPr.Element(Namespaces.W + "tblLayout");
        if (layout != null)
        {
            var type = layout.Attribute(Namespaces.W + "type")?.Value;
            if (type != null)
                sb.AppendLine($"- **Layout:** {type}");
        }

        sb.AppendLine();
        return style;
    }

    /// <summary>
    /// Renders the table style defaults so users understand what the style provides.
    /// </summary>
    private void RenderStyleDefaults(StringBuilder sb, DocumentStructure structure, string? styleName)
    {
        if (styleName == null)
        {
            sb.AppendLine("### Style Defaults");
            sb.AppendLine();
            sb.AppendLine("*No table style applied. All formatting is direct.*");
            sb.AppendLine();
            return;
        }

        var styleInfo = _styleParser.ParseTableStyle(structure.Styles, styleName);
        if (styleInfo == null)
        {
            sb.AppendLine("### Style Defaults");
            sb.AppendLine();
            sb.AppendLine($"*Style `{styleName}` not found in styles.xml*");
            sb.AppendLine();
            return;
        }

        // Render the style detail inline
        sb.Append(_styleParser.RenderStyleDetail(styleInfo, includeHeader: false));
    }

    private void RenderGridStructure(StringBuilder sb, XElement table)
    {
        sb.AppendLine("### Grid Structure");
        sb.AppendLine();

        var tblGrid = table.Element(Namespaces.W + "tblGrid");
        if (tblGrid == null)
        {
            sb.AppendLine("*No tblGrid defined (unusual)*");
            sb.AppendLine();
            return;
        }

        var gridCols = tblGrid.Elements(Namespaces.W + "gridCol").ToList();
        sb.AppendLine($"Grid has **{gridCols.Count}** columns:");
        sb.AppendLine();

        sb.Append("| Col |");
        for (int i = 0; i < gridCols.Count; i++)
        {
            sb.Append($" {i} |");
        }
        sb.AppendLine();

        sb.Append("|-----|");
        for (int i = 0; i < gridCols.Count; i++)
        {
            sb.Append("-----|");
        }
        sb.AppendLine();

        sb.Append("| Width |");
        foreach (var col in gridCols)
        {
            var w = col.Attribute(Namespaces.W + "w")?.Value ?? "?";
            var inches = TwipsToInches(w);
            sb.Append($" {inches}\" |");
        }
        sb.AppendLine();

        sb.AppendLine();
    }

    private void RenderRowsWithMerges(StringBuilder sb, XElement table)
    {
        sb.AppendLine("### Rows & Cells");
        sb.AppendLine();

        var rows = ViewBlocks.Rows(table).ToList();

        for (int rowIdx = 0; rowIdx < rows.Count; rowIdx++)
            RenderRow(sb, rows[rowIdx], rowIdx);
    }

    /// <summary>One row with its cells, grid columns, merge state, and the ID and text of each cell paragraph.</summary>
    private void RenderRow(StringBuilder sb, XElement row, int rowIdx)
    {
        var rowId = row.Attribute(Namespaces.W14 + "paraId")?.Value ?? "no-id";
        // Cell indices match the edit side's ROW_ID[index] addressing (TableHelpers.GetRowCells)
        var cells = TableHelpers.GetRowCells(row);

        sb.AppendLine($"**Row {rowIdx}** `[{rowId}]`");
        var gridBefore = TableHelpers.GetGridBefore(row);
        var gridAfter = TableHelpers.GetGridAfter(row);
        if (gridBefore > 0 || gridAfter > 0)
            sb.AppendLine($"  *(no cells in {gridBefore} grid column(s) before and {gridAfter} after: gridBefore/gridAfter)*");

        // Build visual representation showing spans and paragraph details
        var gridPos = gridBefore;

        for (int cellIdx = 0; cellIdx < cells.Count; cellIdx++)
        {
            var cell = cells[cellIdx];
            var span = GetGridSpan(cell);
            var vMerge = GetVMergeState(cell);
            // Paragraphs inside cell-level content controls count; nested tables are listed by ID
            var paragraphs = ViewBlocks.Blocks(cell).ToList();

            // Format cell header; grid columns are what merge_rows/delete_column address
            var gridColumns = span > 1 ? $"grid {gridPos}-{gridPos + span - 1}" : $"grid {gridPos}";
            var spanNote = span > 1 ? $" ←{span}→ spans {span} columns" : "";
            string cellHeader = vMerge switch
            {
                "continue" => $"  Cell [{cellIdx}] ({gridColumns}) ↓ vmerge continuation{spanNote} - shown as part of the cell above; Word does not display text here, edit the top cell",
                "restart" => $"  Cell [{cellIdx}] ({gridColumns}) ▼ vmerge start{spanNote}",
                _ => $"  Cell [{cellIdx}] ({gridColumns}){spanNote}"
            };
            sb.AppendLine(cellHeader);

            // Show paragraphs inside cell with their IDs
            if (paragraphs.Count == 0)
            {
                sb.AppendLine($"    *(no paragraphs)*");
            }
            else
            {
                foreach (var para in paragraphs)
                {
                    if (para.Name == Namespaces.W + "tbl")
                    {
                        var nestedRows = ViewBlocks.Rows(para).ToList();
                        var nestedCols = nestedRows.Count > 0 ? TableHelpers.GetRowCells(nestedRows[0]).Count : 0;
                        sb.AppendLine($"    [{GetFirstRowId(para)}] Nested table {nestedRows.Count}×{nestedCols} (use it as target for details)");
                        continue;
                    }

                    var paraId = para.Attribute(Namespaces.W14 + "paraId")?.Value ?? "no-id";
                    var text = GetCellText(para, 40);
                    sb.AppendLine($"    [{paraId}] {text}");
                }
            }

            gridPos += span;
        }
        sb.AppendLine();
    }

    private void RenderEditHints(StringBuilder sb, XElement table)
    {
        var firstRowId = GetFirstRowId(table);
        var rows = ViewBlocks.Rows(table).ToList();
        if (rows.Count == 0) return;

        // Find first paragraph ID in the first cell of first row
        var firstCell = TableHelpers.GetRowCells(rows[0]).FirstOrDefault();
        var firstParaId = (firstCell != null
            ? ViewBlocks.Blocks(firstCell).FirstOrDefault(b => b.Name == Namespaces.W + "p")?.Attribute(Namespaces.W14 + "paraId")?.Value
            : null) ?? "PARA_ID";

        sb.AppendLine("### Edit Commands");
        sb.AppendLine();
        sb.AppendLine("```json");
        sb.AppendLine($"// Edit paragraph content in a cell (use paragraph ID from above):");
        sb.AppendLine($"{{\"edit\": \"{firstParaId}\", \"text\": \"New content\"}}");

        if (ViewBlocks.HasWrappedRows(table))
        {
            // The edit side rejects row, cell, and column commands on this table (see the note above).
            if (table.Elements(Namespaces.W + "sdt").Any())
            {
                sb.AppendLine();
                sb.AppendLine("// Row/cell/column commands need the row content controls removed first (document-wide):");
                sb.AppendLine("{\"remove_content_controls\": true}");
            }
            sb.AppendLine("```");
            sb.AppendLine();
            return;
        }

        sb.AppendLine();
        sb.AppendLine($"// Edit cell properties (shading, borders, width, etc.):");
        sb.AppendLine($"{{\"edit_cell\": \"{firstRowId}[0]\", \"shading\": \"#FFFF00\"}}");

        // Only suggest structural commands this table would accept. A new row copies its anchor row's
        // formatting, so the example appends after the last row rather than after a header row; no
        // vertical merge continues past the last row, so the example is always accepted.
        var firstLayout = TableHelpers.GetCellGridLayout(rows[0]);
        var lastRow = rows[^1];
        var lastRowId = lastRow.Attribute(Namespaces.W14 + "paraId")?.Value ?? "ROW_ID";
        var lastValues = TableHelpers.GetRowCells(lastRow).Select((_, i) => $"\"{(char)('A' + i % 26)}\"");
        sb.AppendLine();
        sb.AppendLine("// Add a row at the end; it copies the anchor row's formatting (anchor on a data row, not a header):");
        sb.AppendLine($"{{\"add_row\": \"{lastRowId}\", \"cells\": [{string.Join(", ", lastValues)}]}}");

        if (firstLayout.Count >= 2 && firstLayout.Take(2).All(c => TableHelpers.GetVMerge(c.Cell) == null))
        {
            sb.AppendLine();
            sb.AppendLine($"// Merge cells 0-1 horizontally in first row:");
            sb.AppendLine($"{{\"merge_cells\": \"{firstRowId}\", \"start\": 0, \"count\": 2}}");
        }

        if (rows.Count >= 2)
        {
            // A grid column where both rows have unmerged cells covering the same grid columns.
            var secondLayout = TableHelpers.GetCellGridLayout(rows[1]);
            var mergeable = firstLayout.FirstOrDefault(c => TableHelpers.GetVMerge(c.Cell) == null &&
                secondLayout.Any(s => s.Start == c.Start && s.Span == c.Span && TableHelpers.GetVMerge(s.Cell) == null));
            if (mergeable.Cell != null)
            {
                sb.AppendLine();
                sb.AppendLine($"// Merge rows 0-1 vertically at grid column {mergeable.Start}:");
                sb.AppendLine($"{{\"merge_rows\": \"{firstRowId}\", \"column\": {mergeable.Start}, \"count\": 2}}");
            }
        }
        sb.AppendLine("```");
        sb.AppendLine();
    }

    /// <summary>
    /// Renders cell-level overrides that may cause unexpected behavior.
    /// Similar to list indent overrides - the "hidden layer" that causes confusion.
    /// </summary>
    private void RenderCellOverrides(StringBuilder sb, XElement table, TableStyleInfo? styleInfo)
    {
        var overrides = DetectCellOverrides(table, styleInfo);
        
        if (overrides.Count == 0)
        {
            sb.AppendLine("### Cell-Level Overrides");
            sb.AppendLine();
            sb.AppendLine("✓ No direct cell formatting overrides detected.");
            sb.AppendLine();
            return;
        }

        sb.AppendLine("### Cell-Level Overrides");
        sb.AppendLine();
        if (styleInfo != null)
        {
            sb.AppendLine($"*These direct formatting overrides differ from style `{styleInfo.StyleId}`:*");
        }
        else
        {
            sb.AppendLine("*Direct cell formatting (no style to compare against):*");
        }
        sb.AppendLine();

        // Group by row for readability
        var byRow = overrides.GroupBy(o => o.RowId);
        foreach (var rowGroup in byRow)
        {
            sb.AppendLine($"**Row `{rowGroup.Key}`:**");
            foreach (var ov in rowGroup)
            {
                sb.AppendLine($"  - Cell {ov.CellIndex}: {ov.Description}");
            }
        }
        sb.AppendLine();
    }

    private record CellOverride(string RowId, int CellIndex, string Description);

    private List<CellOverride> DetectCellOverrides(XElement table, TableStyleInfo? styleInfo)
    {
        var overrides = new List<CellOverride>();
        var tblPr = table.Element(Namespaces.W + "tblPr");
        
        // Get table-level border settings for comparison
        var tblBorders = tblPr?.Element(Namespaces.W + "tblBorders");
        var hasTableBorders = tblBorders != null;
        
        // Get style default shading for comparison
        var styleDefaultShading = styleInfo?.DefaultCellProperties?.Shading;
        
        // Get grid column widths
        var gridCols = table.Element(Namespaces.W + "tblGrid")?
            .Elements(Namespaces.W + "gridCol")
            .Select(c => c.Attribute(Namespaces.W + "w")?.Value)
            .ToList() ?? new List<string?>();

        var rows = ViewBlocks.Rows(table).ToList();

        for (int rowIdx = 0; rowIdx < rows.Count; rowIdx++)
        {
            var row = rows[rowIdx];
            var rowId = row.Attribute(Namespaces.W14 + "paraId")?.Value ?? $"row{rowIdx}";
            var cells = TableHelpers.GetRowCells(row);
            var gridPos = TableHelpers.GetGridBefore(row);

            for (int cellIdx = 0; cellIdx < cells.Count; cellIdx++)
            {
                var cell = cells[cellIdx];
                var tcPr = cell.Element(Namespaces.W + "tcPr");
                var span = GetGridSpan(cell);

                if (tcPr != null)
                {
                    // Check for cell width override: an absolute (dxa) width compared with the total width of
                    // the grid columns the cell spans. Percentage and auto widths are not comparable.
                    var tcW = tcPr.Element(Namespaces.W + "tcW");
                    var widthType = tcW?.Attribute(Namespaces.W + "type")?.Value ?? "dxa";
                    if (tcW != null && widthType == "dxa" && gridPos + span <= gridCols.Count &&
                        int.TryParse(tcW.Attribute(Namespaces.W + "w")?.Value, out var cw) && cw > 0)
                    {
                        var spannedWidths = gridCols.Skip(gridPos).Take(span)
                            .Select(w => int.TryParse(w, out var value) ? value : (int?)null).ToList();
                        if (spannedWidths.All(w => w.HasValue))
                        {
                            var gw = spannedWidths.Sum(w => w!.Value);
                            if (Math.Abs(cw - gw) > 50) // More than 50 twips difference
                            {
                                var gridLabel = span > 1 ? $"grid columns {gridPos}-{gridPos + span - 1}" : "grid";
                                overrides.Add(new CellOverride(rowId, cellIdx,
                                    $"Width override: {TwipsToInches(cw.ToString())}\" ({gridLabel}: {TwipsToInches(gw.ToString())}\")"));
                            }
                        }
                    }

                    // Check for cell border overrides
                    var tcBorders = tcPr.Element(Namespaces.W + "tcBorders");
                    if (tcBorders != null && (hasTableBorders || styleInfo?.BaseProperties.Borders != null))
                    {
                        var borderOverrides = new List<string>();
                        foreach (var border in tcBorders.Elements())
                        {
                            var side = border.Name.LocalName;
                            var val = border.Attribute(Namespaces.W + "val")?.Value;
                            if (val == "nil")
                            {
                                borderOverrides.Add($"{side}:nil");
                            }
                            else if (val != null)
                            {
                                var sz = border.Attribute(Namespaces.W + "sz")?.Value;
                                borderOverrides.Add($"{side}:{val}/{sz}");
                            }
                        }
                        if (borderOverrides.Count > 0)
                        {
                            overrides.Add(new CellOverride(rowId, cellIdx, 
                                $"Border overrides: {string.Join(", ", borderOverrides)}"));
                        }
                    }

                    // Check for shading (direct cell background)
                    var shd = tcPr.Element(Namespaces.W + "shd");
                    if (shd != null)
                    {
                        var fill = shd.Attribute(Namespaces.W + "fill")?.Value;
                        if (fill != null && fill != "auto")
                        {
                            var cellShading = $"#{fill}";
                            // Compare with style default if available
                            if (styleDefaultShading != null && cellShading != styleDefaultShading)
                            {
                                overrides.Add(new CellOverride(rowId, cellIdx, 
                                    $"Shading: {cellShading} (style default: {styleDefaultShading})"));
                            }
                            else if (styleDefaultShading == null)
                            {
                                overrides.Add(new CellOverride(rowId, cellIdx, 
                                    $"Shading: {cellShading}"));
                            }
                            // If it matches style default, don't report as override
                        }
                    }

                    // Check for text direction override
                    var textDirection = tcPr.Element(Namespaces.W + "textDirection");
                    if (textDirection != null)
                    {
                        var val = textDirection.Attribute(Namespaces.W + "val")?.Value;
                        overrides.Add(new CellOverride(rowId, cellIdx, 
                            $"Text direction: {val}"));
                    }

                    // Check for vertical alignment override
                    var vAlign = tcPr.Element(Namespaces.W + "vAlign");
                    if (vAlign != null)
                    {
                        var val = vAlign.Attribute(Namespaces.W + "val")?.Value;
                        if (val != null && val != "top") // top is default, only show non-default
                        {
                            overrides.Add(new CellOverride(rowId, cellIdx, 
                                $"vAlign: {val}"));
                        }
                    }

                    // Check for noWrap
                    var noWrap = tcPr.Element(Namespaces.W + "noWrap");
                    if (noWrap != null)
                    {
                        overrides.Add(new CellOverride(rowId, cellIdx, "noWrap enabled"));
                    }

                    // Check for cell margins/padding override
                    var tcMar = tcPr.Element(Namespaces.W + "tcMar");
                    if (tcMar != null)
                    {
                        overrides.Add(new CellOverride(rowId, cellIdx, "Custom cell margins"));
                    }
                }
                
                gridPos += span;
            }
        }

        return overrides;
    }

    /// <summary>
    /// Renders row-level overrides that may cause unexpected behavior.
    /// </summary>
    private void RenderRowOverrides(StringBuilder sb, XElement table)
    {
        var rows = ViewBlocks.Rows(table).ToList();
        var rowOverrides = new List<(string RowId, List<string> Overrides)>();

        for (int rowIdx = 0; rowIdx < rows.Count; rowIdx++)
        {
            var row = rows[rowIdx];
            var rowId = row.Attribute(Namespaces.W14 + "paraId")?.Value ?? $"row{rowIdx}";
            var trPr = row.Element(Namespaces.W + "trPr");
            
            if (trPr == null) continue;

            var overrides = new List<string>();

            // Header row setting
            var tblHeader = trPr.Element(Namespaces.W + "tblHeader");
            if (tblHeader != null)
            {
                overrides.Add("tblHeader (repeats on each page)");
            }

            // Can't split across pages
            var cantSplit = trPr.Element(Namespaces.W + "cantSplit");
            if (cantSplit != null)
            {
                overrides.Add("cantSplit");
            }

            // Fixed row height
            var trHeight = trPr.Element(Namespaces.W + "trHeight");
            if (trHeight != null)
            {
                var val = trHeight.Attribute(Namespaces.W + "val")?.Value;
                var rule = trHeight.Attribute(Namespaces.W + "hRule")?.Value ?? "atLeast";
                overrides.Add($"height: {TwipsToInches(val)}\" ({rule})");
            }

            // Row justification (alignment)
            var jc = trPr.Element(Namespaces.W + "jc");
            if (jc != null)
            {
                var val = jc.Attribute(Namespaces.W + "val")?.Value;
                overrides.Add($"jc: {val}");
            }

            // Hidden row
            var hidden = trPr.Element(Namespaces.W + "hidden");
            if (hidden != null)
            {
                overrides.Add("HIDDEN");
            }

            if (overrides.Count > 0)
            {
                rowOverrides.Add((rowId, overrides));
            }
        }

        if (rowOverrides.Count == 0)
        {
            return;
        }

        sb.AppendLine("### Row-Level Properties");
        sb.AppendLine();

        foreach (var (rowId, overrides) in rowOverrides)
        {
            sb.AppendLine($"- **`{rowId}`:** {string.Join(", ", overrides)}");
        }
        sb.AppendLine();
    }

    #endregion

    #region Diagnostics

    private void RenderDiagnostics(StringBuilder sb, List<XElement> tables)
    {
        var allIssues = new List<(string tableId, string issue)>();

        foreach (var table in tables)
        {
            var tableId = GetFirstRowId(table);
            var issues = DetectTableIssues(table);
            foreach (var issue in issues)
            {
                allIssues.Add((tableId, issue));
            }
        }

        if (allIssues.Count == 0)
        {
            sb.AppendLine("## Diagnostics");
            sb.AppendLine();
            sb.AppendLine("✓ No table structure issues detected.");
            sb.AppendLine();
            return;
        }

        sb.AppendLine("## Diagnostics");
        sb.AppendLine();
        sb.AppendLine($"Found **{allIssues.Count}** issue(s):");
        sb.AppendLine();

        foreach (var (tableId, issue) in allIssues)
        {
            sb.AppendLine($"- `{tableId}`: {issue}");
        }
        sb.AppendLine();
    }

    private List<string> DetectTableIssues(XElement table)
    {
        var issues = new List<string>();
        var gridColCount = GetGridColumnCount(table);
        var rows = ViewBlocks.Rows(table).ToList();

        // Issue 1: Row span doesn't match grid
        for (int rowIdx = 0; rowIdx < rows.Count; rowIdx++)
        {
            var row = rows[rowIdx];
            var rowId = row.Attribute(Namespaces.W14 + "paraId")?.Value ?? $"row{rowIdx}";
            var cells = TableHelpers.GetRowCells(row);
            // Omitted leading/trailing grid columns (gridBefore/gridAfter) count, as in fix_table_grid.
            var gridBefore = TableHelpers.GetGridBefore(row);
            var gridAfter = TableHelpers.GetGridAfter(row);
            var totalSpan = gridBefore + cells.Sum(c => GetGridSpan(c)) + gridAfter;

            if (totalSpan != gridColCount)
            {
                var omitted = gridBefore + gridAfter > 0
                    ? $" (including {gridBefore} omitted before and {gridAfter} after)"
                    : "";
                issues.Add($"Row `{rowId}` spans {totalSpan} columns{omitted} but grid has {gridColCount}");
            }
        }

        // Issue 2: Orphaned vMerge continuation (no restart above)
        var vMergeStarts = new Dictionary<int, int>(); // column -> row where restart is

        for (int rowIdx = 0; rowIdx < rows.Count; rowIdx++)
        {
            var row = rows[rowIdx];
            var rowId = row.Attribute(Namespaces.W14 + "paraId")?.Value ?? $"row{rowIdx}";
            var cells = TableHelpers.GetRowCells(row);
            var gridPos = TableHelpers.GetGridBefore(row);

            // As in fix_orphaned_merges, a merge cannot continue through grid columns this row does not cover.
            var coveredStarts = TableHelpers.GetCellGridLayout(row).Select(c => c.Start).ToHashSet();
            foreach (var start in vMergeStarts.Keys.Where(k => !coveredStarts.Contains(k)).ToList())
                vMergeStarts.Remove(start);

            for (int cellIdx = 0; cellIdx < cells.Count; cellIdx++)
            {
                var cell = cells[cellIdx];
                var vMerge = GetVMergeState(cell);
                var span = GetGridSpan(cell);

                if (vMerge == "restart")
                {
                    vMergeStarts[gridPos] = rowIdx;
                }
                else if (vMerge == "continue")
                {
                    if (!vMergeStarts.ContainsKey(gridPos))
                    {
                        issues.Add($"Row `{rowId}` cell {cellIdx}: vMerge continuation without restart above");
                    }
                }
                else
                {
                    // No vMerge - clear any previous restart
                    vMergeStarts.Remove(gridPos);
                }

                gridPos += span;
            }
        }

        // Issue 3: Very uneven column widths (potential formatting issue)
        var tblGrid = table.Element(Namespaces.W + "tblGrid");
        if (tblGrid != null)
        {
            var gridCols = tblGrid.Elements(Namespaces.W + "gridCol").ToList();
            var widths = gridCols
                .Select(c => ViewUnits.TryParseTwips(c.Attribute(Namespaces.W + "w")?.Value, out var w) ? w : 0)
                .ToList();

            if (widths.Count > 1 && widths.Max() > 0)
            {
                var avg = widths.Average();
                var maxDev = widths.Max(w => Math.Abs(w - avg) / avg);
                if (maxDev > 3.0) // More than 3x deviation from average
                {
                    issues.Add("Column widths are very uneven (may indicate layout issues)");
                }
            }
        }

        return issues;
    }

    #endregion

    #region Helper Methods

    private List<XElement> FindAllTables(DocumentStructure structure)
    {
        var tables = new List<XElement>();

        // Document body (including nested tables; never the mc:Fallback duplicates)
        var body = structure.Document.Root?.Element(Namespaces.W + "body");
        if (body != null)
        {
            tables.AddRange(body.Descendants(Namespaces.W + "tbl").Where(t => !ViewBlocks.InFallback(t)));
        }

        // Headers and footers
        foreach (var hfPart in structure.HeaderFooterParts.Values)
        {
            tables.AddRange(hfPart.Content.Descendants(Namespaces.W + "tbl").Where(t => !ViewBlocks.InFallback(t)));
        }

        return tables;
    }

    private XElement? FindTableByTarget(List<XElement> tables, string targetId)
    {
        foreach (var table in tables)
        {
            var rows = ViewBlocks.Rows(table);
            if (rows.Any(r => r.Attribute(Namespaces.W14 + "paraId")?.Value == targetId))
            {
                return table;
            }
        }

        // A paragraph inside a cell selects its innermost table.
        foreach (var table in tables)
        {
            var paragraph = table.Descendants(Namespaces.W + "p")
                .FirstOrDefault(p => p.Attribute(Namespaces.W14 + "paraId")?.Value == targetId);
            if (paragraph != null && paragraph.Ancestors(Namespaces.W + "tbl").First() == table)
                return table;
        }
        return null;
    }

    private string GetFirstRowId(XElement table)
    {
        return ViewBlocks.FirstRowId(table) ?? "no-id";
    }

    private int GetGridColumnCount(XElement table)
    {
        var tblGrid = table.Element(Namespaces.W + "tblGrid");
        return tblGrid?.Elements(Namespaces.W + "gridCol").Count() ?? 0;
    }

    private int GetGridSpan(XElement cell)
    {
        var span = cell.Element(Namespaces.W + "tcPr")?
            .Element(Namespaces.W + "gridSpan")?
            .Attribute(Namespaces.W + "val")?.Value;
        return span != null && int.TryParse(span, out var s) ? s : 1;
    }

    private string? GetVMergeState(XElement cell)
    {
        var vMerge = cell.Element(Namespaces.W + "tcPr")?
            .Element(Namespaces.W + "vMerge");
        
        if (vMerge == null) return null;
        
        var val = vMerge.Attribute(Namespaces.W + "val")?.Value;
        return val ?? "continue"; // No val attribute means continuation
    }

    private bool HasMergedCells(XElement table)
    {
        var rows = ViewBlocks.Rows(table);
        foreach (var row in rows)
        {
            var cells = TableHelpers.GetRowCells(row);
            foreach (var cell in cells)
            {
                if (GetGridSpan(cell) > 1) return true;
                if (GetVMergeState(cell) != null) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Gets the text content of a single paragraph, truncated to maxLength.
    /// </summary>
    private string GetCellText(XElement paragraph, int maxLength)
    {
        // Visible paragraph text (line breaks, special characters, field results; no instructions)
        var text = ViewText.SingleLine(ViewText.GetPlainText(paragraph));
        if (text.Length > maxLength)
        {
            return text.Substring(0, maxLength - 1) + "…";
        }
        return string.IsNullOrEmpty(text) ? "(empty)" : text;
    }

    private string TwipsToInches(string? twips)
    {
        // Bare twips or universal measures ("1in", "2.5cm"); unparseable values are shown raw
        return twips == null ? "?" : ViewUnits.TwipsToInches(twips);
    }

    private string FormatWidth(string? w, string type)
    {
        if (w == null) return "auto";

        return type switch
        {
            "pct" => ViewUnits.PercentWidth(w),
            "dxa" => $"{TwipsToInches(w)}\"",
            "auto" => "auto",
            _ => $"{w} ({type})"
        };
    }

    #endregion
}
