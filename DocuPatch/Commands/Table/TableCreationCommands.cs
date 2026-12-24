using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using DocuPatch.Parsing;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands.Table;

/// <summary>
/// Handles table creation operations.
/// </summary>
public class TableCreationCommands
{
    private readonly ILogger<TableCreationCommands> _logger;

    public TableCreationCommands(ILogger<TableCreationCommands> logger)
    {
        _logger = logger;
    }

    public void Execute(Command command, CommandContext context, CommandResult result)
    {
        // Table is specified as 2D array: [["H1","H2"],["A","B"]]
        var tableData = ParseTableData(command.Table);
        if (tableData.Count == 0 || tableData.All(r => r.Count == 0))
            throw new InvalidCommandException("Table must have at least one row and column");

        // Rows may differ in length: the table is as wide as its longest row and shorter rows are
        // padded with empty cells, so no supplied value is dropped.
        var colCount = tableData.Max(r => r.Count);

        // Support both standalone {"table": ...} and positioned {"add_after": "ID", "table": ...}
        var position = command.AddAfter ?? command.AddBefore ?? command.After ?? command.Before ?? "last";
        var isBeforePosition = command.AddBefore != null || command.Before != null;
        
        // Resolve a direction-aware cursor so repeated insertions retain command order.
        var requestedPosition = isBeforePosition ? "before" : "after";
        var (targetId, resolvedPosition, cursorKey) = context.ResolveInsertionTarget(position, requestedPosition);

        // Reject nested tables
        XElement? anchorElement = null;
        if (targetId != "first" && targetId != "last")
        {
            anchorElement = context.GetTargetElement(targetId);
            TableHelpers.RejectIfInsideTableCell(anchorElement, "create table");
        }
        var body = context.Reader.GetBody(context.Structure);

        // "last" and "first" are placed by the block at that end of the body, so the table takes the
        // same indent whether or not an earlier command in the batch resolved the position to an ID.
        var placedBy = anchorElement ?? (targetId == "last"
            ? body.Elements().LastOrDefault(e => e.Name == Namespaces.W + "p" || e.Name == Namespaces.W + "tbl")
            : body.Elements().FirstOrDefault(e => e.Name == Namespaces.W + "p" || e.Name == Namespaces.W + "tbl"));

        // Check every formatting option, and find the table to copy, before anything changes.
        var formatting = NewTableFormatting.Parse(command, context, colCount);
        var source = command.Like != null ? ResolveLikeTable(command.Like, context) : null;
        var sourceAlignment = source?.Element(Namespaces.W + "tblPr")?.Element(Namespaces.W + "jc")?.Attribute(Namespaces.W + "val")?.Value;

        // Create table element
        var table = new XElement(Namespaces.W + "tbl");

        // Add table properties
        var layout = ResolveLayout(command, context, body, targetId, placedBy,
            command.Alignment ?? sourceAlignment, formatting.ColumnWidths);
        var tblPr = CreateTableProperties(command, layout, context, source);
        table.Add(tblPr);

        // Add table grid (column definitions)
        var tblGrid = formatting.ColumnWidths != null
            ? new XElement(Namespaces.W + "tblGrid", formatting.ColumnWidths.Select(width =>
                new XElement(Namespaces.W + "gridCol", new XAttribute(Namespaces.W + "w", width))))
            : CreateTableGrid(colCount, layout.GridWidth);
        table.Add(tblGrid);

        // Track first row ID for result
        string? firstRowId = null;

        // Add rows
        for (int rowIdx = 0; rowIdx < tableData.Count; rowIdx++)
        {
            var rowData = tableData[rowIdx];
            var partUri = targetId is "first" or "last" ? "document" : context.GetPartNameForElement(context.GetTargetElement(targetId));
            var row = CreateTableRow(rowData, colCount, context, rowIdx == 0 && command.Header != false, command, partUri);
            if (source != null)
                CopyRowFormatting(source, row, rowIdx, command.Header);
            formatting.Apply(row, rowIdx);
            table.Add(row);

            var rowId = row.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (rowIdx == 0 && rowId != null)
                firstRowId = rowId;
            
            // Track all row IDs for batch feedback
            if (rowId != null)
                result.CreatedIds.Add(rowId);
        }

        // Insert table at position
        if (targetId == "first")
        {
            body.AddFirst(table);
        }
        else if (targetId == "last")
        {
            // Insert before final sectPr if present
            var sectPr = body.Element(Namespaces.W + "sectPr");
            if (sectPr != null)
                sectPr.AddBeforeSelf(table);
            else
                body.Add(table);
        }
        else
        {
            var anchor = context.GetTargetElement(targetId);
            
            // Use helper to escape SDT containers and handle table rows
            anchor = CommandHelpers.GetInsertionAnchor(anchor);
            
            if (resolvedPosition == "before")
                anchor.AddBeforeSelf(table);
            else
                anchor.AddAfterSelf(table);
        }

        // Register all new paragraph IDs
        TableHelpers.RegisterTableElements(table, context.Structure, context);

        // Word joins tables that touch into one table, so a table placed directly against another
        // gets an empty paragraph between them, as Word's own Insert Table leaves.
        var separators = TableHelpers.SeparateFromAdjacentTables(table, context);

        // Like Word, keep a paragraph after a table that ends a cell, header/footer, or note:
        // those containers must end with w:p.
        // Content-control and custom XML wrappers are transparent, so check the real block container.
        var container = table.Ancestors().FirstOrDefault(e => e.Name != Namespaces.W + "sdtContent" &&
            e.Name != Namespaces.W + "sdt" && e.Name != Namespaces.W + "customXml");
        if (container != null && container.Name != Namespaces.W + "body")
            TableHelpers.EnsureEndsWithParagraph(container, context, context.GetPartNameForElement(table.Elements(Namespaces.W + "tr").First()));

        // Remove template placeholder if this is first content added
        TableHelpers.RemoveTemplatePlaceholder(context);

        result.CreatedId = firstRowId;
        result.InsertionTargetId = cursorKey;
        result.Details = $"Added table {tableData.Count}×{colCount}" + layout.Note +
            (source != null ? $", formatted like table {ViewFirstRowId(source)}" : "") +
            (separators.Count > 0
                ? $"; added empty paragraph {string.Join(", ", separators)} to keep it separate from the adjacent table (tables that touch are one table in Word)"
                : "");
        _logger.LogDebug("Added table with {Rows} rows and {Cols} columns", tableData.Count, colCount);
    }

