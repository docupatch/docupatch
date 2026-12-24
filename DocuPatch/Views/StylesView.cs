using System.Text;
using System.Xml.Linq;
using DocuPatch.Commands.List;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Views;

/// <summary>
/// StylesView: Shows paragraph style definitions from the document.
/// Excludes character styles per spec. Shows both built-in and custom styles.
/// Can show all styles or drill into a specific style.
/// </summary>
public class StylesView
{
    private readonly ILogger<StylesView>? _logger;
    private readonly TableStyleParser _tableStyleParser;

    public StylesView(ILogger<StylesView>? logger = null)
    {
        _logger = logger;
        _tableStyleParser = new TableStyleParser();
    }

    /// <summary>
    /// Renders styles view - either all paragraph styles or a specific style.
    /// </summary>
    public string Render(DocumentStructure structure, string? targetStyle = null)
    {
        var sb = new StringBuilder();

        if (structure.Styles == null)
        {
            sb.AppendLine("# Styles");
            sb.AppendLine();
            sb.AppendLine("No styles part found in document.");
            return sb.ToString();
        }

        _logger?.LogDebug("Rendering StylesView, target={Target}", targetStyle ?? "all");

        // Collect all paragraph styles (excluding character styles)
        var paragraphStyles = GetParagraphStyles(structure.Styles);
        _logger?.LogDebug("Found {Count} paragraph styles", paragraphStyles.Count);

        // Resolve effective indentation from numbering definitions
        ResolveNumberingIndentation(paragraphStyles, structure);

        // A style that uses a theme font shows which one and what it currently is
        foreach (var style in paragraphStyles)
        {
            var rPr = style.Element.Element(Namespaces.W + "rPr");
            var rFonts = rPr?.Element(Namespaces.W + "rFonts");
            if (rFonts?.Attribute(Namespaces.W + "asciiTheme") == null && rFonts?.Attribute(Namespaces.W + "hAnsiTheme") == null)
                continue;
            var size = rPr!.Element(Namespaces.W + "sz")?.Attribute(Namespaces.W + "val")?.Value;
            style.Font = ThemeFonts.Describe(rFonts, structure.Theme) + (size != null ? $" {ViewUnits.HalfPointsToPoints(size)}pt" : "");
        }

        // Collect detailed style usage from document body and headers/footers
        var styleUsage = CollectDetailedStyleUsage(structure);

        if (!string.IsNullOrEmpty(targetStyle))
        {
            // Show specific style details
            RenderStyleDetail(sb, paragraphStyles, targetStyle, styleUsage);
        }
        else
        {
            // Show all paragraph styles summary
            RenderStylesSummary(sb, paragraphStyles, styleUsage, structure);
            
            // Add diagnostic section for direct formatting issues
            RenderDiagnostics(sb, structure);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Gets all paragraph styles from the styles.xml document.
    /// Excludes character styles (type="character").
    /// </summary>
    private List<StyleInfo> GetParagraphStyles(XDocument styles)
    {
        var result = new List<StyleInfo>();
        var styleElements = styles.Descendants(Namespaces.W + "style")
            .Where(s =>
            {
                var type = s.Attribute(Namespaces.W + "type")?.Value;
                // Include paragraph styles only (type="paragraph" or missing type)
                // Also include table styles for reference
                return type == "paragraph" || type == "table" || type == null;
            });

        foreach (var style in styleElements)
        {
            var styleId = style.Attribute(Namespaces.W + "styleId")?.Value;
            if (string.IsNullOrEmpty(styleId)) continue;

            var info = new StyleInfo
            {
                StyleId = styleId,
                Name = style.Element(Namespaces.W + "name")?.Attribute(Namespaces.W + "val")?.Value ?? styleId,
                Type = style.Attribute(Namespaces.W + "type")?.Value ?? "paragraph",
                IsDefault = style.Attribute(Namespaces.W + "default") is { } isDefault && StyleDefaults.IsOn(isDefault.Value),
                IsBuiltIn = style.Element(Namespaces.W + "uiPriority") != null,
                BasedOn = style.Element(Namespaces.W + "basedOn")?.Attribute(Namespaces.W + "val")?.Value,
                NextStyle = style.Element(Namespaces.W + "next")?.Attribute(Namespaces.W + "val")?.Value,
                IsHidden = style.Element(Namespaces.W + "semiHidden") != null ||
                           style.Element(Namespaces.W + "hidden") != null,
                Element = style
            };

            // Parse formatting properties
            ParseStyleFormatting(style, info);
            var effectiveNumbering = ListHelpers.GetStyleNumberingInfo(styles, styleId);
            if (effectiveNumbering.HasValue)
            {
                info.NumId = effectiveNumbering.Value.numId;
                info.NumLevel = effectiveNumbering.Value.level;
            }

            result.Add(info);
        }

        // Sort: default first, then headings, then alphabetically
        return result
            .OrderByDescending(s => s.IsDefault)
            .ThenBy(s => s.StyleId.StartsWith("Heading") ? 0 : 1)
            .ThenBy(s => s.StyleId.StartsWith("Heading") ? GetHeadingLevel(s.StyleId) : 100)
            .ThenBy(s => s.Name)
            .ToList();
    }

    private static int GetHeadingLevel(string styleId)
    {
        if (styleId.StartsWith("Heading") && styleId.Length > 7)
        {
            if (int.TryParse(styleId[7..], out var level))
                return level;
        }
        return 0;
    }

    /// <summary>
    /// Resolves the indentation a paragraph in a numbered style renders with. Which wins depends on where
    /// the numbering comes from (see <see cref="IndentResolver"/>): the indent of the style that carries the
    /// numPr, or of a style derived from it, overrides the numbering level; the level overrides the indent
    /// of that style's base styles.
    /// </summary>
    private void ResolveNumberingIndentation(List<StyleInfo> styles, DocumentStructure structure)
    {
        var numbering = structure.Numbering;
        if (numbering == null) return;
        var resolver = new IndentResolver(structure);

        foreach (var style in styles.Where(s => s.NumId.HasValue && s.Type == "paragraph"))
        {
            var numId = style.NumId!.Value;
            var ilvl = style.NumLevel ?? 0;

            var numElement = numbering.Descendants(Namespaces.W + "num")
                .FirstOrDefault(n => n.Attribute(Namespaces.W + "numId")?.Value == numId.ToString());
            if (int.TryParse(numElement?.Element(Namespaces.W + "abstractNumId")?.Attribute(Namespaces.W + "val")?.Value,
                    out var abstractNumId))
                style.AbstractNumId = abstractNumId;

            // What a paragraph that only carries this style renders with.
            var probe = new XElement(Namespaces.W + "p",
                new XElement(Namespaces.W + "pPr",
                    new XElement(Namespaces.W + "pStyle", new XAttribute(Namespaces.W + "val", style.StyleId))));
            var effective = resolver.GetEffectiveIndent(probe);
            if (effective.Source is not ("numbering" or "style"))
                continue;

            var indentParts = new List<string> { $"left:{TwipsToInches(effective.Left.ToString())}\"" };
            if (effective.Hanging != 0) indentParts.Add($"hanging:{TwipsToInches(effective.Hanging.ToString())}\"");
            if (effective.FirstLine != 0) indentParts.Add($"firstLine:{TwipsToInches(effective.FirstLine.ToString())}\"");
            style.EffectiveIndentation = string.Join(", ", indentParts);
            style.IndentationSource = effective.Source == "numbering"
                ? $"numbering level (numId:{numId}, level:{ilvl})"
                : "style indent, which overrides the numbering level's";
        }
    }

    /// <summary>
    /// Parses formatting properties from a style element.
    /// </summary>
    private void ParseStyleFormatting(XElement style, StyleInfo info)
    {
        // Paragraph properties
        var pPr = style.Element(Namespaces.W + "pPr");
        if (pPr != null)
        {
            // Alignment
            var jc = pPr.Element(Namespaces.W + "jc")?.Attribute(Namespaces.W + "val")?.Value;
            if (jc != null) info.Alignment = jc;

            // Spacing
            var spacing = pPr.Element(Namespaces.W + "spacing");
            if (spacing != null)
            {
                var before = spacing.Attribute(Namespaces.W + "before")?.Value;
                var after = spacing.Attribute(Namespaces.W + "after")?.Value;
                var line = spacing.Attribute(Namespaces.W + "line")?.Value;
                var lineRule = spacing.Attribute(Namespaces.W + "lineRule")?.Value;

                // Word inherits each spacing attribute on its own: a style that sets only the line
                // spacing still gets its before/after from the style it is based on.
                if (before != null) info.SpacingParts["before"] = $"before:{TwipsToPoints(before)}pt";
                if (after != null) info.SpacingParts["after"] = $"after:{TwipsToPoints(after)}pt";
                if (line != null && lineRule == "auto" && double.TryParse(line, out var lineVal))
                {
                    var lineSpacing = lineVal / 240.0;
                    info.SpacingParts["line"] = $"line:{lineSpacing:F1}";
                }
                else if (line != null)
                {
                    info.SpacingParts["line"] = $"line:{TwipsToPoints(line)}pt";
                }
                if (info.SpacingParts.Count > 0)
                    info.Spacing = string.Join(", ", info.SpacingParts.Values);
            }

            // Indentation
            var ind = pPr.Element(Namespaces.W + "ind");
            if (ind != null)
            {
                var left = ind.Attribute(Namespaces.W + "left")?.Value;
                var right = ind.Attribute(Namespaces.W + "right")?.Value;
                var firstLine = ind.Attribute(Namespaces.W + "firstLine")?.Value;
                var hanging = ind.Attribute(Namespaces.W + "hanging")?.Value;

                var indentParts = new List<string>();
                if (left != null) indentParts.Add($"left:{TwipsToInches(left)}\"");
                if (right != null) indentParts.Add($"right:{TwipsToInches(right)}\"");
                if (firstLine != null) indentParts.Add($"firstLine:{TwipsToInches(firstLine)}\"");
                if (hanging != null) indentParts.Add($"hanging:{TwipsToInches(hanging)}\"");
                if (indentParts.Count > 0)
                    info.Indentation = string.Join(", ", indentParts);
            }

            // Outline level (for headings); 9 means body text
            var outlineLvl = pPr.Element(Namespaces.W + "outlineLvl")?.Attribute(Namespaces.W + "val")?.Value;
            if (ViewUnits.TryParseInt(outlineLvl, out var outlineLevel) && outlineLevel is >= 0 and <= 8)
            {
                info.OutlineLevel = outlineLevel + 1; // 0-based to 1-based
            }

            // Tab stops
            var tabs = pPr.Element(Namespaces.W + "tabs");
            if (tabs != null)
            {
                var tabStops = tabs.Elements(Namespaces.W + "tab")
                    .Select(t =>
                    {
                        var pos = t.Attribute(Namespaces.W + "pos")?.Value;
                        var tabType = t.Attribute(Namespaces.W + "val")?.Value ?? "left";
                        var leader = t.Attribute(Namespaces.W + "leader")?.Value;
                        var posDisplay = pos != null ? $"{TwipsToInches(pos)}\"" : "?";
                        var leaderStr = leader != null && leader != "none" ? $", {leader} leader" : "";
                        return $"{posDisplay} ({tabType}{leaderStr})";
                    })
                    .ToList();
                if (tabStops.Count > 0)
                    info.Tabs = string.Join("; ", tabStops);
            }

            // Keep with next, keep lines together, page break before (on/off: w:val="0" turns them off)
            info.KeepWithNext = ReadToggle(pPr, "keepNext", StyleInfo.KeepWithNextFlag, info);
            info.KeepLinesTogether = ReadToggle(pPr, "keepLines", StyleInfo.KeepLinesTogetherFlag, info);
            info.ContextualSpacing = ReadToggle(pPr, "contextualSpacing", StyleInfo.ContextualSpacingFlag, info);
            info.PageBreakBefore = ReadToggle(pPr, "pageBreakBefore", StyleInfo.PageBreakBeforeFlag, info);

            // Numbering properties (links style to outline numbering for headings)
            var numPr = pPr.Element(Namespaces.W + "numPr");
            if (numPr != null)
            {
                var numIdVal = numPr.Element(Namespaces.W + "numId")?.Attribute(Namespaces.W + "val")?.Value;
                var ilvlVal = numPr.Element(Namespaces.W + "ilvl")?.Attribute(Namespaces.W + "val")?.Value;
                if (numIdVal != null && int.TryParse(numIdVal, out var numId))
                    info.NumId = numId;
                if (ilvlVal != null && int.TryParse(ilvlVal, out var ilvl))
                    info.NumLevel = ilvl;
            }
        }

        // Run properties (default formatting for paragraphs in this style)
        var rPr = style.Element(Namespaces.W + "rPr");
        if (rPr != null)
        {
            var fontParts = new List<string>();

            // Font family
            var rFonts = rPr.Element(Namespaces.W + "rFonts");
            if (rFonts != null)
            {
                var ascii = rFonts.Attribute(Namespaces.W + "ascii")?.Value
                    ?? rFonts.Attribute(Namespaces.W + "hAnsi")?.Value;
                if (ascii != null) fontParts.Add(ascii);
            }

            // Font size (in half-points, or a universal measure such as "12pt")
            var sz = rPr.Element(Namespaces.W + "sz")?.Attribute(Namespaces.W + "val")?.Value;
            if (sz != null)
            {
                fontParts.Add($"{ViewUnits.HalfPointsToPoints(sz)}pt");
            }

            if (fontParts.Count > 0)
                info.Font = string.Join(" ", fontParts);

            // Bold / italic: explicit off (w:val="0"/"false"/"off") overrides an inherited on
            info.Bold = ReadToggle(rPr, "b", StyleInfo.BoldFlag, info);
            info.Italic = ReadToggle(rPr, "i", StyleInfo.ItalicFlag, info);

            // Underline
            var u = rPr.Element(Namespaces.W + "u");
            if (u != null)
            {
                var val = u.Attribute(Namespaces.W + "val")?.Value;
                if (val != null && val != "none") info.Underline = val;
            }

            // Color
            // A theme color shows its name ("accent1 darker 25% (#0F4761)"), which set_theme_colors changes
            info.Color = ThemeColors.Describe(rPr.Element(Namespaces.W + "color")) ?? info.Color;

            // Strike / double strike
            info.Strike = ReadToggle(rPr, "strike", StyleInfo.StrikeFlag, info);
            info.DoubleStrike = ReadToggle(rPr, "dstrike", StyleInfo.DoubleStrikeFlag, info);

            // Vertical alignment (subscript/superscript)
            var vertAlign = rPr.Element(Namespaces.W + "vertAlign")?.Attribute(Namespaces.W + "val")?.Value;
            if (vertAlign == "subscript") info.Subscript = true;
            if (vertAlign == "superscript") info.Superscript = true;

            // Highlight
            var highlight = rPr.Element(Namespaces.W + "highlight")?.Attribute(Namespaces.W + "val")?.Value;
            if (highlight != null && highlight != "none") info.Highlight = highlight;

            // Text shading (w:shd within rPr)
            var rShd = rPr.Element(Namespaces.W + "shd");
            if (rShd != null)
            {
                var fill = rShd.Attribute(Namespaces.W + "fill")?.Value;
                if (fill != null && fill != "auto") info.TextShading = $"#{fill}";
            }

            // Caps/SmallCaps
            info.AllCaps = ReadToggle(rPr, "caps", StyleInfo.AllCapsFlag, info);
            info.SmallCaps = ReadToggle(rPr, "smallCaps", StyleInfo.SmallCapsFlag, info);
        }
    }

    /// <summary>
    /// Reads an OOXML on/off property. Records an explicit value (on or off) in
    /// <see cref="StyleInfo.Toggles"/> so inheritance can tell "off" from "not set"; returns whether it is on.
    /// </summary>
    private static bool ReadToggle(XElement properties, string elementName, string flag, StyleInfo info)
    {
        var element = properties.Element(Namespaces.W + elementName);
        if (element == null) return false;
        var on = StyleDefaults.IsOn(element.Attribute(Namespaces.W + "val")?.Value);
        info.Toggles[flag] = on;
        return on;
    }

    /// <summary>
    /// Collects style usage counts from the document, along with sample paragraph IDs and numIds.
    /// </summary>
    private Dictionary<string, StyleUsageInfo> CollectDetailedStyleUsage(DocumentStructure structure)
    {
        var usage = new Dictionary<string, StyleUsageInfo>(StringComparer.OrdinalIgnoreCase);
        // Paragraphs without w:pStyle use the document's default paragraph style ("Normal", "Standard", ...)
        var defaultStyleId = StyleDefaults.GetDefaultParagraphStyleId(structure.Styles);

        void CountInDocument(XDocument doc, string rootElement = "body")
        {
            var root = rootElement == "body"
                ? doc.Root?.Element(Namespaces.W + "body")
                : doc.Root;
            if (root == null) return;

            foreach (var para in ViewBlocks.AllParagraphs(root))
            {
                var pPr = para.Element(Namespaces.W + "pPr");
                var styleId = pPr?.Element(Namespaces.W + "pStyle")?
                    .Attribute(Namespaces.W + "val")?.Value;
                var paraId = para.Attribute(Namespaces.W14 + "paraId")?.Value;
                var numPr = pPr?.Element(Namespaces.W + "numPr");
                var numId = numPr?.Element(Namespaces.W + "numId")?.Attribute(Namespaces.W + "val")?.Value;

                var key = styleId ?? defaultStyleId;
                if (!usage.TryGetValue(key, out var info))
                {
                    info = new StyleUsageInfo();
                    usage[key] = info;
                }
                info.Count++;
                if (paraId != null && info.SampleIds.Count < 5)
                {
                    info.SampleIds.Add(paraId);
                }
                if (ViewUnits.TryParseInt(numId, out var numIdValue))
                {
                    info.NumIds.Add(numIdValue);
                }
            }

            // Count table styles
            foreach (var table in root.Descendants(Namespaces.W + "tbl").Where(t => !ViewBlocks.InFallback(t)))
            {
                var tblStyle = table.Element(Namespaces.W + "tblPr")?
                    .Element(Namespaces.W + "tblStyle")?
                    .Attribute(Namespaces.W + "val")?.Value;
                if (tblStyle != null)
                {
                    if (!usage.TryGetValue(tblStyle, out var info))
                    {
                        info = new StyleUsageInfo();
                        usage[tblStyle] = info;
                    }
                    info.Count++;
                }
            }
        }

        CountInDocument(structure.Document);

        foreach (var part in structure.HeaderFooterParts.Values)
        {
            CountInDocument(part.Content, "hdr");
        }

        return usage;
    }
    
    /// <summary>
    /// Collects style usage counts from the document.
    /// </summary>
    /// <summary>
    /// Renders a summary of all paragraph styles.
    /// </summary>
    private void RenderStylesSummary(StringBuilder sb, List<StyleInfo> styles,
        Dictionary<string, StyleUsageInfo> usage, DocumentStructure structure)
    {
        sb.AppendLine($"# Styles — {Path.GetFileName(structure.FilePath)}");
        sb.AppendLine();

        // Theme fonts: what styles that use the theme's heading/body font render in (set_theme_fonts changes them)
        if (ThemeFonts.HeadingFont(structure.Theme) != null || ThemeFonts.BodyFont(structure.Theme) != null)
        {
            var defaults = structure.Styles?.Root?.Element(Namespaces.W + "docDefaults")?.Element(Namespaces.W + "rPrDefault")?
                .Element(Namespaces.W + "rPr")?.Element(Namespaces.W + "rFonts");
            sb.AppendLine($"**Theme fonts:** heading {ThemeFonts.HeadingFont(structure.Theme) ?? "(none)"}, " +
                $"body {ThemeFonts.BodyFont(structure.Theme) ?? "(none)"}. " +
                $"Document default font: {ThemeFonts.Describe(defaults, structure.Theme) ?? "not set"}.");
            sb.AppendLine();
        }

        // Theme colors: what text in a theme color shows (set_theme_colors changes them)
        if (ThemeColors.Scheme(structure.Theme) is { } scheme)
        {
            var colors = ThemeColors.SchemeSlots
                .Select(slot => (slot.Key, Hex: ThemeColors.SlotHex(scheme.Element(Namespaces.A + slot.Value))))
                .Where(slot => slot.Hex != null)
                .Select(slot => $"{slot.Key} #{slot.Hex}");
            sb.AppendLine($"**Theme colors:** {string.Join(", ", colors)}.");
            sb.AppendLine();
        }

        // Group by type
        var paragraphStyles = styles.Where(s => s.Type == "paragraph").ToList();
        var tableStyles = styles.Where(s => s.Type == "table").ToList();

        // Render used styles first
        var usedStyles = paragraphStyles.Where(s => usage.ContainsKey(s.StyleId)).ToList();
        var unusedStyles = paragraphStyles.Where(s => !usage.ContainsKey(s.StyleId) && !s.IsHidden).ToList();

        if (usedStyles.Count > 0)
        {
            sb.AppendLine("## Styles In Use");
            sb.AppendLine();
            RenderStyleList(sb, usedStyles, usage);
        }

        // Render available styles (not used, not hidden)
        if (unusedStyles.Count > 0)
        {
            sb.AppendLine("## Available Styles");
            sb.AppendLine();
            RenderStyleList(sb, unusedStyles, usage);
        }

        RenderUndefinedStyles(sb, structure);

        // Render table styles
        var usedTableStyles = tableStyles.Where(s => usage.ContainsKey(s.StyleId)).ToList();
        if (usedTableStyles.Count > 0 || tableStyles.Count > 0)
        {
            sb.AppendLine("## Table Styles");
            sb.AppendLine();
            var relevantTableStyles = tableStyles.Where(s => usage.ContainsKey(s.StyleId) || !s.IsHidden).ToList();
            foreach (var style in relevantTableStyles)
            {
                var usageInfo = usage.GetValueOrDefault(style.StyleId);
                var usageStr = usageInfo != null ? $" — used {usageInfo.Count}x" : "";
                sb.AppendLine($"- `{style.StyleId}`: {style.Name}{usageStr}");
            }
            sb.AppendLine();
        }

        // Stats
        sb.AppendLine($"*Total: {paragraphStyles.Count} paragraph styles, {usedStyles.Count} in use*");
    }

    /// <summary>
    /// Lists paragraph (w:pStyle) and character (w:rStyle) style IDs that content references but styles.xml
    /// does not define. Word renders such paragraphs in the default paragraph style and such runs without a
    /// character style, so the reference has no effect.
    /// </summary>
    private static void RenderUndefinedStyles(StringBuilder sb, DocumentStructure structure)
    {
        var defined = new HashSet<string>(
            structure.Styles?.Root?.Elements(Namespaces.W + "style")
                .Select(s => s.Attribute(Namespaces.W + "styleId")?.Value)
                .OfType<string>() ?? Enumerable.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);

        var undefined = new Dictionary<(string Kind, string Id), (int Count, string? Sample)>();
        foreach (var (_, content) in structure.ContentParts())
        {
            foreach (var reference in content.Descendants()
                         .Where(e => e.Name == Namespaces.W + "pStyle" || e.Name == Namespaces.W + "rStyle"))
            {
                var id = reference.Attribute(Namespaces.W + "val")?.Value;
                if (string.IsNullOrEmpty(id) || defined.Contains(id))
                    continue;
                var kind = reference.Name.LocalName == "pStyle" ? "paragraph" : "character";
                var paraId = reference.Ancestors(Namespaces.W + "p").FirstOrDefault()?
                    .Attribute(Namespaces.W14 + "paraId")?.Value;
                var key = (kind, id);
                undefined[key] = undefined.TryGetValue(key, out var seen)
                    ? (seen.Count + 1, seen.Sample ?? paraId)
                    : (1, paraId);
            }
        }

        if (undefined.Count == 0)
            return;

        sb.AppendLine("## Undefined Styles Referenced");
        sb.AppendLine();
        sb.AppendLine("These style IDs are used but not defined, so Word ignores them (paragraphs show the default paragraph style). " +
            "Define them with `create_style`, or move the paragraphs to an existing style with `change_style`.");
        sb.AppendLine();
        foreach (var ((kind, id), (count, sample)) in undefined.OrderBy(pair => pair.Key.Kind).ThenBy(pair => pair.Key.Id, StringComparer.OrdinalIgnoreCase))
        {
            var sampleText = sample != null ? $", e.g. `{sample}`" : "";
            sb.AppendLine($"- `{id}` ({kind} style) — used {count}x{sampleText}");
        }
        sb.AppendLine();
    }

    /// <summary>
    /// Renders diagnostics for direct formatting issues in paragraphs.
    /// </summary>
    private void RenderDiagnostics(StringBuilder sb, DocumentStructure structure)
    {
        var body = structure.Document?.Root?.Element(Namespaces.W + "body");
        if (body == null) return;

        // Collect paragraphs with direct formatting overrides
        var directFormattingByStyle = new Dictionary<string, List<(string ParaId, List<string> Overrides)>>(StringComparer.OrdinalIgnoreCase);
        var preserveElements = new HashSet<string> { "pStyle", "numPr", "sectPr" };
        var listOverridesByStyle = new Dictionary<string, List<(string ParaId, int NumId, int StyleNumId, bool? StyleListIsBullet)>>(
            StringComparer.OrdinalIgnoreCase);
        
        // TOC styles have Word-generated formatting that is expected and intentional
        var excludeStyles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) 
        { 
            "TOC1", "TOC2", "TOC3", "TOC4", "TOC5", "TOC6", "TOC7", "TOC8", "TOC9", "TOCHeading" 
        };

        // Paragraphs without w:pStyle use the document's default paragraph style
        var defaultStyleId = StyleDefaults.GetDefaultParagraphStyleId(structure.Styles);
        var definedStyles = new HashSet<string>(
            structure.Styles?.Root?.Elements(Namespaces.W + "style")
                .Select(s => s.Attribute(Namespaces.W + "styleId")?.Value)
                .OfType<string>() ?? Enumerable.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);

        foreach (var para in ViewBlocks.AllParagraphs(body))
        {
            var paraId = para.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (paraId == null) continue;

            var pPr = para.Element(Namespaces.W + "pPr");
            if (pPr == null) continue;

            var styleName = pPr.Element(Namespaces.W + "pStyle")?.Attribute(Namespaces.W + "val")?.Value ?? defaultStyleId;
            
            // Skip TOC styles - Word generates formatting on these that is expected
            if (excludeStyles.Contains(styleName)) continue;

            // Skip empty paragraphs - direct formatting on paragraphs with no text content
            // is harmless noise (common with page break spacers and layout gaps)
            var hasText = para.Descendants(Namespaces.W + "t").Any(t => !string.IsNullOrWhiteSpace(t.Value));
            if (!hasText) continue;
            
            // Find direct formatting elements
            var overrides = pPr.Elements()
                .Where(e => !preserveElements.Contains(e.Name.LocalName))
                .Where(e => !IsBenignRpr(e))  // Exclude paragraph mark rPr that only has color:auto
                .Select(e => e.Name.LocalName)
                .ToList();

            // A direct numPr to a different list than the one the paragraph's style supplies replaces the
            // style's list (and its indent, since a direct numPr's level outranks the style). numId 0 is a
            // deliberate "not numbered", and the style's own list at another level is an ordinary level change.
            if (FindListOverride(pPr, styleName, structure) is { } listOverride)
            {
                if (!listOverridesByStyle.TryGetValue(styleName, out var overridden))
                {
                    overridden = new List<(string, int, int, bool?)>();
                    listOverridesByStyle[styleName] = overridden;
                }
                overridden.Add((paraId, listOverride.NumId, listOverride.StyleNumId, listOverride.StyleListIsBullet));
            }

            if (overrides.Count > 0)
            {
                if (!directFormattingByStyle.TryGetValue(styleName, out var list))
                {
                    list = new List<(string, List<string>)>();
                    directFormattingByStyle[styleName] = list;
                }
                list.Add((paraId, overrides));
            }
        }

        var totalAffected = directFormattingByStyle.Values.Sum(l => l.Count);
        var totalListOverrides = listOverridesByStyle.Values.Sum(l => l.Count);

        if (totalListOverrides > 0)
            RenderListOverrides(sb, listOverridesByStyle, totalListOverrides);

        if (totalAffected > 0)
        {
            sb.AppendLine();
            sb.AppendLine("---");
            sb.AppendLine();
            sb.AppendLine("## ⚠️ Direct Formatting Detected");
            sb.AppendLine();
            sb.AppendLine($"Found **{totalAffected} paragraph(s)** with direct formatting that overrides their style.");
            sb.AppendLine();
            sb.AppendLine("### 🔧 Recommended Fix");
            sb.AppendLine();
            sb.AppendLine("**Preview changes** (see what will be normalized):");
            sb.AppendLine("```json");
            sb.AppendLine("{\"clear_direct_formatting\": \"all\", \"preview\": true}");
            sb.AppendLine("```");
            sb.AppendLine();

            // Suggest normalizing the most common style with overrides, but only a style that
            // exists in styles.xml (an undefined or fallback default style cannot be normalized).
            var topStyle = directFormattingByStyle
                .Where(kvp => definedStyles.Contains(kvp.Key))
                .OrderByDescending(kvp => kvp.Value.Count)
                .Select(kvp => kvp.Key)
                .FirstOrDefault();
            if (topStyle != null)
            {
                sb.AppendLine("**Normalize a specific style** (recommended - do one style at a time):");
                sb.AppendLine("```json");
                sb.AppendLine($"{{\"normalize_style\": \"{topStyle}\", \"preview\": true}}");
                sb.AppendLine("```");
                sb.AppendLine();
            }
            sb.AppendLine("---");
            sb.AppendLine();
            sb.AppendLine("### Issue Details");
            sb.AppendLine();
            sb.AppendLine("<details>");
            sb.AppendLine("<summary>Click to expand breakdown by style</summary>");
            sb.AppendLine();

            foreach (var kvp in directFormattingByStyle.OrderByDescending(k => k.Value.Count))
            {
                var styleName = kvp.Key;
                var paras = kvp.Value;
                
                sb.AppendLine($"#### `{styleName}` ({paras.Count} paragraphs)");
                sb.AppendLine();

                // Group by override types
                var overrideGroups = paras
                    .SelectMany(p => p.Overrides.Select(o => (p.ParaId, Override: o)))
                    .GroupBy(x => x.Override)
                    .OrderByDescending(g => g.Count())
                    .ToList();

                sb.AppendLine("Common overrides:");
                foreach (var group in overrideGroups.Take(5))
                {
                    sb.AppendLine($"- `{group.Key}`: {group.Count()} occurrences");
                }

                // Show sample paragraph IDs
                var sampleIds = paras.Take(3).Select(p => $"`{p.ParaId}`");
                sb.AppendLine($"- Sample IDs: {string.Join(", ", sampleIds)}");
                sb.AppendLine();

                // Provide single-paragraph fix command
                sb.AppendLine("Fix single paragraph:");
                sb.AppendLine("```json");
                sb.AppendLine($"{{\"clear_direct_formatting\": \"{paras[0].ParaId}\"}}");
                sb.AppendLine("```");
                sb.AppendLine();
            }

            sb.AppendLine("</details>");
            sb.AppendLine();
            sb.AppendLine("### Understanding Direct Formatting");
            sb.AppendLine();
            sb.AppendLine("Direct formatting is applied directly to a paragraph (e.g., via Format → Paragraph)");
            sb.AppendLine("rather than through a style. This can cause:");
            sb.AppendLine("- Inconsistent appearance when style definitions change");
            sb.AppendLine("- Difficulty maintaining document consistency");
            sb.AppendLine("- Larger file sizes and complexity");
            sb.AppendLine();
            sb.AppendLine("Use `normalize_style` to reset paragraphs to their style's formatting.");
        }
        else if (totalListOverrides == 0)
        {
            sb.AppendLine();
            sb.AppendLine("---");
            sb.AppendLine();
            sb.AppendLine("## ✓ No Direct Formatting Issues");
            sb.AppendLine();
            sb.AppendLine("All paragraphs use their style definitions consistently.");
        }
    }

    /// <summary>
    /// The list a paragraph's direct numPr puts it in when that replaces the list its style supplies.
    /// </summary>
    private static (int NumId, int StyleNumId, bool? StyleListIsBullet)? FindListOverride(
        XElement pPr, string styleName, DocumentStructure structure)
    {
        var numIdValue = pPr.Element(Namespaces.W + "numPr")?.Element(Namespaces.W + "numId")?
            .Attribute(Namespaces.W + "val")?.Value;
        if (!int.TryParse(numIdValue, out var numId) || numId == 0)
            return null;
        if (ListHelpers.GetStyleNumberingInfo(structure.Styles, styleName) is not { } styleNumbering
            || styleNumbering.numId == numId)
            return null;
        // Another instance of the style's own definition is a restart (Word's Restart Numbering writes one):
        // the same levels and formats, numbered from its own start. Only a different definition is an override.
        if (structure.Numbering is { } numbering
            && DefinitionOf(numbering, numId) is int definition
            && definition == DefinitionOf(numbering, styleNumbering.numId))
            return null;
        return (numId, styleNumbering.numId,
            ListHelpers.IsBulletListLevel(structure.Numbering, styleNumbering.numId, styleNumbering.level));
    }

    private static int? DefinitionOf(XDocument numbering, int numId) =>
        ListHelpers.FindNum(numbering, numId) is { } num ? ListHelpers.GetNumAbstractNumId(num) : null;

    private static void RenderListOverrides(StringBuilder sb,
        Dictionary<string, List<(string ParaId, int NumId, int StyleNumId, bool? StyleListIsBullet)>> byStyle,
        int total)
    {
        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine("## ⚠️ List Overrides Detected");
        sb.AppendLine();
        sb.AppendLine($"Found **{total} paragraph(s)** whose own numbering (numPr) puts them in a different list than " +
            "the one their style supplies. They number separately from the style's list, and the other list's " +
            "level indent replaces the style's indent.");
        sb.AppendLine();

        foreach (var (styleName, paras) in byStyle.OrderByDescending(kvp => kvp.Value.Count))
        {
            var styleNumId = paras[0].StyleNumId;
            var otherLists = paras.Select(p => p.NumId).Distinct().OrderBy(id => id).ToList();
            sb.AppendLine($"#### `{styleName}` ({paras.Count} paragraphs, style list numId {styleNumId})");
            sb.AppendLine();
            sb.AppendLine($"- Overriding numIds: {string.Join(", ", otherLists)}");
            sb.AppendLine($"- Sample IDs: {string.Join(", ", paras.Take(3).Select(p => $"`{p.ParaId}`"))}");
            var type = paras[0].StyleListIsBullet == false ? "numbered" : "bullet";
            sb.AppendLine("- Return one to the style's list:");
            sb.AppendLine("```json");
            sb.AppendLine($"{{\"set_list\": \"{paras[0].ParaId}\", \"type\": \"{type}\", \"style\": \"{styleName}\"}}");
            sb.AppendLine("```");
            if (type == "numbered")
            {
                sb.AppendLine("  This continues the style's numbering. For the first item of a list that should number " +
                    "separately, add `\"start\": 1`: it restarts on the style's own definition, as Word's Restart Numbering does.");
            }
            sb.AppendLine();
        }
    }

    /// <summary>
    /// Checks if an rPr element in pPr is benign (paragraph mark formatting that doesn't affect visible content).
    /// Word often adds these automatically and they only control what happens if you type at the paragraph mark.
    /// </summary>
    private static bool IsBenignRpr(XElement element)
    {
        // Only applies to rPr elements
        if (element.Name.LocalName != "rPr") return false;
        
        // Check if the rPr only contains benign elements
        var children = element.Elements().ToList();
        if (children.Count == 0) return true;  // Empty rPr is benign
        
        // Character formatting on the paragraph mark is benign - it doesn't affect
        // visible text content, only what happens when typing at the end of the paragraph.
        var benignCharFormatting = new HashSet<string>
        {
            "b", "bCs", "i", "iCs", "u", "strike", "dstrike",
            "sz", "szCs", "vertAlign", "caps", "smallCaps",
            "highlight", "lang"
        };

        foreach (var child in children)
        {
            var localName = child.Name.LocalName;
            
            // Known benign character formatting elements
            if (benignCharFormatting.Contains(localName)) continue;

            // color with val="auto" is benign
            if (localName == "color")
            {
                var val = child.Attribute(Namespaces.W + "val")?.Value;
                if (val == "auto") continue;
                return false;  // Non-auto color is not benign
            }
            
            // rFonts with only eastAsia or hint attributes are benign Word defaults
            if (localName == "rFonts")
            {
                var hasReal = child.Attribute(Namespaces.W + "ascii") != null ||
                              child.Attribute(Namespaces.W + "hAnsi") != null ||
                              child.Attribute(Namespaces.W + "cs") != null;
                if (!hasReal) continue;
                return false;
            }
            
            // Any other element means it's not benign
            return false;
        }
        
        return true;  // All children were benign
    }

    /// <summary>
    /// Renders a list of styles with basic info.
    /// </summary>
    private void RenderStyleList(StringBuilder sb, List<StyleInfo> styles, Dictionary<string, StyleUsageInfo> usage)
    {
        foreach (var style in styles)
        {
            var usageInfo = usage.GetValueOrDefault(style.StyleId);
            var parts = new List<string>();

            if (style.IsDefault) parts.Add("default");
            if (style.BasedOn != null) parts.Add($"based on {style.BasedOn}");
            if (style.OutlineLevel.HasValue) parts.Add($"outline level {style.OutlineLevel}");
            
            // Show font/character formatting summary
            var fontSummary = BuildFontSummary(style);
            if (fontSummary != null) parts.Add(fontSummary);
            
            // Show indentation with source clarity
            if (style.EffectiveIndentation != null)
            {
                parts.Add($"indent:{style.EffectiveIndentation} *({style.IndentationSource})*");
            }
            else if (style.Indentation != null)
            {
                parts.Add($"indent:{style.Indentation}");
            }
            
            if (usageInfo != null)
            {
                parts.Add($"used {usageInfo.Count}x");
            }

            var suffix = parts.Count > 0 ? $" — {string.Join(", ", parts)}" : "";
            var displayName = style.Name != style.StyleId ? $": {style.Name}" : "";
            sb.AppendLine($"- `{style.StyleId}`{displayName}{suffix}");
            
            // Show sample paragraph IDs for used styles
            if (usageInfo != null && usageInfo.SampleIds.Count > 0)
            {
                var samples = string.Join(", ", usageInfo.SampleIds.Select(id => $"`{id}`"));
                sb.AppendLine($"  - samples: {samples}");
            }
        }
        sb.AppendLine();
    }

    /// <summary>
    /// Builds a compact font/character formatting summary for the style list view.
    /// </summary>
    private static string? BuildFontSummary(StyleInfo style)
    {
        var fontParts = new List<string>();

        if (style.Font != null) fontParts.Add(style.Font);
        if (style.Bold) fontParts.Add("bold");
        if (style.Italic) fontParts.Add("italic");
        if (style.Underline != null) fontParts.Add("underline");
        if (style.Strike) fontParts.Add("strike");
        if (style.DoubleStrike) fontParts.Add("double-strike");
        if (style.Subscript) fontParts.Add("subscript");
        if (style.Superscript) fontParts.Add("superscript");
        if (style.Color != null) fontParts.Add(style.Color);
        if (style.Highlight != null) fontParts.Add($"highlight:{style.Highlight}");
        if (style.TextShading != null) fontParts.Add($"shading:{style.TextShading}");
        if (style.AllCaps) fontParts.Add("allcaps");
        if (style.SmallCaps) fontParts.Add("smallcaps");

        return fontParts.Count > 0 ? string.Join(" ", fontParts) : null;
    }

    /// <summary>
    /// Renders detailed information about a specific style.
    /// </summary>
    private void RenderStyleDetail(StringBuilder sb, List<StyleInfo> styles, string targetStyle, Dictionary<string, StyleUsageInfo> usage)
    {
        var style = styles.FirstOrDefault(s =>
            s.StyleId.Equals(targetStyle, StringComparison.OrdinalIgnoreCase) ||
            s.Name.Equals(targetStyle, StringComparison.OrdinalIgnoreCase));

        if (style == null)
        {
            var similar = styles
                .Where(s => s.StyleId.Contains(targetStyle, StringComparison.OrdinalIgnoreCase) ||
                           s.Name.Contains(targetStyle, StringComparison.OrdinalIgnoreCase))
                .Take(5)
                .Select(s => s.StyleId)
                .ToList();

            throw new StyleNotFoundException(targetStyle,
                similar.Count > 0 ? similar : styles.Select(s => s.StyleId).ToList());
        }

        // For table styles, use the dedicated parser
        if (style.Type == "table")
        {
            RenderTableStyleDetail(sb, style, usage);
            return;
        }

        sb.AppendLine($"# Style: {style.StyleId}");
        sb.AppendLine();

        // Basic info
        sb.AppendLine("## Properties");
        sb.AppendLine($"- **Name:** {style.Name}");
        sb.AppendLine($"- **Type:** {style.Type}");
        if (style.IsDefault) sb.AppendLine("- **Default:** Yes");
        if (style.BasedOn != null) sb.AppendLine($"- **Based On:** `{style.BasedOn}`");
        if (style.NextStyle != null) sb.AppendLine($"- **Next Style:** `{style.NextStyle}`");
        if (style.OutlineLevel.HasValue) sb.AppendLine($"- **Outline Level:** {style.OutlineLevel}");
        if (style.NumId.HasValue)
        {
            var abstractPart = style.AbstractNumId.HasValue
                ? $", abstractNumId={style.AbstractNumId}"
                : "";
            sb.AppendLine($"- **Linked to Numbering:** numId={style.NumId}{abstractPart}, level={style.NumLevel ?? 0}");
        }
        sb.AppendLine();

        // Paragraph formatting
        var hasParagraphFormatting = style.Alignment != null || style.Spacing != null ||
            style.Indentation != null || style.EffectiveIndentation != null ||
            style.Tabs != null ||
            style.KeepWithNext || style.KeepLinesTogether || style.PageBreakBefore || style.ContextualSpacing;

        if (hasParagraphFormatting)
        {
            sb.AppendLine("## Paragraph Formatting");
            if (style.Alignment != null) sb.AppendLine($"- **Alignment:** {style.Alignment}");
            if (style.Spacing != null)
            {
                var inherited = BuildInheritanceChain(styles, style).Skip(1)
                    .SelectMany(s => s.SpacingParts.Keys).Where(k => !style.SpacingParts.ContainsKey(k)).Distinct().ToList();
                var note = inherited.Count > 0
                    ? $" *({string.Join("/", inherited)} inherited: see Effective Formatting)*"
                    : "";
                sb.AppendLine($"- **Spacing:** {style.Spacing}{note}");
            }
            
            // Show indentation with clear source attribution
            if (style.Indentation != null && style.EffectiveIndentation != null)
            {
                // Both style and numbering have indentation - show the style's and the one Word renders
                sb.AppendLine($"- **Style Indentation:** {style.Indentation}");
                sb.AppendLine($"- **Effective Indentation:** {style.EffectiveIndentation} *(applied by Word: {style.IndentationSource})*");
            }
            else if (style.EffectiveIndentation != null)
            {
                // Only numbering indentation
                sb.AppendLine($"- **Indentation:** {style.EffectiveIndentation}");
                sb.AppendLine($"  - *Source: {style.IndentationSource}*");
            }
            else if (style.Indentation != null)
            {
                // Only direct style indentation
                sb.AppendLine($"- **Indentation:** {style.Indentation}");
            }
            
            if (style.Tabs != null) sb.AppendLine($"- **Tab Stops:** {style.Tabs}");
            if (style.KeepWithNext) sb.AppendLine("- **Keep With Next:** Yes");
            if (style.KeepLinesTogether) sb.AppendLine("- **Keep Lines Together:** Yes");
            if (style.ContextualSpacing) sb.AppendLine("- **Contextual Spacing:** Yes (no space between paragraphs of this style)");
            if (style.PageBreakBefore) sb.AppendLine("- **Page Break Before:** Yes");
            sb.AppendLine();
        }

        // Font/character formatting
        var hasCharacterFormatting = style.Font != null || style.Bold || style.Italic ||
            style.Underline != null || style.Strike || style.DoubleStrike ||
            style.Subscript || style.Superscript ||
            style.Color != null || style.Highlight != null || style.TextShading != null ||
            style.AllCaps || style.SmallCaps;

        if (hasCharacterFormatting)
        {
            sb.AppendLine("## Character Formatting");
            if (style.Font != null) sb.AppendLine($"- **Font:** {style.Font}");
            if (style.Bold) sb.AppendLine("- **Bold:** Yes");
            if (style.Italic) sb.AppendLine("- **Italic:** Yes");
            if (style.Underline != null) sb.AppendLine($"- **Underline:** {style.Underline}");
            if (style.Strike) sb.AppendLine("- **Strikethrough:** Yes");
            if (style.DoubleStrike) sb.AppendLine("- **Double Strikethrough:** Yes");
            if (style.Subscript) sb.AppendLine("- **Subscript:** Yes");
            if (style.Superscript) sb.AppendLine("- **Superscript:** Yes");
            if (style.Color != null) sb.AppendLine($"- **Color:** {style.Color}");
            if (style.Highlight != null) sb.AppendLine($"- **Highlight:** {style.Highlight}");
            if (style.TextShading != null) sb.AppendLine($"- **Text Shading:** {style.TextShading}");
            if (style.AllCaps) sb.AppendLine("- **All Caps:** Yes");
            if (style.SmallCaps) sb.AppendLine("- **Small Caps:** Yes");
            sb.AppendLine();
        }

        // Usage with detailed info
        var usageInfo = usage.GetValueOrDefault(style.StyleId);
        var usageCount = usageInfo?.Count ?? 0;
        sb.AppendLine("## Usage");
        sb.AppendLine($"- **Count:** {usageCount} paragraph{(usageCount != 1 ? "s" : "")}");
        if (usageInfo != null)
        {
            if (usageInfo.NumIds.Count > 0)
            {
                var numIdList = string.Join(", ", usageInfo.NumIds.OrderBy(n => n));
                sb.AppendLine($"- **List NumIds:** {numIdList}");
            }
            if (usageInfo.SampleIds.Count > 0)
            {
                var samples = string.Join(", ", usageInfo.SampleIds.Select(id => $"`{id}`"));
                sb.AppendLine($"- **Sample Paragraphs:** {samples}");
            }
        }
        sb.AppendLine();

        // Style hierarchy and effective formatting
        if (style.BasedOn != null)
        {
            sb.AppendLine("## Style Chain");
            RenderStyleChain(sb, styles, style);
        }

        // Show effective (computed) formatting by resolving inheritance, ending at the document defaults
        RenderEffectiveFormatting(sb, styles, style);
    }

    /// <summary>
    /// Renders detailed information about a table style using the shared parser.
    /// </summary>
    private void RenderTableStyleDetail(StringBuilder sb, StyleInfo style, Dictionary<string, StyleUsageInfo> usage)
    {
        var tableStyleInfo = _tableStyleParser.ParseTableStyle(style.Element.Document, style.StyleId);

        if (tableStyleInfo == null)
        {
            sb.AppendLine($"# Style: {style.StyleId}");
            sb.AppendLine();
            sb.AppendLine($"*Unable to parse table style `{style.StyleId}`*");
            return;
        }

        // Use the shared renderer with header
        sb.Append(_tableStyleParser.RenderStyleDetail(tableStyleInfo, includeHeader: true));

        // Add usage info
        var usageInfo = usage.GetValueOrDefault(style.StyleId);
        var usageCount = usageInfo?.Count ?? 0;
        sb.AppendLine("## Usage");
        sb.AppendLine($"- **Count:** {usageCount} table{(usageCount != 1 ? "s" : "")}");
        sb.AppendLine();
    }

    /// <summary>
    /// Renders the style inheritance chain.
    /// </summary>
    private void RenderStyleChain(StringBuilder sb, List<StyleInfo> styles, StyleInfo style)
    {
        var chain = new List<string> { style.StyleId };
        var current = style;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { style.StyleId };

        // Stops at a cycle or at a basedOn style that is not defined (shown as missing).
        while (current.BasedOn is { } basedOn && seen.Add(basedOn))
        {
            var parent = styles.FirstOrDefault(s => s.StyleId.Equals(basedOn, StringComparison.OrdinalIgnoreCase));
            if (parent == null)
            {
                chain.Add($"{basedOn} (missing)");
                break;
            }
            chain.Add(parent.StyleId);
            current = parent;
        }

        sb.AppendLine($"`{string.Join("` → `", chain)}`");
        sb.AppendLine();
    }

    /// <summary>
    /// Resolves inherited properties across the basedOn chain and renders effective formatting.
    /// Shows each property with its source style so the user can see computed values.
    /// </summary>
    private void RenderEffectiveFormatting(StringBuilder sb, List<StyleInfo> styles, StyleInfo style)
    {
        var chain = BuildInheritanceChain(styles, style);

        // If there's only the style itself, no inheritance to resolve
        if (chain.Count < 2) return;

        // Resolve each property: first non-null value in the chain wins
        var effectiveProps = new List<(string Label, string Value, string Source)>();

        // Paragraph properties
        ResolveProperty(chain, effectiveProps, "Alignment", s => s.Alignment);
        ResolveSpacing(chain, effectiveProps);
        ResolveProperty(chain, effectiveProps, "Indentation", s => s.Indentation);
        ResolveProperty(chain, effectiveProps, "Tab Stops", s => s.Tabs);
        ResolveFlag(chain, effectiveProps, StyleInfo.KeepWithNextFlag);
        ResolveFlag(chain, effectiveProps, StyleInfo.KeepLinesTogetherFlag);
        ResolveFlag(chain, effectiveProps, StyleInfo.ContextualSpacingFlag);
        ResolveFlag(chain, effectiveProps, StyleInfo.PageBreakBeforeFlag);

        // Character properties
        ResolveProperty(chain, effectiveProps, "Font", s => s.Font);
        ResolveFlag(chain, effectiveProps, StyleInfo.BoldFlag);
        ResolveFlag(chain, effectiveProps, StyleInfo.ItalicFlag);
        ResolveProperty(chain, effectiveProps, "Underline", s => s.Underline);
        ResolveFlag(chain, effectiveProps, StyleInfo.StrikeFlag);
        ResolveFlag(chain, effectiveProps, StyleInfo.DoubleStrikeFlag);
        ResolveProperty(chain, effectiveProps, "Subscript", s => s.Subscript ? "Yes" : null);
        ResolveProperty(chain, effectiveProps, "Superscript", s => s.Superscript ? "Yes" : null);
        ResolveProperty(chain, effectiveProps, "Color", s => s.Color);
        ResolveProperty(chain, effectiveProps, "Highlight", s => s.Highlight);
        ResolveProperty(chain, effectiveProps, "Text Shading", s => s.TextShading);
        ResolveFlag(chain, effectiveProps, StyleInfo.AllCapsFlag);
        ResolveFlag(chain, effectiveProps, StyleInfo.SmallCapsFlag);

        if (effectiveProps.Count == 0) return;

        sb.AppendLine("## Effective Formatting (Inherited)");
        sb.AppendLine();
        sb.AppendLine("Computed values after resolving the full inheritance chain:");
        sb.AppendLine();

        foreach (var (label, value, source) in effectiveProps)
        {
            if (source == MixedSources)
            {
                // Each part already names where it comes from
                sb.AppendLine($"- **{label}:** {value}");
            }
            else if (source == style.StyleId)
            {
                // Defined on this style directly, already shown above
                sb.AppendLine($"- **{label}:** {value}");
            }
            else if (source == DocumentDefaultsId)
            {
                sb.AppendLine($"- **{label}:** {value} *(from document defaults)*");
            }
            else
            {
                sb.AppendLine($"- **{label}:** {value} *(from `{source}`)*");
            }
        }
        sb.AppendLine();
    }

    /// <summary>The style, then the styles it is based on, then the document defaults (w:docDefaults).</summary>
    private List<StyleInfo> BuildInheritanceChain(List<StyleInfo> styles, StyleInfo style)
    {
        var chain = new List<StyleInfo> { style };
        var current = style;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { style.StyleId };

        while (current.BasedOn != null && !seen.Contains(current.BasedOn))
        {
            seen.Add(current.BasedOn);
            var parent = styles.FirstOrDefault(s => s.StyleId.Equals(current.BasedOn, StringComparison.OrdinalIgnoreCase));
            if (parent == null) break;
            chain.Add(parent);
            current = parent;
        }

        // Document defaults apply beneath every style
        var documentDefaults = ParseDocumentDefaults(style.Element.Document);
        if (documentDefaults != null) chain.Add(documentDefaults);
        return chain;
    }

    /// <summary>Pseudo style ID for w:docDefaults in inheritance chains.</summary>
    private const string DocumentDefaultsId = "(document defaults)";

    /// <summary>Formatting from w:docDefaults (pPrDefault/rPrDefault), or null when there is none.</summary>
    private StyleInfo? ParseDocumentDefaults(XDocument? styles)
    {
        var defaults = styles?.Root?.Element(Namespaces.W + "docDefaults");
        var pPr = defaults?.Element(Namespaces.W + "pPrDefault")?.Element(Namespaces.W + "pPr");
        var rPr = defaults?.Element(Namespaces.W + "rPrDefault")?.Element(Namespaces.W + "rPr");
        if (pPr == null && rPr == null) return null;

        var element = new XElement(Namespaces.W + "style",
            pPr != null ? new XElement(pPr) : null,
            rPr != null ? new XElement(rPr) : null);
        var info = new StyleInfo { StyleId = DocumentDefaultsId, Name = "Document defaults", Element = element };
        ParseStyleFormatting(element, info);
        return info;
    }

    /// <summary>
    /// Resolves a string property by walking the inheritance chain.
    /// </summary>
    private static void ResolveProperty(List<StyleInfo> chain, List<(string Label, string Value, string Source)> results,
        string label, Func<StyleInfo, string?> getter)
    {
        foreach (var ancestor in chain)
        {
            var value = getter(ancestor);
            if (value != null)
            {
                results.Add((label, value, ancestor.StyleId));
                return;
            }
        }
    }

    /// <summary>Source marker for an effective value whose parts come from different styles.</summary>
    private const string MixedSources = "(mixed)";

    /// <summary>
    /// Resolves spacing attribute by attribute (before, after, line), as Word does: the nearest style
    /// that sets an attribute wins for that attribute alone. When the parts come from different styles,
    /// each part names its source.
    /// </summary>
    private static void ResolveSpacing(List<StyleInfo> chain, List<(string Label, string Value, string Source)> results)
    {
        var parts = new List<(string Value, string Source)>();
        foreach (var key in new[] { "before", "after", "line" })
        {
            var owner = chain.FirstOrDefault(s => s.SpacingParts.ContainsKey(key));
            if (owner != null) parts.Add((owner.SpacingParts[key], owner.StyleId));
        }
        if (parts.Count == 0) return;

        var sources = parts.Select(p => p.Source).Distinct().ToList();
        if (sources.Count == 1)
        {
            results.Add(("Spacing", string.Join(", ", parts.Select(p => p.Value)), sources[0]));
            return;
        }

        var self = chain[0].StyleId;
        results.Add(("Spacing", string.Join(", ", parts.Select(p =>
            p.Source == self ? p.Value
            : p.Source == DocumentDefaultsId ? $"{p.Value} *(from document defaults)*"
            : $"{p.Value} *(from `{p.Source}`)*")), MixedSources));
    }

    /// <summary>
    /// Resolves an on/off property by walking the inheritance chain: the nearest explicit value
    /// (on or off) wins. "Yes" is reported when it is on; "No" when an explicit off overrides an
    /// ancestor that turns it on. Nothing is reported when it is never set or only set off.
    /// </summary>
    private static void ResolveFlag(List<StyleInfo> chain, List<(string Label, string Value, string Source)> results,
        string flag)
    {
        for (var i = 0; i < chain.Count; i++)
        {
            if (!chain[i].Toggles.TryGetValue(flag, out var on)) continue;

            if (on)
            {
                results.Add((flag, "Yes", chain[i].StyleId));
            }
            else if (chain.Skip(i + 1).Any(ancestor => ancestor.Toggles.TryGetValue(flag, out var inherited) && inherited))
            {
                results.Add((flag, "No", chain[i].StyleId));
            }
            return;
        }
    }

    private static string TwipsToPoints(string twips) => ViewUnits.TwipsToPoints(twips, "F0");

    private static string TwipsToInches(string twips) => ViewUnits.TwipsToInches(twips, "F2");
}

/// <summary>
/// Holds parsed style information.
/// </summary>
public class StyleInfo
{
    public const string KeepWithNextFlag = "Keep With Next";
    public const string KeepLinesTogetherFlag = "Keep Lines Together";
    public const string ContextualSpacingFlag = "Contextual Spacing";
    public const string PageBreakBeforeFlag = "Page Break Before";
    public const string BoldFlag = "Bold";
    public const string ItalicFlag = "Italic";
    public const string StrikeFlag = "Strikethrough";
    public const string DoubleStrikeFlag = "Double Strikethrough";
    public const string AllCapsFlag = "All Caps";
    public const string SmallCapsFlag = "Small Caps";

