using System.Xml.Linq;
using DocuPatch.Commands.Table;
using DocuPatch.Engine;
using DocuPatch.Models;

namespace DocuPatch.Views;

/// <summary>
/// Shared block, row, and cell enumeration for the explore views. Word wraps body content,
/// rows, and cell content in content controls (w:sdt) and custom XML; every view must see
/// through those wrappers in the same way. Markup-compatibility blocks are read from their
/// first mc:Choice only: mc:Fallback is a duplicate copy for older consumers.
/// </summary>
internal static class ViewBlocks
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace Mc = Namespaces.Mc;

    /// <summary>Paragraphs and tables of a container (body, header, cell, text box, sdtContent) in document order.</summary>
    public static IEnumerable<XElement> Blocks(XElement container)
    {
        foreach (var child in container.Elements())
        {
            foreach (var block in BlocksOf(child))
                yield return block;
        }
    }

    /// <summary>The element itself when it is a paragraph or table, else the blocks inside a block-level wrapper.</summary>
    public static IEnumerable<XElement> BlocksOf(XElement element)
    {
        if (element.Name == W + "p" || element.Name == W + "tbl")
        {
            yield return element;
            yield break;
        }

        var inner = Unwrap(element);
        if (inner == null) yield break;
        foreach (var block in Blocks(inner))
            yield return block;
    }

    /// <summary>Table rows in order, including rows wrapped in row-level content controls or custom XML.</summary>
    public static IEnumerable<XElement> Rows(XElement table)
    {
        foreach (var row in RowsIn(table))
            yield return row;
    }

    private static IEnumerable<XElement> RowsIn(XElement container)
    {
        foreach (var child in container.Elements())
        {
            if (child.Name == W + "tr")
            {
                yield return child;
                continue;
            }

            var inner = Unwrap(child);
            if (inner == null) continue;
            foreach (var row in RowsIn(inner))
                yield return row;
        }
    }

    /// <summary>
    /// Whether the table has rows inside a row-level content control or custom XML element (for
    /// example a repeating section). The edit side rejects every row, cell-structure, and column
    /// command on such tables (CommandExecutor.ValidateTableRowLayout); this mirrors its test.
    /// </summary>
    public static bool HasWrappedRows(XElement table) => RowWrappers(table).Any();

    /// <summary>
    /// Explanation shown instead of row/cell command hints for a table with wrapped rows, or null when
    /// its rows are all direct children (row commands work).
    /// </summary>
    public static string? WrappedRowsNote(XElement table)
    {
        var wrappers = RowWrappers(table).ToList();
        if (wrappers.Count == 0) return null;
        var contentControls = wrappers.Any(wrapper => wrapper.Name == W + "sdt");
        var remedy = contentControls
            ? " until the content controls are removed with {\"remove_content_controls\": true}"
            : "";
        return (contentControls
                   ? "Rows are inside content controls (e.g. a repeating section)"
                   : "Rows are inside custom XML elements") +
               ": edit cell text by paragraph ID; row, cell, and column commands (add_row, delete_row, " +
               $"edit_row, edit_cell, merge_cells, add_column, ...) are unavailable for this table{remedy}.";
    }

    private static IEnumerable<XElement> RowWrappers(XElement table) =>
        table.Elements()
            .Where(e => e.Name == W + "sdt" || e.Name == W + "customXml")
            .Where(wrapper => wrapper.Descendants(W + "tr")
                .Any(row => row.Ancestors(W + "tbl").First() == table));

    /// <summary>
    /// Row cells as the edit side addresses them (ROW_ID[index]); kept on TableHelpers so the
    /// indices shown by the views always match edit_cell and related commands.
    /// </summary>
    public static List<XElement> Cells(XElement row) => TableHelpers.GetRowCells(row);

    public static string? RowId(XElement row) => row.Attribute(Namespaces.W14 + "paraId")?.Value;

    public static string? ParaId(XElement element) => element.Attribute(Namespaces.W14 + "paraId")?.Value;

    /// <summary>A table is identified by its first row's ID.</summary>
    public static string? FirstRowId(XElement table) => Rows(table).Select(RowId).FirstOrDefault();

    public static bool InFallback(XElement element) => element.Ancestors(Mc + "Fallback").Any();

    /// <summary>
    /// Text-box contents (w:txbxContent) anchored in this paragraph: not inside mc:Fallback and not
    /// inside another paragraph's text box.
    /// </summary>
    public static IEnumerable<XElement> TextBoxes(XElement paragraph) =>
        paragraph.Descendants(W + "txbxContent").Where(content =>
            content.Ancestors(W + "p").FirstOrDefault() == paragraph && !InFallback(content));

    /// <summary>Descendants with the given name that belong to this paragraph (not to a nested text-box paragraph or mc:Fallback).</summary>
    public static IEnumerable<XElement> OwnDescendants(XElement paragraph, XName name) =>
        paragraph.Descendants(name).Where(element =>
            element.Ancestors(W + "p").FirstOrDefault() == paragraph && !InFallback(element));

    /// <summary>All paragraphs of a part, excluding duplicate mc:Fallback copies.</summary>
    public static IEnumerable<XElement> AllParagraphs(XContainer root) =>
        root.Descendants(W + "p").Where(paragraph => !InFallback(paragraph));

    private static XElement? Unwrap(XElement element)
    {
        if (element.Name == W + "sdt") return element.Element(W + "sdtContent");
        if (element.Name == W + "customXml" || element.Name == W + "sdtContent" ||
            element.Name == W + "ins" || element.Name == W + "moveTo")
            return element;
        if (element.Name == Mc + "AlternateContent") return element.Element(Mc + "Choice");
        return null;
    }
}

