using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using DocuPatch.Parsing;

namespace DocuPatch.Commands;

/// <summary>
/// Shared helper methods for command handlers.
/// Reduces code duplication for common tasks like text extraction and run building.
/// </summary>
public static class CommandHelpers
{
    /// <summary>
    /// Paragraph properties for new content. The command's <c>style</c> is resolved by ID or display name
    /// against <paramref name="styles"/> and rejected when it is not a defined paragraph style.
    /// </summary>
    public static XElement? BuildParagraphProperties(Command command, XDocument? styles, string? defaultStyle = null)
    {
        var pPr = Style.StyleHelpers.BuildParagraphProperties(command)
            ?? new XElement(Namespaces.W + "pPr");
        var style = command.Style != null
            ? Style.StyleHelpers.ResolveParagraphStyleId(styles, command.Style)
            : defaultStyle != null ? BuiltInStyles.ResolveId(styles, defaultStyle) : null;
        if (!string.IsNullOrEmpty(style))
            OoxmlOrder.Set(pPr, new XElement(Namespaces.W + "pStyle",
                new XAttribute(Namespaces.W + "val", style)), OoxmlOrder.ParagraphProperties);
        Style.StyleHelpers.TurnOffInheritedParagraphToggles(pPr, command, styles,
            !string.IsNullOrEmpty(style) ? style : StyleDefaults.GetDefaultParagraphStyleId(styles));

        // Keep the generated properties in Word's CT_PPr element order.
        OoxmlOrder.Sort(pPr, OoxmlOrder.ParagraphProperties);
        return pPr.HasElements ? pPr : null;
    }

    private static readonly string[] HighlightColors =
    [
        "black", "blue", "cyan", "green", "magenta", "red", "yellow", "white", "darkBlue", "darkCyan",
        "darkGreen", "darkMagenta", "darkRed", "darkYellow", "darkGray", "lightGray", "none"
    ];

    private static readonly string[] UnderlineStyles =
    [
        "single", "words", "double", "thick", "dotted", "dottedHeavy", "dash", "dashedHeavy", "dashLong",
        "dashLongHeavy", "dotDash", "dashDotHeavy", "dotDotDash", "dashDotDotHeavy", "wave", "wavyHeavy",
        "wavyDouble", "none"
    ];

    // ST_Border line styles in Word's spelling. Art borders are not included.
    private static readonly HashSet<string> BorderStyles = new(StringComparer.OrdinalIgnoreCase)
    {
        "single", "double", "dashed", "dotted", "thick", "none",
        "dashSmallGap", "dotDash", "dotDotDash", "triple", "thinThickSmallGap",
        "thickThinSmallGap", "thinThickThinSmallGap", "thinThickMediumGap",
        "thickThinMediumGap", "thinThickThinMediumGap", "thinThickLargeGap",
        "thickThinLargeGap", "thinThickThinLargeGap", "wave", "doubleWave",
        "dashDotStroked", "threeDEmboss", "threeDEngrave", "outset", "inset"
    };

    private static readonly JsonSerializerOptions BorderJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    /// <summary>A whole-number option; anything else (a quoted number, a fraction) is rejected by name.</summary>
    public static int JsonInt(JsonElement value, string optionName) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : throw new InvalidCommandException($"{optionName} must be a whole number, not {JsonText(value)}",
                "Write the number without quotes.");

    /// <summary>A text option; a number or other value is rejected by name.</summary>
    public static string? JsonString(JsonElement value, string optionName) =>
        value.ValueKind is JsonValueKind.String or JsonValueKind.Null
            ? value.GetString()
            : throw new InvalidCommandException($"{optionName} must be text, not {JsonText(value)}",
                "Put the value in quotes.");

