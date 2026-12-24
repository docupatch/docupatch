using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands.Table;

/// <summary>
/// Handles table-level property modifications.
/// </summary>
public class TablePropertyCommands
{
    private readonly ILogger<TablePropertyCommands> _logger;

    public TablePropertyCommands(ILogger<TablePropertyCommands> logger)
    {
        _logger = logger;
    }

    public void EditTableProperties(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.EditTable);
        var element = context.GetTargetElement(targetId);

        // Find the table
        XElement table;
        if (element.Name.LocalName == "tbl")
        {
            table = element;
        }
        else if (element.Name.LocalName == "tr")
        {
            table = element.Parent!;
        }
        else
        {
            table = element.Ancestors(Namespaces.W + "tbl").FirstOrDefault()
                ?? throw new InvalidCommandException($"Element {targetId} is not in a table");
        }

        // Check the every-row and every-cell options before anything changes.
        var vAlign = command.EffectiveVAlign != null ? TableHelpers.ParseCellVerticalAlignment(command.EffectiveVAlign) : null;
        int? rowHeight = command.RowHeight != null ? TableHelpers.ParseTwips(command.RowHeight, "row_height") : null;
        if (command.HeightRule != null && rowHeight == null)
            throw new InvalidCommandException("height_rule needs row_height", "Add \"row_height\", e.g. \"0.3in\".");
        var heightRule = TableHelpers.ParseHeightRule(command.HeightRule);
        var cellMargins = ParseCellMargins(command);
        var clearCellPadding = command.ClearCellPadding == true;
        var everyRow = vAlign != null || rowHeight != null || clearCellPadding;
        var rows = everyRow ? TableHelpers.GetTableRows(table) : [];
        if (rows.Count > 0 && rows.Any(row => row.Parent != table))
            throw new InvalidCommandException(
                "valign, row_height and clear_cell_padding cannot change this table: some of its rows are inside a content control (for example a repeating section)",
                "Edit the cell paragraphs directly, or remove the content controls first with remove_content_controls.");

        var tblPr = table.Element(Namespaces.W + "tblPr") ?? new XElement(Namespaces.W + "tblPr");
        if (table.Element(Namespaces.W + "tblPr") == null)
        {
            var tblGrid = table.Element(Namespaces.W + "tblGrid");
            if (tblGrid != null)
                tblGrid.AddBeforeSelf(tblPr);
            else
                table.AddFirst(tblPr);
        }

        // Apply properties
        ApplyWidth(command, tblPr);
        ApplyAlignment(command, tblPr);
        ApplyBorders(command, tblPr);
        ApplyStyle(command, tblPr, context);
        ApplyIndent(command, tblPr);
        ApplyLayout(command, tblPr);
        ApplyLook(command, tblPr);
        ApplyCellMargins(cellMargins, tblPr);

        var clearedCells = 0;
        foreach (var row in rows)
        {
            if (rowHeight is int height)
                TableHelpers.SetRowHeight(row, height, heightRule);
            if (vAlign != null)
                foreach (var cell in TableHelpers.GetRowCells(row))
                    TableHelpers.SetCellVerticalAlignment(TableHelpers.GetOrCreateCellProperties(cell), vAlign);
            if (clearCellPadding)
                foreach (var cell in TableHelpers.GetRowCells(row))
                {
                    var tcMar = cell.Element(Namespaces.W + "tcPr")?.Element(Namespaces.W + "tcMar");
                    if (tcMar == null) continue;
                    tcMar.Remove();
                    clearedCells++;
                }
        }

        var details = "Updated table properties";
        if (vAlign != null || rowHeight != null)
            details += $"; set {(vAlign != null && rowHeight != null ? "vertical alignment and row height" : vAlign != null ? "vertical alignment" : "row height")} on all {rows.Count} row(s)";
        if (cellMargins.Count > 0)
            details += "; default cell margins now " + DescribeCellMargins(tblPr);
        if (clearCellPadding)
            details += clearedCells == 0
                ? "; no cell had margins of its own"
                : $"; removed the own margins of {clearedCells} cell(s), so every cell uses the table's";
        else if (cellMargins.Count > 0 && CountCellsWithOwnMargins(table) is > 0 and var overriding)
            details += $" - note: {overriding} cell(s) keep margins of their own and ignore these; add \"clear_cell_padding\": true to make them follow the table";