/// <summary>
/// Section membership and header/footer attribution shared by the views. Membership is computed
/// from the body in one ordered pass, with section breaks decided by the reader's rule
/// (<see cref="SectionBreaks"/>), so wrapped content is attributed by position rather than by ID lookups.
/// </summary>
internal static class ViewSections
{
    private static readonly XNamespace W = Namespaces.W;

    /// <summary>Body blocks (paragraphs and tables, through wrappers) with their 1-based section index.</summary>
    public static List<(XElement Block, int Section)> BodyBlocks(DocumentStructure structure)
    {
        var result = new List<(XElement, int)>();
        var body = structure.Document?.Root?.Element(W + "body");
        if (body == null) return result;

        var maxSection = Math.Max(1, structure.Sections.Count);
        var section = 1;
        foreach (var block in ViewBlocks.Blocks(body))
        {
            result.Add((block, section));
            // A section-ending paragraph may sit inside a block-level content control or custom XML.
            if (SectionBreaks.EndsSection(block))
                section = Math.Min(section + 1, maxSection);
        }
        return result;
    }

    /// <summary>Section index of a body element (including nested cell or text-box content), or null outside the body.</summary>
    public static int? SectionOf(DocumentStructure structure, XElement element)
    {
        var body = element.AncestorsAndSelf(W + "body").FirstOrDefault();
        if (body == null || element == body) return null;

        // The section-ending paragraph (and anything inside it) belongs to the section it ends.
        var index = 1;
        foreach (var sectionBreak in SectionBreaks.BreakParagraphs(body))
        {
            if (sectionBreak == element || element.Ancestors().Contains(sectionBreak) ||
                XNode.CompareDocumentOrder(sectionBreak, element) > 0)
                break;
            index++;
        }
        return Math.Min(index, Math.Max(1, structure.Sections.Count));
    }

    /// <summary>
    /// Marker for a body paragraph that ends a section, such as "[SECTION BREAK (nextPage)]" (the type is how
    /// the next section starts, as accepted by add_section_break), or null when the paragraph ends no section.
    /// The paragraph's ID is the target for edit_section on the section it ends.
    /// </summary>
    public static string? SectionBreakMarker(DocumentStructure? structure, XElement paragraph)
    {
        if (!SectionBreaks.EndsSection(paragraph)) return null;
        var index = structure == null ? null : SectionOf(structure, paragraph);
        var next = index is int ended ? structure!.Sections.FirstOrDefault(section => section.Index == ended + 1) : null;
        return $"[SECTION BREAK ({next?.BreakType ?? "nextPage"})]";
    }

    /// <summary>Whether Word displays headers/footers of this type for the section.</summary>
    public static bool IsApplicable(DocumentStructure structure, WordSection section, string type) => type switch
    {
        "first" => section.HasTitlePage,
        "even" => EvenAndOddHeaders(structure),
        _ => true
    };

    public static bool EvenAndOddHeaders(DocumentStructure structure)
    {
        var setting = structure.Settings?.Root?.Element(W + "evenAndOddHeaders");
        return setting != null && StyleDefaults.IsOn(setting.Attribute(W + "val")?.Value);
    }

