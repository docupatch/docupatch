using System.Xml.Linq;
using DocuPatch.Models;

namespace DocuPatch.Engine;

/// <summary>
/// Word's built-in styles that DocuPatch references when it creates headings, footnotes, endnotes, hyperlinks,
/// captions, tables of contents, and "Table Grid" tables. Word adds such a style's definition to styles.xml the first time it is used; a reference to a
/// missing definition silently falls back to the default style (no superscript note marks, plain black
/// hyperlinks). Before saving, any of these styles that edited content references but the document lacks
/// is added with Word's own definition.
/// </summary>
public static class BuiltInStyles
{
    private static XElement W(string name, params object[] content) => new(Namespaces.W + name, content);
    private static XAttribute Val(object value) => new(Namespaces.W + "val", value);

    private static XElement Style(string type, string id, string name, string? basedOn, int uiPriority,
        bool semiHidden, bool qFormat, XElement? pPr, XElement rPr, string? next = null)
    {
        var style = W("style", new XAttribute(Namespaces.W + "type", type), new XAttribute(Namespaces.W + "styleId", id),
            W("name", Val(name)));
        if (basedOn != null) style.Add(W("basedOn", Val(basedOn)));
        if (next != null) style.Add(W("next", Val(next)));
        style.Add(W("uiPriority", Val(uiPriority)));
        if (semiHidden) style.Add(W("semiHidden"));
        style.Add(W("unhideWhenUsed"));
        if (qFormat) style.Add(W("qFormat"));
        if (pPr != null) style.Add(pPr);
        style.Add(rPr);
        return style;
    }

    private static XElement NoteText(string id, string name, string defaultParagraph) =>
        Style("paragraph", id, name, defaultParagraph, 99, semiHidden: true, qFormat: false,
            W("pPr", W("spacing", new XAttribute(Namespaces.W + "after", 0),
                new XAttribute(Namespaces.W + "line", 240), new XAttribute(Namespaces.W + "lineRule", "auto"))),
            W("rPr", W("sz", Val(20)), W("szCs", Val(20))));

    private static XElement NoteReference(string id, string name, string? defaultCharacter) =>
        Style("character", id, name, defaultCharacter, 99, semiHidden: true, qFormat: false, null,
            W("rPr", W("vertAlign", Val("superscript"))));

    /// <summary>Style ID of Word's built-in "Table Grid" table style.</summary>
    public const string TableGridId = "TableGrid";

    /// <summary>
    /// The built-in table style a request names when the document does not define it: "Table Grid" (by its
    /// display name or ID) resolves to <see cref="TableGridId"/>, added at save. Null for any other name.
    /// </summary>
    public static string? ResolveMissingTableStyle(string requested) =>
        requested.Trim().Equals("Table Grid", StringComparison.OrdinalIgnoreCase) ||
        requested.Trim().Equals(TableGridId, StringComparison.OrdinalIgnoreCase) ? TableGridId : null;

    /// <summary>Word's "Table Grid": single 1/2pt borders on every edge, no space after paragraphs.</summary>
    private static XElement TableGrid(string? defaultTable)
    {
        var style = W("style", new XAttribute(Namespaces.W + "type", "table"), new XAttribute(Namespaces.W + "styleId", TableGridId),
            W("name", Val("Table Grid")));
        if (defaultTable != null) style.Add(W("basedOn", Val(defaultTable)));
        style.Add(W("uiPriority", Val(39)),
            W("pPr", W("spacing", new XAttribute(Namespaces.W + "after", 0),
                new XAttribute(Namespaces.W + "line", 240), new XAttribute(Namespaces.W + "lineRule", "auto"))),
            W("tblPr", W("tblBorders", new[] { "top", "left", "bottom", "right", "insideH", "insideV" }.Select(side =>
                W(side, Val("single"), new XAttribute(Namespaces.W + "sz", 4), new XAttribute(Namespaces.W + "space", 0),
                    new XAttribute(Namespaces.W + "color", "auto"))))));
        return style;
    }