    /// <summary>Explicitly set on/off properties of this style (absent = inherited), keyed by the flag constants.</summary>
    public Dictionary<string, bool> Toggles { get; } = new(StringComparer.Ordinal);

    public string StyleId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "paragraph";
    public bool IsDefault { get; set; }
    public bool IsBuiltIn { get; set; }
    public bool IsHidden { get; set; }
    public string? BasedOn { get; set; }
    public string? NextStyle { get; set; }
    public int? OutlineLevel { get; set; }
    public XElement Element { get; set; } = null!;

    // Numbering reference (if style links to outline numbering)
    public int? NumId { get; set; }
    public int? AbstractNumId { get; set; }
    public int? NumLevel { get; set; }  // 0-based ilvl

    // Paragraph formatting
    public string? Alignment { get; set; }
    public string? Spacing { get; set; }
    /// <summary>The spacing attributes this style sets itself, keyed before/after/line, in display form.</summary>
    public Dictionary<string, string> SpacingParts { get; } = new();
    public string? Indentation { get; set; }
    public string? EffectiveIndentation { get; set; }  // From numbering definition
    public string? IndentationSource { get; set; }  // "style" or "numbering"
    public string? Tabs { get; set; }
    public bool KeepWithNext { get; set; }
    public bool KeepLinesTogether { get; set; }
    public bool ContextualSpacing { get; set; }
    public bool PageBreakBefore { get; set; }

    // Character formatting
    public string? Font { get; set; }
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    public string? Underline { get; set; }
    public bool Strike { get; set; }
    public bool DoubleStrike { get; set; }
    public bool Subscript { get; set; }
    public bool Superscript { get; set; }
    public string? Color { get; set; }
    public string? Highlight { get; set; }
    public string? TextShading { get; set; }
    public bool AllCaps { get; set; }
    public bool SmallCaps { get; set; }
}

/// <summary>
/// Holds style usage information.
/// </summary>
public class StyleUsageInfo
{
    public int Count { get; set; }
    public List<string> SampleIds { get; } = new();
    public HashSet<int> NumIds { get; } = new();
}
