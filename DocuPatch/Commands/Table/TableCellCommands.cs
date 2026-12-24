using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands.Table;

/// <summary>
/// Handles table cell operations: edit content and properties.
/// </summary>
public class TableCellCommands
{
    private readonly ILogger<TableCellCommands> _logger;

    public TableCellCommands(ILogger<TableCellCommands> logger)
    {
        _logger = logger;
    }

    public void EditCell(Command command, CommandContext context, CommandResult result)
    {
        // Cell reference format: "ROW_ID[N]" where N is cell index
        var cellRef = command.EditCell!;
        var (rowId, cellIndex) = TableHelpers.ParseCellReference(cellRef, context);

        var row = context.GetTargetElement(rowId);
        // Element type validation: EditCell uses cell reference format, row validation happens via ParseCellReference

        var cells = TableHelpers.GetRowCells(row);
        if (cellIndex < 0 || cellIndex >= cells.Count)
            throw new InvalidCommandException($"Cell index {cellIndex} out of range (0-{cells.Count - 1})");

        var cell = cells[cellIndex];

        // Reject text/content - users should use edit command on paragraph ID instead
        if (command.Text != null || command.Content != null)
        {
            // Get the first paragraph ID to suggest in error
            var firstPara = cell.Element(Namespaces.W + "p");
            var paraId = firstPara?.Attribute(Namespaces.W14 + "paraId")?.Value ?? "PARA_ID";
            
            throw new InvalidCommandException(
                "edit_cell does not support text/content modification. " +
                "Use the 'edit' command on the paragraph ID inside the cell instead.",
                $"Use {{\"edit\": \"{paraId}\", \"text\": \"your content\"}} to edit paragraph content. " +
                "Use explore(view=\"tables\") or explore(view=\"full\") to see paragraph IDs inside cells.");
        }

        var tcPr = TableHelpers.GetOrCreateCellProperties(cell);

        // Apply cell properties only - text/content editing is done via edit command on paragraph IDs
        ApplyShading(command, tcPr);
        ApplyBorders(command, tcPr);
        ApplyWidth(command, tcPr);
        ApplyVerticalAlignment(command, tcPr);
        var paddingNote = ApplyPadding(command, tcPr);
        ApplyNoWrap(command, tcPr);

        var firstParaId = cell.Element(Namespaces.W + "p")?.Attribute(Namespaces.W14 + "paraId")?.Value;
        result.ModifiedId = firstParaId ?? rowId;
        result.Details = $"Edited cell properties for {cellRef}{paddingNote}";
        _logger.LogDebug("Edited cell properties {CellRef}", cellRef);
    }

    private void ApplyShading(Command command, XElement tcPr)
    {
        if (command.Shading == null) return;

        TableHelpers.SetCellShading(tcPr, TableHelpers.ParseShadingFill(command.Shading));
    }

    private void ApplyBorders(Command command, XElement tcPr)
    {
        // Build first so an invalid value leaves any existing borders intact
        XElement? borders = null;
        if (command.Borders is string borderStyle)
        {
            borders = TableHelpers.CreateCellBorders(borderStyle);
        }
        else if (command.BordersObject is JsonElement bordersObj)
        {
            borders = TableHelpers.CreateCellBordersFromObject(bordersObj);
        }
        if (borders == null) return;

        tcPr.Element(Namespaces.W + "tcBorders")?.Remove();
        OoxmlOrder.Insert(tcPr, borders, OoxmlOrder.CellProperties);
    }

    private void ApplyWidth(Command command, XElement tcPr)
    {
        if (command.Width == null) return;

        // tcW accepts absolute widths (dxa), percentages (pct), and auto.
        OoxmlOrder.Set(tcPr, TableHelpers.CreateWidthElement("tcW",
            TableHelpers.ParsePreferredWidth(command.Width, "cell width")), OoxmlOrder.CellProperties);
    }

    private void ApplyVerticalAlignment(Command command, XElement tcPr)
    {
        var verticalAlignment = command.EffectiveVAlign;
        if (verticalAlignment == null) return;

        TableHelpers.SetCellVerticalAlignment(tcPr, TableHelpers.ParseCellVerticalAlignment(verticalAlignment));
    }

    /// <summary>The value of <c>padding</c> that removes a cell's own margins, so it uses the table's.</summary>
    public const string TablePadding = "table";

    /// <returns>A note for the change report when the padding was reset to the table's, else "".</returns>
    private string ApplyPadding(Command command, XElement tcPr)
    {
        if (command.Padding == null && command.PaddingObject == null) return "";

        if (string.Equals(command.Padding?.Trim(), TablePadding, StringComparison.OrdinalIgnoreCase))
        {
            var own = tcPr.Element(Namespaces.W + "tcMar");
            own?.Remove();
            return own != null
                ? "; removed its own cell margins, so it uses the table's"
                : "; it already uses the table's cell margins";
        }

        var tcMar = new XElement(Namespaces.W + "tcMar");

        if (command.Padding != null)
        {
            // Uniform padding
            var twips = TableHelpers.ParseTwips(command.Padding, "padding");
            AddMarginElement(tcMar, "top", twips);
            AddMarginElement(tcMar, "left", twips);
            AddMarginElement(tcMar, "bottom", twips);
            AddMarginElement(tcMar, "right", twips);
        }
        else if (command.PaddingObject is JsonElement paddingObj)
        {
            // Per-side padding
            foreach (var side in new[] { "top", "left", "bottom", "right" })
            {
                if (paddingObj.TryGetProperty(side, out var value))
                    AddMarginElement(tcMar, side, TableHelpers.ParseTwips(
                        value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText(), $"{side} padding"));
            }
        }

        tcPr.Element(Namespaces.W + "tcMar")?.Remove();
        if (tcMar.HasElements)
            OoxmlOrder.Insert(tcPr, tcMar, OoxmlOrder.CellProperties);
        return "";
    }

    private void AddMarginElement(XElement tcMar, string side, int twips)
    {
        tcMar.Add(new XElement(Namespaces.W + side,
            new XAttribute(Namespaces.W + "w", twips),
            new XAttribute(Namespaces.W + "type", "dxa")));
    }

    private void ApplyNoWrap(Command command, XElement tcPr)
    {
        if (!command.NoWrap.HasValue) return;

        tcPr.Element(Namespaces.W + "noWrap")?.Remove();
        if (command.NoWrap.Value)
        {
            OoxmlOrder.Insert(tcPr, new XElement(Namespaces.W + "noWrap"), OoxmlOrder.CellProperties);
        }
    }
}
