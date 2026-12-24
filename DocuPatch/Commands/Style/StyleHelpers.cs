using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;

namespace DocuPatch.Commands.Style;

/// <summary>
/// Shared helper methods and validation sets for style operations.
/// </summary>
public static class StyleHelpers
{
    private const string PlaceholderTextStyleId = "PlaceholderText";
    private const string PlaceholderTextStyleName = "Placeholder Text";

    #region Validation Sets

    /// <summary>
    /// Valid alignment values for paragraph styles
    /// </summary>
    public static readonly HashSet<string> ValidAlignments = new(StringComparer.OrdinalIgnoreCase)
    {
        "left", "center", "right", "both", "distribute"
    };

    /// <summary>
    /// Valid underline styles
    /// </summary>
    public static readonly HashSet<string> ValidUnderlineStyles = new(StringComparer.OrdinalIgnoreCase)
    {
        "single", "words", "double", "thick", "dotted", "dottedHeavy",
        "dash", "dashedHeavy", "dashLong", "dashLongHeavy", "dotDash",
        "dashDotHeavy", "dotDotDash", "dashDotDotHeavy", "wave",
        "wavyHeavy", "wavyDouble", "none"
    };

    /// <summary>
    /// Canonical ST_Underline spelling for a case-insensitive user value (e.g. "dottedheavy" → "dottedHeavy").
    /// Word ignores misspelled enumeration values, so the stored spelling must be exact.
    /// </summary>
    public static string CanonicalUnderline(string value) =>
        ValidUnderlineStyles.TryGetValue(value.Trim(), out var canonical)
            ? canonical
            : throw new InvalidCommandException(
                $"Invalid underline style: '{value}'",
                $"Valid values: {string.Join(", ", ValidUnderlineStyles)}");

