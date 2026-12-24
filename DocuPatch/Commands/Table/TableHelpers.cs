using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using DocuPatch.Parsing;

namespace DocuPatch.Commands.Table;

/// <summary>
/// Shared helper methods for table operations.
/// </summary>
public static class TableHelpers
{
    /// <summary>
    /// Resolves a table style by either its style ID or display name and returns
    /// the canonical style ID required by w:tblStyle.
    /// </summary>
    public static string ResolveTableStyleId(XDocument? styles, string requestedStyle)
    {
        var requested = requestedStyle.Trim();
        var tableStyles = styles?.Descendants(Namespaces.W + "style")
            .Where(style => string.Equals(
                style.Attribute(Namespaces.W + "type")?.Value,
                "table",
                StringComparison.OrdinalIgnoreCase))
            .ToList() ?? new List<XElement>();

        var match = tableStyles.FirstOrDefault(style =>
        {
            var styleId = style.Attribute(Namespaces.W + "styleId")?.Value;
            var displayName = style.Element(Namespaces.W + "name")?
                .Attribute(Namespaces.W + "val")?.Value;
            return string.Equals(styleId, requested, StringComparison.OrdinalIgnoreCase)
                || string.Equals(displayName, requested, StringComparison.OrdinalIgnoreCase);
        });

        var resolvedId = match?.Attribute(Namespaces.W + "styleId")?.Value;
        if (!string.IsNullOrWhiteSpace(resolvedId))
            return resolvedId;

        // Word's built-in "Table Grid" is always available in Word; its definition is added at save.
        if (BuiltInStyles.ResolveMissingTableStyle(requested) is { } builtIn)
            return builtIn;

        var availableStyles = tableStyles.Select(style =>
        {
            var styleId = style.Attribute(Namespaces.W + "styleId")?.Value ?? "unknown";
            var displayName = style.Element(Namespaces.W + "name")?
                .Attribute(Namespaces.W + "val")?.Value;
            return string.IsNullOrWhiteSpace(displayName)
                || displayName.Equals(styleId, StringComparison.OrdinalIgnoreCase)
                ? styleId
                : $"{styleId} ({displayName})";
        });
        throw new StyleNotFoundException(requestedStyle, availableStyles);
    }

    /// <summary>
    /// Gets all cells in a row, including cells wrapped in SDT (content control) elements.
    /// Word can wrap table cells in w:sdt elements, which makes direct children enumeration miss them.
    /// This method handles both direct w:tc children and w:sdt/w:sdtContent/w:tc wrapped cells.
    /// </summary>
    public static List<XElement> GetRowCells(XElement row)
    {
        var cells = new List<XElement>();
        foreach (var child in row.Elements())
        {
            if (child.Name == Namespaces.W + "tc")
            {
                cells.Add(child);
            }
            else if (child.Name == Namespaces.W + "sdt")
            {
                // Content control wrapping a cell - find the tc inside sdtContent
                var sdtContent = child.Element(Namespaces.W + "sdtContent");
                if (sdtContent != null)
                {
                    foreach (var tc in sdtContent.Elements(Namespaces.W + "tc"))
                    {
                        cells.Add(tc);
                    }
                }
            }
            else if (child.Name == Namespaces.W + "customXml")
            {
                // Custom XML wrapper - cells are direct children
                foreach (var tc in child.Elements(Namespaces.W + "tc"))
                {
                    cells.Add(tc);
                }
            }
        }
        return cells;
    }

    /// <summary>
    /// Gets the grid span of a cell (how many columns it spans).
    /// </summary>
    public static int GetGridSpan(XElement cell)
    {
        var span = cell.Element(Namespaces.W + "tcPr")?.Element(Namespaces.W + "gridSpan")?.Attribute(Namespaces.W + "val")?.Value;
        return span != null ? int.Parse(span) : 1;
    }

    /// <summary>
    /// Sets the grid span of a cell.
    /// </summary>
    public static void SetGridSpan(XElement cell, int span)
    {
        var tcPr = GetOrCreateCellProperties(cell);

        tcPr.Element(Namespaces.W + "gridSpan")?.Remove();
        if (span > 1)
        {
            OoxmlOrder.Insert(tcPr, new XElement(Namespaces.W + "gridSpan",
                new XAttribute(Namespaces.W + "val", span)), OoxmlOrder.CellProperties);
        }
    }

    /// <summary>Returns the cell's w:tcPr, creating it as the first child (CT_Tc order) when missing.</summary>
    public static XElement GetOrCreateCellProperties(XElement cell)
    {
        var tcPr = cell.Element(Namespaces.W + "tcPr");
        if (tcPr != null) return tcPr;
        tcPr = new XElement(Namespaces.W + "tcPr");
        cell.AddFirst(tcPr);
        return tcPr;
    }

    /// <summary>
    /// Returns the row's w:trPr, creating it after any w:tblPrEx (CT_Row order: tblPrEx, trPr, cells).
    /// </summary>
    public static XElement GetOrCreateRowProperties(XElement row)
    {
        var trPr = row.Element(Namespaces.W + "trPr");
        if (trPr != null) return trPr;
        trPr = new XElement(Namespaces.W + "trPr");
        var tblPrEx = row.Element(Namespaces.W + "tblPrEx");
        if (tblPrEx != null) tblPrEx.AddAfterSelf(trPr);
        else row.AddFirst(trPr);
        return trPr;
    }

    /// <summary>Number of grid columns omitted before the first cell of a row (w:trPr/w:gridBefore).</summary>
    public static int GetGridBefore(XElement row) => GetRowGridOffset(row, "gridBefore");

    /// <summary>Number of grid columns omitted after the last cell of a row (w:trPr/w:gridAfter).</summary>
    public static int GetGridAfter(XElement row) => GetRowGridOffset(row, "gridAfter");