    private List<List<string>> ParseTableData(object? tableObj)
    {
        if (tableObj == null)
            return new List<List<string>>();

        if (tableObj is JsonElement jsonElement)
        {
            var result = new List<List<string>>();
            if (jsonElement.ValueKind == JsonValueKind.Array)
            {
                var rowIndex = 0;
                foreach (var row in jsonElement.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Array)
                        throw new InvalidCommandException(
                            $"Table row {rowIndex} must be an array of cell values",
                            "Use a 2D array such as {\"table\": [[\"H1\", \"H2\"], [\"A\", \"B\"]]}.");
                    var rowList = new List<string>();
                    var cellIndex = 0;
                    foreach (var cell in row.EnumerateArray())
                    {
                        rowList.Add(cell.ValueKind switch
                        {
                            JsonValueKind.String => cell.GetString()!,
                            JsonValueKind.Number => cell.GetRawText(),
                            _ => throw new InvalidCommandException(
                                $"Table cell [{rowIndex}][{cellIndex}] must be a string or number, not {cell.ValueKind.ToString().ToLowerInvariant()}",
                                "Write each cell as text, e.g. \"\" for an empty cell.")
                        });
                        cellIndex++;
                    }
                    result.Add(rowList);
                    rowIndex++;
                }
            }
            return result;
        }

