using System.Xml.Linq;
using DocuPatch.Models;

namespace DocuPatch.Engine;

/// <summary>
/// Resolves the effective (rendered) indentation for paragraphs.
/// Word merges w:ind attribute by attribute, with this precedence (highest first):
/// 1. Direct paragraph formatting (pPr/ind)
/// 2. Numbering level indent (abstractNum/lvl/pPr/ind, or a num's lvlOverride/lvl) for numbered paragraphs
/// 3. Paragraph style indent (walked down the basedOn chain, derived styles overriding their bases)
/// 4. Document defaults (docDefaults/pPrDefault)
/// When the numbering is inherited from a style rather than set by the paragraph's own numPr, Word ranks
/// the style that carries the numPr, and the styles derived from it, above the level (2 and 3 swap for
/// them); the level still outranks that style's base styles.
/// w:start/w:end are the strict-schema aliases of w:left/w:right; w:hanging and w:firstLine are
/// mutually exclusive, so whichever the higher-precedence source sets replaces the other.
///
/// This class ensures views show what Word actually renders, not misleading style values.
/// </summary>
public class IndentResolver
{
    private readonly DocumentStructure _structure;

    public IndentResolver(DocumentStructure structure)
    {
        _structure = structure;
    }

    /// <summary>
    /// Gets the effective indent for a paragraph - what Word actually renders.
    /// </summary>
    public EffectiveIndent GetEffectiveIndent(XElement paragraph)
    {
        var pPr = paragraph.Element(Namespaces.W + "pPr");
        var merged = new IndentValues();
        var source = "default";
        string? sourceDetail = null;

        // 4. Document defaults
        merged.Apply(_structure.Styles?.Root?
            .Element(Namespaces.W + "docDefaults")?
            .Element(Namespaces.W + "pPrDefault")?
            .Element(Namespaces.W + "pPr")?
            .Element(Namespaces.W + "ind"));

        // 3./2. Paragraph style chain (base first so derived styles override) and the numbering level.
        // Where the level sits in that order depends on where the numbering comes from (measured in Word 16):
        // with a direct numPr the level overrides every style; with numbering inherited from a style, the
        // style carrying the numPr and the styles derived from it override the level, while that style's own
        // base styles do not.
        var styleId = StyleDefaults.GetParagraphStyleId(paragraph, _structure.Styles);
        var chain = GetStyleChain(styleId);
        var numbering = ListNumberCalculator.ResolveParagraphNumbering(paragraph, _structure.Styles);
        var lvl = numbering is { } resolved ? FindLevel(resolved.NumId, resolved.Level) : null;
        var directNumId = pPr?.Element(Namespaces.W + "numPr")?.Element(Namespaces.W + "numId") != null;
        var numberingStyleIndex = lvl == null || directNumId
            ? chain.Count
            : chain.FindIndex(style => style.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "numPr")?
                .Element(Namespaces.W + "numId") != null);
        if (numberingStyleIndex < 0)
            numberingStyleIndex = chain.Count;