    /// <summary>Text of a JSON value, so a number such as 720 reads the same as "720".</summary>
    public static string? JsonText(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();

    /// <summary>
    /// Rejects an option that is not an object or that has keys the command would otherwise ignore.
    /// Nested options are not covered by CommandValidator, so a misspelled key would report success and change nothing.
    /// </summary>
    public static void RequireKnownKeys(JsonElement json, string optionName, params string[] validKeys)
    {
        var hint = $"Valid keys: {string.Join(", ", validKeys)}";
        if (json.ValueKind != JsonValueKind.Object)
            throw new InvalidCommandException($"{optionName} must be an object", hint);
        foreach (var property in json.EnumerateObject())
        {
            if (!validKeys.Contains(property.Name, StringComparer.Ordinal))
                throw new InvalidCommandException($"Unknown {optionName} key '{property.Name}'", hint);
        }
    }

    /// <summary>Largest font size Word accepts, in points.</summary>
    public const double MaxFontSizePoints = 1638;

    /// <summary>
    /// Converts a user font size in points to the integer half-point count w:sz requires.
    /// Sizes are rounded to the nearest half point (Word's own granularity).
    /// </summary>
    public static int FontSizeToHalfPoints(double points)
    {
        if (!double.IsFinite(points) || points < 1 || points > MaxFontSizePoints)
            throw new InvalidCommandException(
                $"Invalid font_size {points.ToString(System.Globalization.CultureInfo.InvariantCulture)}. " +
                $"Use a size in points from 1 to {MaxFontSizePoints} (rounded to the nearest half point).");
        return (int)Math.Round(points * WordUnits.HalfPointsPerPoint, MidpointRounding.AwayFromZero);
    }

    /// <summary>Half-point count formatted for a w:sz/w:szCs value.</summary>
    public static string FormatHalfPoints(int halfPoints) =>
        halfPoints.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Validates a border style (any case) and returns the spelling Word stores.</summary>
    public static string NormalizeBorderStyle(string style)
    {
        if (!BorderStyles.TryGetValue(style.Trim(), out var normalized))
            throw new InvalidCommandException($"Invalid border style '{style}'",
                $"Valid styles: {string.Join(", ", BorderStyles)}");
        return normalized;
    }

    /// <summary>Reads a paragraph borders object, rejecting keys that are not border sides.</summary>
    public static ParagraphBorderSpec? ParseBorderSides(JsonElement json)
    {
        try
        {
            return JsonSerializer.Deserialize<ParagraphBorderSpec>(json.GetRawText(), BorderJsonOptions);
        }
        catch (JsonException)
        {
            throw new InvalidCommandException("Invalid borders value. Expected an object with top, bottom, left, right, between, and/or bar.",
                "Example: {\"bottom\": \"single\"} or {\"left\": {\"style\": \"thick\", \"color\": \"#2E74B5\"}}");
        }
    }

    /// <summary>Reads a paragraph border side object, rejecting unknown keys and properties of the wrong type.</summary>
    public static BorderSideSpec? ParseBorderSide(JsonElement json, string sideName)
    {
        try
        {
            return JsonSerializer.Deserialize<BorderSideSpec>(json.GetRawText(), BorderJsonOptions);
        }
        catch (JsonException)
        {
            throw InvalidBorderSide(sideName);
        }
    }

    public static InvalidCommandException InvalidBorderSide(string sideName) =>
        new($"Invalid '{sideName}' border. Use a style name or an object with string style, color, width, and space.",
            "Example: \"single\" or {\"style\": \"thick\", \"color\": \"#2E74B5\", \"width\": \"3pt\"}");

    /// <summary>Validates a run or border color and returns the RRGGBB value Word stores.</summary>
    public static string NormalizeColor(string color)
    {
        var value = color.Trim().TrimStart('#');
        // "auto" (Word's automatic color) is the other value ST_HexColor allows.
        if (value.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return "auto";
        if (value.Length != 6 || !value.All(Uri.IsHexDigit))
            throw new InvalidCommandException($"Invalid color '{color}'. Use hex format: '#RRGGBB' or 'RRGGBB', or 'auto'");
        return value.ToUpperInvariant();
    }

    /// <summary>
    /// Maps a highlight name (any case) to its canonical ST_HighlightColor spelling.
    /// Returns null for "none".
    /// </summary>
    public static string? NormalizeHighlight(string highlight)
    {
        var canonical = HighlightColors.FirstOrDefault(h => h.Equals(highlight.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidCommandException(
                $"Invalid highlight color '{highlight}'. Valid values: {string.Join(", ", HighlightColors)}",
                "Use text_shading for arbitrary hex background colors.");
        return canonical == "none" ? null : canonical;
    }

    /// <summary>
    /// Maps an underline value (any case, or true/false) to its canonical ST_Underline spelling.
    /// Returns null when the value removes underlining ("none" or "false").
    /// </summary>
    public static string? NormalizeUnderline(string underline)
    {
        var value = underline.Trim();
        if (value.Equals("true", StringComparison.OrdinalIgnoreCase)) return "single";
        if (value.Equals("false", StringComparison.OrdinalIgnoreCase)) return null;
        var canonical = UnderlineStyles.FirstOrDefault(u => u.Equals(value, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidCommandException(
                $"Invalid underline style '{underline}'. Valid values: {string.Join(", ", UnderlineStyles)}");
        return canonical == "none" ? null : canonical;
    }

    public static int GetHeadingLevel(Command command) =>
        command.H1 != null ? 1 : command.H2 != null ? 2 : command.H3 != null ? 3 :
        command.H4 != null ? 4 : command.H5 != null ? 5 : command.H6 != null ? 6 : command.Level ?? 1;

    /// <summary>Shared inline construction for paragraphs and lists, including part-scoped links.</summary>
    public static IEnumerable<XElement> BuildInlineContent(Run run, Command? command,
        CommandContext? context, string partUri = "document")
    {
        if (run.TabType != null)
        {
            XElement content;
            if (run.TabType == "tab")
                content = new XElement(Namespaces.W + "tab");
            else if (run.TabType is "ptab:left" or "ptab:center" or "ptab:right")
                content = new XElement(Namespaces.W + "ptab",
                    new XAttribute(Namespaces.W + "relativeTo", "margin"),
                    new XAttribute(Namespaces.W + "alignment", run.TabType[5..]),
                    new XAttribute(Namespaces.W + "leader", "none"));
            else
                throw new InvalidCommandException($"Invalid tab marker type '{run.TabType}'",
                    "Use [TAB], [TAB:left], [TAB:center], or [TAB:right].");
            var tabRun = BuildRun(run, command);
            tabRun.Elements(Namespaces.W + "t").Remove();
            tabRun.Add(content);
            yield return tabRun;
            yield break;
        }
        // Escaped braces (\{PAGE\}) are literal text, never field markers.
        if (run.NoFieldExpansion || !RunBuilder.ContainsFieldMarkers(run.Text))
        {
            yield return BuildRun(run, command, context, partUri);
            yield break;
        }

        // Build once so a linked sequence of text and fields uses one relationship.
        var template = BuildRun(run, command, context, partUri);
        var properties = template.DescendantsAndSelf(Namespaces.W + "r").First().Element(Namespaces.W + "rPr");
        var expanded = RunBuilder.BuildWithFieldExpansion(run).ToList();
        foreach (var item in expanded)
        {
            item.Element(Namespaces.W + "rPr")?.Remove();
            if (properties != null) item.AddFirst(new XElement(properties));
        }
        if (template.Name == Namespaces.W + "hyperlink")
            yield return new XElement(template.Name, template.Attributes(), expanded);
        else
            foreach (var item in expanded) yield return item;
    }

    /// <summary>
    /// Gets the appropriate insertion anchor for add_after/add_before operations.
    /// A table row addresses its table. If the anchor block is the direct content of a block-level
    /// content control (w:sdt), the content control becomes the anchor so new content is inserted
    /// beside it rather than inside it. Only content controls that wrap the anchor at its own block
    /// level are escaped: a paragraph in a table cell stays in that cell even when the cell, row, or
    /// whole table is wrapped in a content control, so new paragraphs never land directly in w:tbl
    /// or w:tr.
    /// </summary>
    /// <param name="anchor">The target element found by paraId</param>
    /// <returns>The element to use for AddAfterSelf/AddBeforeSelf operations</returns>
    public static XElement GetInsertionAnchor(XElement anchor)
    {
        // A table row addresses its table (PREV after table creation, rows inside a
        // repeating-section content control).
        if (anchor.Name == Namespaces.W + "tr")
        {
            anchor = anchor.Ancestors(Namespaces.W + "tbl").FirstOrDefault()
                ?? throw new InvalidCommandException("Table row is not inside a table");
        }

        // A paragraph or table whose parent is w:sdtContent is the content of a block-level
        // content control. Step out of it (and any directly nested block controls), but never
        // past a cell, row, or table boundary.
        while (anchor.Parent is { } parent && parent.Name == Namespaces.W + "sdtContent" &&
               parent.Parent is { } sdt && sdt.Name == Namespaces.W + "sdt" &&
               (anchor.Name == Namespaces.W + "p" || anchor.Name == Namespaces.W + "tbl" ||
                anchor.Name == Namespaces.W + "sdt"))
        {
            anchor = sdt;
        }

        return anchor;
    }

    /// <summary>
    /// Removes block-level content controls left without content after a paragraph or table was
    /// deleted from or moved out of <paramref name="container"/>; a control cannot be empty.
    /// Returns the container that now holds the place the content was removed from.
    /// </summary>
    public static XElement? RemoveEmptyContentControls(XElement? container)
    {
        while (container != null && container.Name == Namespaces.W + "sdtContent" && !container.HasElements &&
               container.Parent is { } sdt && sdt.Name == Namespaces.W + "sdt")
        {
            container = sdt.Parent;
            sdt.Remove();
        }
        return container;
    }

    /// <summary>
    /// Extracts text content from a command property which might be a string or JsonElement.
    /// </summary>
    public static string GetTextAsString(object? value)
    {
        if (value == null) return "";
        if (value is JsonElement element && element.ValueKind == JsonValueKind.String)
            return element.GetString()!;
        if (value is string s)
            return s;
        return value.ToString()!;
    }

    /// <summary>
    /// Extracts content from a command, checking Text, P, H1-H6 properties.
    /// </summary>
    public static string GetContentAsString(Command command)
    {
        if (command.Text != null)
        {
            return GetTextAsString(command.Text);
        }
        
        if (command.P != null) return command.P;
        if (command.H1 != null) return command.H1;
        if (command.H2 != null) return command.H2;
        if (command.H3 != null) return command.H3;
        if (command.H4 != null) return command.H4;
        if (command.H5 != null) return command.H5;
        if (command.H6 != null) return command.H6;
        
        return "";
    }

    /// <summary>
    /// Builds a run element from a Run model, with optional command-level formatting.
    /// Handles hyperlinks if context is provided.
    /// </summary>
    public static XElement BuildRun(
        Run run,
        Command? command = null,
        CommandContext? context = null,
        string partUri = "document")
    {
        RunBuilder.ValidateText(run.Text, "Text");
        if (run.Hyperlink != null) RunBuilder.ValidateText(run.Hyperlink, "Link URL");

        var r = new XElement(Namespaces.W + "r");
        var rPr = new XElement(Namespaces.W + "rPr");
        bool hasProps = false;

        // Merge command-level formatting with run formatting
        // Command takes precedence if explicitly set (including explicit false to remove formatting)
        bool isBold = command?.Bold.HasValue == true ? command.Bold.Value : run.Bold;
        bool isItalic = command?.Italic.HasValue == true ? command.Italic.Value : run.Italic;
        bool isStrike = command?.Strike.HasValue == true ? command.Strike.Value : run.Strike;
        // Values are validated and canonicalized exactly as the edit path does.
        string? underlineStyle = !string.IsNullOrEmpty(command?.Underline)
            ? NormalizeUnderline(command.Underline)
            : run.Underline ? NormalizeUnderline(run.UnderlineStyle ?? "single") : null;
        string? color = !string.IsNullOrEmpty(command?.Color) ? command.Color : run.Color;
        if (!string.IsNullOrEmpty(color)) color = NormalizeColor(color);
        string? highlight = !string.IsNullOrEmpty(command?.Highlight) ? command.Highlight : run.Highlight;
        if (!string.IsNullOrEmpty(highlight)) highlight = NormalizeHighlight(highlight);
        string? font = !string.IsNullOrEmpty(command?.Font) ? command.Font : run.Font;
        int? size = command?.FontSize.HasValue == true ? FontSizeToHalfPoints(command.FontSize!.Value) : run.Size;
        bool isSuperscript = command?.Superscript.HasValue == true ? command.Superscript.Value : run.Superscript;
        bool isSubscript = command?.Subscript.HasValue == true ? command.Subscript.Value : run.Subscript;
        bool isDoubleStrike = command?.DoubleStrike == true;

        if (!string.IsNullOrEmpty(font))
        {
            var rFonts = new XElement(Namespaces.W + "rFonts");
            if (!ThemeFonts.TryApplyThemeFont(rFonts, font))
            {
                rFonts.SetAttributeValue(Namespaces.W + "ascii", font!);
                rFonts.SetAttributeValue(Namespaces.W + "hAnsi", font!);
            }
            rPr.Add(rFonts);
        }
        // An option given as false is written as an explicit "off": the paragraph's style may turn the
        // property on, and saying nothing would leave new text bold (or italic, struck) after all.
        XElement Off(string name) => new(Namespaces.W + name, new XAttribute(Namespaces.W + "val", "0"));
        if (isBold) rPr.Add(new XElement(Namespaces.W + "b"));
        else if (command?.Bold == false) rPr.Add(Off("b"));
        if (isItalic) rPr.Add(new XElement(Namespaces.W + "i"));
        else if (command?.Italic == false) rPr.Add(Off("i"));
        if (isStrike) rPr.Add(new XElement(Namespaces.W + "strike"));
        else if (command?.Strike == false) rPr.Add(Off("strike"));
        if (isDoubleStrike) rPr.Add(new XElement(Namespaces.W + "dstrike"));
        if (!string.IsNullOrEmpty(color))
        {
            var colorElement = new XElement(Namespaces.W + "color", new XAttribute(Namespaces.W + "val", color!));
            ThemeColors.ApplyToColorElement(colorElement, !string.IsNullOrEmpty(command?.Color) ? command : null);
            rPr.Add(colorElement);
        }
        if (size.HasValue)
        {
            rPr.Add(new XElement(Namespaces.W + "sz",
                new XAttribute(Namespaces.W + "val", FormatHalfPoints(size.Value))));
            rPr.Add(new XElement(Namespaces.W + "szCs",
                new XAttribute(Namespaces.W + "val", FormatHalfPoints(size.Value))));
        }
        if (!string.IsNullOrEmpty(highlight))
        {
            rPr.Add(new XElement(Namespaces.W + "highlight",
                new XAttribute(Namespaces.W + "val", highlight!)));
        }
        if (underlineStyle != null)
        {
            rPr.Add(new XElement(Namespaces.W + "u",
                new XAttribute(Namespaces.W + "val", underlineStyle)));
        }
        else if (!string.IsNullOrEmpty(command?.Underline))
        {
            // underline "none"/false: override an underline the style supplies.
            rPr.Add(new XElement(Namespaces.W + "u", new XAttribute(Namespaces.W + "val", "none")));
        }
        if (isSuperscript)
        {
            rPr.Add(new XElement(Namespaces.W + "vertAlign",
                new XAttribute(Namespaces.W + "val", "superscript")));
        }
        else if (isSubscript)
        {
            rPr.Add(new XElement(Namespaces.W + "vertAlign",
                new XAttribute(Namespaces.W + "val", "subscript")));
        }
        // Elements above are emitted in CT_RPr order; rStyle (for links) is inserted first below.
        hasProps = rPr.HasElements;

        // Handle hyperlinks
        if (!string.IsNullOrEmpty(run.Hyperlink))
        {
            // If we have context, we can create a real hyperlink relationship
            if (context != null)
            {
                var rId = context.Writer.AddHyperlink(context.Structure, partUri, run.Hyperlink);
                
                // Add Hyperlink style if no other style present
                var rStyle = rPr.Element(Namespaces.W + "rStyle");
                if (rStyle == null)
                {
                    rPr.AddFirst(new XElement(Namespaces.W + "rStyle",
                        new XAttribute(Namespaces.W + "val", "Hyperlink")));
                    hasProps = true;
                }

                if (hasProps)
                    r.Add(rPr);

                RunBuilder.AddText(r, run.Text);

                RunBuilder.ValidateText(run.HyperlinkTooltip, "Link title");
                return new XElement(Namespaces.W + "hyperlink",
                    new XAttribute(Namespaces.R + "id", rId),
                    run.HyperlinkTooltip != null ? new XAttribute(Namespaces.W + "tooltip", run.HyperlinkTooltip) : null,
                    r);
            }
            else
            {
                // Fallback: just style it as a link
                var rStyle = rPr.Element(Namespaces.W + "rStyle");
                if (rStyle == null)
                {
                    rPr.AddFirst(new XElement(Namespaces.W + "rStyle",
                        new XAttribute(Namespaces.W + "val", "Hyperlink")));
                    hasProps = true;
                }
            }
        }

        if (hasProps)
            r.Add(rPr);

        RunBuilder.AddText(r, run.Text);

        return r;
    }

    /// <summary>
    /// True when parsed text has no markup, tabs, or breaks, so a targeted text edit can stay
    /// inside the existing run.
    /// </summary>
    public static bool IsPlainText(IEnumerable<Run> runs) => runs.All(run =>
        run.TabType == null && run.Hyperlink == null && !run.Bold && !run.Italic && !run.Strike &&
        (run.NoFieldExpansion || !RunBuilder.ContainsFieldMarkers(run.Text)) &&
        run.Text.IndexOfAny(['\t', '\r', '\n']) < 0);

    /// <summary>
    /// Places new inline content in a paragraph: at "start", "end" (the default), or a text character
    /// index given by the command's <c>at</c> option.
    /// </summary>
    public static void PlaceInline(XElement paragraph, Command command, params XElement[] content) =>
        ParagraphTextEditor.InsertContent(paragraph, content, command.At ?? "end");
}