        return new List<List<string>>();
    }

    /// <summary>Where the new table sits: its left indent, preferred width, total grid width, and a result note.</summary>
    private readonly record struct TableLayout(int Indent, (int Width, string Type) Width, int GridWidth, string Note);

    /// <summary>
    /// Like Word's Insert Table (measured in Word 16), a table added next to a paragraph takes that
    /// paragraph's effective left indent (direct, style, or list level; first-line, hanging, and right indents
    /// do not count) as its w:tblInd, and its columns share the text width that remains. An explicit `indent`
    /// replaces the inherited one, and an explicit `width` is kept as given. Centered and right-aligned tables
    /// inherit no indent: Word ignores w:tblInd for them.
    /// </summary>
    private static TableLayout ResolveLayout(Command command, CommandContext context, XElement body, string targetId,
        XElement? anchorElement, string? requestedAlignment, int[]? columnWidths)
    {
        var textWidth = TableHelpers.GetTextWidth(body, anchorElement);

        var alignment = requestedAlignment != null ? TableHelpers.ParseTableAlignment(requestedAlignment) : null;
        var inherited = false;
        int indent;
        if (command.TableIndent != null)
        {
            indent = TableHelpers.ParseTwips(command.TableIndent, "table indent", allowNegative: true);
        }
        else if (anchorElement?.Name == Namespaces.W + "p" && alignment is null or "left" or "start")
        {
            indent = new IndentResolver(context.Structure).GetEffectiveIndent(anchorElement).Left;
            inherited = indent != 0;
        }
        else
        {
            indent = 0;
        }

        var remaining = Math.Max(textWidth - indent, 720);
        if (columnWidths != null)
        {
            // Given column widths make the table exactly as wide as they add up to.
            var total = columnWidths.Sum();
            var placedBy = anchorElement?.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;
            var indentNote = inherited ? $", indented {Inches(indent)} to match the paragraph it was placed by ({placedBy})" : "";
            return new TableLayout(indent, (total, "dxa"), total, indentNote + $", {Inches(total)} wide (column_widths)");
        }
        (int Width, string Type) width = command.Width != null
            ? TableHelpers.ParsePreferredWidth(command.Width, "table width")
            : indent != 0 ? (remaining, "dxa") : (5000, "pct");

        // Word measures a percentage width from the full text width wherever the table starts, so an
        // indented "100%" table would run past the right margin by its indent. Take the percentage of
        // the width that remains instead.
        var percentOfRemaining = width.Type == "pct" && indent != 0;
        if (percentOfRemaining)
            width = (Math.Max((int)((long)remaining * width.Width / 5000), 1), "dxa");

        var gridWidth = width.Type switch
        {
            "dxa" => width.Width,
            "pct" => (int)((long)textWidth * width.Width / 5000),
            _ => remaining,
        };

        var placedById = anchorElement?.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;
        var note = inherited ? $", indented {Inches(indent)} to match the paragraph it was placed by ({placedById})" : "";
        if (percentOfRemaining)
            note += $", {Inches(width.Width)} wide ({command.Width!.Trim()} of the width left after the indent)";
        else if (inherited && command.Width == null)
            note += $", {Inches(remaining)} wide";
        return new TableLayout(indent, width, Math.Max(gridWidth, 720), note);
    }

    private static string Inches(int twips) =>
        $"{WordUnits.TwipsToInches(twips).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}in";

    private XElement CreateTableProperties(Command command, TableLayout layout, CommandContext context, XElement? source)
    {
        if (source != null)
            return CreateTablePropertiesLike(command, layout, context, source);

        var tblPr = new XElement(Namespaces.W + "tblPr");

        // Table style
        if (command.Style != null)
        {
            var styleId = TableHelpers.ResolveTableStyleId(context.Structure.Styles, command.Style);
            tblPr.Add(new XElement(Namespaces.W + "tblStyle",
                new XAttribute(Namespaces.W + "val", styleId)));
        }

        // Table width ("100%" = 5000 fiftieths of a percent; "auto"; or an absolute size)
        tblPr.Add(TableHelpers.CreateWidthElement("tblW", layout.Width));

        if (layout.Indent != 0)
        {
            tblPr.Add(new XElement(Namespaces.W + "tblInd",
                new XAttribute(Namespaces.W + "w", layout.Indent),
                new XAttribute(Namespaces.W + "type", "dxa")));
        }

        // Table alignment (CT_TblPr: jc precedes tblBorders)
        if (command.Alignment != null)
        {
            tblPr.Add(new XElement(Namespaces.W + "jc",
                new XAttribute(Namespaces.W + "val", TableHelpers.ParseTableAlignment(command.Alignment))));
        }

        // Table borders (only if no style or explicitly set)
        if (command.Borders != null)
        {
            tblPr.Add(TableHelpers.CreateTableBorders(command.Borders));
        }
        else if (command.Style == null)
        {
            // Default single borders if no style applied
            tblPr.Add(TableHelpers.CreateTableBorders("single"));
        }

        // Table look (for styled tables)
        tblPr.Add(TableHelpers.BuildTableLook(command.Look, existing: null));

        OoxmlOrder.Sort(tblPr, OoxmlOrder.TableProperties);
        return tblPr;
    }

    /// <summary>
    /// Table properties copied from <paramref name="source"/>: style, alignment, borders, shading, cell
    /// spacing and margins, layout, look, and banding. Its width, indent, floating position, and accessibility
    /// title/description are not copied: the new table gets its own from where it is placed. Options given on
    /// the command replace what was copied.
    /// </summary>
    private static XElement CreateTablePropertiesLike(Command command, TableLayout layout, CommandContext context, XElement source)
    {
        var tblPr = TableHelpers.CopyPropertiesExcept(source.Element(Namespaces.W + "tblPr"),
            "tblW", "tblInd", "tblpPr", "tblOverlap", "tblCaption", "tblDescription", "tblPrChange")
            ?? new XElement(Namespaces.W + "tblPr");

        OoxmlOrder.Set(tblPr, TableHelpers.CreateWidthElement("tblW", layout.Width), OoxmlOrder.TableProperties);
        if (layout.Indent != 0)
            OoxmlOrder.Set(tblPr, new XElement(Namespaces.W + "tblInd",
                new XAttribute(Namespaces.W + "w", layout.Indent),
                new XAttribute(Namespaces.W + "type", "dxa")), OoxmlOrder.TableProperties);
        if (command.Style != null)
            OoxmlOrder.Set(tblPr, new XElement(Namespaces.W + "tblStyle", new XAttribute(Namespaces.W + "val",
                TableHelpers.ResolveTableStyleId(context.Structure.Styles, command.Style))), OoxmlOrder.TableProperties);
        if (command.Alignment != null)
            OoxmlOrder.Set(tblPr, new XElement(Namespaces.W + "jc",
                new XAttribute(Namespaces.W + "val", TableHelpers.ParseTableAlignment(command.Alignment))), OoxmlOrder.TableProperties);
        if (command.Borders != null)
            OoxmlOrder.Set(tblPr, TableHelpers.CreateTableBorders(command.Borders), OoxmlOrder.TableProperties);
        if (command.Look != null)
            OoxmlOrder.Set(tblPr, TableHelpers.BuildTableLook(command.Look, tblPr.Element(Namespaces.W + "tblLook")),
                OoxmlOrder.TableProperties);

        OoxmlOrder.Sort(tblPr, OoxmlOrder.TableProperties);
        return tblPr;
    }

    /// <summary>The table containing the element <c>like</c> names (any row or cell paragraph ID).</summary>
    private static XElement ResolveLikeTable(string like, CommandContext context)
    {
        var likeId = context.ResolveTargetId(like);
        var element = context.GetTargetElement(likeId);
        var table = TableHelpers.FindTable(element)
            ?? throw new InvalidCommandException($"'like' names {likeId}, which is not in a table",
                "Give the ID of any row, or of a paragraph in any cell, of the table whose formatting to copy.");
        if (TableHelpers.GetTableRows(table).Count == 0)
            throw new InvalidCommandException($"The table {likeId} is in has no rows to copy formatting from");
        return table;
    }

    private static string ViewFirstRowId(XElement table) =>
        TableHelpers.GetTableRows(table).FirstOrDefault()?.Attribute(Namespaces.W14 + "paraId")?.Value ?? "?";

    /// <summary>
    /// Gives a new row the formatting of the matching row of <paramref name="source"/>, as Word's Insert Row
    /// copies its neighbour: row properties (height, can't-split), row-level table exceptions, every cell's
    /// properties (shading, borders, margins, vertical alignment, no-wrap, text direction) and each cell's
    /// first paragraph and run formatting (paragraph style, alignment, spacing, bold...). The new first row
    /// copies the source's first row; every other row copies the source's first body row (the first row
    /// after the first that does not repeat as a header). Cell widths and merges are not copied. Only the
    /// first row can repeat as a header: from the source's first row, or as <c>header</c> says.
    /// </summary>
    private static void CopyRowFormatting(XElement source, XElement row, int rowIndex, bool? header)
    {
        var sourceRows = TableHelpers.GetTableRows(source);
        var bodyRow = sourceRows.Skip(1).FirstOrDefault(r =>
                          r.Element(Namespaces.W + "trPr")?.Element(Namespaces.W + "tblHeader") == null)
                      ?? sourceRows.ElementAtOrDefault(1) ?? sourceRows[0];
        var template = rowIndex == 0 && header != false ? sourceRows[0] : bodyRow;

        row.Element(Namespaces.W + "trPr")?.Remove();
        if (TableHelpers.CopyRowProperties(template) is { } rowProperties)
        {
            rowProperties.Elements(Namespaces.W + "gridBefore").Remove();
            rowProperties.Elements(Namespaces.W + "gridAfter").Remove();
            rowProperties.Elements(Namespaces.W + "wBefore").Remove();
            rowProperties.Elements(Namespaces.W + "wAfter").Remove();
            if (rowIndex > 0 || header == false)
                rowProperties.Elements(Namespaces.W + "tblHeader").Remove();
            if (rowProperties.HasElements)
                row.AddFirst(rowProperties);
        }
        if (rowIndex == 0 && header == true &&
            row.Element(Namespaces.W + "trPr")?.Element(Namespaces.W + "tblHeader") == null)
            OoxmlOrder.Set(TableHelpers.GetOrCreateRowProperties(row), new XElement(Namespaces.W + "tblHeader"),
                OoxmlOrder.RowProperties);
        if (TableHelpers.CopyRowTablePropertyExceptions(template) is { } exceptions)
            row.AddFirst(exceptions);

        var sourceCells = TableHelpers.GetRowCells(template);
        if (sourceCells.Count == 0) return;
        var cells = TableHelpers.GetRowCells(row);
        for (var i = 0; i < cells.Count; i++)
        {
            var sourceCell = sourceCells[Math.Min(i, sourceCells.Count - 1)];
            var tcPr = TableHelpers.GetOrCreateCellProperties(cells[i]);
            var copied = TableHelpers.CopyPropertiesExcept(sourceCell.Element(Namespaces.W + "tcPr"),
                "cnfStyle", "vMerge", "hMerge", "gridSpan", "tcW", "tcPrChange");
            foreach (var property in copied?.Elements().ToList() ?? [])
                OoxmlOrder.Set(tcPr, property, OoxmlOrder.CellProperties);
            TableHelpers.InheritCellParagraphFormatting(sourceCell, cells[i]);
        }
    }

    /// <summary>
    /// Formatting options for a new table's rows and cells, checked before the table is built:
    /// column_widths, header_style, cell_style, header_shading, valign, row_height, and height_rule.
    /// They apply after anything copied with <c>like</c>, so they win over it.
    /// </summary>
    private sealed record NewTableFormatting(int[]? ColumnWidths, string? HeaderStyle, string? CellStyle,
        string? HeaderFill, string? VAlign, int? RowHeight, string HeightRule)
    {
        public static NewTableFormatting Parse(Command command, CommandContext context, int columnCount)
        {
            int[]? widths = null;
            if (command.ColumnWidths != null)
            {
                if (command.ColumnWidths.Length != columnCount)
                    throw new InvalidCommandException(
                        $"column_widths gives {command.ColumnWidths.Length} width(s), but the table has {columnCount} column(s)",
                        "Give one width per column, e.g. \"column_widths\": [\"2in\", \"4.5in\"].");
                widths = command.ColumnWidths.Select((width, index) =>
                {
                    var twips = TableHelpers.ParseTwips(width, $"column_widths[{index}]");
                    return twips > 0 ? twips : throw new InvalidCommandException($"column_widths[{index}] must be greater than zero");
                }).ToArray();
            }

            var styles = context.Structure.Styles;
            var headerStyle = command.HeaderStyle != null
                ? Style.StyleHelpers.ResolveParagraphStyleId(styles, command.HeaderStyle, "header_style") : null;
            var cellStyle = command.CellStyle != null
                ? Style.StyleHelpers.ResolveParagraphStyleId(styles, command.CellStyle, "cell_style") : null;
            var headerFill = command.HeaderShading != null ? TableHelpers.ParseShadingFill(command.HeaderShading) : null;
            var vAlign = command.EffectiveVAlign != null ? TableHelpers.ParseCellVerticalAlignment(command.EffectiveVAlign) : null;
            int? rowHeight = command.RowHeight != null ? TableHelpers.ParseTwips(command.RowHeight, "row_height") : null;
            if (command.HeightRule != null && rowHeight == null)
                throw new InvalidCommandException("height_rule needs row_height", "Add \"row_height\", e.g. \"0.3in\".");
            var heightRule = TableHelpers.ParseHeightRule(command.HeightRule);
            return new NewTableFormatting(widths, headerStyle, cellStyle, headerFill, vAlign, rowHeight, heightRule);
        }

        public void Apply(XElement row, int rowIndex)
        {
            if (RowHeight is int height)
                TableHelpers.SetRowHeight(row, height, HeightRule);

            var style = rowIndex == 0 && HeaderStyle != null ? HeaderStyle : CellStyle;
            var cells = TableHelpers.GetRowCells(row);
            for (var i = 0; i < cells.Count; i++)
            {
                var tcPr = TableHelpers.GetOrCreateCellProperties(cells[i]);
                if (ColumnWidths != null)
                    OoxmlOrder.Set(tcPr, TableHelpers.CreateWidthElement("tcW", (ColumnWidths[i], "dxa")), OoxmlOrder.CellProperties);
                if (VAlign != null)
                    TableHelpers.SetCellVerticalAlignment(tcPr, VAlign);
                if (rowIndex == 0 && HeaderFill != null)
                    TableHelpers.SetCellShading(tcPr, HeaderFill);
                if (style != null)
                    foreach (var paragraph in cells[i].Elements(Namespaces.W + "p"))
                        TableHelpers.SetParagraphStyle(paragraph, style);
            }
        }
    }

    private XElement CreateTableGrid(int colCount, int totalWidth)
    {
        var tblGrid = new XElement(Namespaces.W + "tblGrid");

        // Even columns across the table's width; the leftover twips go to the last columns, as Word does.
        for (int i = 0; i < colCount; i++)
        {
            var colWidth = totalWidth / colCount + (i >= colCount - totalWidth % colCount ? 1 : 0);
            tblGrid.Add(new XElement(Namespaces.W + "gridCol",
                new XAttribute(Namespaces.W + "w", colWidth)));
        }

        return tblGrid;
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