    /// <summary>
    /// Canonical ST_LineSpacingRule spelling (auto, exact, atLeast) for a case-insensitive user value;
    /// null means auto. Other values are rejected.
    /// </summary>
    public static string CanonicalLineRule(string? value)
    {
        if (value == null)
            return "auto";
        foreach (var rule in new[] { "auto", "exact", "atLeast" })
        {
            if (rule.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase))
                return rule;
        }
        throw new InvalidCommandException(
            $"Invalid line_rule '{value}'. Valid values: auto, exact, atLeast");
    }

    /// <summary>
    /// Valid tab stop types
    /// </summary>
    public static readonly HashSet<string> ValidTabTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "left", "right", "center", "decimal", "bar"
    };

    /// <summary>
    /// Valid tab stop leaders
    /// </summary>
    public static readonly HashSet<string> ValidTabLeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "none", "dot", "hyphen", "underscore", "middledot"
    };

    #endregion

    #region Style Lookup Methods



    public static XElement? FindStyleById(XDocument styles, string styleId)
    {
        return styles.Descendants(Namespaces.W + "style")
            .FirstOrDefault(s =>
            {
                var id = s.Attribute(Namespaces.W + "styleId")?.Value;
                return id != null && id.Equals(styleId, StringComparison.OrdinalIgnoreCase);
            });
    }

    /// <summary>Resolve user input by ID first, then by an unambiguous display name.</summary>
    public static XElement? FindStyleByIdOrName(XDocument styles, string reference)
    {
        var byId = FindStyleById(styles, reference);
        if (byId != null) return byId;

        var matches = styles.Descendants(Namespaces.W + "style")
            .Where(s => string.Equals(s.Element(Namespaces.W + "name")?
                .Attribute(Namespaces.W + "val")?.Value, reference, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matches.Count > 1)
            throw new InvalidCommandException($"Style name '{reference}' is ambiguous",
                "Use an exact style ID from explore view:'styles'.");
        return matches.SingleOrDefault();
    }

    /// <summary>
    /// Resolves a command's paragraph style option (style ID or unambiguous display name, e.g. "Heading1" or
    /// "heading 1") to the style ID written to w:pStyle. A reference to a style the document does not define,
    /// or to a character/table/numbering style, is rejected: Word ignores such a w:pStyle and shows the
    /// paragraph in the default style. Built-in styles DocuPatch adds on save when they are referenced
    /// (Caption, Footnote Text, Endnote Text) are accepted by ID.
    /// </summary>
    public static string ResolveParagraphStyleId(XDocument? styles, string reference, string optionName = "style")
    {
        if (string.IsNullOrWhiteSpace(reference))
            throw new InvalidCommandException($"{optionName} must be a non-empty paragraph style ID or name");

        var style = styles?.Root == null ? null : FindStyleByIdOrName(styles, reference);
        if (style == null)
        {
            if (BuiltInStyles.IsAddedWhenReferenced(reference, "paragraph"))
                return reference;
            throw new StyleNotFoundException(reference, styles == null
                ? null
                : styles.Descendants(Namespaces.W + "style")
                    .Where(s => (s.Attribute(Namespaces.W + "type")?.Value ?? "paragraph") == "paragraph")
                    .Select(DescribeStyle));
        }

        var styleId = style.Attribute(Namespaces.W + "styleId")?.Value
            ?? throw new InvalidCommandException($"Style '{reference}' has no style ID");
        var type = style.Attribute(Namespaces.W + "type")?.Value ?? "paragraph";
        if (type != "paragraph")
        {
            throw new InvalidCommandException(
                $"Style '{styleId}' is a {type} style; {optionName} needs a paragraph style",
                "Use explore(view:'styles') to list the document's paragraph styles.");
        }

        return styleId;
    }

    private static string DescribeStyle(XElement style)
    {
        var id = style.Attribute(Namespaces.W + "styleId")?.Value ?? "unknown";
        var name = style.Element(Namespaces.W + "name")?.Attribute(Namespaces.W + "val")?.Value;
        return string.IsNullOrEmpty(name) || name.Equals(id, StringComparison.OrdinalIgnoreCase) ? id : $"{id} ({name})";
    }

    /// <summary>
    /// Resolves Word's built-in Placeholder Text character style, adding the definition Word uses
    /// when the document does not have it yet so the run reference is never left dangling.
    /// </summary>
    public static string EnsurePlaceholderTextStyle(CommandContext context)
    {
        var styles = context.Structure.Styles;
        if (styles?.Root == null)
            throw new InvalidCommandException(
                "Document has no styles part",
                "The document must have a styles.xml part to hold the Placeholder Text style");

        var existing = FindPlaceholderTextStyleId(styles);
        if (existing != null) return existing;

        const string baseStyle = "DefaultParagraphFont";
        var style = new XElement(Namespaces.W + "style",
            new XAttribute(Namespaces.W + "type", "character"),
            new XAttribute(Namespaces.W + "styleId", PlaceholderTextStyleId),
            new XElement(Namespaces.W + "name", new XAttribute(Namespaces.W + "val", PlaceholderTextStyleName)),
            FindStyleById(styles, baseStyle) != null
                ? new XElement(Namespaces.W + "basedOn", new XAttribute(Namespaces.W + "val", baseStyle))
                : null,
            new XElement(Namespaces.W + "uiPriority", new XAttribute(Namespaces.W + "val", "99")),
            new XElement(Namespaces.W + "semiHidden"),
            new XElement(Namespaces.W + "rPr",
                new XElement(Namespaces.W + "color", new XAttribute(Namespaces.W + "val", "666666"))));
        styles.Root!.Add(style);
        context.Structure.DirtyParts.Add("styles");
        return PlaceholderTextStyleId;
    }

    /// <summary>
    /// The document's Placeholder Text style ID, or null when it has none. Word keeps the English
    /// name for built-in styles, but the ID can differ in documents from other language versions.
    /// </summary>
    public static string? FindPlaceholderTextStyleId(XDocument styles) =>
        (FindStyleById(styles, PlaceholderTextStyleId)
            ?? styles.Descendants(Namespaces.W + "style").FirstOrDefault(s =>
                s.Attribute(Namespaces.W + "type")?.Value == "character" &&
                s.Element(Namespaces.W + "name")?.Attribute(Namespaces.W + "val")?.Value == PlaceholderTextStyleName))
        ?.Attribute(Namespaces.W + "styleId")?.Value;

    public static List<string> GetAvailableParagraphStyleIds(XDocument styles)
    {
        return styles.Descendants(Namespaces.W + "style")
            .Where(s =>
            {
                var type = s.Attribute(Namespaces.W + "type")?.Value;
                return type == "paragraph" || type == null;
            })
            .Select(s => s.Attribute(Namespaces.W + "styleId")?.Value)
            .Where(id => id != null)
            .Cast<string>()
            .ToList();
    }

    public static List<string> FindDependentStyles(XDocument styles, string styleId)
    {
        return styles.Descendants(Namespaces.W + "style")
            .Where(s =>
            {
                var basedOn = s.Element(Namespaces.W + "basedOn")?.Attribute(Namespaces.W + "val")?.Value;
                return basedOn != null && basedOn.Equals(styleId, StringComparison.OrdinalIgnoreCase);
            })
            .Select(s => s.Attribute(Namespaces.W + "styleId")?.Value ?? "unknown")
            .ToList();
    }

    /// <summary>
    /// Resolves a based_on reference (style ID or unambiguous display name) to the ID of an existing paragraph
    /// style and rejects inheritance loops: a style cannot be based on itself or on any style that is
    /// (directly or indirectly) based on it. <paramref name="styleId"/> is the style being edited, or null
    /// for a new style.
    /// </summary>
    public static string ResolveBasedOn(XDocument styles, string basedOn, string? styleId, string styleType = "paragraph")
    {
        var baseStyle = FindStyleByIdOrName(styles, basedOn);
        if (baseStyle == null)
        {
            throw new StyleNotFoundException(basedOn, GetAvailableParagraphStyleIds(styles), "Base style");
        }

        var baseId = baseStyle.Attribute(Namespaces.W + "styleId")?.Value
            ?? throw new InvalidCommandException($"Base style '{basedOn}' has no style ID");
        var baseType = baseStyle.Attribute(Namespaces.W + "type")?.Value;
        if ((baseType ?? "paragraph") != styleType)
        {
            throw new InvalidCommandException(
                $"Base style '{baseId}' is a {baseType ?? "paragraph"} style; a {styleType} style can only be based on a {styleType} style");
        }

        if (styleId == null)
            return baseId;

        if (baseId.Equals(styleId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidCommandException($"Style '{styleId}' cannot be based on itself");

        var chain = new List<string> { baseId };
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { baseId };
        var current = baseStyle;
        while (current.Element(Namespaces.W + "basedOn")?.Attribute(Namespaces.W + "val")?.Value is { } parentId)
        {
            if (parentId.Equals(styleId, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidCommandException(
                    $"Basing '{styleId}' on '{baseId}' would create an inheritance loop: " +
                    $"{styleId} → {string.Join(" → ", chain)} → {styleId}",
                    $"Choose a base style that does not inherit from '{styleId}'.");
            }

            if (!visited.Add(parentId))
                break;
            chain.Add(parentId);
            current = FindStyleById(styles, parentId);
            if (current == null)
                break;
        }

        return baseId;
    }

    /// <summary>
    /// Elements of a paragraph's w:pPr that are direct formatting and may be removed to fall back to the
    /// style: everything except the style reference, list membership, section break, frame, bidirectional
    /// and text-flow settings, HTML div and table-conditional markers, revision records (w:pPrChange), and
    /// non-WordprocessingML extensions. In the paragraph-mark w:rPr only formatting is removed; tracked
    /// insert/delete/move marks and w:rPrChange stay.
    /// </summary>
    public static List<XElement> GetDirectFormattingElements(XElement pPr)
    {
        var elements = pPr.Elements()
            .Where(e => e.Name.Namespace == Namespaces.W
                && e.Name.LocalName != "rPr"
                && !PreservedParagraphProperties.Contains(e.Name.LocalName))
            .ToList();

        if (pPr.Element(Namespaces.W + "rPr") is { } markRunProperties)
        {
            elements.AddRange(markRunProperties.Elements()
                .Where(e => e.Name.Namespace == Namespaces.W
                    && !PreservedParagraphMarkRunProperties.Contains(e.Name.LocalName)));
        }

        return elements;
    }

    /// <summary>Removes <see cref="GetDirectFormattingElements"/> and any paragraph-mark rPr left empty.</summary>
    public static void RemoveDirectFormatting(XElement pPr, IEnumerable<XElement> elements)
    {
        foreach (var element in elements.ToList())
            element.Remove();
        if (pPr.Element(Namespaces.W + "rPr") is { } markRunProperties && !markRunProperties.HasElements)
            markRunProperties.Remove();
    }

    private static readonly HashSet<string> PreservedParagraphProperties = new(StringComparer.Ordinal)
    {
        "pStyle", "numPr", "sectPr", "pPrChange", "framePr", "bidi", "divId", "cnfStyle", "textDirection"
    };

    private static readonly HashSet<string> PreservedParagraphMarkRunProperties = new(StringComparer.Ordinal)
    {
        "ins", "del", "moveFrom", "moveTo", "rPrChange"
    };

    public static string GenerateStyleId(string styleName)
    {
        // Convert name to valid style ID (remove spaces, special chars)
        var id = new string(styleName
            .Where(c => char.IsLetterOrDigit(c))
            .ToArray());

        // Ensure it starts with a letter
        if (id.Length == 0 || !char.IsLetter(id[0]))
        {
            id = "Style" + id;
        }

        return id;
    }

    #endregion

    #region Property Builders

    public static XElement? BuildParagraphProperties(Command command)
    {
        var elements = new List<XElement>();

        // Alignment
        if (command.Alignment != null)
        {
            if (!ValidAlignments.Contains(command.Alignment))
            {
                throw new InvalidCommandException(
                    $"Invalid alignment: '{command.Alignment}'",
                    "Valid values: left, center, right, both, distribute");
            }
            elements.Add(new XElement(Namespaces.W + "jc",
                new XAttribute(Namespaces.W + "val", command.Alignment.ToLowerInvariant())));
        }

        // Spacing
        if (command.Spacing != null)
        {
            ValidateSpacing(command.Spacing);
            var spacingElement = new XElement(Namespaces.W + "spacing");
            if (command.Spacing.Before.HasValue)
            {
                spacingElement.Add(new XAttribute(Namespaces.W + "before",
                    PointsToTwips(command.Spacing.Before.Value)));
            }
            if (command.Spacing.After.HasValue)
            {
                spacingElement.Add(new XAttribute(Namespaces.W + "after",
                    PointsToTwips(command.Spacing.After.Value)));
            }
            if (command.Spacing.Line.HasValue)
            {
                var lineRule = CanonicalLineRule(command.Spacing.LineRule);
                if (lineRule == "auto")
                {
                    spacingElement.Add(new XAttribute(Namespaces.W + "line",
                        LineMultipleUnits(command.Spacing.Line.Value)));
                }
                else
                {
                    spacingElement.Add(new XAttribute(Namespaces.W + "line",
                        PointsToTwips(command.Spacing.Line.Value)));
                }
                spacingElement.Add(new XAttribute(Namespaces.W + "lineRule", lineRule));
            }
            elements.Add(spacingElement);
        }

        // Indentation
        if (command.Indent != null)
        {
            ValidateIndent(command.Indent);
            var indElement = new XElement(Namespaces.W + "ind");
            if (command.Indent.Left.HasValue)
            {
                indElement.Add(new XAttribute(Namespaces.W + "left",
                    IndentTwips(command.Indent.Left.Value)));
            }
            if (command.Indent.Right.HasValue)
            {
                indElement.Add(new XAttribute(Namespaces.W + "right",
                    IndentTwips(command.Indent.Right.Value)));
            }
            if (command.Indent.FirstLine.HasValue)
            {
                indElement.Add(new XAttribute(Namespaces.W + "firstLine",
                    IndentTwips(command.Indent.FirstLine.Value)));
            }
            if (command.Indent.Hanging.HasValue)
            {
                indElement.Add(new XAttribute(Namespaces.W + "hanging",
                    IndentTwips(command.Indent.Hanging.Value)));
            }
            elements.Add(indElement);
        }

        // Outline level
        if (command.OutlineLevel.HasValue)
        {
            var level = Math.Max(0, Math.Min(8, command.OutlineLevel.Value - 1));
            elements.Add(new XElement(Namespaces.W + "outlineLvl",
                new XAttribute(Namespaces.W + "val", level)));
        }

        // Keep with next
        if (command.KeepWithNext == true)
        {
            elements.Add(new XElement(Namespaces.W + "keepNext"));
        }

        // Keep lines together
        if (command.KeepLinesTogether == true)
        {
            elements.Add(new XElement(Namespaces.W + "keepLines"));
        }

        // Contextual spacing (false is written by the caller, which knows what is inherited)
        if (command.ContextualSpacing == true)
        {
            elements.Add(new XElement(Namespaces.W + "contextualSpacing"));
        }

        // Page break before
        if (command.PageBreakBefore == true)
        {
            elements.Add(new XElement(Namespaces.W + "pageBreakBefore"));
        }

        // Widow/orphan control
        if (command.WidowControl.HasValue)
        {
            if (command.WidowControl.Value)
            {
                elements.Add(new XElement(Namespaces.W + "widowControl"));
            }
            else
            {
                elements.Add(new XElement(Namespaces.W + "widowControl",
                    new XAttribute(Namespaces.W + "val", "0")));
            }
        }

        // Tab stops
        if (command.Tabs != null)
        {
            var tabsElement = BuildTabStops(command.Tabs);
            if (tabsElement != null)
            {
                elements.Add(tabsElement);
            }
        }

        // Paragraph borders
        if (command.ParagraphBorders != null)
        {
            var pBdr = BuildParagraphBorders(command.ParagraphBorders);
            if (pBdr != null)
            {
                elements.Add(pBdr);
            }
        }

        // Paragraph shading
        if (command.ParagraphShading != null)
        {
            var shd = BuildParagraphShading(command.ParagraphShading);
            if (shd != null)
            {
                elements.Add(shd);
            }
        }

        if (elements.Count == 0)
            return null;

        var pPr = new XElement(Namespaces.W + "pPr", elements);
        OoxmlOrder.Sort(pPr, OoxmlOrder.ParagraphProperties);
        return pPr;
    }

    public static XElement? BuildRunProperties(Command command)
    {
        var elements = new List<XElement>();

        // Font
        if (command.Font != null)
        {
            var rFonts = new XElement(Namespaces.W + "rFonts");
            if (!ThemeFonts.TryApplyThemeFont(rFonts, command.Font))
            {
                rFonts.SetAttributeValue(Namespaces.W + "ascii", command.Font);
                rFonts.SetAttributeValue(Namespaces.W + "hAnsi", command.Font);
            }
            elements.Add(rFonts);
        }

        // Font size (in half-points)
        if (command.FontSize.HasValue)
        {
            var halfPoints = CommandHelpers.FontSizeToHalfPoints(command.FontSize.Value);
            elements.Add(new XElement(Namespaces.W + "sz",
                new XAttribute(Namespaces.W + "val", halfPoints)));
            elements.Add(new XElement(Namespaces.W + "szCs",
                new XAttribute(Namespaces.W + "val", halfPoints)));
        }

        // Bold
        if (command.Bold == true)
        {
            elements.Add(new XElement(Namespaces.W + "b"));
            elements.Add(new XElement(Namespaces.W + "bCs"));
        }

        // Italic
        if (command.Italic == true)
        {
            elements.Add(new XElement(Namespaces.W + "i"));
            elements.Add(new XElement(Namespaces.W + "iCs"));
        }

        // Underline
        if (command.Underline != null)
        {
            if (!ValidUnderlineStyles.Contains(command.Underline))
            {
                throw new InvalidCommandException(
                    $"Invalid underline style: '{command.Underline}'",
                    "Valid values: single, double, thick, dotted, dash, wave, none, etc.");
            }
            elements.Add(new XElement(Namespaces.W + "u",
                new XAttribute(Namespaces.W + "val", CanonicalUnderline(command.Underline))));
        }

        // Strike
        if (command.Strike == true)
        {
            elements.Add(new XElement(Namespaces.W + "strike"));
        }

        // Color
        if (command.Color != null)
        {
            var colorElement = new XElement(Namespaces.W + "color",
                new XAttribute(Namespaces.W + "val", CommandHelpers.NormalizeColor(command.Color)));
            ThemeColors.ApplyToColorElement(colorElement, command);
            elements.Add(colorElement);
        }

        // All caps
        if (command.AllCaps == true)
        {
            elements.Add(new XElement(Namespaces.W + "caps"));
        }

        // Small caps
        if (command.SmallCaps == true)
        {
            elements.Add(new XElement(Namespaces.W + "smallCaps"));
        }

        if (elements.Count == 0)
            return null;

        var rPr = new XElement(Namespaces.W + "rPr", elements);
        OoxmlOrder.Sort(rPr, OoxmlOrder.RunProperties);
        return rPr;
    }

    #endregion

    #region Property Updaters

    public static void UpdateParagraphProperties(XElement styleElement, Command command)
{
    var pPr = styleElement.Element(Namespaces.W + "pPr");
    if (pPr == null && HasParagraphPropertyChanges(command))
    {
        pPr = OoxmlOrder.GetOrAdd(styleElement, "pPr", OoxmlOrder.Style);
    }

    if (pPr == null) return;

    ApplyParagraphPropertyChanges(pPr, command);
    if (command.ContextualSpacing.HasValue)
    {
        pPr.Element(Namespaces.W + "contextualSpacing")?.Remove();
        if (command.ContextualSpacing.Value)
            pPr.Add(new XElement(Namespaces.W + "contextualSpacing"));
        else
            TurnOffInheritedParagraphToggles(pPr, command, styleElement.Document,
                styleElement.Element(Namespaces.W + "basedOn")?.Attribute(Namespaces.W + "val")?.Value, "contextualSpacing");
    }
    // Children are added or replaced without regard to position; restore CT_PPr order.
    OoxmlOrder.Sort(pPr, OoxmlOrder.ParagraphProperties);
}

/// <summary>
/// The paragraph on/off options and their elements. Given as false, each needs an explicit
/// <c>w:val="0"</c> when the style chain turns it on, or the paragraph (or derived style) keeps it.
/// </summary>
private static (bool? Value, string Element)[] ParagraphToggles(Command command) =>
[
    (command.ContextualSpacing, "contextualSpacing"),
    (command.KeepWithNext, "keepNext"),
    (command.KeepLinesTogether, "keepLines"),
    (command.PageBreakBefore, "pageBreakBefore"),
];

/// <summary>True when the command turns off one of the paragraph on/off options.</summary>
public static bool TurnsOffParagraphToggle(Command command) =>
    ParagraphToggles(command).Any(toggle => toggle.Value == false);

/// <summary>
/// For <c>contextual_spacing</c>, <c>keep_with_next</c>, <c>keep_lines_together</c>, and
/// <c>page_break_before</c> given as false: writes the element with <c>w:val="0"</c> when the style chain
/// starting at <paramref name="inheritedFromStyleId"/> (or the document defaults) turns it on, so the
/// setting is really off (Heading 1 keeps with next, List Paragraph uses contextual spacing); otherwise
/// writes nothing. <paramref name="only"/> limits this to one element.
/// </summary>
public static void TurnOffInheritedParagraphToggles(XElement pPr, Command command, XDocument? styles,
    string? inheritedFromStyleId, string? only = null)
{
    foreach (var (value, element) in ParagraphToggles(command))
    {
        if (value != false || (only != null && element != only)
            || !StyleToggleResolver.IsStyleParagraphPropertyOn(styles, inheritedFromStyleId, element))
            continue;
        OoxmlOrder.Set(pPr, new XElement(Namespaces.W + element,
            new XAttribute(Namespaces.W + "val", "0")), OoxmlOrder.ParagraphProperties);
    }
}

/// <summary>
/// Rules an indent obeys whichever command sets it (new content, edit, or a style): a paragraph has a
/// first-line indent or a hanging indent, never both, and neither is negative.
/// </summary>
public static void ValidateIndent(IndentSpec indent)
{
    if (indent.FirstLine.HasValue && indent.Hanging.HasValue)
        throw new InvalidCommandException("Indent 'firstLine' and 'hanging' cannot both be set",
            "Use firstLine to indent the first line, or hanging to outdent it; setting one removes the other.");
    if (indent.FirstLine < 0 || indent.Hanging < 0)
        throw new InvalidCommandException("Indent 'firstLine' and 'hanging' must not be negative",
            "Use hanging instead of a negative firstLine (and vice versa).");
}

/// <summary>Rules paragraph spacing obeys whichever command sets it.</summary>
public static void ValidateSpacing(SpacingSpec spacing)
{
    if (spacing.Before < 0 || spacing.After < 0 || spacing.Before > 1584 || spacing.After > 1584)
        throw new InvalidCommandException("Spacing 'before' and 'after' must be from 0 to 1584 points");
    if (spacing.Line <= 0)
        throw new InvalidCommandException("Spacing 'line' must be greater than 0",
            "With line_rule auto it is a multiple of single spacing (1.5 = one and a half lines); with exact or atLeast it is in points.");
}

/// <summary>An indent in inches as twips, rounded to the nearest twip.</summary>
public static int IndentTwips(double inches)
{
    var twips = Math.Round(inches * WordUnits.TwipsPerInch);
    return twips is >= -31680 and <= 31680
        ? (int)twips
        : throw new InvalidCommandException($"Indent {inches.ToString(System.Globalization.CultureInfo.InvariantCulture)}in is out of range (at most 22 inches)");
}

/// <summary>Points as twips, rounded to the nearest twip.</summary>
public static int PointsToTwips(double points) => (int)Math.Round(points * 20);

/// <summary>A line-spacing multiple as 240ths of a line (1.15 is 276), rounded.</summary>
public static int LineMultipleUnits(double multiple) => (int)Math.Round(multiple * 240);

private static void ApplyParagraphPropertyChanges(XElement pPr, Command command)
{

    // Update alignment
    if (command.Alignment != null)
    {
        if (!ValidAlignments.Contains(command.Alignment))
        {
            throw new InvalidCommandException(
                $"Invalid alignment: '{command.Alignment}'",
                "Valid values: left, center, right, both, distribute");
        }
        UpdateOrAddElement(pPr, Namespaces.W + "jc",
            new XAttribute(Namespaces.W + "val", command.Alignment.ToLowerInvariant()));
    }

    // Update spacing
    if (command.Spacing != null)
    {
        ValidateSpacing(command.Spacing);
        var spacing = pPr.Element(Namespaces.W + "spacing");
        if (spacing == null)
        {
            spacing = new XElement(Namespaces.W + "spacing");
            pPr.Add(spacing);
        }
        if (command.Spacing.Before.HasValue)
        {
            spacing.SetAttributeValue(Namespaces.W + "before", PointsToTwips(command.Spacing.Before.Value));
        }
        if (command.Spacing.After.HasValue)
        {
            spacing.SetAttributeValue(Namespaces.W + "after", PointsToTwips(command.Spacing.After.Value));
        }
        if (command.Spacing.Line.HasValue)
        {
            var lineRule = CanonicalLineRule(command.Spacing.LineRule);
            if (lineRule == "auto")
            {
                spacing.SetAttributeValue(Namespaces.W + "line", LineMultipleUnits(command.Spacing.Line.Value));
            }
            else
            {
                spacing.SetAttributeValue(Namespaces.W + "line", PointsToTwips(command.Spacing.Line.Value));
            }
            spacing.SetAttributeValue(Namespaces.W + "lineRule", lineRule);
        }
    }

    // Update indentation
    if (command.Indent != null)
    {
        ValidateIndent(command.Indent);
        var ind = pPr.Element(Namespaces.W + "ind");
        if (ind == null)
        {
            ind = new XElement(Namespaces.W + "ind");
            pPr.Add(ind);
        }
        if (command.Indent.Left.HasValue)
        {
            ind.SetAttributeValue(Namespaces.W + "left",
                IndentTwips(command.Indent.Left.Value));
        }
        if (command.Indent.Right.HasValue)
        {
            ind.SetAttributeValue(Namespaces.W + "right",
                IndentTwips(command.Indent.Right.Value));
        }
        if (command.Indent.FirstLine.HasValue)
        {
            // Remove hanging if setting firstLine (they're mutually exclusive)
            ind.Attribute(Namespaces.W + "hanging")?.Remove();
            ind.SetAttributeValue(Namespaces.W + "firstLine",
                IndentTwips(command.Indent.FirstLine.Value));
        }
        if (command.Indent.Hanging.HasValue)
        {
            // Remove firstLine if setting hanging (they're mutually exclusive)
            ind.Attribute(Namespaces.W + "firstLine")?.Remove();
            ind.SetAttributeValue(Namespaces.W + "hanging",
                IndentTwips(command.Indent.Hanging.Value));
        }
    }

    // Update outline level
    if (command.OutlineLevel.HasValue)
    {
        var level = Math.Max(0, Math.Min(8, command.OutlineLevel.Value - 1));
        UpdateOrAddElement(pPr, Namespaces.W + "outlineLvl",
            new XAttribute(Namespaces.W + "val", level));
    }

    // Update keep with next
    if (command.KeepWithNext.HasValue)
    {
        var element = pPr.Element(Namespaces.W + "keepNext");
        if (command.KeepWithNext.Value)
        {
            if (element == null) pPr.Add(new XElement(Namespaces.W + "keepNext"));
        }
        else
        {
            element?.Remove();
        }
    }

    // Update keep lines together
    if (command.KeepLinesTogether.HasValue)
    {
        var element = pPr.Element(Namespaces.W + "keepLines");
        if (command.KeepLinesTogether.Value)
        {
            if (element == null) pPr.Add(new XElement(Namespaces.W + "keepLines"));
        }
        else
        {
            element?.Remove();
        }
    }

    // Update page break before
    if (command.PageBreakBefore.HasValue)
    {
        var element = pPr.Element(Namespaces.W + "pageBreakBefore");
        if (command.PageBreakBefore.Value)
        {
            if (element == null) pPr.Add(new XElement(Namespaces.W + "pageBreakBefore"));
        }
        else
        {
            element?.Remove();
        }
    }

    // Update widow/orphan control
    if (command.WidowControl.HasValue)
    {
        var element = pPr.Element(Namespaces.W + "widowControl");
        if (command.WidowControl.Value)
        {
            if (element == null)
            {
                pPr.Add(new XElement(Namespaces.W + "widowControl"));
            }
            else
            {
                element.Attribute(Namespaces.W + "val")?.Remove();
            }
        }
        else
        {
            if (element == null)
            {
                pPr.Add(new XElement(Namespaces.W + "widowControl",
                    new XAttribute(Namespaces.W + "val", "0")));
            }
            else
            {
                element.SetAttributeValue(Namespaces.W + "val", "0");
            }
        }
    }

    // Update tab stops
    if (command.Tabs != null)
    {
        pPr.Element(Namespaces.W + "tabs")?.Remove();
        var tabsElement = BuildTabStops(command.Tabs);
        if (tabsElement != null)
        {
            pPr.Add(tabsElement);
        }
    }

    // Update paragraph borders
    if (command.ParagraphBorders != null)
    {
        pPr.Element(Namespaces.W + "pBdr")?.Remove();
        var pBdr = BuildParagraphBorders(command.ParagraphBorders);
        if (pBdr != null)
        {
            pPr.Add(pBdr);
        }
    }

    // Update paragraph shading
    if (command.ParagraphShading != null)
    {
        pPr.Element(Namespaces.W + "shd")?.Remove();
        var shd = BuildParagraphShading(command.ParagraphShading);
        if (shd != null)
        {
            pPr.Add(shd);
        }
    }
}

public static void UpdateRunProperties(XElement styleElement, Command command)
{
    var rPr = styleElement.Element(Namespaces.W + "rPr");
    if (rPr == null && HasRunPropertyChanges(command))
    {
        rPr = OoxmlOrder.GetOrAdd(styleElement, "rPr", OoxmlOrder.Style);
    }

    if (rPr == null) return;

    ApplyRunPropertyChanges(rPr, command);
    // Children are added or replaced without regard to position; restore CT_RPr order.
    OoxmlOrder.Sort(rPr, OoxmlOrder.RunProperties);
}

private static void ApplyRunPropertyChanges(XElement rPr, Command command)
{

    // Update font
    if (command.Font != null)
    {
        var rFonts = rPr.Element(Namespaces.W + "rFonts");
        if (rFonts == null)
        {
            rFonts = new XElement(Namespaces.W + "rFonts");
            rPr.Add(rFonts);
        }
        // "+Headings"/"+Body" point the style at the theme's heading or body font, as Word's Font box does
        if (!ThemeFonts.TryApplyThemeFont(rFonts, command.Font))
        {
            rFonts.SetAttributeValue(Namespaces.W + "ascii", command.Font);
            rFonts.SetAttributeValue(Namespaces.W + "hAnsi", command.Font);
            // A theme font reference outranks the font name, so Word drops the Latin ones when a style's font is
            // set (measured in Word 16: Heading 1 keeps eastAsiaTheme and cstheme, loses asciiTheme/hAnsiTheme).
            rFonts.Attribute(Namespaces.W + "asciiTheme")?.Remove();
            rFonts.Attribute(Namespaces.W + "hAnsiTheme")?.Remove();
        }
    }

    // Update font size
    if (command.FontSize.HasValue)
    {
        var halfPoints = CommandHelpers.FontSizeToHalfPoints(command.FontSize.Value);
        UpdateOrAddElement(rPr, Namespaces.W + "sz", new XAttribute(Namespaces.W + "val", halfPoints));
        UpdateOrAddElement(rPr, Namespaces.W + "szCs", new XAttribute(Namespaces.W + "val", halfPoints));
    }

    // Update bold
    if (command.Bold.HasValue)
    {
        UpdateBooleanElement(rPr, "b", command.Bold.Value);
        UpdateBooleanElement(rPr, "bCs", command.Bold.Value);
    }

    // Update italic
    if (command.Italic.HasValue)
    {
        UpdateBooleanElement(rPr, "i", command.Italic.Value);
        UpdateBooleanElement(rPr, "iCs", command.Italic.Value);
    }

    // Update underline
    if (command.Underline != null)
    {
        if (!ValidUnderlineStyles.Contains(command.Underline))
        {
            throw new InvalidCommandException(
                $"Invalid underline style: '{command.Underline}'");
        }
        // "none" is written out rather than removed: a style this one is based on may underline.
        UpdateOrAddElement(rPr, Namespaces.W + "u",
            new XAttribute(Namespaces.W + "val", CanonicalUnderline(command.Underline)));
    }

    // Update strike
    if (command.Strike.HasValue)
    {
        UpdateBooleanElement(rPr, "strike", command.Strike.Value);
    }

    // Update color
    if (command.Color != null)
    {
        UpdateOrAddElement(rPr, Namespaces.W + "color",
            new XAttribute(Namespaces.W + "val", CommandHelpers.NormalizeColor(command.Color)));
        ThemeColors.ApplyToColorElement(rPr.Element(Namespaces.W + "color")!, command);
    }

    // Update all caps
    if (command.AllCaps.HasValue)
    {
        UpdateBooleanElement(rPr, "caps", command.AllCaps.Value);
    }

    // Update small caps
    if (command.SmallCaps.HasValue)
    {
        UpdateBooleanElement(rPr, "smallCaps", command.SmallCaps.Value);
    }
}

/// <summary>
/// Maps user-facing property names to the XML elements they control.
/// Used by the "clear" array to remove specific properties from a style.
/// </summary>
private static readonly Dictionary<string, (string Section, string[] Elements)> ClearableProperties = new(StringComparer.OrdinalIgnoreCase)
{
    // Paragraph properties (live under pPr)
    { "alignment", ("pPr", ["jc"]) },
    { "spacing", ("pPr", ["spacing"]) },
    { "indent", ("pPr", ["ind"]) },
    { "outline_level", ("pPr", ["outlineLvl"]) },
    { "keep_with_next", ("pPr", ["keepNext"]) },
    { "keep_lines_together", ("pPr", ["keepLines"]) },
    { "contextual_spacing", ("pPr", ["contextualSpacing"]) },
    { "page_break_before", ("pPr", ["pageBreakBefore"]) },
    { "widow_control", ("pPr", ["widowControl"]) },
    { "tabs", ("pPr", ["tabs"]) },
    { "borders", ("pPr", ["pBdr"]) },
    { "shading", ("pPr", ["shd"]) },

    // Run/character properties (live under rPr)
    { "font", ("rPr", ["rFonts"]) },
    { "font_size", ("rPr", ["sz", "szCs"]) },
    { "bold", ("rPr", ["b", "bCs"]) },
    { "italic", ("rPr", ["i", "iCs"]) },
    { "underline", ("rPr", ["u"]) },
    { "strike", ("rPr", ["strike"]) },
    { "double_strike", ("rPr", ["dstrike"]) },
    { "color", ("rPr", ["color"]) },
    { "highlight", ("rPr", ["highlight"]) },
    { "text_shading", ("rPr", ["shd"]) },
    { "all_caps", ("rPr", ["caps"]) },
    { "small_caps", ("rPr", ["smallCaps"]) },
    { "subscript", ("rPr", ["vertAlign"]) },
    { "superscript", ("rPr", ["vertAlign"]) },
};

/// <summary>
/// Clears specified properties from a style element by removing their XML elements.
/// </summary>
/// <summary>Whether a clear target is a paragraph property (alignment, spacing, ...) rather than a character one.</summary>
public static bool IsParagraphClearTarget(string property) =>
    ClearableProperties.TryGetValue(property, out var mapping) && mapping.Section == "pPr";

/// <summary>Whether a clear target is a character property (font, bold, color, ...).</summary>
public static bool IsRunClearTarget(string property) =>
    ClearableProperties.TryGetValue(property, out var mapping) && mapping.Section == "rPr";

public static List<string> ClearStyleProperties(XElement styleElement, string[] propertiesToClear)
{
    var cleared = new List<string>();
    var unknown = new List<string>();

    var pPr = styleElement.Element(Namespaces.W + "pPr");
    var rPr = styleElement.Element(Namespaces.W + "rPr");

    foreach (var prop in propertiesToClear)
    {
        if (!ClearableProperties.TryGetValue(prop, out var mapping))
        {
            unknown.Add(prop);
            continue;
        }

        var (section, elementNames) = mapping;
        var parent = section == "pPr" ? pPr : rPr;
        if (parent == null) continue;

        foreach (var elemName in elementNames)
        {
            var element = parent.Element(Namespaces.W + elemName);
            if (element != null)
            {
                element.Remove();
                if (!cleared.Contains(prop))
                    cleared.Add(prop);
            }
        }
    }

    if (unknown.Count > 0)
    {
        var validNames = string.Join(", ", ClearableProperties.Keys.OrderBy(k => k));
        throw new InvalidCommandException(
            $"Unknown properties to clear: {string.Join(", ", unknown)}",
            $"Valid property names: {validNames}");
    }

    // Clean up empty pPr/rPr containers
    if (pPr != null && !pPr.HasElements) pPr.Remove();
    if (rPr != null && !rPr.HasElements) rPr.Remove();

    return cleared;
}

public static void UpdateStyleVisibility(XElement styleElement, Command command)
{
    // w:hidden
    if (command.Hidden.HasValue)
    {
        var element = styleElement.Element(Namespaces.W + "hidden");
        if (command.Hidden.Value)
        {
            if (element == null) styleElement.Add(new XElement(Namespaces.W + "hidden"));
        }
        else
        {
            element?.Remove();
        }
    }

    // w:uiPriority
    if (command.UiPriority.HasValue)
    {
        var element = styleElement.Element(Namespaces.W + "uiPriority");
        if (element != null)
        {
            element.SetAttributeValue(Namespaces.W + "val", command.UiPriority.Value);
        }
        else
        {
            styleElement.Add(new XElement(Namespaces.W + "uiPriority",
                new XAttribute(Namespaces.W + "val", command.UiPriority.Value)));
        }
    }

    // w:semiHidden
    if (command.SemiHidden.HasValue)
    {
        var element = styleElement.Element(Namespaces.W + "semiHidden");
        if (command.SemiHidden.Value)
        {
            if (element == null) styleElement.Add(new XElement(Namespaces.W + "semiHidden"));
        }
        else
        {
            element?.Remove();
        }
    }

    // w:unhideWhenUsed
    if (command.UnhideWhenUsed.HasValue)
    {
        var element = styleElement.Element(Namespaces.W + "unhideWhenUsed");
        if (command.UnhideWhenUsed.Value)
        {
            if (element == null) styleElement.Add(new XElement(Namespaces.W + "unhideWhenUsed"));
        }
        else
        {
            element?.Remove();
        }
    }

    // w:qFormat
    if (command.EffectiveQFormat.HasValue)
    {
        var element = styleElement.Element(Namespaces.W + "qFormat");
        if (command.EffectiveQFormat.Value)
        {
            if (element == null) styleElement.Add(new XElement(Namespaces.W + "qFormat"));
        }
        else
        {
            element?.Remove();
        }
    }

    // The flags above are appended; CT_Style requires them before pPr/rPr.
    OoxmlOrder.Sort(styleElement, OoxmlOrder.Style);
}

public static void UpdateOrAddElement(XElement parent, XName name, params object[] content)
{
    var element = parent.Element(name);
    if (element != null)
    {
        element.RemoveAttributes();
        foreach (var attr in content.OfType<XAttribute>())
        {
            element.Add(attr);
        }
    }
    else
    {
        parent.Add(new XElement(name, content));
    }
}

public static void UpdateBooleanElement(XElement parent, string localName, bool value)
{
    var element = parent.Element(Namespaces.W + localName);
    if (value)
    {
        if (element == null)
        {
            parent.Add(new XElement(Namespaces.W + localName));
        }
    }
    else
    {
        element?.Remove();
    }
}

public static bool HasParagraphPropertyChanges(Command command)
{
    return command.Alignment != null ||
           command.Spacing != null ||
           command.Indent != null ||
           command.OutlineLevel.HasValue ||
           command.KeepWithNext.HasValue ||
           command.KeepLinesTogether.HasValue ||
           command.ContextualSpacing.HasValue ||
           command.PageBreakBefore.HasValue ||
           command.WidowControl.HasValue ||
           command.Tabs != null ||
           command.ParagraphBorders != null ||
           command.ParagraphShading != null;
}

public static bool HasRunPropertyChanges(Command command)
{
    return command.Font != null ||
           command.FontSize.HasValue ||
           command.Bold.HasValue ||
           command.Italic.HasValue ||
           command.Underline != null ||
           command.Strike.HasValue ||
           command.Color != null ||
           command.AllCaps.HasValue ||
           command.SmallCaps.HasValue;
}


    #endregion

    #region Tab Stop Helpers


public static XElement? BuildTabStops(object tabsValue)
{
    var tabStops = ParseTabStops(tabsValue);
    if (tabStops.Count == 0)
    {
        return null;
    }

    var tabsElement = new XElement(Namespaces.W + "tabs");

    foreach (var tab in tabStops)
    {
        var tabElement = new XElement(Namespaces.W + "tab");

        // Position (required)
        if (string.IsNullOrEmpty(tab.Pos))
        {
            throw new InvalidCommandException("Tab stop requires 'pos' property");
        }
        var positionTwips = ParseSizeToTwips(tab.Pos);
        tabElement.Add(new XAttribute(Namespaces.W + "pos", positionTwips));

        // Type (default: left)
        var tabType = tab.Type?.ToLowerInvariant() ?? "left";
        if (!ValidTabTypes.Contains(tabType))
        {
            throw new InvalidCommandException(
                $"Invalid tab type '{tab.Type}'. Valid values: {string.Join(", ", ValidTabTypes)}");
        }
        tabElement.Add(new XAttribute(Namespaces.W + "val", tabType));

        // Leader (optional)
        if (!string.IsNullOrEmpty(tab.Leader))
        {
            var leader = tab.Leader.ToLowerInvariant();
            if (!ValidTabLeaders.Contains(leader))
            {
                throw new InvalidCommandException(
                    $"Invalid tab leader '{tab.Leader}'. Valid values: {string.Join(", ", ValidTabLeaders)}");
            }
            var leaderVal = leader switch
            {
                "dot" => "dot",
                "hyphen" => "hyphen",
                "underscore" => "underscore",
                "middledot" => "middleDot",
                "none" => "none",
                _ => leader
            };
            tabElement.Add(new XAttribute(Namespaces.W + "leader", leaderVal));
        }

        tabsElement.Add(tabElement);
    }

    return tabsElement;
}

public static List<TabStopSpec> ParseTabStops(object tabsValue)
{
    if (tabsValue is System.Text.Json.JsonElement jsonElement)
    {
        if (jsonElement.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            var tabs = new List<TabStopSpec>();
            foreach (var item in jsonElement.EnumerateArray())
            {
                var tab = System.Text.Json.JsonSerializer.Deserialize<TabStopSpec>(item.GetRawText(),
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (tab != null)
                {
                    tabs.Add(tab);
                }
            }
            return tabs;
        }
    }
    else if (tabsValue is IEnumerable<TabStopSpec> tabList)
    {
        return tabList.ToList();
    }

    throw new InvalidCommandException(
        "Invalid tabs value. Expected array of tab stop objects.",
        "Example: [{\"pos\": \"0.5in\", \"type\": \"left\"}]");
}

/// <summary>Culture-invariant size parse (in, cm, mm, pt, or bare twips); see ListHelpers.ParseSizeToTwips.</summary>
public static int ParseSizeToTwips(string size) => DocuPatch.Commands.List.ListHelpers.ParseSizeToTwips(size);

/// <summary>
/// Parses a size with an optional "pt" or "in" unit (bare numbers are points) and returns it in points.
/// Culture-invariant; invalid input throws InvalidCommandException.
/// </summary>
private static double ParsePointSize(string size, string what)
{
    var text = size?.Trim().ToLowerInvariant() ?? "";
    var (number, pointsPerUnit) = text switch
    {
        _ when text.EndsWith("pt") => (text[..^2], 1.0),
        _ when text.EndsWith("in") => (text[..^2], 72.0),
        _ => (text, 1.0)
    };

    if (!WordUnits.TryParseNumber(number, out var value))
    {
        throw new InvalidCommandException(
            $"Invalid {what} '{size}'. Use a number with '.' as the decimal separator and an optional unit (pt or in), e.g. \"0.5pt\".");
    }

    return value * pointsPerUnit;
}


    #endregion

    #region Border Helpers


public static XElement? BuildParagraphBorders(object bordersValue)
{
    var borderSpec = ParseParagraphBorders(bordersValue);
    if (borderSpec == null)
    {
        return null;
    }

    var pBdr = new XElement(Namespaces.W + "pBdr");

    AddBorderSide(pBdr, "top", borderSpec.Top);
    AddBorderSide(pBdr, "left", borderSpec.Left);
    AddBorderSide(pBdr, "bottom", borderSpec.Bottom);
    AddBorderSide(pBdr, "right", borderSpec.Right);
    AddBorderSide(pBdr, "between", borderSpec.Between);
    AddBorderSide(pBdr, "bar", borderSpec.Bar);

    return pBdr.HasElements ? pBdr : null;
}

public static ParagraphBorderSpec? ParseParagraphBorders(object bordersValue)
{
    if (bordersValue is System.Text.Json.JsonElement jsonElement)
    {
        if (jsonElement.ValueKind == System.Text.Json.JsonValueKind.False)
        {
            return null;
        }

        if (jsonElement.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            return CommandHelpers.ParseBorderSides(jsonElement);
        }
    }
    else if (bordersValue is bool b && !b)
    {
        return null;
    }
    else if (bordersValue is ParagraphBorderSpec spec)
    {
        return spec;
    }

    throw new InvalidCommandException(
        "Invalid borders value. Expected object with border sides.");
}

public static void AddBorderSide(XElement parent, string sideName, object? sideValue)
{
    if (sideValue == null) return;

    string style = "single";
    string? color = null;
    int? widthEighths = null;
    int? spacePt = null;

    if (sideValue is string styleStr)
    {
        style = styleStr;
    }
    else if (sideValue is System.Text.Json.JsonElement jsonElement)
    {
        if (jsonElement.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            style = jsonElement.GetString() ?? "single";
        }
        else if (jsonElement.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            var borderSide = CommandHelpers.ParseBorderSide(jsonElement, sideName);
            if (borderSide != null)
            {
                style = borderSide.Style ?? "single";
                color = borderSide.Color?.TrimStart('#');
                if (!string.IsNullOrEmpty(borderSide.Width))
                {
                    widthEighths = ParseSizeToEighthsOfPoint(borderSide.Width);
                }
                if (!string.IsNullOrEmpty(borderSide.Space))
                {
                    spacePt = ParseSizeToPoints(borderSide.Space);
                }
            }
        }
        else
        {
            throw CommandHelpers.InvalidBorderSide(sideName);
        }
    }
    else if (sideValue is BorderSideSpec borderSpec)
    {
        style = borderSpec.Style ?? "single";
        color = borderSpec.Color?.TrimStart('#');
        if (!string.IsNullOrEmpty(borderSpec.Width))
        {
            widthEighths = ParseSizeToEighthsOfPoint(borderSpec.Width);
        }
        if (!string.IsNullOrEmpty(borderSpec.Space))
        {
            spacePt = ParseSizeToPoints(borderSpec.Space);
        }
    }

    // Validate before the "none" return so a bad color is not silently dropped
    style = CommandHelpers.NormalizeBorderStyle(style);
    color = string.IsNullOrEmpty(color) ? "auto" : CommandHelpers.NormalizeColor(color);

    if (style == "none")
    {
        return;
    }

    var borderElement = new XElement(Namespaces.W + sideName,
        new XAttribute(Namespaces.W + "val", style),
        new XAttribute(Namespaces.W + "color", color));

    if (widthEighths.HasValue)
    {
        borderElement.Add(new XAttribute(Namespaces.W + "sz", widthEighths.Value));
    }
    else
    {
        borderElement.Add(new XAttribute(Namespaces.W + "sz", 4));
    }

    if (spacePt.HasValue)
    {
        borderElement.Add(new XAttribute(Namespaces.W + "space", spacePt.Value));
    }
    else
    {
        borderElement.Add(new XAttribute(Namespaces.W + "space", 1));
    }

    parent.Add(borderElement);
}

public static int ParseSizeToEighthsOfPoint(string size) =>
    (int)(ParsePointSize(size, "border width") * 8);

public static int ParseSizeToPoints(string size) =>
    (int)ParsePointSize(size, "border spacing");


    #endregion

    #region Shading Helpers



public static XElement? BuildParagraphShading(object shadingValue)
{
    if (shadingValue is System.Text.Json.JsonElement json)
    {
        if (json.ValueKind == System.Text.Json.JsonValueKind.False)
            return null;
        if (json.ValueKind != System.Text.Json.JsonValueKind.String)
            throw new InvalidCommandException("'shading' must be a hex color string or false");
        shadingValue = json.GetString()!;
    }

    if (shadingValue is not string shadingText)
        throw new InvalidCommandException("'shading' must be a hex color string or false");

    if (shadingText.Equals("false", StringComparison.OrdinalIgnoreCase))
    {
        return null;
    }

    var color = shadingText.TrimStart('#');
    if (color.Length != 6 || !IsHexString(color))
    {
        throw new InvalidCommandException(
            $"Invalid shading color '{shadingText}'. Use hex format: '#RRGGBB' or 'RRGGBB'");
    }

    return new XElement(Namespaces.W + "shd",
        new XAttribute(Namespaces.W + "val", "clear"),
        new XAttribute(Namespaces.W + "color", "auto"),
        new XAttribute(Namespaces.W + "fill", color.ToUpperInvariant()));
}

public static bool IsHexString(string str)
{
    return str.All(c => (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F') || (c >= 'a' && c <= 'f'));
}

    #endregion
}