    private static int GetRowGridOffset(XElement row, string name)
    {
        var value = row.Element(Namespaces.W + "trPr")?.Element(Namespaces.W + name)?.Attribute(Namespaces.W + "val")?.Value;
        return int.TryParse(value, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0 ? n : 0;
    }

    /// <summary>
    /// Sets w:gridBefore or w:gridAfter on a row, removing the element when the value is zero.
    /// </summary>
    public static void SetRowGridOffset(XElement row, string name, int value)
    {
        if (value <= 0)
        {
            row.Element(Namespaces.W + "trPr")?.Element(Namespaces.W + name)?.Remove();
            return;
        }
        OoxmlOrder.Set(GetOrCreateRowProperties(row),
            new XElement(Namespaces.W + name, new XAttribute(Namespaces.W + "val", value)), OoxmlOrder.RowProperties);
    }

    /// <summary>
    /// Maps each physical cell of a row to the grid columns it occupies, starting after w:gridBefore.
    /// </summary>
    public static List<(XElement Cell, int Start, int Span)> GetCellGridLayout(XElement row)
    {
        var layout = new List<(XElement, int, int)>();
        var position = GetGridBefore(row);
        foreach (var cell in GetRowCells(row))
        {
            var span = GetGridSpan(cell);
            layout.Add((cell, position, span));
            position += span;
        }
        return layout;
    }

    /// <summary>
    /// Finds the cell covering a grid column in a row, honoring w:gridBefore. Returns (-1, null) when the
    /// column falls in the row's omitted leading/trailing grid columns.
    /// </summary>
    public static (int cellIndex, XElement? cell) FindCellAtGridColumn(XElement row, int gridColumn) =>
        FindCellAtGridColumn(GetRowCells(row), gridColumn, GetGridBefore(row));

    /// <summary>True when a vMerge element marks a continuation (no w:val, or w:val="continue").</summary>
    public static bool IsVMergeContinuation(XElement? vMerge) =>
        vMerge != null && vMerge.Attribute(Namespaces.W + "val")?.Value != "restart";

    /// <summary>True when a vMerge element starts a vertically merged region.</summary>
    public static bool IsVMergeRestart(XElement? vMerge) =>
        vMerge?.Attribute(Namespaces.W + "val")?.Value == "restart";

    /// <summary>Gets the w:vMerge element of a cell, if any.</summary>
    public static XElement? GetVMerge(XElement? cell) =>
        cell?.Element(Namespaces.W + "tcPr")?.Element(Namespaces.W + "vMerge");

    /// <summary>The cell of a row covering exactly grid columns [start, start + span), if any.</summary>
    public static XElement? CellAtGridRange(XElement row, int start, int span) =>
        GetCellGridLayout(row).FirstOrDefault(c => c.Start == start && c.Span == span).Cell;

    /// <summary>
    /// The first and last row indexes of the vertically merged region that the cell covering grid columns
    /// [start, start + span) in row <paramref name="rowIndex"/> belongs to: from its restart cell down through
    /// its continuation cells. A cell without vMerge is its own one-row region.
    /// </summary>
    public static (int First, int Last) GetVerticalMergeExtent(IReadOnlyList<XElement> rows, int rowIndex, int start, int span)
    {
        var vMerge = GetVMerge(CellAtGridRange(rows[rowIndex], start, span));
        if (vMerge == null) return (rowIndex, rowIndex);
        var first = rowIndex;
        while (IsVMergeContinuation(GetVMerge(CellAtGridRange(rows[first], start, span))) && first > 0 &&
               GetVMerge(CellAtGridRange(rows[first - 1], start, span)) != null)
            first--;
        var last = rowIndex;
        while (last + 1 < rows.Count && IsVMergeContinuation(GetVMerge(CellAtGridRange(rows[last + 1], start, span))))
            last++;
        return (first, last);
    }

    /// <summary>
    /// True when a paragraph carries no content: only optional paragraph properties without a section break.
    /// </summary>
    public static bool IsEmptyParagraph(XElement element) =>
        element.Name == Namespaces.W + "p" &&
        element.Elements().All(e => e.Name == Namespaces.W + "pPr" && e.Element(Namespaces.W + "sectPr") == null);

    /// <summary>True when a cell holds nothing but empty paragraphs.</summary>
    public static bool IsCellEmpty(XElement cell) =>
        cell.Elements().Where(e => e.Name != Namespaces.W + "tcPr").All(IsEmptyParagraph);

    /// <summary>Creates an empty paragraph with fresh IDs (not yet registered).</summary>
    public static XElement CreateEmptyParagraph(CommandContext context)
    {
        var (paraId, textId) = context.IdRegistry.GenerateParaIds();
        return new XElement(Namespaces.W + "p",
            new XAttribute(Namespaces.W14 + "paraId", paraId),
            new XAttribute(Namespaces.W14 + "textId", textId));
    }

    /// <summary>
    /// Ensures a block container (cell, header/footer, note) ends with a paragraph as the schema requires,
    /// appending and registering an empty paragraph when needed.
    /// </summary>
    public static void EnsureEndsWithParagraph(XElement container, CommandContext context, string partName)
    {
        // Content controls and custom XML are transparent: a cell ending in an sdt-wrapped paragraph is valid.
        var last = StructuralInvariants.EffectiveChildren(container)
            .LastOrDefault(e => e.Name == Namespaces.W + "p" || e.Name == Namespaces.W + "tbl");
        if (last?.Name == Namespaces.W + "p") return;
        var paragraph = CreateEmptyParagraph(context);
        container.Add(paragraph);
        context.Structure.AllElements[paragraph.Attribute(Namespaces.W14 + "paraId")!.Value] = (partName, paragraph);
    }

    /// <summary>
    /// Removes a whole table, records its IDs as deleted, removes a content control it leaves empty, and
    /// keeps a containing cell or header/footer valid.
    /// Bookmarks and comments crossing the table move to its edge; comments and notes anchored only in it
    /// are deleted (see <see cref="AnnotationCleanup.PrepareRemoval"/>). Returns that summary, if any.
    /// </summary>
    public static string? RemoveTableAndCleanup(XElement table, CommandContext context)
    {
        var partName = context.GetPartNameForElement(table);
        var annotationChanges = AnnotationCleanup.PrepareRemoval([table], context);
        var container = table.Parent;
        var ids = new List<string>();
        CollectParaIds(table, ids);
        var releaseRelationships = PrepareRelationshipRelease(table, context);
        table.Remove();
        releaseRelationships();
        foreach (var id in ids)
        {
            context.Structure.AllElements.Remove(id);
            context.Session.DeletedIds.Add(id);
        }
        // A content control that held only the table goes with it, as when its last paragraph is deleted.
        container = CommandHelpers.RemoveEmptyContentControls(container);
        // What is left may be wrappers around a cell or header: look through them for the real container.
        while (container != null && (container.Name == Namespaces.W + "sdtContent" || container.Name == Namespaces.W + "sdt" ||
                                     container.Name == Namespaces.W + "customXml"))
            container = container.Parent;
        if (container != null && (container.Name == Namespaces.W + "tc" || container.Name == Namespaces.W + "hdr" ||
                                  container.Name == Namespaces.W + "ftr" || container.Name == Namespaces.W + "footnote" ||
                                  container.Name == Namespaces.W + "endnote" || container.Name == Namespaces.W + "comment"))
            EnsureEndsWithParagraph(container, context, partName);
        return annotationChanges;
    }

    /// <summary>
    /// Call before removing an element; run the result afterwards. It drops the relationships (links, images)
    /// that only the removed content used, so a deleted picture does not stay in the file.
    /// </summary>
    public static Action PrepareRelationshipRelease(XElement element, CommandContext context)
    {
        var partName = context.GetPartNameForElement(element);
        var ids = element.DescendantsAndSelf().Attributes().Where(a => a.Name.Namespace == Namespaces.R)
            .Select(a => a.Value).ToHashSet(StringComparer.Ordinal);
        return () =>
        {
            foreach (var id in ids) context.Writer.DeleteRelationshipIfUnused(context.Structure, partName, id);
        };
    }

    /// <summary>
    /// The table's column grid. A table without one (not written by Word, but some generators omit it)
    /// cannot have columns added or removed until the grid is rebuilt.
    /// </summary>
    public static XElement RequireGrid(XElement table, string targetId) =>
        table.Element(Namespaces.W + "tblGrid") ?? throw new InvalidCommandException(
            "This table has no column grid (w:tblGrid), so its columns cannot be changed",
            $"Rebuild the grid first with {{\"fix_table_grid\": \"{targetId}\"}}, then retry.");

    /// <summary>
    /// Removes a cell from its row, along with a content-control or custom XML wrapper it leaves empty.
    /// </summary>
    public static void RemoveCell(XElement cell)
    {
        var wrapper = cell.Parent;
        cell.Remove();
        while (wrapper != null && wrapper.Name != Namespaces.W + "tr" && !wrapper.Descendants(Namespaces.W + "tc").Any())
        {
            var next = wrapper.Parent;
            if (wrapper.Name == Namespaces.W + "sdtContent")
            {
                // The whole content control goes with its content.
                wrapper = next;
                continue;
            }
            wrapper.Remove();
            wrapper = next;
        }
    }

    /// <summary>
    /// Gets the width of a cell in twips.
    /// </summary>
    public static int GetCellWidth(XElement cell)
    {
        var width = cell.Element(Namespaces.W + "tcPr")?.Element(Namespaces.W + "tcW")?.Attribute(Namespaces.W + "w")?.Value;
        return int.TryParse(width, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    /// <summary>The cell's tcW w:type (dxa when absent, per the schema default).</summary>
    public static string GetCellWidthType(XElement cell) =>
        cell.Element(Namespaces.W + "tcPr")?.Element(Namespaces.W + "tcW")?.Attribute(Namespaces.W + "type")?.Value ?? "dxa";

    /// <summary>
    /// Gets a cell at a specific index in a row.
    /// </summary>
    public static XElement? GetCellAtIndex(XElement row, int index)
    {
        var cells = GetRowCells(row);
        return index >= 0 && index < cells.Count ? cells[index] : null;
    }

    /// <summary>
    /// Finds the cell and its index at a specific grid column.
    /// </summary>
    public static (int cellIndex, XElement? cell) FindCellAtGridColumn(List<XElement> cells, int gridColumn, int gridBefore = 0)
    {
        int currentGridCol = gridBefore;
        for (int i = 0; i < cells.Count; i++)
        {
            var cell = cells[i];
            var span = GetGridSpan(cell);

            if (gridColumn >= currentGridCol && gridColumn < currentGridCol + span)
                return (i, cell);

            currentGridCol += span;
        }
        return (-1, null);
    }

    /// <summary>
    /// Finds the cell index for a grid column position.
    /// </summary>
    public static int FindCellIndexForGridColumn(List<XElement> cells, int gridColumn, int gridBefore = 0)
    {
        int currentGridCol = gridBefore;
        for (int i = 0; i < cells.Count; i++)
        {
            if (gridColumn < currentGridCol + GetGridSpan(cells[i]))
                return i;
            currentGridCol += GetGridSpan(cells[i]);
        }
        return cells.Count;
    }

    /// <summary>
    /// Checks if insert would be within a merged cell's span.
    /// </summary>
    public static bool IsInsertWithinSpan(List<XElement> cells, int cellIndex, int gridColumn, int gridBefore = 0)
    {
        int currentGridCol = gridBefore;
        for (int i = 0; i < cellIndex; i++)
        {
            currentGridCol += GetGridSpan(cells[i]);
        }

        var cell = cells[cellIndex];
        var span = GetGridSpan(cell);
        return gridColumn > currentGridCol && gridColumn < currentGridCol + span;
    }

    /// <summary>
    /// Collects all paraIds from an element and its descendants.
    /// </summary>
    public static void CollectParaIds(XElement element, List<string> ids)
    {
        var paraId = element.Attribute(Namespaces.W14 + "paraId")?.Value;
        if (paraId != null)
            ids.Add(paraId);

        foreach (var child in element.Elements())
        {
            CollectParaIds(child, ids);
        }
    }

    /// <summary>
    /// Registers all elements with paraIds in the structure with correct part name.
    /// </summary>
    public static void RegisterTableElements(XElement element, DocumentStructure structure, CommandContext context)
    {
        var paraId = element.Attribute(Namespaces.W14 + "paraId")?.Value;
        if (paraId != null)
        {
            structure.AllElements[paraId] = (context.GetPartNameForElement(element), element);
        }

        foreach (var child in element.Elements())
        {
            RegisterTableElements(child, structure, context);
        }
    }

    /// <summary>
    /// Parses a cell reference like "ROW_ID[N]" into row ID and cell index.
    /// Supports PREV token: "PREV[0]" resolves to the last created element.
    /// </summary>
    public static (string rowId, int cellIndex) ParseCellReference(string cellRef, CommandContext? context = null)
    {
        var bracketIndex = cellRef.IndexOf('[');
        if (bracketIndex < 0)
            throw new Exceptions.InvalidCommandException($"Invalid cell reference '{cellRef}'. Expected format: ROW_ID[N]");

        var rowId = cellRef[..bracketIndex];
        var indexStr = cellRef[(bracketIndex + 1)..].TrimEnd(']');

        // Resolve PREV token if context is provided
        if (rowId == "PREV" && context != null)
        {
            rowId = context.ResolveTargetId("PREV");
        }

        if (!int.TryParse(indexStr, out var cellIndex))
            throw new Exceptions.InvalidCommandException($"Invalid cell index in '{cellRef}'");

        return (rowId, cellIndex);
    }

    /// <summary>
    /// Parses an absolute size ("1.5in", "2cm", "10mm", "12pt", "96px", or plain twips) to twips.
    /// Parsing is culture-invariant; invalid, non-finite, out-of-range, or (unless allowed) negative
    /// values are rejected instead of silently defaulting.
    /// </summary>
    public static int ParseTwips(string? value, string propertyName = "size", bool allowNegative = false)
    {
        var twips = WordUnits.ParseTwips(value, propertyName, allowNegative: true);
        if (twips > 31680 * 10 || twips < -31680 * 10 || (!allowNegative && twips < 0))
            throw new InvalidCommandException($"{propertyName} '{value}' is out of range",
                allowNegative ? "Use a size within Word's supported range." : "Use a non-negative size within Word's supported range.");
        return twips;
    }

    /// <summary>
    /// Parses a preferred width for w:tblW/w:tcW: "50%" (type pct, fiftieths of a percent), "auto",
    /// or an absolute size (type dxa). Returns the w:w and w:type attribute values.
    /// </summary>
    public static (int Width, string Type) ParsePreferredWidth(string? value, string propertyName = "width")
    {
        var text = value?.Trim() ?? "";
        if (text.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return (0, "auto");
        if (text.EndsWith('%'))
        {
            if (!WordUnits.TryParseNumber(text[..^1], out var percent) || text.Length == 1 || percent <= 0 || percent > 100)
                throw new InvalidCommandException($"Invalid {propertyName} '{value}'",
                    "Percentages must be greater than 0% and at most 100%, e.g. '50%' or '33.3%'.");
            return ((int)Math.Round(percent * WordUnits.PercentageDivisor, MidpointRounding.AwayFromZero), "pct");
        }
        return (ParseTwips(value, propertyName), "dxa");
    }

    /// <summary>Validates a cell vertical alignment (ST_VerticalJc): top, center, bottom.</summary>
    public static string ParseCellVerticalAlignment(string value) =>
        ParseEnumValue(value, "valign", new[] { "top", "center", "bottom" });

    /// <summary>Validates a table alignment (ST_JcTable): left, center, right, start, end.</summary>
    public static string ParseTableAlignment(string value) =>
        ParseEnumValue(value, "table alignment", new[] { "left", "center", "right", "start", "end" });

    /// <summary>Validates a table layout. "auto" is Word's AutoFit, serialized as ST_TblLayoutType "autofit".</summary>
    public static string ParseTableLayout(string value)
    {
        var normalized = ParseEnumValue(value, "layout", new[] { "auto", "autofit", "fixed" });
        return normalized == "fixed" ? "fixed" : "autofit";
    }

    /// <summary>Validates a row height rule: atLeast (default), exact, or auto.</summary>
    public static string ParseHeightRule(string? value, string optionName = "height_rule")
    {
        var rule = value ?? "atLeast";
        if (rule is not ("atLeast" or "exact" or "auto"))
            throw new InvalidCommandException($"Invalid {optionName} '{rule}'", "Use 'atLeast', 'exact', or 'auto'.");
        return rule;
    }

    /// <summary>Sets a cell's fill (w:shd clear, auto pattern color) from a value already parsed by ParseShadingFill.</summary>
    public static void SetCellShading(XElement tcPr, string fill) =>
        OoxmlOrder.Set(tcPr, new XElement(Namespaces.W + "shd",
            new XAttribute(Namespaces.W + "val", "clear"),
            new XAttribute(Namespaces.W + "color", "auto"),
            new XAttribute(Namespaces.W + "fill", fill)), OoxmlOrder.CellProperties);

    /// <summary>Sets a cell's vertical alignment from a value already parsed by ParseCellVerticalAlignment.</summary>
    public static void SetCellVerticalAlignment(XElement tcPr, string alignment) =>
        OoxmlOrder.Set(tcPr, new XElement(Namespaces.W + "vAlign",
            new XAttribute(Namespaces.W + "val", alignment)), OoxmlOrder.CellProperties);

    /// <summary>Sets a row's height (twips) and height rule.</summary>
    public static void SetRowHeight(XElement row, int twips, string rule) =>
        OoxmlOrder.Set(GetOrCreateRowProperties(row), new XElement(Namespaces.W + "trHeight",
            new XAttribute(Namespaces.W + "val", twips),
            new XAttribute(Namespaces.W + "hRule", rule)), OoxmlOrder.RowProperties);

    /// <summary>The table an element belongs to: the table itself, a row's table, or a cell paragraph's innermost table.</summary>
    public static XElement? FindTable(XElement element) =>
        element.Name == Namespaces.W + "tbl" ? element : element.Ancestors(Namespaces.W + "tbl").FirstOrDefault();

    /// <summary>The table's rows, including rows wrapped in content controls or custom XML, but not rows of nested tables.</summary>
    public static List<XElement> GetTableRows(XElement table) =>
        table.Descendants(Namespaces.W + "tr").Where(row => row.Ancestors(Namespaces.W + "tbl").First() == table).ToList();

    /// <summary>Gives a paragraph the paragraph style <paramref name="styleId"/> (an already resolved style ID).</summary>
    public static void SetParagraphStyle(XElement paragraph, string styleId)
    {
        var pPr = paragraph.Element(Namespaces.W + "pPr");
        if (pPr == null) paragraph.AddFirst(pPr = new XElement(Namespaces.W + "pPr"));
        OoxmlOrder.Set(pPr, new XElement(Namespaces.W + "pStyle", new XAttribute(Namespaces.W + "val", styleId)),
            OoxmlOrder.ParagraphProperties);
    }

    /// <summary>Validates a cell shading fill: "#RRGGBB", "RRGGBB", or "auto". Returns the w:fill value.</summary>
    public static string ParseShadingFill(string value)
    {
        var text = value.Trim();
        if (text.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return "auto";
        var hex = text.StartsWith('#') ? text[1..] : text;
        if (hex.Length != 6 || !hex.All(Uri.IsHexDigit))
            throw new InvalidCommandException($"Invalid shading color '{value}'",
                "Use a 6-digit hex color such as '#FFFF00' or 'FFFF00', or 'auto' for no fill.");
        return hex.ToUpperInvariant();
    }

    private static string ParseEnumValue(string value, string propertyName, string[] allowed)
    {
        var normalized = value.Trim().ToLowerInvariant();
        if (!allowed.Contains(normalized))
            throw new InvalidCommandException($"Invalid {propertyName} '{value}'",
                $"Valid values: {string.Join(", ", allowed)}.");
        return normalized;
    }

    /// <summary>
    /// The text width (twips) of the body section that holds <paramref name="near"/>: page width minus the
    /// left and right margins and the gutter, or one column's width when the section has several columns.
    /// Elements outside the body (headers, footers) and a null element use the final section.
    /// </summary>
    public static int GetTextWidth(XElement body, XElement? near)
    {
        var w = Namespaces.W;
        XElement? sectPr = null;
        if (near?.AncestorsAndSelf().FirstOrDefault(e => e.Parent == body) is { } block)
        {
            sectPr = new[] { block }.Concat(block.ElementsAfterSelf())
                .Select(e => e.Name == w + "p" ? e.Element(w + "pPr")?.Element(w + "sectPr") : null)
                .FirstOrDefault(s => s != null);
        }
        sectPr ??= body.Element(w + "sectPr");

        static int Twips(XElement? element, string attribute, int fallback) =>
            int.TryParse(element?.Attribute(Namespaces.W + attribute)?.Value, out var value) ? value : fallback;

        var pgMar = sectPr?.Element(w + "pgMar");
        var width = Twips(sectPr?.Element(w + "pgSz"), "w", 12240)
            - Twips(pgMar, "left", 1440) - Twips(pgMar, "right", 1440) - Twips(pgMar, "gutter", 0);

        var cols = sectPr?.Element(w + "cols");
        var count = Twips(cols, "num", 1);
        if (count > 1)
        {
            var equal = cols!.Attribute(w + "equalWidth")?.Value is not ("0" or "false" or "off");
            width = equal || cols.Element(w + "col") is not { } first
                ? (width - Twips(cols, "space", 720) * (count - 1)) / count
                : Twips(first, "w", width / count);
        }
        return Math.Max(width, 720);
    }

    /// <summary>
    /// Builds w:tblLook from a command's <c>look</c> object. An option that is not given keeps the value
    /// of <paramref name="existing"/> (the edited table's current look) or, for a new table, Word's
    /// default: first row and first column emphasized, banded rows.
    /// </summary>
    public static XElement BuildTableLook(object? look, XElement? existing)
    {
        bool firstRow = true, lastRow = false, firstColumn = true, lastColumn = false;
        bool noHBand = false, noVBand = true;

        if (existing != null)
        {
            // Word 2010+ writes one attribute per flag; older documents carry only the w:val bitmask.
            int? bits = int.TryParse(existing.Attribute(Namespaces.W + "val")?.Value,
                System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
                ? parsed : null;
            bool Flag(string name, int mask, bool fallback) =>
                existing.Attribute(Namespaces.W + name)?.Value is { } text ? text is "1" or "true" or "on"
                : bits.HasValue ? (bits.Value & mask) != 0 : fallback;

            firstRow = Flag("firstRow", 0x0020, firstRow);
            lastRow = Flag("lastRow", 0x0040, lastRow);
            firstColumn = Flag("firstColumn", 0x0080, firstColumn);
            lastColumn = Flag("lastColumn", 0x0100, lastColumn);
            noHBand = Flag("noHBand", 0x0200, noHBand);
            noVBand = Flag("noVBand", 0x0400, noVBand);
        }

        if (look != null)
        {
            const string options = "first_row, last_row, first_column, last_column, banded_rows, banded_columns";
            if (look is not JsonElement { ValueKind: JsonValueKind.Object } lookObject)
                throw new InvalidCommandException("'look' must be an object of true/false options",
                    $"Example: \"look\": {{\"first_column\": false, \"banded_rows\": true}}. Options: {options}.");

            foreach (var option in lookObject.EnumerateObject())
            {
                if (option.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidCommandException($"look '{option.Name}' must be true or false");
                var on = option.Value.GetBoolean();
                switch (option.Name)
                {
                    case "first_row": firstRow = on; break;
                    case "last_row": lastRow = on; break;
                    case "first_column": firstColumn = on; break;
                    case "last_column": lastColumn = on; break;
                    case "banded_rows": noHBand = !on; break;
                    case "banded_columns": noVBand = !on; break;
                    default:
                        throw new InvalidCommandException($"Unknown look option '{option.Name}'", $"Options: {options}.");
                }
            }
        }

        var val = 0x0000;
        if (firstRow) val |= 0x0020;
        if (lastRow) val |= 0x0040;
        if (firstColumn) val |= 0x0080;
        if (lastColumn) val |= 0x0100;
        if (noHBand) val |= 0x0200;
        if (noVBand) val |= 0x0400;

        return new XElement(Namespaces.W + "tblLook",
            new XAttribute(Namespaces.W + "val", val.ToString("X4")),
            new XAttribute(Namespaces.W + "firstRow", firstRow ? "1" : "0"),
            new XAttribute(Namespaces.W + "lastRow", lastRow ? "1" : "0"),
            new XAttribute(Namespaces.W + "firstColumn", firstColumn ? "1" : "0"),
            new XAttribute(Namespaces.W + "lastColumn", lastColumn ? "1" : "0"),
            new XAttribute(Namespaces.W + "noHBand", noHBand ? "1" : "0"),
            new XAttribute(Namespaces.W + "noVBand", noVBand ? "1" : "0"));
    }

    /// <summary>Creates a preferred-width element (tblW, tcW, ...) from a parsed width.</summary>
    public static XElement CreateWidthElement(string name, (int Width, string Type) width) =>
        new(Namespaces.W + name,
            new XAttribute(Namespaces.W + "w", width.Width),
            new XAttribute(Namespaces.W + "type", width.Type));

    /// <summary>
    /// Creates table borders element.
    /// </summary>
    public static XElement CreateTableBorders(string borderStyle)
    {
        borderStyle = CommandHelpers.NormalizeBorderStyle(borderStyle);
        var borders = new XElement(Namespaces.W + "tblBorders");
        var borderTypes = new[] { "top", "left", "bottom", "right", "insideH", "insideV" };

        foreach (var borderType in borderTypes)
        {
            borders.Add(new XElement(Namespaces.W + borderType,
                new XAttribute(Namespaces.W + "val", borderStyle),
                new XAttribute(Namespaces.W + "sz", "4"),
                new XAttribute(Namespaces.W + "space", "0"),
                new XAttribute(Namespaces.W + "color", "auto")));
        }

        return borders;
    }

    /// <summary>
    /// Creates cell borders element.
    /// </summary>
    public static XElement CreateCellBorders(string borderStyle)
    {
        borderStyle = CommandHelpers.NormalizeBorderStyle(borderStyle);
        var borders = new XElement(Namespaces.W + "tcBorders");
        var borderTypes = new[] { "top", "left", "bottom", "right" };

        foreach (var borderType in borderTypes)
        {
            borders.Add(new XElement(Namespaces.W + borderType,
                new XAttribute(Namespaces.W + "val", borderStyle),
                new XAttribute(Namespaces.W + "sz", "4"),
                new XAttribute(Namespaces.W + "space", "0"),
                new XAttribute(Namespaces.W + "color", "auto")));
        }

        return borders;
    }

    /// <summary>
    /// Creates cell borders from object specification.
    /// </summary>
    public static XElement CreateCellBordersFromObject(System.Text.Json.JsonElement bordersObj)
    {
        var borders = new XElement(Namespaces.W + "tcBorders");

        // Per-side styles and common properties are separate forms; allowing a mix would silently drop one
        var sides = new[] { "top", "left", "bottom", "right" };
        if (bordersObj.ValueKind == System.Text.Json.JsonValueKind.Object
            && sides.Any(side => bordersObj.TryGetProperty(side, out _)))
        {
            CommandHelpers.RequireKnownKeys(bordersObj, "cell borders", sides);
            foreach (var side in sides)
            {
                if (!bordersObj.TryGetProperty(side, out var sideVal)) continue;
                if (sideVal.ValueKind != System.Text.Json.JsonValueKind.String)
                    throw new InvalidCommandException($"Cell border '{side}' must be a style name",
                        "To set color or width, use {\"style\": \"single\", \"color\": \"#FF0000\", \"width\": \"2pt\"} for all sides.");
                borders.Add(CreateBorderElement(side, CommandHelpers.NormalizeBorderStyle(sideVal.GetString()!), "auto", "4"));
            }
            return borders;
        }

        // If no per-side, use common properties
        CommandHelpers.RequireKnownKeys(bordersObj, "cell borders", "style", "color", "width");
        var style = bordersObj.TryGetProperty("style", out var s) ? CommandHelpers.NormalizeBorderStyle(CommandHelpers.JsonText(s) ?? "") : "single";
        var color = bordersObj.TryGetProperty("color", out var c) ? CommandHelpers.NormalizeColor(CommandHelpers.JsonText(c) ?? "") : "auto";
        var width = bordersObj.TryGetProperty("width", out var w) ? ParseBorderWidth(CommandHelpers.JsonText(w) ?? "") : "4";

        foreach (var side in sides)
        {
            borders.Add(CreateBorderElement(side, style, color, width));
        }

        return borders;
    }

    private static XElement CreateBorderElement(string side, string style, string color, string size)
    {
        return new XElement(Namespaces.W + side,
            new XAttribute(Namespaces.W + "val", style),
            new XAttribute(Namespaces.W + "sz", size),
            new XAttribute(Namespaces.W + "space", "0"),
            new XAttribute(Namespaces.W + "color", color));
    }

    private static string ParseBorderWidth(string width)
    {
        // Border size is in eighths of a point; plain numbers are already eighths.
        var text = width.Trim().ToLowerInvariant();
        var isPoints = text.EndsWith("pt", StringComparison.Ordinal);
        if (isPoints) text = text[..^2];
        if (!WordUnits.TryParseNumber(text, out var number) || number < 0)
            throw new InvalidCommandException($"Invalid border width '{width}'",
                "Use points such as '0.5pt' or a whole number of eighths of a point.");
        var eighths = Math.Round(isPoints ? number * 8 : number, MidpointRounding.AwayFromZero);
        if (eighths > 96)
            throw new InvalidCommandException($"Border width '{width}' is out of range", "Word supports borders up to 12pt.");
        return ((int)eighths).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Creates a table cell with optional paragraph style and command-level formatting.
    /// </summary>
    public static XElement CreateTableCell(string content, CommandContext context, string? style = null, Command? command = null,
        string partUri = "document")
    {
        var cell = new XElement(Namespaces.W + "tc");

        // Cell properties
        var tcPr = new XElement(Namespaces.W + "tcPr");
        tcPr.Add(new XElement(Namespaces.W + "tcW",
            new XAttribute(Namespaces.W + "w", "0"),
            new XAttribute(Namespaces.W + "type", "auto")));
        cell.Add(tcPr);

        // Cell content (paragraph with optional style)
        var (paraId, textId) = context.IdRegistry.GenerateParaIds();
        var paragraph = new XElement(Namespaces.W + "p",
            new XAttribute(Namespaces.W14 + "paraId", paraId),
            new XAttribute(Namespaces.W14 + "textId", textId));

        // Add paragraph properties with style if specified
        if (!string.IsNullOrEmpty(style))
        {
            var pPr = new XElement(Namespaces.W + "pPr",
                new XElement(Namespaces.W + "pStyle",
                    new XAttribute(Namespaces.W + "val", style)));
            paragraph.Add(pPr);
        }

        // Add content runs
        var runs = MarkdownParser.Parse(content);
        foreach (var run in runs)
        {
            paragraph.Add(CommandHelpers.BuildInlineContent(run, command, context, partUri));
        }

        cell.Add(paragraph);
        return cell;
    }

    /// <summary>
    /// A copy of <paramref name="properties"/> (trPr, tcPr, tblPrEx, pPr, rPr) without the named
    /// children, or null when nothing is left. Used to carry an existing row's or cell's formatting
    /// over to a new one while leaving behind what belongs only to the original: cached
    /// conditional-formatting flags and merge markers. (Revision marks need no handling: documents
    /// with tracked revisions are opened read-only.)
    /// </summary>
    public static XElement? CopyPropertiesExcept(XElement? properties, params string[] excluded)
    {
        if (properties == null) return null;
        var copy = new XElement(properties);
        copy.Elements().Where(e => e.Name.Namespace == Namespaces.W && excluded.Contains(e.Name.LocalName)).Remove();
        return copy.HasElements || copy.HasAttributes ? copy : null;
    }

    /// <summary>
    /// Row properties for a row Word inserts beside <paramref name="sourceRow"/>: all of them
    /// (height, can't-split, header-row repeat, alignment, omitted edge columns) except the cached
    /// conditional-formatting flags. Word 16's Insert Row Above/Below copies the repeat-header flag too.
    /// </summary>
    public static XElement? CopyRowProperties(XElement sourceRow) =>
        CopyPropertiesExcept(sourceRow.Element(Namespaces.W + "trPr"), "cnfStyle");

    /// <summary>The source row's table-property exceptions (row-level borders, cell margins).</summary>
    public static XElement? CopyRowTablePropertyExceptions(XElement sourceRow) =>
        CopyPropertiesExcept(sourceRow.Element(Namespaces.W + "tblPrEx"));

    /// <summary>
    /// Cell properties for a cell Word inserts below or above <paramref name="sourceCell"/>: all of
    /// them (width, span, borders, shading, no-wrap, margins, text direction, vertical alignment)
    /// except the vertical-merge marker and cached conditional-formatting flags.
    /// </summary>
    public static XElement? CopyCellProperties(XElement sourceCell) =>
        CopyPropertiesExcept(sourceCell.Element(Namespaces.W + "tcPr"), "cnfStyle", "vMerge");

    /// <summary>
    /// Gives a newly created cell's single paragraph the formatting Word gives a cell it inserts
    /// beside <paramref name="sourceCell"/> (measured against Word 16): the paragraph properties of
    /// the source cell's first paragraph, and as its character formatting the formatting at the
    /// start of the source cell, which is its first run (or, in an empty paragraph, the paragraph
    /// mark). The source paragraph mark's own formatting does not carry over when the paragraph
    /// has text. Text already in the new paragraph keeps its own direct formatting over the
    /// inherited formatting, so explicit options (bold: false) win.
    /// </summary>
    public static void InheritCellParagraphFormatting(XElement sourceCell, XElement newCell)
    {
        var source = sourceCell.Descendants(Namespaces.W + "p")
            .FirstOrDefault(p => p.Ancestors(Namespaces.W + "tc").First() == sourceCell);
        var paragraph = newCell.Element(Namespaces.W + "p");
        if (source == null || paragraph == null) return;

        var sourceProperties = source.Element(Namespaces.W + "pPr");
        var properties = CopyPropertiesExcept(sourceProperties, "cnfStyle", "sectPr", "rPr")
            ?? new XElement(Namespaces.W + "pPr");

        var firstRun = source.Descendants(Namespaces.W + "r")
            .FirstOrDefault(run => run.Ancestors(Namespaces.W + "p").First() == source);
        var characterFormatting = CopyPropertiesExcept(
            firstRun != null ? firstRun.Element(Namespaces.W + "rPr") : sourceProperties?.Element(Namespaces.W + "rPr"));
        ParagraphTextEditor.RemoveHyperlinkStyle(characterFormatting);
        if (characterFormatting != null && !characterFormatting.HasElements && !characterFormatting.HasAttributes)
            characterFormatting = null;
        if (characterFormatting != null)
            OoxmlOrder.Set(properties, characterFormatting, OoxmlOrder.ParagraphProperties);

        paragraph.Element(Namespaces.W + "pPr")?.Remove();
        if (properties.HasElements || properties.HasAttributes)
            paragraph.AddFirst(properties);

        if (characterFormatting != null)
            foreach (var content in paragraph.Elements().Where(e => e.Name != Namespaces.W + "pPr").ToList())
                ParagraphTextEditor.InheritRunProperties(content, characterFormatting);
    }

    /// <summary>
    /// Removes an element from the DOM and cleans up its paraId (and any nested paraIds) from AllElements.
    /// This prevents "ELEMENT_DETACHED" errors during safety validation.
    /// </summary>
    public static void RemoveElementAndCleanup(XElement element, DocumentStructure structure)
    {
        // Collect all paraIds from this element and its descendants BEFORE removing
        var idsToRemove = new List<string>();
        CollectParaIds(element, idsToRemove);

        // Remove from DOM
        element.Remove();

        // Clean up AllElements
        foreach (var id in idsToRemove)
        {
            structure.AllElements.Remove(id);
        }
    }

    /// <summary>
    /// Removes multiple elements from the DOM and cleans up their paraIds from AllElements.
    /// </summary>
    public static void RemoveElementsAndCleanup(IEnumerable<XElement> elements, DocumentStructure structure)
    {
        foreach (var element in elements.ToList()) // ToList to avoid modification during iteration
        {
            RemoveElementAndCleanup(element, structure);
        }
    }

    /// <summary>
    /// Validates table structure after operations.
    /// Grid column count must equal sum of gridSpan values in any row.
    /// </summary>
    public static void ValidateTableStructure(XElement table)
    {
        var tblGrid = table.Element(Namespaces.W + "tblGrid");
        if (tblGrid == null) return;

        var gridColCount = tblGrid.Elements(Namespaces.W + "gridCol").Count();
        if (gridColCount == 0)
            throw new Exceptions.DocumentCorruptionException(
                "Table structure invalid: the table grid has no columns. This would corrupt the document.");

        foreach (var row in table.Elements(Namespaces.W + "tr"))
        {
            var rowId = row.Attribute(Namespaces.W14 + "paraId")?.Value ?? "unknown";
            var cells = GetRowCells(row);
            if (cells.Count == 0)
                throw new Exceptions.DocumentCorruptionException(
                    $"Table structure invalid: Row {rowId} has no cells. This would corrupt the document.");
            // gridBefore/gridAfter are grid columns the row intentionally leaves without cells.
            var rowSpan = GetGridBefore(row) + cells.Sum(c => GetGridSpan(c)) + GetGridAfter(row);
            if (rowSpan != gridColCount)
            {
                throw new Exceptions.DocumentCorruptionException(
                    $"Table structure invalid: Row {rowId} spans {rowSpan} columns but table has {gridColCount} grid columns. " +
                    "This would corrupt the document.");
            }
        }
    }

    /// <summary>
    /// Checks if an element is inside a table cell. Throws if nested tables would be created.
    /// </summary>
    public static void RejectIfInsideTableCell(XElement element, string operation)
    {
        var parent = element.Parent;
        while (parent != null)
        {
            if (parent.Name.LocalName == "tc")
            {
                throw new Exceptions.InvalidCommandException(
                    $"Nested tables are not supported. Cannot {operation} inside a table cell.");
            }
            parent = parent.Parent;
        }
    }

    /// <summary>
    /// Removes the template placeholder paragraph if present.
    /// </summary>
    public static void RemoveTemplatePlaceholder(CommandContext context) =>
        context.RemoveTemplatePlaceholder();

    /// <summary>
    /// Puts an empty paragraph between <paramref name="table"/> and a table directly before or after
    /// it, and returns the IDs of the paragraphs added. A side is left as it is when its flag is false.
    /// </summary>
    internal static List<string> SeparateFromAdjacentTables(XElement table, CommandContext context,
        bool before = true, bool after = true)
    {
        // Bookmark and range markers between two tables do not keep Word from joining them.
        static bool IsBlock(XElement e) =>
            e.Name == Namespaces.W + "p" || e.Name == Namespaces.W + "tbl" ||
            e.Name == Namespaces.W + "sdt" || e.Name == Namespaces.W + "customXml";

        var added = new List<string>();
        var partName = context.GetPartNameForElement(table);
        XElement NewSeparator()
        {
            var paragraph = CreateEmptyParagraph(context);
            var id = paragraph.Attribute(Namespaces.W14 + "paraId")!.Value;
            context.Structure.AllElements[id] = (partName, paragraph);
            added.Add(id);
            return paragraph;
        }

        if (before && table.ElementsBeforeSelf().LastOrDefault(IsBlock)?.Name == Namespaces.W + "tbl")
            table.AddBeforeSelf(NewSeparator());
        if (after && table.ElementsAfterSelf().FirstOrDefault(IsBlock)?.Name == Namespaces.W + "tbl")
            table.AddAfterSelf(NewSeparator());
        return added;
    }
}