    /// <summary>
    /// Word's "toc N" style (measured in Word 16): based on Normal, 5pt after, and indented one em of
    /// the document's base font size per level below the first (240 twips per level at 12pt).
    /// </summary>
    private static XElement TocLevel(string id, int level, string defaultParagraph, int baseHalfPoints)
    {
        var pPr = W("pPr", W("spacing", new XAttribute(Namespaces.W + "after", 100)));
        if (level > 1) pPr.Add(W("ind", new XAttribute(Namespaces.W + "left", (level - 1) * baseHalfPoints * 10)));
        var style = W("style", new XAttribute(Namespaces.W + "type", "paragraph"), new XAttribute(Namespaces.W + "styleId", id),
            W("name", Val($"toc {level}")), W("basedOn", Val(defaultParagraph)), W("next", Val(defaultParagraph)),
            W("autoRedefine"), W("uiPriority", Val(39)), W("unhideWhenUsed"), pPr);
        return style;
    }

    /// <summary>Word's "TOC Heading" style (measured in Word 16): Heading 1 without outline level.</summary>
    private static XElement TocHeading(string defaultParagraph, bool hasHeading1) =>
        W("style", new XAttribute(Namespaces.W + "type", "paragraph"), new XAttribute(Namespaces.W + "styleId", "TOCHeading"),
            W("name", Val("TOC Heading")), W("basedOn", Val(hasHeading1 ? "Heading1" : defaultParagraph)), W("next", Val(defaultParagraph)),
            W("uiPriority", Val(39)), W("unhideWhenUsed"), W("qFormat"),
            W("pPr", W("spacing", new XAttribute(Namespaces.W + "before", 240), new XAttribute(Namespaces.W + "after", 0)),
                W("outlineLvl", Val(9))),
            W("rPr", W("sz", Val(32)), W("szCs", Val(32))));

    /// <summary>
    /// Word's "heading N" style (Word 16's definition, as in the blank template): kept with the next
    /// paragraph, outline level N-1, heading font for levels 1 and 2, and smaller sizes and spacing by level.
    /// </summary>
    private static XElement Heading(string id, int level, string defaultParagraph)
    {
        var spacing = W("spacing");
        var (before, after) = level switch
        {
            1 => (360, 80), 2 or 3 => (160, 80), 4 or 5 => (80, 40), 6 or 7 => (40, 0), _ => (0, 0)
        };
        if (before > 0) spacing.Add(new XAttribute(Namespaces.W + "before", before));
        spacing.Add(new XAttribute(Namespaces.W + "after", after));

        var fonts = W("rFonts");
        if (level <= 2) fonts.Add(new XAttribute(Namespaces.W + "asciiTheme", "majorHAnsi"));
        fonts.Add(new XAttribute(Namespaces.W + "eastAsiaTheme", "majorEastAsia"));
        if (level <= 2) fonts.Add(new XAttribute(Namespaces.W + "hAnsiTheme", "majorHAnsi"));
        fonts.Add(new XAttribute(Namespaces.W + "cstheme", "majorBidi"));

        var rPr = W("rPr", fonts);
        if (level is 4 or 6 or 8) rPr.Add(W("i"), W("iCs"));
        rPr.Add(level switch
        {
            <= 5 => W("color", Val("0F4761"), new XAttribute(Namespaces.W + "themeColor", "accent1"),
                new XAttribute(Namespaces.W + "themeShade", "BF")),
            <= 7 => W("color", Val("595959"), new XAttribute(Namespaces.W + "themeColor", "text1"),
                new XAttribute(Namespaces.W + "themeTint", "A6")),
            _ => W("color", Val("272727"), new XAttribute(Namespaces.W + "themeColor", "text1"),
                new XAttribute(Namespaces.W + "themeTint", "D8")),
        });
        if (level <= 3)
        {
            var size = level switch { 1 => 40, 2 => 32, _ => 28 };
            rPr.Add(W("sz", Val(size)), W("szCs", Val(size)));
        }

        return Style("paragraph", id, $"heading {level}", defaultParagraph, 9, semiHidden: false, qFormat: true,
            W("pPr", W("keepNext"), W("keepLines"), spacing, W("outlineLvl", Val(level - 1))), rPr, next: defaultParagraph);
    }

