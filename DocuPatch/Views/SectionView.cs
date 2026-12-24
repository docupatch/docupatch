using System.Text;
using System.Xml.Linq;
using DocuPatch.Commands.Table;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Views;

/// <summary>
/// SectionView: Drills into specific content by element ID.
/// Shows detailed content of an element and its children, with section context.
/// </summary>
public class SectionView
{
    private readonly ILogger<SectionView>? _logger;
    private DocumentStructure? _currentStructure;
    private ListNumberCalculator? _listNumberCalculator;
    private IndentResolver? _indentResolver;

    public SectionView(ILogger<SectionView>? logger = null)
    {
        _logger = logger;
    }

    /// <summary>
    /// Renders section view for a specific element.
    /// </summary>
    public string Render(DocumentStructure structure, string targetId)
    {
        Prepare(structure);
        return RenderTarget(structure, targetId);
    }

    /// <summary>
    /// Renders several targets, building the list-number and indent resolvers once.
    /// Each entry is followed by a horizontal rule.
    /// </summary>
    public string RenderMany(DocumentStructure structure, IReadOnlyCollection<string> targetIds)
    {
        Prepare(structure);
        var sb = new StringBuilder();
        sb.AppendLine($"# Bulk Section View ({targetIds.Count} elements)");
        sb.AppendLine();

        // Rows of the same table are shown together: the table once, then the cells of each requested row.
        var shownTables = new HashSet<XElement>();
        foreach (var targetId in targetIds)
        {
            var table = RowTable(structure, targetId);
            if (table != null && !shownTables.Add(table))
                continue;
            var rowIds = table == null ? null : targetIds.Where(id => RowTable(structure, id) == table).Distinct().ToList();
            sb.AppendLine(RenderTarget(structure, targetId, rowIds));
            sb.AppendLine();
            sb.AppendLine("---");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>The table of a row target, or null when the ID is not a table row.</summary>
    private static XElement? RowTable(DocumentStructure structure, string targetId) =>
        structure.AllElements.TryGetValue(targetId, out var entry) && entry.Element.Name == Namespaces.W + "tr"
            ? entry.Element.Ancestors(Namespaces.W + "tbl").FirstOrDefault()
            : null;

    private void Prepare(DocumentStructure structure)
    {
        _currentStructure = structure;
        _listNumberCalculator = new ListNumberCalculator(structure);
        _indentResolver = new IndentResolver(structure);
    }

    private string RenderTarget(DocumentStructure structure, string targetId, IReadOnlyList<string>? rowIds = null)
    {
        _logger?.LogDebug("Rendering SectionView for element {TargetId}", targetId);

        // Find the element
        if (!structure.AllElements.TryGetValue(targetId, out var entry))
        {
            var available = structure.AllElements.Keys.Take(10).ToList();
            _logger?.LogWarning("Element {TargetId} not found. Available: {Available}", targetId, string.Join(", ", available));
            throw new ElementNotFoundException(targetId, available);
        }

        var (part, element) = entry;
        var sb = new StringBuilder();

        // Header
        var elementType = GetElementType(element);
        var summary = GetElementSummary(element);
        var shownIds = rowIds is { Count: > 1 } ? string.Join(", ", rowIds) : targetId;
        sb.AppendLine($"## Section: {shownIds} {elementType}{(rowIds is { Count: > 1 } ? $" ({rowIds.Count} rows of one table)" : "")}");
        if (!string.IsNullOrEmpty(summary))
        {
            sb.AppendLine($"\"{summary}\"");
        }
        sb.AppendLine();

        // Show section context
        RenderLocationInfo(sb, structure, element, part);

        // Render based on element type
        if (element.Name == Namespaces.W + "p")
        {
            RenderParagraphDetail(sb, element);
        }
        else if (element.Name == Namespaces.W + "tbl")
        {
            RenderTableDetail(sb, element);
        }
        else if (element.Name == Namespaces.W + "tr")
        {
            // For table row, show the full table (the row may sit inside a row-level content control)
            var table = element.Ancestors(Namespaces.W + "tbl").FirstOrDefault();
            if (table != null)
            {
                RenderTableDetail(sb, table);
                foreach (var rowId in rowIds ?? [targetId])
                    if (structure.AllElements.TryGetValue(rowId, out var rowEntry))
                        RenderRowCells(sb, table, rowEntry.Element);
            }
        }
        else
        {
            // Generic element - show structure
            RenderGenericElement(sb, element, 0);
        }

        // Context: show neighbors
        sb.AppendLine();
        RenderContext(sb, structure, element, part);

        return sb.ToString();
    }

    private void RenderLocationInfo(StringBuilder sb, DocumentStructure structure, XElement element, string part)
    {
        // Part keys come from DocumentReader: "document", "header:rIdN", "footer:rIdN", "comments", ...
        if (part == "document")
        {
            // Section from the element's position in the body (works for cell, text-box, and content-control content)
            var section = ViewSections.SectionOf(structure, element);
            sb.AppendLine(section != null ? $"*Location: Body, Section {section}*" : "*Location: Body*");
        }
        else if (part.StartsWith("header:", StringComparison.Ordinal) || part.StartsWith("footer:", StringComparison.Ordinal))
        {
            var rId = part[(part.IndexOf(':') + 1)..];
            if (structure.HeaderFooterParts.TryGetValue(rId, out var headerFooter))
            {
                var context = headerFooter.GetSectionContext(structure.Sections.Count);
                var sectionInfo = string.IsNullOrEmpty(context) ? "" : $" ({context})";
                sb.AppendLine($"*Location: {headerFooter.GetDisplayName()}{sectionInfo}, {headerFooter.PartPath}*");
            }
            else
            {
                var kind = part.StartsWith("header:", StringComparison.Ordinal) ? "Header" : "Footer";
                sb.AppendLine($"*Location: {kind} ({rId})*");
            }
        }
        else
        {
            sb.AppendLine($"*Location: {part}*");
        }
        sb.AppendLine();
    }

    private void RenderParagraphDetail(StringBuilder sb, XElement paragraph)
    {
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? "no-id";
        var style = GetParagraphStyle(paragraph);
        
        sb.AppendLine($"[{paraId}] Paragraph");
        if (style != null)
        {
            var styleDetails = GetEnrichedStyleInfo(style);
            sb.AppendLine($"  Style: {styleDetails}");
        }

        // Formatting
        var pPr = paragraph.Element(Namespaces.W + "pPr");
        if (pPr != null)
        {
            RenderParagraphProperties(sb, pPr);
        }
        
        // Show the EFFECTIVE indent (what Word actually renders)
        var effectiveIndent = _indentResolver!.GetEffectiveIndent(paragraph);
        sb.AppendLine($"  Indent: {effectiveIndent.ToDetailedString()}");

        // Content with run formatting, in document order. Runs, simple fields, and hyperlinks are
        // rendered once each, also when wrapped in w:ins, w:sdt, w:smartTag, w:customXml, etc.
        sb.AppendLine("  Content:");

        var before = sb.Length;
        RenderContent(sb, paragraph);
        if (sb.Length == before)
        {
            sb.AppendLine("    (empty)");
        }

        // Text boxes anchored here have their own paragraphs (from mc:Choice only)
        foreach (var textBox in ViewBlocks.TextBoxes(paragraph))
        {
            var ids = ViewBlocks.Blocks(textBox)
                .Select(block => block.Name == Namespaces.W + "tbl" ? ViewBlocks.FirstRowId(block) : ViewBlocks.ParaId(block))
                .Where(id => id != null);
            sb.AppendLine($"  Text box: {string.Join(", ", ids)}");
        }

        // List info with resolved type and level details
        var numPr = pPr?.Element(Namespaces.W + "numPr");
        if (numPr != null)
        {
            var numId = numPr.Element(Namespaces.W + "numId")?.Attribute(Namespaces.W + "val")?.Value;
            var ilvl = numPr.Element(Namespaces.W + "ilvl")?.Attribute(Namespaces.W + "val")?.Value ?? "0";
            var listType = GetListTypeInfo(numId, ViewUnits.ParseIntOrDefault(ilvl, 0));
            
            // Get calculated list number
            var calculatedNum = _listNumberCalculator?.GetListNumber(paraId);
            var displayNum = calculatedNum?.DisplayNumber ?? "?";
            var numInfo = calculatedNum?.IsBullet == true ? "" : $" → {displayNum}";
            
            sb.AppendLine($"  List: {listType}, level={ilvl}{numInfo}");
            sb.AppendLine($"    numId={numId}");
            
            // Note: The actual rendered indent is shown above in "Indent:" line
        }

        if (ViewSections.SectionBreakMarker(_currentStructure, paragraph) is { } sectionBreak)
        {
            var ended = _currentStructure == null ? null : ViewSections.SectionOf(_currentStructure, paragraph);
            sb.AppendLine($"  {sectionBreak} ends section {ended?.ToString() ?? "?"}; use {{\"edit_section\": \"{paraId}\"}} to change its layout");
        }
    }

    /// <summary>Renders runs, simple fields, and hyperlinks of a container in document order.</summary>
    private void RenderContent(StringBuilder sb, XElement container)
    {
        foreach (var child in container.Elements())
        {
            if (child.Name == Namespaces.W + "r")
            {
                RenderRun(sb, child);
            }
            else if (child.Name == Namespaces.W + "fldSimple")
            {
                RenderSimpleField(sb, child);
            }
            else if (child.Name == Namespaces.W + "hyperlink")
            {
                RenderHyperlink(sb, child);
            }
            else if (child.Name == Namespaces.W + "sdt")
            {
                if (child.Element(Namespaces.W + "sdtContent") is { } content) RenderContent(sb, content);
            }
            else if (child.Name == Namespaces.W + "smartTag" || child.Name == Namespaces.W + "customXml" ||
                     child.Name == Namespaces.W + "ins" || child.Name == Namespaces.W + "moveTo" ||
                     child.Name == Namespaces.W + "dir" || child.Name == Namespaces.W + "bdo")
            {
                RenderContent(sb, child);
            }
            else if (child.Name == Namespaces.Mc + "AlternateContent")
            {
                if (child.Element(Namespaces.Mc + "Choice") is { } choice) RenderContent(sb, choice);
            }
            else if (child.Name == Namespaces.M + "oMath" || child.Name == Namespaces.M + "oMathPara")
            {
                sb.AppendLine($"    {ViewText.EquationMarker(child)}");
            }
        }
    }

    private void RenderRun(StringBuilder sb, XElement run)
    {
        // Check for field characters (complex fields)
        var fldChar = run.Element(Namespaces.W + "fldChar");
        if (fldChar != null)
        {
            var fldCharType = fldChar.Attribute(Namespaces.W + "fldCharType")?.Value;
            if (fldCharType == "begin") sb.AppendLine("    [FIELD: START]");
            else if (fldCharType == "end") sb.AppendLine("    [FIELD: END]");
            else if (fldCharType == "separate") sb.AppendLine("    [FIELD: SEPARATOR]");
        }

        var instrText = run.Element(Namespaces.W + "instrText");
        if (instrText != null)
        {
             sb.AppendLine($"    [FIELD CODE] \"{instrText.Value}\"");
        }

        // Check for drawings (images), including those inside mc:Choice (never mc:Fallback)
        var drawing = run.Element(Namespaces.W + "drawing")
            ?? run.Element(Namespaces.Mc + "AlternateContent")?.Element(Namespaces.Mc + "Choice")?.Element(Namespaces.W + "drawing");
        if (drawing != null)
        {
            RenderDrawing(sb, drawing);
        }

        // Text, tabs, line breaks, and special characters in document order
        var text = ViewText.SingleLine(ViewText.GetRunText(run));
        if (string.IsNullOrEmpty(text) && fldChar == null && instrText == null && drawing == null) return;

        var rPr = run.Element(Namespaces.W + "rPr");
        var formatting = new List<string>();

        if (rPr != null)
        {
            if (IsOn(rPr.Element(Namespaces.W + "b"))) formatting.Add("bold");
            if (IsOn(rPr.Element(Namespaces.W + "i"))) formatting.Add("italic");
            var underline = rPr.Element(Namespaces.W + "u");
            if (underline != null && underline.Attribute(Namespaces.W + "val")?.Value != "none") formatting.Add("underline");
            if (IsOn(rPr.Element(Namespaces.W + "strike"))) formatting.Add("strikethrough");
            
            var color = rPr.Element(Namespaces.W + "color")?.Attribute(Namespaces.W + "val")?.Value;
            if (color != null) formatting.Add($"color:{color}");
            
            var sz = rPr.Element(Namespaces.W + "sz")?.Attribute(Namespaces.W + "val")?.Value;
            if (sz != null) formatting.Add($"size:{sz}");
        }

        if (!string.IsNullOrEmpty(text))
        {
            if (formatting.Count > 0)
            {
                sb.AppendLine($"    [{string.Join(",", formatting)}] \"{Truncate(text, 60)}\"");
            }
            else
            {
                sb.AppendLine($"    \"{Truncate(text, 60)}\"");
            }
        }
    }
    
    /// <summary>
    /// Renders drawing (image) information with details useful for MCP users.
    /// </summary>
    private void RenderDrawing(StringBuilder sb, XElement drawing)
    {
        var inline = drawing.Element(Namespaces.Wp + "inline");
        var anchor = drawing.Element(Namespaces.Wp + "anchor");
        var container = inline ?? anchor;
        
        if (container == null)
        {
            sb.AppendLine("    [IMAGE: unknown format]");
            return;
        }

        var imgType = anchor != null ? "FLOATING IMAGE" : "INLINE IMAGE";
        var details = new List<string>();
        
        // Get extent (size)
        var extent = container.Element(Namespaces.Wp + "extent");
        if (extent != null)
        {
            var cx = extent.Attribute("cx")?.Value;
            var cy = extent.Attribute("cy")?.Value;
            
            if (cx != null && cy != null && 
                long.TryParse(cx, out var cxEmu) && 
                long.TryParse(cy, out var cyEmu))
            {
                // Convert EMU to inches (914400 EMU = 1 inch)
                var widthIn = cxEmu / 914400.0;
                var heightIn = cyEmu / 914400.0;
                details.Add($"size: {widthIn:F2}\" × {heightIn:F2}\"");
            }
        }
        
        // Get doc properties (name, description)
        var docPr = container.Element(Namespaces.Wp + "docPr");
        if (docPr != null)
        {
            var id = docPr.Attribute("id")?.Value;
            var name = docPr.Attribute("name")?.Value;
            var descr = docPr.Attribute("descr")?.Value;
            
            if (id != null) details.Add($"id: {id}");
            if (!string.IsNullOrEmpty(name)) details.Add($"name: \"{name}\"");
            if (!string.IsNullOrEmpty(descr)) details.Add($"alt: \"{Truncate(descr, 40)}\"");
        }
        
        // For floating images, get position info
        if (anchor != null)
        {
            var behindDoc = anchor.Attribute("behindDoc")?.Value == "1";
            if (behindDoc) details.Add("behind text");
            
            var positionH = anchor.Element(Namespaces.Wp + "positionH");
            var positionV = anchor.Element(Namespaces.Wp + "positionV");
            
            if (positionH != null)
            {
                var relFrom = positionH.Attribute("relativeFrom")?.Value;
                if (relFrom != null) details.Add($"h-rel: {relFrom}");
            }
            if (positionV != null)
            {
                var relFrom = positionV.Attribute("relativeFrom")?.Value;
                if (relFrom != null) details.Add($"v-rel: {relFrom}");
            }
        }
        
        var detailStr = details.Count > 0 ? $" ({string.Join(", ", details)})" : "";
        sb.AppendLine($"    [{imgType}]{detailStr}");
    }

    private void RenderSimpleField(StringBuilder sb, XElement fldSimple)
    {
        var instr = fldSimple.Attribute(Namespaces.W + "instr")?.Value ?? "UNKNOWN";
        sb.AppendLine($"    [FIELD: {instr}]");
        // Render the cached result inside the field, in order
        RenderContent(sb, fldSimple);
    }

    private void RenderHyperlink(StringBuilder sb, XElement hyperlink)
    {
        var rId = hyperlink.Attribute(Namespaces.R + "id")?.Value;
        var anchor = hyperlink.Attribute(Namespaces.W + "anchor")?.Value;
        var target = _currentStructure?.ResolveHyperlinkTarget(hyperlink);
        var label = rId != null ? $"rId={rId}" : anchor != null ? $"anchor={anchor}" : "no target";
        sb.AppendLine($"    [HYPERLINK {label}{(target != null ? $" → {target}" : "")}]");
        RenderContent(sb, hyperlink);
    }

    private static bool IsOn(XElement? toggle) =>
        toggle != null && StyleDefaults.IsOn(toggle.Attribute(Namespaces.W + "val")?.Value);

    /// <summary>
    /// Renders paragraph properties. Note: Indent is NOT shown here because it may be 
    /// overridden by numbering. Use RenderEffectiveIndent for accurate indent display.
    /// </summary>
    private void RenderParagraphProperties(StringBuilder sb, XElement pPr)
    {
        var props = new List<string>();

        var jc = pPr.Element(Namespaces.W + "jc")?.Attribute(Namespaces.W + "val")?.Value;
        if (jc != null) props.Add($"align:{jc}");

        // NOTE: We deliberately don't show indent from pPr here because it may be 
        // overridden by numbering. Effective indent is shown separately.

        var spacing = pPr.Element(Namespaces.W + "spacing");
        if (spacing != null)
        {
            var before = spacing.Attribute(Namespaces.W + "before")?.Value;
            var after = spacing.Attribute(Namespaces.W + "after")?.Value;
            var line = spacing.Attribute(Namespaces.W + "line")?.Value;
            var lineRule = spacing.Attribute(Namespaces.W + "lineRule")?.Value;
            if (before != null) props.Add($"space-before:{ViewUnits.TwipsToPoints(before)}pt");
            if (after != null) props.Add($"space-after:{ViewUnits.TwipsToPoints(after)}pt");
            if (line != null && lineRule is null or "auto" && WordUnits.TryParseNumber(line, out var lineVal))
            {
                props.Add($"line:{ViewUnits.Format(lineVal / 240.0, "F1")}");
            }
            else if (line != null)
            {
                props.Add($"line:{ViewUnits.TwipsToPoints(line)}pt");
            }
        }

        if (props.Count > 0)
        {
            sb.AppendLine($"  Props: {string.Join(", ", props)}");
        }
    }

    private void RenderTableDetail(StringBuilder sb, XElement table)
    {
        var rows = ViewBlocks.Rows(table).ToList();
        var firstRowId = rows.FirstOrDefault()?.Attribute(Namespaces.W14 + "paraId")?.Value ?? "no-id";
        
        sb.AppendLine($"[{firstRowId}] Table:");
        sb.AppendLine("(Structural preview - edit via commands)");
        if (ViewBlocks.WrappedRowsNote(table) is { } wrappedNote)
            sb.AppendLine($"  Note: {wrappedNote}");

        // Render table properties
        var tblPr = table.Element(Namespaces.W + "tblPr");
        if (tblPr != null)
        {
            var props = new List<string>();
            
            var style = tblPr.Element(Namespaces.W + "tblStyle")?.Attribute(Namespaces.W + "val")?.Value;
            if (style != null) props.Add($"style: {style}");
            
            var width = tblPr.Element(Namespaces.W + "tblW");
            if (width != null)
            {
                var w = width.Attribute(Namespaces.W + "w")?.Value;
                var type = width.Attribute(Namespaces.W + "type")?.Value;
                if (w != null) props.Add($"width: {w} ({type})");
            }

            var look = tblPr.Element(Namespaces.W + "tblLook");
            if (look != null)
            {
                var val = look.Attribute(Namespaces.W + "val")?.Value;
                if (val != null) props.Add($"look: {val}");
            }

            if (props.Count > 0)
            {
                sb.AppendLine($"  Properties: {string.Join(", ", props)}");
            }
        }
        sb.AppendLine();

        // Lay every row out on the table grid so cells line up by grid column: omitted columns
        // (gridBefore/gridAfter) stay blank, a merged cell's extra columns show "←", and a vertical-merge
        // continuation shows "↑". Each cell keeps its ROW_ID[index] reference.
        var gridCount = Math.Max(table.Element(Namespaces.W + "tblGrid")?.Elements(Namespaces.W + "gridCol").Count() ?? 0,
            rows.Select(r => TableHelpers.GetGridBefore(r) + TableHelpers.GetRowCells(r).Sum(TableHelpers.GetGridSpan) +
                             TableHelpers.GetGridAfter(r)).DefaultIfEmpty(0).Max());
        var slotsByRow = rows.Select(row =>
        {
            var slots = Enumerable.Repeat("", gridCount).ToArray();
            var layout = TableHelpers.GetCellGridLayout(row);
            for (var index = 0; index < layout.Count; index++)
            {
                var (cell, start, span) = layout[index];
                if (start >= gridCount) continue;
                var text = TableHelpers.IsVMergeContinuation(TableHelpers.GetVMerge(cell)) ? "↑" : GetCellText(cell);
                slots[start] = $"{text} [{index}]";
                for (var column = start + 1; column < Math.Min(start + span, gridCount); column++)
                    slots[column] = "←";
            }
            return slots;
        }).ToList();
        var colWidths = Enumerable.Range(0, gridCount)
            .Select(column => Math.Max(3, slotsByRow.Select(slots => slots[column].Length).DefaultIfEmpty(0).Max()))
            .ToList();

        // Render as markdown table
        for (int rowIdx = 0; rowIdx < rows.Count; rowIdx++)
        {
            var row = rows[rowIdx];
            var rowId = row.Attribute(Namespaces.W14 + "paraId")?.Value ?? "no-id";

            sb.Append($"| ");
            for (int i = 0; i < colWidths.Count; i++)
            {
                sb.Append(slotsByRow[rowIdx][i].PadRight(colWidths[i]));
                sb.Append(" | ");
            }
            sb.AppendLine($"[{rowId}]");

            // Header separator after first row
            if (rowIdx == 0)
            {
                sb.Append("|");
                for (int i = 0; i < colWidths.Count; i++)
                {
                    sb.Append(new string('-', colWidths[i] + 2));
                    sb.Append("|");
                }
                sb.AppendLine();
            }
        }
    }

    /// <summary>
    /// The cells of one row with the ID of every paragraph in them, so the paragraphs can be edited or styled
    /// without a separate tables view.
    /// </summary>
    private static void RenderRowCells(StringBuilder sb, XElement table, XElement row)
    {
        var rowId = row.Attribute(Namespaces.W14 + "paraId")?.Value ?? "no-id";
        var rowIndex = ViewBlocks.Rows(table).ToList().IndexOf(row);
        sb.AppendLine();
        sb.AppendLine($"Cells of row {rowIndex} [{rowId}]:");
        var cells = TableHelpers.GetRowCells(row);
        for (var index = 0; index < cells.Count; index++)
        {
            var blocks = ViewBlocks.Blocks(cells[index]).ToList();
            if (blocks.Count == 0)
            {
                sb.AppendLine($"  [{index}] (no paragraphs)");
                continue;
            }
            for (var b = 0; b < blocks.Count; b++)
            {
                var label = b == 0 ? $"[{index}]" : new string(' ', $"[{index}]".Length);
                var block = blocks[b];
                if (block.Name == Namespaces.W + "tbl")
                {
                    sb.AppendLine($"  {label} [{ViewBlocks.FirstRowId(block)}] Nested table");
                    continue;
                }
                var text = ViewText.SingleLine(ViewText.GetPlainText(block));
                sb.AppendLine($"  {label} {ViewBlocks.ParaId(block) ?? "no-id"} \"{Truncate(text, 60)}\"");
            }
        }
    }

    private string GetCellText(XElement cell)
    {
        // Visible text of every paragraph in the cell (content controls and nested tables included)
        return Truncate(ViewText.SingleLine(ViewText.GetContainerText(cell)), 20);
    }

    private void RenderGenericElement(StringBuilder sb, XElement element, int indent)
    {
        var indentStr = new string(' ', indent * 2);
        var paraId = element.Attribute(Namespaces.W14 + "paraId")?.Value;
        var idStr = paraId != null ? $"[{paraId}] " : "";
        var name = element.Name.LocalName;

        sb.AppendLine($"{indentStr}{idStr}{name}");

        foreach (var child in element.Elements().Take(10))
        {
            RenderGenericElement(sb, child, indent + 1);
        }

        if (element.Elements().Count() > 10)
        {
            sb.AppendLine($"{indentStr}  ... and {element.Elements().Count() - 10} more");
        }
    }

    private void RenderContext(StringBuilder sb, DocumentStructure structure, XElement element, string part)
    {
        // A row is shown with its whole table, so its neighbours are the blocks around that table.
        var row = element.Name == Namespaces.W + "tr" ? element : null;
        var block = row?.Ancestors(Namespaces.W + "tbl").FirstOrDefault() ?? element;
        // Neighbours are the content blocks (paragraphs and tables, seen through content controls and custom
        // XML) of the enclosing story: body, cell, header/footer, text box, or note. Never pPr/tblPr/tblGrid/sectPr.
        var container = block.Ancestors().FirstOrDefault(ancestor => StoryContainers.Contains(ancestor.Name.LocalName)
            && ancestor.Name.Namespace == Namespaces.W) ?? block.Parent;
        if (container == null) return;
        var siblings = ViewBlocks.Blocks(container).ToList();
        var idx = siblings.IndexOf(block);
        if (idx < 0) return;

        sb.AppendLine("Context:");

        // Previous
        if (idx > 0)
        {
            var prev = siblings[idx - 1];
            sb.AppendLine($"  ↑ [{BlockId(prev)}] {GetElementType(prev)}: \"{Truncate(GetElementSummary(prev), 30)}\"");
        }

        // Current
        if (row != null)
        {
            var rows = ViewBlocks.Rows(block).ToList();
            sb.AppendLine($"  → Row {rows.IndexOf(row)} of {rows.Count} in table [{BlockId(block)}] (block {idx + 1} of {siblings.Count})");
        }
        else
        {
            sb.AppendLine($"  → Current element (block {idx + 1} of {siblings.Count})");
        }

        // Next
        if (idx < siblings.Count - 1)
        {
            var next = siblings[idx + 1];
            sb.AppendLine($"  ↓ [{BlockId(next)}] {GetElementType(next)}: \"{Truncate(GetElementSummary(next), 30)}\"");
        }
    }

    private static readonly HashSet<string> StoryContainers = new(StringComparer.Ordinal)
    {
        "body", "tc", "hdr", "ftr", "txbxContent", "comment", "footnote", "endnote"
    };

    /// <summary>Paragraph ID, or a table's first-row ID (tables are targeted by row IDs).</summary>
    private static string BlockId(XElement block) =>
        (block.Name == Namespaces.W + "tbl" ? ViewBlocks.FirstRowId(block) : ViewBlocks.ParaId(block)) ?? "no-id";

    private string GetElementType(XElement element)
    {
        if (element.Name == Namespaces.W + "p")
        {
            var style = GetParagraphStyle(element);
            if (OutlineLevelResolver.GetHeadingLevel(element, _currentStructure?.Styles).HasValue)
            {
                return style ?? "Heading";
            }
            return "Paragraph";
        }
        if (element.Name == Namespaces.W + "tbl") return "Table";
        if (element.Name == Namespaces.W + "tr") return "TableRow";
        if (element.Name == Namespaces.W + "tc") return "TableCell";
        return element.Name.LocalName;
    }

    private string GetElementSummary(XElement element)
    {
        if (element.Name == Namespaces.W + "p")
        {
            return ViewText.SingleLine(ViewText.GetPlainText(element).Trim());
        }
        if (element.Name == Namespaces.W + "tc")
        {
            return ViewText.SingleLine(ViewText.GetContainerText(element).Trim());
        }
        if (element.Name == Namespaces.W + "tbl")
        {
            var rows = ViewBlocks.Rows(element).Count();
            var cols = element.Element(Namespaces.W + "tblGrid")?.Elements(Namespaces.W + "gridCol").Count() ?? 0;
            return $"{rows}×{cols}";
        }
        return "";
    }

    private string? GetParagraphStyle(XElement paragraph)
    {
        return paragraph
            .Element(Namespaces.W + "pPr")?
            .Element(Namespaces.W + "pStyle")?
            .Attribute(Namespaces.W + "val")?.Value;
    }

    private static string Truncate(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (text.Length <= maxLength) return text;
        return text[..(maxLength - 3)] + "...";
    }

    /// <summary>
    /// Gets enriched style information including base style and key properties.
    /// Example: "Text2 (based on Text, left indent: 0.5in)"
    /// </summary>
    private string GetEnrichedStyleInfo(string styleId)
    {
        if (_currentStructure?.Styles == null)
            return styleId;

        var styleElement = _currentStructure.Styles.Descendants(Namespaces.W + "style")
            .FirstOrDefault(s => s.Attribute(Namespaces.W + "styleId")?.Value == styleId);

        if (styleElement == null)
            return styleId;

        var parts = new List<string>();
        
        // Based on
        var basedOn = styleElement.Element(Namespaces.W + "basedOn")?.Attribute(Namespaces.W + "val")?.Value;
        if (basedOn != null)
            parts.Add($"based on {basedOn}");

        // Key paragraph properties
        var pPr = styleElement.Element(Namespaces.W + "pPr");
        if (pPr != null)
        {
            // Indentation
            var ind = pPr.Element(Namespaces.W + "ind");
            if (ind != null)
            {
                var left = ind.Attribute(Namespaces.W + "left")?.Value;
                if (left != null && int.TryParse(left, out var twips) && twips != 0)
                    parts.Add($"left: {twips / 1440.0:F2}in");
            }

            // Alignment
            var jc = pPr.Element(Namespaces.W + "jc")?.Attribute(Namespaces.W + "val")?.Value;
            if (jc != null && jc != "left")
                parts.Add($"align: {jc}");

            // Spacing (if notable)
            var spacing = pPr.Element(Namespaces.W + "spacing");
            if (spacing != null)
            {
                var before = spacing.Attribute(Namespaces.W + "before")?.Value;
                if (before != null && int.TryParse(before, out var beforeTwips) && beforeTwips >= 120) // 6pt or more
                    parts.Add($"before: {beforeTwips / 20}pt");
                var after = spacing.Attribute(Namespaces.W + "after")?.Value;
                if (after != null && int.TryParse(after, out var afterTwips) && afterTwips >= 120) // 6pt or more
                    parts.Add($"after: {afterTwips / 20}pt");
            }
        }

        // Font info from rPr
        var rPr = styleElement.Element(Namespaces.W + "rPr");
        if (rPr != null)
        {
            var sz = rPr.Element(Namespaces.W + "sz")?.Attribute(Namespaces.W + "val")?.Value;
            if (sz != null && int.TryParse(sz, out var halfPoints))
            {
                var points = halfPoints / 2.0;
                parts.Add($"{points}pt");
            }
        }

        if (parts.Count == 0)
            return styleId;

        return $"{styleId} ({string.Join(", ", parts)})";
    }

    /// <summary>
    /// Gets list type information from numbering.xml.
    /// Returns human-readable format like "bullet (•)" or "numbered (decimal)".
    /// </summary>
    private string GetListTypeInfo(string? numId, int level)
    {
        if (numId == null || _currentStructure?.Numbering == null)
            return "list";

        // Find the w:num element with this numId
        var numElement = _currentStructure.Numbering.Descendants(Namespaces.W + "num")
            .FirstOrDefault(n => n.Attribute(Namespaces.W + "numId")?.Value == numId);

        if (numElement == null)
            return $"numId={numId}";

        // Get the abstractNumId
        var abstractNumId = numElement.Element(Namespaces.W + "abstractNumId")
            ?.Attribute(Namespaces.W + "val")?.Value;

        if (abstractNumId == null)
            return $"numId={numId}";

        // Find the abstractNum element
        var abstractNum = _currentStructure.Numbering.Descendants(Namespaces.W + "abstractNum")
            .FirstOrDefault(a => a.Attribute(Namespaces.W + "abstractNumId")?.Value == abstractNumId);

        if (abstractNum == null)
            return $"numId={numId}";

        // Find the level definition
        var lvl = abstractNum.Elements(Namespaces.W + "lvl")
            .FirstOrDefault(l => l.Attribute(Namespaces.W + "ilvl")?.Value == level.ToString());

        if (lvl == null)
            return $"numId={numId}";

        // Check numFmt to determine if bullet or numbered
        var numFmt = lvl.Element(Namespaces.W + "numFmt")?.Attribute(Namespaces.W + "val")?.Value ?? "bullet";

        if (numFmt == "bullet")
        {
            // Get the bullet character
            var lvlText = lvl.Element(Namespaces.W + "lvlText")?.Attribute(Namespaces.W + "val")?.Value ?? "•";
            return $"bullet ({LevelTextDisplay.Describe(lvlText, LevelTextDisplay.LevelFont(lvl))})";
        }

        // Numbered list - show the format
        return $"numbered ({numFmt})";
    }

    /// <summary>
}
