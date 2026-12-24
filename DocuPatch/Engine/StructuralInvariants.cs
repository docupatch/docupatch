using System.Globalization;
using System.Xml.Linq;

namespace DocuPatch.Engine;

/// <summary>
/// A table-structure rule violation, keyed by the element that violates it. Equality uses the
/// element's identity, so a violation that already existed when the batch started compares equal
/// to the same violation found at save time, while one on a new or different element does not.
/// </summary>
public readonly record struct StructuralViolation(string Kind, XElement Element)
{
    public const string MissingGrid = "missing-grid";
    public const string ContentInTable = "content-in-table";
    public const string ContentInRow = "content-in-row";
    public const string RowWithoutCells = "row-without-cells";
    public const string CellWithoutFinalParagraph = "cell-without-final-paragraph";
    public const string GridMismatch = "grid-mismatch";
    public const string NoteInTextBox = "note-in-text-box";
    public const string TableWithoutRows = "table-without-rows";

    public string Describe()
    {
        var row = Element.Name == Namespaces.W + "tr" ? Element : Element.AncestorsAndSelf(Namespaces.W + "tr").FirstOrDefault();
        var rowId = row?.Attribute(Namespaces.W14 + "paraId")?.Value;
        var tableId = (Element.Name == Namespaces.W + "tbl" ? Element : Element.Ancestors(Namespaces.W + "tbl").FirstOrDefault())?
            .Descendants(Namespaces.W + "tr").FirstOrDefault()?.Attribute(Namespaces.W14 + "paraId")?.Value;
        return Kind switch
        {
            MissingGrid => $"table {tableId ?? "(no rows)"} has no w:tblGrid",
            ContentInTable => $"table {tableId ?? "(no rows)"} has a paragraph or run directly inside w:tbl",
            ContentInRow => $"row {rowId ?? "?"} has a paragraph or run directly inside w:tr",
            NoteInTextBox => "a text box contains a footnote or endnote reference, which Word does not allow",
            TableWithoutRows => "a table has no rows",
            RowWithoutCells => $"row {rowId ?? "?"} has no cells",
            CellWithoutFinalParagraph => $"a cell in row {rowId ?? "?"} does not end with a paragraph",
            GridMismatch => $"table {tableId ?? "(no rows)"} has rows whose column spans do not match its grid columns",
            _ => Kind
        };
    }
}

/// <summary>
/// Save-time structural invariants for WordprocessingML tables. Word reports a document as
/// unreadable when a table has no rows, a row has no cells, a cell does not end with a paragraph, paragraph or run
/// content sits directly inside w:tbl/w:tr, a table has no w:tblGrid, or a row's
/// gridBefore + gridSpan total + gridAfter differs from the grid column count.
/// Rows and cells wrapped in w:sdt or w:customXml are seen through their wrappers.
/// </summary>
public static class StructuralInvariants
{
    private static readonly XName Tbl = Namespaces.W + "tbl";
    private static readonly XName Tr = Namespaces.W + "tr";
    private static readonly XName Tc = Namespaces.W + "tc";
    private static readonly XName P = Namespaces.W + "p";
    private static readonly XName R = Namespaces.W + "r";

    /// <summary>Collects every violation in the given parts (one pass over their tables).</summary>
    public static HashSet<StructuralViolation> Collect(IEnumerable<XDocument> parts)
    {
        var violations = new HashSet<StructuralViolation>();
        foreach (var part in parts)
        {
            foreach (var table in part.Descendants(Tbl))
                CollectTable(table, violations);
            foreach (var reference in part.Descendants().Where(e =>
                         e.Name == Namespaces.W + "footnoteReference" || e.Name == Namespaces.W + "endnoteReference"))
                if (reference.Ancestors(Namespaces.W + "txbxContent").Any())
                    violations.Add(new(StructuralViolation.NoteInTextBox, reference));
        }
        return violations;
    }

    private static void CollectTable(XElement table, HashSet<StructuralViolation> violations)
    {
        var grid = table.Element(Namespaces.W + "tblGrid");
        if (grid == null)
            violations.Add(new(StructuralViolation.MissingGrid, table));
        var gridColumns = grid?.Elements(Namespaces.W + "gridCol").Count();

        var gridMismatch = false;
        var hasRows = false;
        foreach (var child in EffectiveChildren(table))
        {
            if (child.Name == P || child.Name == R)
            {
                violations.Add(new(StructuralViolation.ContentInTable, table));
                continue;
            }
            if (child.Name != Tr)
                continue;

            var row = child;
            hasRows = true;
            var cellCount = 0;
            var width = GridValue(row.Element(Namespaces.W + "trPr")?.Element(Namespaces.W + "gridBefore")) +
                        GridValue(row.Element(Namespaces.W + "trPr")?.Element(Namespaces.W + "gridAfter"));
            foreach (var rowChild in EffectiveChildren(row))
            {
                if (rowChild.Name == P || rowChild.Name == R)
                {
                    violations.Add(new(StructuralViolation.ContentInRow, row));
                    continue;
                }
                if (rowChild.Name != Tc)
                    continue;

                cellCount++;
                var span = rowChild.Element(Namespaces.W + "tcPr")?.Element(Namespaces.W + "gridSpan");
                width += span == null ? 1 : Math.Max(1, GridValue(span));

                var lastBlock = EffectiveChildren(rowChild).LastOrDefault(e => e.Name == P || e.Name == Tbl);
                if (lastBlock?.Name != P)
                    violations.Add(new(StructuralViolation.CellWithoutFinalParagraph, rowChild));
            }

            if (cellCount == 0)
                violations.Add(new(StructuralViolation.RowWithoutCells, row));
            else if (gridColumns.HasValue && width != gridColumns.Value)
                gridMismatch = true;
        }

        if (!hasRows)
            violations.Add(new(StructuralViolation.TableWithoutRows, table));
        if (gridMismatch)
            violations.Add(new(StructuralViolation.GridMismatch, table));
    }

    /// <summary>
    /// Children as Word sees them for table structure: w:sdt (through w:sdtContent) and
    /// w:customXml wrappers are transparent; their property elements are not content.
    /// </summary>
    public static IEnumerable<XElement> EffectiveChildren(XElement parent)
    {
        foreach (var child in parent.Elements())
        {
            if (child.Name == Namespaces.W + "sdt")
            {
                var content = child.Element(Namespaces.W + "sdtContent");
                if (content == null) continue;
                foreach (var nested in EffectiveChildren(content))
                    yield return nested;
            }
            else if (child.Name == Namespaces.W + "customXml")
            {
                foreach (var nested in EffectiveChildren(child))
                    yield return nested;
            }
            else
            {
                yield return child;
            }
        }
    }

    private static int GridValue(XElement? element) =>
        int.TryParse(element?.Attribute(Namespaces.W + "val")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? Math.Max(0, value)
            : 0;
}