    /// <summary>Font size (half-points) of the default paragraph style, else the document default, else Word's 10pt.</summary>
    private static int BaseHalfPoints(XElement stylesRoot, string defaultParagraph)
    {
        var normal = stylesRoot.Elements(Namespaces.W + "style")
            .FirstOrDefault(s => s.Attribute(Namespaces.W + "styleId")?.Value == defaultParagraph);
        var size = normal?.Element(Namespaces.W + "rPr")?.Element(Namespaces.W + "sz")
            ?? stylesRoot.Element(Namespaces.W + "docDefaults")?.Element(Namespaces.W + "rPrDefault")
                ?.Element(Namespaces.W + "rPr")?.Element(Namespaces.W + "sz");
        return int.TryParse(size?.Attribute(Namespaces.W + "val")?.Value, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var halfPoints) && halfPoints > 0 ? halfPoints : 20;
    }

    /// <summary>Word's definition of a supported built-in style, or null for any other style ID.</summary>
    private static XElement? Create(string styleId, string defaultParagraph, string? defaultCharacter, string? defaultTable,
        XElement stylesRoot) => styleId switch
    {
        TableGridId => TableGrid(defaultTable),
        ['H', 'e', 'a', 'd', 'i', 'n', 'g', >= '1' and <= '9'] => Heading(styleId, styleId[7] - '0', defaultParagraph),
        "TOCHeading" => TocHeading(defaultParagraph, stylesRoot.Elements(Namespaces.W + "style")
            .Any(s => s.Attribute(Namespaces.W + "styleId")?.Value == "Heading1")),
        ['T', 'O', 'C', >= '1' and <= '9'] => TocLevel(styleId, styleId[3] - '0', defaultParagraph, BaseHalfPoints(stylesRoot, defaultParagraph)),
        "FootnoteText" => NoteText(styleId, "footnote text", defaultParagraph),
        "EndnoteText" => NoteText(styleId, "endnote text", defaultParagraph),
        "FootnoteReference" => NoteReference(styleId, "footnote reference", defaultCharacter),
        "EndnoteReference" => NoteReference(styleId, "endnote reference", defaultCharacter),
        "Hyperlink" => Style("character", styleId, "Hyperlink", defaultCharacter, 99, semiHidden: false, qFormat: false, null,
            W("rPr", W("color", Val("0563C1"), new XAttribute(Namespaces.W + "themeColor", "hyperlink")), W("u", Val("single")))),
        "Caption" => Style("paragraph", styleId, "caption", defaultParagraph, 35, semiHidden: false, qFormat: true,
            W("pPr", W("spacing", new XAttribute(Namespaces.W + "after", 200),
                new XAttribute(Namespaces.W + "line", 240), new XAttribute(Namespaces.W + "lineRule", "auto"))),
            W("rPr", W("i"), W("iCs"), W("color", Val("44546A"), new XAttribute(Namespaces.W + "themeColor", "text2")),
                W("sz", Val(18)), W("szCs", Val(18))), next: defaultParagraph),
        _ => null
    };

    /// <summary>True when <see cref="EnsureReferencedStyles"/> adds a <paramref name="type"/> style with this ID.</summary>
    public static bool IsAddedWhenReferenced(string styleId, string type) =>
        Create(styleId, "Normal", null, null, new XElement(Namespaces.W + "styles"))?.Attribute(Namespaces.W + "type")?.Value == type;