    /// <summary>
    /// Headers and footers shown for a section: its explicit references, applicable ones it inherits
    /// ("Link to Previous") from an earlier section, and blank entries (no part) for first-page or
    /// even-page headers/footers Word displays empty because no section in the chain defines one.
    /// </summary>
    public static List<SectionHeaderFooter> HeadersFooters(DocumentStructure structure, WordSection section)
    {
        var result = new List<SectionHeaderFooter>();
        foreach (var (kind, explicitRefs, effective) in new[]
                 {
                     ("header", section.HeaderRefs, section.EffectiveHeaderRefs),
                     ("footer", section.FooterRefs, section.EffectiveFooterRefs)
                 })
        {
            foreach (var (type, rId) in explicitRefs.OrderBy(r => TypeOrder(r.Key)))
            {
                if (structure.HeaderFooterParts.TryGetValue(rId, out var part))
                    result.Add(new SectionHeaderFooter(part, kind, type, null, IsApplicable(structure, section, type)));
            }

            foreach (var (type, reference) in effective.OrderBy(r => TypeOrder(r.Key)))
            {
                if (explicitRefs.ContainsKey(type) || !IsApplicable(structure, section, type)) continue;
                if (structure.HeaderFooterParts.TryGetValue(reference.RId, out var part))
                    result.Add(new SectionHeaderFooter(part, kind, type, reference.SourceSection, true));
            }

            // With "Different First Page" (or odd/even pages) on and no part of that type anywhere in the
            // inheritance chain, Word shows an empty header/footer there, not the default one.
            if (effective.Count == 0) continue;
            foreach (var type in new[] { "first", "even" })
            {
                if (IsApplicable(structure, section, type) && !effective.ContainsKey(type))
                    result.Add(new SectionHeaderFooter(null, kind, type, null, true));
            }
        }
        return result;
    }

    private static int TypeOrder(string type) => type switch { "default" => 0, "first" => 1, "even" => 2, _ => 3 };

    public static string TypeDisplay(string type) => type switch
    {
        "first" => "first page",
        "even" => "even pages",
        _ => type
    };
}

/// <summary>
/// A header or footer as displayed for one section. <see cref="Part"/> is null for a blank one (see
/// <see cref="ViewSections.HeadersFooters"/>); <see cref="Displayed"/> is false for an explicit
/// first-page or even-page reference that Word does not use because the matching setting is off.
/// </summary>
internal sealed record SectionHeaderFooter(HeaderFooterPart? Part, string Kind, string Type, int? InheritedFrom, bool Displayed)
{
    public string Name => $"{char.ToUpperInvariant(Kind[0])}{Kind[1..]} ({ViewSections.TypeDisplay(Type)})";

    public string Title
    {
        get
        {
            if (Part == null) return $"{Name} — none (blank)";
            if (!Displayed)
                return Type == "first"
                    ? $"{Name} — not displayed (Different First Page is off)"
                    : $"{Name} — not displayed (different odd and even pages is off)";
            return InheritedFrom is int source ? $"{Name} — inherited from section {source}" : Name;
        }
    }

    /// <summary>
    /// One-line reference for a part whose content was already rendered for section <paramref name="shownIn"/>;
    /// <paramref name="where"/> says where it appears (e.g. "shown above").
    /// </summary>
    public string ReferenceTitle(int shownIn, string where)
    {
        if (InheritedFrom is int source)
            return source == shownIn
                ? $"{Name} — inherited from section {source} ({where})"
                : $"{Name} — inherited from section {source} ({where}, section {shownIn})";
        return $"{Title} — same part as section {shownIn} ({where})";
    }
}

/// <summary>
/// Remembers which header/footer parts a view has already rendered in full, so a part shared by many
/// sections (explicitly or through "Link to Previous") is shown once and referenced afterwards.
/// </summary>
internal sealed class RenderedParts
{
    private readonly Dictionary<string, int> _shownIn = new(StringComparer.Ordinal);

    /// <summary>The section where the part was rendered, or null (and the part is recorded for <paramref name="section"/>) when this is its first use.</summary>
    public int? Claim(HeaderFooterPart part, int section)
    {
        if (_shownIn.TryGetValue(part.RId, out var shownIn)) return shownIn;
        _shownIn[part.RId] = section;
        return null;
    }
}