        for (var i = chain.Count - 1; i >= 0; i--)
        {
            if (i == numberingStyleIndex && lvl != null)
                ApplyLevel(lvl, numbering!.Value, merged, ref source, ref sourceDetail);

            if (merged.Apply(chain[i].Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "ind")))
            {
                source = "style";
                sourceDetail = styleId;
            }
        }

        if (numberingStyleIndex == chain.Count && lvl != null)
            ApplyLevel(lvl, numbering!.Value, merged, ref source, ref sourceDetail);

        // 1. Direct paragraph indent
        if (merged.Apply(pPr?.Element(Namespaces.W + "ind")))
        {
            source = "direct";
            sourceDetail = null;
        }

        return new EffectiveIndent
        {
            Left = merged.Left,
            Hanging = merged.Hanging,
            FirstLine = merged.FirstLine,
            Right = merged.Right,
            Source = source,
            SourceDetail = sourceDetail
        };
    }

    private static void ApplyLevel(XElement lvl, (int NumId, int Level) numbering, IndentValues merged,
        ref string source, ref string? sourceDetail)
    {
        merged.Apply(lvl.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "ind"));
        // A numbered paragraph's indent comes from its level even when the level leaves it unset.
        source = "numbering";
        sourceDetail = $"numId:{numbering.NumId}, level:{numbering.Level}";
    }

    /// <summary>
    /// The paragraph style and its basedOn ancestors, most derived first. Iterative with a visited set,
    /// because documents can contain basedOn cycles.
    /// </summary>
    private List<XElement> GetStyleChain(string? styleId)
    {
        var chain = new List<XElement>();
        var styles = _structure.Styles?.Root?.Elements(Namespaces.W + "style").ToList();
        if (styles == null)
            return chain;

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (styleId != null && visited.Add(styleId))
        {
            var style = styles.FirstOrDefault(s => string.Equals(
                s.Attribute(Namespaces.W + "styleId")?.Value, styleId, StringComparison.OrdinalIgnoreCase));
            if (style == null)
                break;
            chain.Add(style);
            styleId = style.Element(Namespaces.W + "basedOn")?.Attribute(Namespaces.W + "val")?.Value;
        }

        return chain;
    }

    /// <summary>The level definition a num renders with: its lvlOverride/lvl, else the abstractNum's lvl.</summary>
    private XElement? FindLevel(int numId, int ilvl)
    {
        var root = _structure.Numbering?.Root;
        if (root == null)
            return null;

        var numElement = root.Elements(Namespaces.W + "num")
            .FirstOrDefault(n => n.Attribute(Namespaces.W + "numId")?.Value == numId.ToString());
        if (numElement == null)
            return null;

        var overrideLevel = numElement.Elements(Namespaces.W + "lvlOverride")
            .FirstOrDefault(o => o.Attribute(Namespaces.W + "ilvl")?.Value == ilvl.ToString())?
            .Element(Namespaces.W + "lvl");
        if (overrideLevel != null)
            return overrideLevel;

        var abstractNumIdStr = numElement.Element(Namespaces.W + "abstractNumId")?.Attribute(Namespaces.W + "val")?.Value;
        return root.Elements(Namespaces.W + "abstractNum")
            .FirstOrDefault(a => a.Attribute(Namespaces.W + "abstractNumId")?.Value == abstractNumIdStr)?
            .Elements(Namespaces.W + "lvl")
            .FirstOrDefault(l => l.Attribute(Namespaces.W + "ilvl")?.Value == ilvl.ToString());
    }

    /// <summary>Accumulates w:ind attributes from lower to higher precedence sources.</summary>
    private sealed class IndentValues
    {
        public int Left { get; private set; }
        public int Right { get; private set; }
        public int Hanging { get; private set; }
        public int FirstLine { get; private set; }

        /// <summary>Overrides the attributes <paramref name="ind"/> sets; returns true when it sets any.</summary>
        public bool Apply(XElement? ind)
        {
            if (ind == null)
                return false;

            var changed = false;
            if (ParseTwips(ind, "start", "left") is { } left) { Left = left; changed = true; }
            if (ParseTwips(ind, "end", "right") is { } right) { Right = right; changed = true; }

            if (ParseTwips(ind, "hanging") is { } hanging)
            {
                Hanging = hanging;
                FirstLine = 0;
                changed = true;
            }
            else if (ParseTwips(ind, "firstLine") is { } firstLine)
            {
                FirstLine = firstLine;
                Hanging = 0;
                changed = true;
            }

            return changed;
        }

        private static int? ParseTwips(XElement ind, params string[] names)
        {
            foreach (var name in names)
            {
                var value = ind.Attribute(Namespaces.W + name)?.Value;
                if (value != null && int.TryParse(value, out var twips))
                    return twips;
            }
            return null;
        }
    }

    /// <summary>
    /// Gets the effective indent for a table.
    /// </summary>
    public EffectiveIndent GetTableIndent(XElement table)
    {
        var tblPr = table.Element(Namespaces.W + "tblPr");
        var tblInd = tblPr?.Element(Namespaces.W + "tblInd");

        if (tblInd == null)
        {
            return new EffectiveIndent { Source = "default" };
        }

        var w = tblInd.Attribute(Namespaces.W + "w")?.Value;
        var left = w != null && int.TryParse(w, out var twips) ? twips : 0;

        return new EffectiveIndent
        {
            Left = left,
            Source = "table"
        };
    }
}