    /// <summary>
    /// The ID under which the document defines a built-in style DocuPatch writes by its English ID.
    /// Word built in another language names the IDs differently ("berschrift1" for "heading 1",
    /// "Lienhypertexte" for "Hyperlink") but keeps the built-in name, so when <paramref name="builtInId"/>
    /// is not defined, the style of the same type with that built-in name is used. Returns
    /// <paramref name="builtInId"/> itself when the document has neither; the definition is then added at save.
    /// </summary>
    public static string ResolveId(XDocument? styles, string builtInId)
    {
        var root = styles?.Root;
        if (root == null || Create(builtInId, "Normal", null, null, new XElement(Namespaces.W + "styles")) is not { } definition)
            return builtInId;
        var all = root.Elements(Namespaces.W + "style").ToList();
        if (all.Any(s => s.Attribute(Namespaces.W + "styleId")?.Value == builtInId))
            return builtInId;

        var name = definition.Element(Namespaces.W + "name")!.Attribute(Namespaces.W + "val")!.Value;
        var type = definition.Attribute(Namespaces.W + "type")!.Value;
        return all.FirstOrDefault(s =>
                (s.Attribute(Namespaces.W + "type")?.Value ?? "paragraph") == type &&
                string.Equals(s.Element(Namespaces.W + "name")?.Attribute(Namespaces.W + "val")?.Value, name,
                    StringComparison.OrdinalIgnoreCase))
            ?.Attribute(Namespaces.W + "styleId")?.Value ?? builtInId;
    }

    /// <summary>
    /// Makes every supported built-in style that a modified content part references (w:pStyle / w:rStyle /
    /// w:tblStyle) resolve to a definition. A reference whose style the document defines under another ID
    /// (see <see cref="ResolveId"/>) is pointed at that ID; otherwise Word's definition is added to styles.xml,
    /// which is created when the package has none. Marks the styles part dirty when anything is added.
    /// </summary>
    public static void EnsureReferencedStyles(DocumentStructure structure)
    {
        var root = structure.Styles?.Root;
        var defined = (root?.Elements(Namespaces.W + "style") ?? [])
            .Select(s => s.Attribute(Namespaces.W + "styleId")?.Value)
            .Where(id => id != null)
            .ToHashSet(StringComparer.Ordinal)!;
        var references = structure.ContentParts()
            .Where(part => structure.DirtyParts.Contains(part.Part))
            .SelectMany(part => part.Content.Descendants())
            .Where(e => e.Name == Namespaces.W + "pStyle" || e.Name == Namespaces.W + "rStyle" || e.Name == Namespaces.W + "tblStyle")
            .Select(e => e.Attribute(Namespaces.W + "val"))
            .Where(val => val != null && !defined.Contains(val.Value))
            .ToList();
        if (references.Count == 0)
            return;

        // The same style under the document's own ID: use it instead of adding a second style of that name.
        foreach (var reference in references)
        {
            var resolved = ResolveId(structure.Styles, reference!.Value);
            if (resolved != reference.Value)
                reference.Value = resolved;
        }
        var missing = references.Select(val => val!.Value).Where(id => !defined.Contains(id))
            .Distinct(StringComparer.Ordinal)
            .Where(id => Create(id, "Normal", null, null, new XElement(Namespaces.W + "styles")) != null)
            .ToList();
        if (missing.Count == 0)
            return;

        if (root == null)
        {
            // A package without a styles part: start one holding the default paragraph style the new
            // definitions are based on. The writer adds its relationship and content type.
            root = new XElement(Namespaces.W + "styles",
                new XAttribute(XNamespace.Xmlns + "w", Namespaces.W),
                W("style", new XAttribute(Namespaces.W + "type", "paragraph"), new XAttribute(Namespaces.W + "default", "1"),
                    new XAttribute(Namespaces.W + "styleId", StyleDefaults.FallbackParagraphStyleId),
                    W("name", Val("Normal")), W("qFormat")));
            structure.Styles = new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), root);
        }

        var defaultParagraph = StyleDefaults.GetDefaultParagraphStyleId(structure.Styles);
        var defaultCharacter = StyleDefaults.GetDefaultStyleId(structure.Styles, "character");
        var defaultTable = StyleDefaults.GetDefaultStyleId(structure.Styles, "table");
        foreach (var id in missing)
            root.Add(Create(id, defaultParagraph, defaultCharacter, defaultTable, root)!);
        structure.DirtyParts.Add("styles");
    }
}