        result.ModifiedId = targetId;
        result.Details = details;
        _logger.LogDebug("Updated table properties for {TargetId}", targetId);
    }

    private static readonly string[] MarginSides = ["top", "left", "bottom", "right"];

    /// <summary>The cell margins <c>padding</c> sets, by side (top, left, bottom, right), checked before anything changes.</summary>
    private static Dictionary<string, int> ParseCellMargins(Command command)
    {
        var margins = new Dictionary<string, int>();
        if (command.Padding != null)
        {
            if (string.Equals(command.Padding.Trim(), TableCellCommands.TablePadding, StringComparison.OrdinalIgnoreCase))
                throw new InvalidCommandException(
                    "padding \"table\" applies to edit_cell, where it removes a cell's own margins",
                    "On edit_table, padding sets the table's default cell margins: give a size such as \"0.08in\" or " +
                    "{\"left\": \"0.08in\", \"right\": \"0.08in\"}. To make every cell use them, add \"clear_cell_padding\": true.");
            var twips = TableHelpers.ParseTwips(command.Padding, "padding");
            foreach (var side in MarginSides) margins[side] = twips;
        }
        else if (command.PaddingObject is JsonElement sides)
        {
            foreach (var property in sides.EnumerateObject())
            {
                var side = MarginSides.FirstOrDefault(s => s.Equals(property.Name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidCommandException($"Unknown padding side '{property.Name}'",
                        "Use top, left, bottom and right, e.g. {\"left\": \"0.08in\", \"right\": \"0.08in\"}");
                var value = property.Value;
                margins[side] = TableHelpers.ParseTwips(
                    value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText(), $"{side} padding");
            }
            if (margins.Count == 0)
                throw new InvalidCommandException("padding names no side", "Use top, left, bottom and/or right, e.g. {\"left\": \"0.08in\"}");
        }
        return margins;
    }

    /// <summary>
    /// Sets the named sides of the table's default cell margins (tblCellMar); sides not named keep their value.
    /// "left"/"right" also replace the bidi-neutral "start"/"end" spellings of the same side.
    /// </summary>
    private static void ApplyCellMargins(Dictionary<string, int> margins, XElement tblPr)
    {
        if (margins.Count == 0) return;

        var tblCellMar = OoxmlOrder.GetOrAdd(tblPr, "tblCellMar", OoxmlOrder.TableProperties);

        foreach (var (side, twips) in margins)
        {
            var alias = side switch { "left" => "start", "right" => "end", _ => null };
            if (alias != null) tblCellMar.Element(Namespaces.W + alias)?.Remove();
            tblCellMar.Element(Namespaces.W + side)?.Remove();
            tblCellMar.Add(new XElement(Namespaces.W + side,
                new XAttribute(Namespaces.W + "w", twips),
                new XAttribute(Namespaces.W + "type", "dxa")));
        }

        // Schema order: top, start/left, bottom, end/right.
        var order = new[] { "top", "start", "left", "bottom", "end", "right" };
        var sorted = tblCellMar.Elements().OrderBy(e => Array.IndexOf(order, e.Name.LocalName) is var i && i < 0 ? order.Length : i).ToList();
        tblCellMar.RemoveNodes();
        tblCellMar.Add(sorted);
    }

    private static string DescribeCellMargins(XElement tblPr)
    {
        var tblCellMar = tblPr.Element(Namespaces.W + "tblCellMar");
        if (tblCellMar == null) return "unset";
        return string.Join(", ", tblCellMar.Elements().Select(e =>
            $"{e.Name.LocalName} {FormatMargin(e)}"));
    }

    private static string FormatMargin(XElement side)
    {
        var w = side.Attribute(Namespaces.W + "w")?.Value;
        return side.Attribute(Namespaces.W + "type")?.Value is null or "dxa" && int.TryParse(w, out var twips)
            ? (twips / 1440.0).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "in"
            : w ?? "?";
    }

    private static int CountCellsWithOwnMargins(XElement table) =>
        TableHelpers.GetTableRows(table).SelectMany(TableHelpers.GetRowCells)
            .Count(cell => cell.Element(Namespaces.W + "tcPr")?.Element(Namespaces.W + "tcMar") != null);

    private void ApplyWidth(Command command, XElement tblPr)
    {
        if (command.Width == null) return;

        OoxmlOrder.Set(tblPr, TableHelpers.CreateWidthElement("tblW",
            TableHelpers.ParsePreferredWidth(command.Width, "table width")), OoxmlOrder.TableProperties);
    }

    private void ApplyAlignment(Command command, XElement tblPr)
    {
        if (command.Alignment == null) return;

        OoxmlOrder.Set(tblPr, new XElement(Namespaces.W + "jc",
            new XAttribute(Namespaces.W + "val", TableHelpers.ParseTableAlignment(command.Alignment))), OoxmlOrder.TableProperties);
    }

    private void ApplyBorders(Command command, XElement tblPr)
    {
        if (command.Borders == null) return;

        OoxmlOrder.Set(tblPr, TableHelpers.CreateTableBorders(command.Borders), OoxmlOrder.TableProperties);
    }

    private void ApplyStyle(Command command, XElement tblPr, CommandContext context)
    {
        if (command.Style == null) return;

        var styleId = TableHelpers.ResolveTableStyleId(context.Structure.Styles, command.Style);
        OoxmlOrder.Set(tblPr, new XElement(Namespaces.W + "tblStyle",
            new XAttribute(Namespaces.W + "val", styleId)), OoxmlOrder.TableProperties);
    }

    private void ApplyIndent(Command command, XElement tblPr)
    {
        if (command.TableIndent == null) return;

        OoxmlOrder.Set(tblPr, new XElement(Namespaces.W + "tblInd",
            new XAttribute(Namespaces.W + "w", TableHelpers.ParseTwips(command.TableIndent, "table indent", allowNegative: true)),
            new XAttribute(Namespaces.W + "type", "dxa")), OoxmlOrder.TableProperties);
    }

    private void ApplyLayout(Command command, XElement tblPr)
    {
        if (command.Layout == null) return;

        OoxmlOrder.Set(tblPr, new XElement(Namespaces.W + "tblLayout",
            new XAttribute(Namespaces.W + "type", TableHelpers.ParseTableLayout(command.Layout))), OoxmlOrder.TableProperties);
    }

    private void ApplyLook(Command command, XElement tblPr)
    {
        if (command.Look == null) return;

        // Only the options given change; the rest keep the table's current look.
        OoxmlOrder.Set(tblPr, TableHelpers.BuildTableLook(command.Look, tblPr.Element(Namespaces.W + "tblLook")),
            OoxmlOrder.TableProperties);
    }
}
