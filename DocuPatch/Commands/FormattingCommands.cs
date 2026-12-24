using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;
using DocuPatch.Commands.Style;

namespace DocuPatch.Commands;

/// <summary>
/// Handles formatting operations:
/// - Apply/change paragraph styles
/// - Apply/change character (run) formatting
/// - Paragraph properties (alignment, indent, spacing)
/// - Run properties (bold, italic, underline, color, font, size)
/// 
/// Note: Per REWRITE_PLAN.md section 6.3, we support applying existing styles
/// but not creating new style definitions. Style creation should be done in Word first.
/// </summary>
public class FormattingCommands : ICommandHandler
{
    private readonly ILogger<FormattingCommands> _logger;

    private static readonly string[] PPr = OoxmlOrder.ParagraphProperties;
    private static readonly string[] RPr = OoxmlOrder.RunProperties;

    // Canonical ST_LineSpacingRule values
    private static readonly string[] LineRules = ["auto", "exact", "atLeast"];

    // Valid paragraph alignment values
    private static readonly HashSet<string> ValidAlignments = new(StringComparer.OrdinalIgnoreCase)
    {
        "left", "center", "right", "both", "distribute"
    };

    public FormattingCommands(ILogger<FormattingCommands> logger)
    {
        _logger = logger;
    }

    public void Execute(Command command, CommandContext context, CommandResult result)
    {
        var commandType = command.GetCommandType();

        // FormattingCommands handles Edit commands that only modify formatting
        // (no text/content changes, just style/formatting properties)
        switch (commandType)
        {
            case CommandType.Edit:
                // Check if this is a formatting-only edit
                if (IsFormattingOnlyEdit(command))
                {
                    ApplyFormattingProperties(command, context, result);
                }
                else
                {
                    throw new InvalidCommandException(
                        "FormattingCommands handles formatting-only edits. " +
                        "Use ParagraphCommands for content changes.");
                }
                break;
            default:
                throw new InvalidCommandException($"FormattingCommands cannot handle: {commandType}");
        }
    }

    /// <summary>
    /// Determines if a command is a formatting-only edit (no content changes).
    /// </summary>
    private static bool IsFormattingOnlyEdit(Command command)
    {
        // Has formatting properties but no content changes
        return command.Edit != null && HasFormattingProperties(command) &&
               command.Text == null &&
               command.Content == null &&
               command.Insert == null &&
               command.Replace == null &&
               command.Find == null;
    }

    public static bool HasFormattingProperties(Command command)
    {
        return command.Style != null ||
               command.Alignment != null ||
               command.Indent != null ||
               command.Spacing != null ||
               command.Bold != null ||
               command.Italic != null ||
               command.Underline != null ||
               command.Strike != null ||
               command.DoubleStrike != null ||
               command.Color != null ||
               command.Highlight != null ||
               command.TextShading != null ||
               command.FontSize != null ||
               command.Font != null ||
               command.Subscript != null ||
               command.Superscript != null ||
               command.AllCaps != null ||
               command.SmallCaps != null ||
               command.KeepWithNext != null ||
               command.KeepLinesTogether != null ||
               command.ContextualSpacing != null ||
               command.PageBreakBefore != null ||
               command.WidowControl != null ||
               command.Tabs != null ||
               command.ParagraphBorders != null ||
               command.ParagraphShading != null;
    }

    /// <summary>
    /// Applies formatting changes to a paragraph or its runs.
    /// </summary>
    public void ApplyFormattingProperties(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.GetTargetId());
        var element = context.GetTargetElement(targetId);
        var paraId = element.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;

        // Apply paragraph-level formatting
        if (command.Style != null)
        {
            ApplyParagraphStyle(element, Style.StyleHelpers.ResolveParagraphStyleId(context.Structure.Styles, command.Style));
            _logger.LogDebug("Applied style '{Style}' to {ParaId}", command.Style, paraId);
        }

        if (command.Alignment != null)
        {
            ApplyAlignment(element, command.Alignment);
            _logger.LogDebug("Applied alignment '{Alignment}' to {ParaId}", command.Alignment, paraId);
        }

        if (command.Indent != null)
        {
            ApplyIndent(element, command.Indent);
            _logger.LogDebug("Applied indent to {ParaId}", paraId);
        }

        if (command.Spacing != null)
        {
            ApplySpacing(element, command.Spacing);
            _logger.LogDebug("Applied spacing to {ParaId}", paraId);
        }

        var styles = context.Structure.Styles;
        ApplyParagraphToggle(element, "keepNext", command.KeepWithNext, styles);
        ApplyParagraphToggle(element, "keepLines", command.KeepLinesTogether, styles);
        ApplyParagraphToggle(element, "contextualSpacing", command.ContextualSpacing, styles);
        ApplyParagraphToggle(element, "pageBreakBefore", command.PageBreakBefore, styles);

        // Apply widow/orphan control
        if (command.WidowControl != null)
        {
            ApplyWidowControl(element, command.WidowControl.Value);
            _logger.LogDebug("Applied widow control {Value} to {ParaId}", command.WidowControl.Value, paraId);
        }

        // Apply tab stops
        if (command.Tabs != null)
        {
            ApplyTabStops(element, command.Tabs);
            _logger.LogDebug("Applied tab stops to {ParaId}", paraId);
        }

        // Apply paragraph borders
        if (command.ParagraphBorders != null)
        {
            ApplyParagraphBorders(element, command.ParagraphBorders);
            _logger.LogDebug("Applied paragraph borders to {ParaId}", paraId);
        }

        // Apply paragraph shading
        if (command.ParagraphShading != null)
        {
            ApplyParagraphShading(element, command.ParagraphShading);
            _logger.LogDebug("Applied paragraph shading to {ParaId}", paraId);
        }

        // Apply run-level formatting to all runs if specified
        if (HasRunFormatting(command))
        {
            ApplyRunFormattingToAllRuns(element, command, styles);
            _logger.LogDebug("Applied run formatting to all runs in {ParaId}", paraId);
        }

        result.ModifiedId = paraId;
        result.Details = BuildFormattingDetails(command);
    }

    #region Paragraph Formatting

    /// <summary>
    /// true turns the property on; false removes direct formatting and, when the paragraph style
    /// chain or document defaults would still turn it on, writes an explicit w:val="0" override.
    /// </summary>
    private static void ApplyParagraphToggle(XElement paragraph, string propertyName, bool? value, XDocument? styles)
    {
        if (!value.HasValue)
            return;

        var pPr = GetOrCreateParagraphProperties(paragraph);
        if (value.Value)
        {
            OoxmlOrder.GetOrAdd(pPr, propertyName, PPr).Attribute(Namespaces.W + "val")?.Remove();
        }
        else
        {
            pPr.Element(Namespaces.W + propertyName)?.Remove();
            if (StyleToggleResolver.IsParagraphPropertyInheritedOn(styles, paragraph, propertyName))
                OoxmlOrder.Set(pPr, new XElement(Namespaces.W + propertyName,
                    new XAttribute(Namespaces.W + "val", "0")), PPr);
        }
    }

    /// <summary>
    /// Applies a paragraph style.
    /// </summary>
    private void ApplyParagraphStyle(XElement paragraph, string styleName)
    {
        var pPr = GetOrCreateParagraphProperties(paragraph);
        OoxmlOrder.GetOrAdd(pPr, "pStyle", PPr).SetAttributeValue(Namespaces.W + "val", styleName);
    }

    /// <summary>
    /// Applies paragraph alignment (justification).
    /// </summary>
    private void ApplyAlignment(XElement paragraph, string alignment)
    {
        var normalizedAlignment = alignment.ToLowerInvariant();
        if (!ValidAlignments.Contains(normalizedAlignment))
        {
            throw new InvalidCommandException(
                $"Invalid alignment '{alignment}'. Valid values: {string.Join(", ", ValidAlignments)}");
        }

        var pPr = GetOrCreateParagraphProperties(paragraph);
        OoxmlOrder.GetOrAdd(pPr, "jc", PPr).SetAttributeValue(Namespaces.W + "val", normalizedAlignment);
    }

    /// <summary>
    /// Applies paragraph indentation.
    /// </summary>
    private void ApplyIndent(XElement paragraph, IndentSpec indent)
    {
        // A paragraph has a first-line indent or a hanging indent, never both: setting one replaces
        // the other, as in Word's paragraph dialog.
        StyleHelpers.ValidateIndent(indent);

        var pPr = GetOrCreateParagraphProperties(paragraph);
        var ind = OoxmlOrder.GetOrAdd(pPr, "ind", PPr);

        // Values are in inches (or a unit string converted to inches). Character-unit attributes
        // (leftChars, firstLineChars, ...) take precedence in Word, so the matching ones are removed.
        void Set(string name, double inches, params string[] replaced)
        {
            ind.SetAttributeValue(Namespaces.W + name, InchesToTwips(inches));
            foreach (var attribute in replaced) ind.Attribute(Namespaces.W + attribute)?.Remove();
        }
        if (indent.Left.HasValue) Set("left", indent.Left.Value, "leftChars", "start", "startChars");
        if (indent.Right.HasValue) Set("right", indent.Right.Value, "rightChars", "end", "endChars");
        if (indent.FirstLine.HasValue) Set("firstLine", indent.FirstLine.Value, "firstLineChars", "hanging", "hangingChars");
        if (indent.Hanging.HasValue) Set("hanging", indent.Hanging.Value, "hangingChars", "firstLine", "firstLineChars");
    }

    private static int InchesToTwips(double inches) => StyleHelpers.IndentTwips(inches);

    /// <summary>
    /// Applies paragraph spacing (before, after, line spacing).
    /// </summary>
    private void ApplySpacing(XElement paragraph, SpacingSpec spacing)
    {
        // Validate before touching the paragraph so a bad rule leaves no partial change.
        var lineRule = spacing.LineRule == null ? "auto"
            : LineRules.FirstOrDefault(rule => rule.Equals(spacing.LineRule.Trim(), StringComparison.OrdinalIgnoreCase))
              ?? throw new InvalidCommandException(
                  $"Invalid line_rule '{spacing.LineRule}'. Valid values: {string.Join(", ", LineRules)}");
        StyleHelpers.ValidateSpacing(spacing);

        var pPr = GetOrCreateParagraphProperties(paragraph);
        var spacingElem = OoxmlOrder.GetOrAdd(pPr, "spacing", PPr);

        // Before and after are in points -> twips
        if (spacing.Before.HasValue)
            spacingElem.SetAttributeValue(Namespaces.W + "before", TwipsFromPoints(spacing.Before.Value));
        if (spacing.After.HasValue)
            spacingElem.SetAttributeValue(Namespaces.W + "after", TwipsFromPoints(spacing.After.Value));

        // Line spacing can be in points (exact) or a multiplier (auto)
        if (spacing.Line.HasValue)
        {
            spacingElem.SetAttributeValue(Namespaces.W + "lineRule", lineRule);

            if (lineRule == "auto")
            {
                // For auto, value is 240ths of a line (240 = single, 480 = double)
                spacingElem.SetAttributeValue(Namespaces.W + "line", StyleHelpers.LineMultipleUnits(spacing.Line.Value));
            }
            else
            {
                // For exact/atLeast, value is in twips
                spacingElem.SetAttributeValue(Namespaces.W + "line", TwipsFromPoints(spacing.Line.Value));
            }
        }
    }

    /// <summary>
    /// Applies widow/orphan control.
    /// </summary>
    private void ApplyWidowControl(XElement paragraph, bool enable)
    {
        var pPr = GetOrCreateParagraphProperties(paragraph);
        var widowControl = OoxmlOrder.GetOrAdd(pPr, "widowControl", PPr);

        if (enable)
        {
            // In Word, widowControl without val or val="1" enables it; remove any val="0"
            widowControl.Attribute(Namespaces.W + "val")?.Remove();
        }
        else
        {
            // Explicitly disable with val="0" (Word's defaults usually enable widow control)
            widowControl.SetAttributeValue(Namespaces.W + "val", "0");
        }
    }

    /// <summary>
    /// Applies tab stops to a paragraph.
    /// </summary>
    private void ApplyTabStops(XElement paragraph, object tabsValue)
    {
        // Parse and build before touching the paragraph so invalid input changes nothing.
        var tabStops = ParseTabStops(tabsValue);
        var pPr = GetOrCreateParagraphProperties(paragraph);

        // Remove existing tabs element
        pPr.Element(Namespaces.W + "tabs")?.Remove();

        // If empty array, just clear (already done)
        if (tabStops.Count == 0)
        {
            return;
        }

        // Build tabs element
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
                // Map user-friendly names to Word's internal names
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

        OoxmlOrder.Insert(pPr, tabsElement, PPr);
    }

    /// <summary>
    /// Applies paragraph borders.
    /// </summary>
    private void ApplyParagraphBorders(XElement paragraph, object bordersValue)
    {
        var pPr = GetOrCreateParagraphProperties(paragraph);

        var borderSpec = ParseParagraphBorders(bordersValue);
        if (borderSpec == null)
        {
            pPr.Element(Namespaces.W + "pBdr")?.Remove();
            return; // Just clearing borders
        }

        var pBdr = new XElement(Namespaces.W + "pBdr");

        AddBorderSide(pBdr, "top", borderSpec.Top);
        AddBorderSide(pBdr, "left", borderSpec.Left);
        AddBorderSide(pBdr, "bottom", borderSpec.Bottom);
        AddBorderSide(pBdr, "right", borderSpec.Right);
        AddBorderSide(pBdr, "between", borderSpec.Between);
        AddBorderSide(pBdr, "bar", borderSpec.Bar);

        // Every side has validated, so existing borders can be replaced
        pPr.Element(Namespaces.W + "pBdr")?.Remove();
        if (pBdr.HasElements)
        {
            OoxmlOrder.Insert(pPr, pBdr, PPr);
        }
    }

    /// <summary>
    /// Applies paragraph shading (background color).
    /// </summary>
    private void ApplyParagraphShading(XElement paragraph, object shadingValue)
    {
        var pPr = GetOrCreateParagraphProperties(paragraph);
        
        // Remove existing shd element
        pPr.Element(Namespaces.W + "shd")?.Remove();

        if (shadingValue is System.Text.Json.JsonElement json)
        {
            if (json.ValueKind == System.Text.Json.JsonValueKind.False)
                return;
            if (json.ValueKind != System.Text.Json.JsonValueKind.String)
                throw new InvalidCommandException("'shading' must be a hex color string or false");
            shadingValue = json.GetString()!;
        }

        if (shadingValue is not string shadingText)
            throw new InvalidCommandException("'shading' must be a hex color string or false");

        // Check for false/removal
        if (shadingText.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return; // Just clearing
        }

        // Parse color
        var color = shadingText.TrimStart('#');
        if (color.Length != 6 || !IsHexString(color))
        {
            throw new InvalidCommandException(
                $"Invalid shading color '{shadingText}'. Use hex format: '#RRGGBB' or 'RRGGBB'");
        }

        // Create shading element
        var shd = new XElement(Namespaces.W + "shd",
            new XAttribute(Namespaces.W + "val", "clear"),
            new XAttribute(Namespaces.W + "color", "auto"),
            new XAttribute(Namespaces.W + "fill", color.ToUpperInvariant()));

        OoxmlOrder.Insert(pPr, shd, PPr);
    }

    #endregion

    #region Tab Stop Helpers

    // Valid tab stop types
    private static readonly HashSet<string> ValidTabTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "left", "right", "center", "decimal", "bar"
    };

    // Valid tab leaders
    private static readonly HashSet<string> ValidTabLeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "none", "dot", "hyphen", "underscore", "middledot"
    };

    /// <summary>
    /// Parses tab stops from command value (array of TabStopSpec or JSON).
    /// </summary>
    private List<TabStopSpec> ParseTabStops(object tabsValue)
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
            "Example: [{\"pos\": \"0.5in\", \"type\": \"left\"}, {\"pos\": \"6in\", \"type\": \"right\", \"leader\": \"dot\"}]");
    }

    /// <summary>
    /// Parses a size string to twips.
    /// </summary>
    private static int ParseSizeToTwips(string size) => WordUnits.ParseTwips(size, "tab position", allowNegative: true);

    /// <summary>Culture-invariant number parse for user sizes; invalid input is rejected, never defaulted.</summary>
    private static double ParseSizeNumber(string number, string original, string what) =>
        WordUnits.TryParseNumber(number, out var value)
            ? value
            : throw new InvalidCommandException(
                $"Invalid {what} '{original}'. Use a number with a unit, for example \"0.5in\", \"1.27cm\", \"12.7mm\", or \"36pt\" (use '.' as the decimal separator)");

    private static int ToInt(double value, string original) =>
        value is >= int.MinValue and <= int.MaxValue
            ? (int)value
            : throw new InvalidCommandException($"Size '{original}' is out of range");

    #endregion

    #region Border Helpers

    /// <summary>
    /// Parses paragraph borders specification.
    /// </summary>
    private ParagraphBorderSpec? ParseParagraphBorders(object bordersValue)
    {
        if (bordersValue is System.Text.Json.JsonElement jsonElement)
        {
            if (jsonElement.ValueKind == System.Text.Json.JsonValueKind.False)
            {
                return null; // Clear borders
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
            "Invalid borders value. Expected object with border sides.",
            "Example: {\"bottom\": \"single\"} or {\"left\": {\"style\": \"thick\", \"color\": \"#2E74B5\"}}");
    }

    /// <summary>
    /// Adds a border side element to the parent.
    /// </summary>
    private void AddBorderSide(XElement parent, string sideName, object? sideValue)
    {
        if (sideValue == null) return;

        string style = "single";
        string? color = null;
        int? widthEighths = null; // Width in eighths of a point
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
                        // Width is in eighths of a point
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

        // Handle "none" - don't add element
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
            borderElement.Add(new XAttribute(Namespaces.W + "sz", 4)); // Default 0.5pt
        }

        if (spacePt.HasValue)
        {
            borderElement.Add(new XAttribute(Namespaces.W + "space", spacePt.Value));
        }
        else
        {
            borderElement.Add(new XAttribute(Namespaces.W + "space", 1)); // Default 1pt space
        }

        parent.Add(borderElement);
    }

    /// <summary>
    /// Parses a size string to eighths of a point (for border width).
    /// </summary>
    private static int ParseSizeToEighthsOfPoint(string size)
    {
        var original = size;
        size = size.Trim().ToLowerInvariant();

        if (size.EndsWith("pt"))
            return ToInt(ParseSizeNumber(size[..^2], original, "border width") * 8, original); // 1 point = 8 eighths
        if (size.EndsWith("in"))
            return ToInt(ParseSizeNumber(size[..^2], original, "border width") * 72 * 8, original); // 1 inch = 72 points

        // Assume points
        return ToInt(ParseSizeNumber(size, original, "border width") * 8, original);
    }

    /// <summary>
    /// Parses a size string to points.
    /// </summary>
    private static int ParseSizeToPoints(string size)
    {
        var original = size;
        size = size.Trim().ToLowerInvariant();

        if (size.EndsWith("pt"))
            return ToInt(ParseSizeNumber(size[..^2], original, "border space"), original);
        if (size.EndsWith("in"))
            return ToInt(ParseSizeNumber(size[..^2], original, "border space") * 72, original);

        // Assume points
        return ToInt(ParseSizeNumber(size, original, "border space"), original);
    }

    #endregion

    #region Run (Character) Formatting

    /// <summary>
    /// Checks if command has any run-level formatting properties.
    /// </summary>
    private static bool HasRunFormatting(Command command)
    {
        return command.Bold != null ||
               command.Italic != null ||
               command.Underline != null ||
               command.Strike != null ||
               command.DoubleStrike != null ||
               command.Color != null ||
               command.Highlight != null ||
               command.TextShading != null ||
               command.FontSize != null ||
               command.Font != null ||
               command.Subscript != null ||
               command.Superscript != null ||
               command.AllCaps != null ||
               command.SmallCaps != null;
    }

    /// <summary>
    /// Applies run formatting to all runs in a paragraph.
    /// Uses Descendants to find runs even inside wrappers like SDT, smartTag, etc.
    /// </summary>
    private void ApplyRunFormattingToAllRuns(XElement paragraph, Command command, XDocument? styles)
    {
        // Validate and canonicalize once, before any run changes.
        var values = new RunValues(
            command.Underline == null ? null : CommandHelpers.NormalizeUnderline(command.Underline),
            command.Color == null ? null : CommandHelpers.NormalizeColor(command.Color),
            command.Highlight == null ? null : CommandHelpers.NormalizeHighlight(command.Highlight),
            command.FontSize.HasValue
                ? CommandHelpers.FormatHalfPoints(CommandHelpers.FontSizeToHalfPoints(command.FontSize.Value))
                : null);

        if (command.Superscript == true && command.Subscript == true)
            throw new InvalidCommandException("Text cannot be both superscript and subscript",
                "Set one of superscript or subscript to true.");

        var runs = paragraph.Descendants(Namespaces.W + "r").ToList();

        foreach (var run in runs)
        {
            ApplyRunFormatting(run, paragraph, command, values, styles);
        }

        // Formatting a whole paragraph in Word formats its paragraph mark too, so text typed at its
        // end (or into an empty paragraph) takes the same formatting.
        var hadParagraphProperties = paragraph.Element(Namespaces.W + "pPr") != null;
        var pPr = GetOrCreateParagraphProperties(paragraph);
        ApplyRunFormatting(pPr, paragraph, command, values, styles);
        if (!hadParagraphProperties && !pPr.HasElements && !pPr.HasAttributes)
            pPr.Remove();
    }

    /// <summary>Validated, canonical run property values (null when the option is absent or removes the property).</summary>
    private sealed record RunValues(string? Underline, string? Color, string? Highlight, string? HalfPoints);

    /// <summary>
    /// Applies run formatting properties to a single run, or to the paragraph mark when
    /// <paramref name="run"/> is the paragraph's w:pPr (its w:rPr holds the mark's properties).
    /// </summary>
    private void ApplyRunFormatting(XElement run, XElement paragraph, Command command, RunValues values, XDocument? styles)
    {
        var rPr = run.Name == Namespaces.W + "pPr"
            ? OoxmlOrder.GetOrAdd(run, "rPr", PPr)
            : GetOrCreateRunProperties(run);

        ApplyRunToggle(rPr, run, paragraph, styles, "b", command.Bold);
        ApplyRunToggle(rPr, run, paragraph, styles, "i", command.Italic);

        // Underline
        if (command.Underline != null)
        {
            if (values.Underline == null)
            {
                // Removing the direct underline is enough unless a style underlines the text; then,
                // as Word does, the run needs an explicit "none" to override it.
                rPr.Element(Namespaces.W + "u")?.Remove();
                if (StyleToggleResolver.IsUnderlineInherited(styles, paragraph, run))
                    OoxmlOrder.Set(rPr, new XElement(Namespaces.W + "u",
                        new XAttribute(Namespaces.W + "val", "none")), RPr);
            }
            else
                OoxmlOrder.GetOrAdd(rPr, "u", RPr).SetAttributeValue(Namespaces.W + "val", values.Underline);
        }

        ApplyRunToggle(rPr, run, paragraph, styles, "strike", command.Strike);

        // Double Strikethrough
        if (command.DoubleStrike.HasValue)
        {
            ApplyRunToggle(rPr, run, paragraph, styles, "dstrike", command.DoubleStrike);
            // Remove single strike if double strike is applied
            if (command.DoubleStrike.Value)
                rPr.Element(Namespaces.W + "strike")?.Remove();
        }

        // Subscript/Superscript (vertAlign)
        // Subscript/Superscript (vertAlign). false removes only that alignment: superscript false
        // leaves subscript text subscript.
        if (command.Superscript == true)
            OoxmlOrder.GetOrAdd(rPr, "vertAlign", RPr).SetAttributeValue(Namespaces.W + "val", "superscript");
        else if (command.Subscript == true)
            OoxmlOrder.GetOrAdd(rPr, "vertAlign", RPr).SetAttributeValue(Namespaces.W + "val", "subscript");
        else if (rPr.Element(Namespaces.W + "vertAlign") is { } vertAlign &&
                 vertAlign.Attribute(Namespaces.W + "val")?.Value is var alignment &&
                 ((alignment == "superscript" && command.Superscript == false) ||
                  (alignment == "subscript" && command.Subscript == false)))
            vertAlign.Remove();

        ApplyRunToggle(rPr, run, paragraph, styles, "caps", command.AllCaps);
        ApplyRunToggle(rPr, run, paragraph, styles, "smallCaps", command.SmallCaps);

        // Color
        if (values.Color != null)
        {
            var colorElement = OoxmlOrder.GetOrAdd(rPr, "color", RPr);
            colorElement.SetAttributeValue(Namespaces.W + "val", values.Color);
            // A theme color (w:themeColor, with its tint/shade) outranks w:val in Word: an old one must go for a
            // hex color to show, and a theme color option writes its own.
            ThemeColors.ApplyToColorElement(colorElement, command);
        }

        // Highlight
        if (command.Highlight != null)
        {
            if (values.Highlight == null)
                rPr.Element(Namespaces.W + "highlight")?.Remove();
            else
                OoxmlOrder.GetOrAdd(rPr, "highlight", RPr).SetAttributeValue(Namespaces.W + "val", values.Highlight);
        }

        // Text Shading (arbitrary background color, different from highlight)
        if (command.TextShading != null)
        {
            ApplyTextShading(rPr, command.TextShading);
        }

        // Font size (in points, Word uses integer half-points); szCs for complex scripts
        if (values.HalfPoints != null)
        {
            OoxmlOrder.GetOrAdd(rPr, "sz", RPr).SetAttributeValue(Namespaces.W + "val", values.HalfPoints);
            OoxmlOrder.GetOrAdd(rPr, "szCs", RPr).SetAttributeValue(Namespaces.W + "val", values.HalfPoints);
        }

        // Font family
        if (command.Font != null)
        {
            ApplyFont(rPr, command.Font);
        }

        // Remove empty rPr if no properties remain
        if (!rPr.HasElements)
        {
            rPr.Remove();
        }
    }

    /// <summary>
    /// true turns the toggle on (dropping any w:val="0"); false removes direct formatting and, when
    /// the run's character style, paragraph style, or document defaults would still turn it on,
    /// writes an explicit w:val="0" override.
    /// </summary>
    private static void ApplyRunToggle(XElement runProperties, XElement run, XElement paragraph,
        XDocument? styles, string propertyName, bool? value)
    {
        if (!value.HasValue)
            return;

        if (value.Value)
        {
            OoxmlOrder.GetOrAdd(runProperties, propertyName, RPr).Attribute(Namespaces.W + "val")?.Remove();
        }
        else
        {
            runProperties.Element(Namespaces.W + propertyName)?.Remove();
            if (StyleToggleResolver.IsRunPropertyInheritedOn(styles, paragraph, run, propertyName))
                OoxmlOrder.Set(runProperties, new XElement(Namespaces.W + propertyName,
                    new XAttribute(Namespaces.W + "val", "0")), RPr);
        }
    }

    /// <summary>
    /// Applies font family.
    /// </summary>
    private static void ApplyFont(XElement rPr, string fontName)
    {
        // As Word does (measured): set the Latin and complex-script fonts and drop their theme font
        // references, which take precedence over explicit font names. East Asian fonts are untouched.
        var rFonts = OoxmlOrder.GetOrAdd(rPr, "rFonts", RPr);
        // "+Headings"/"+Body" point the text at the theme's heading or body font instead
        if (ThemeFonts.TryApplyThemeFont(rFonts, fontName))
            return;
        rFonts.SetAttributeValue(Namespaces.W + "ascii", fontName);
        rFonts.SetAttributeValue(Namespaces.W + "hAnsi", fontName);
        rFonts.SetAttributeValue(Namespaces.W + "cs", fontName);
        rFonts.Attribute(Namespaces.W + "asciiTheme")?.Remove();
        rFonts.Attribute(Namespaces.W + "hAnsiTheme")?.Remove();
        rFonts.Attribute(Namespaces.W + "cstheme")?.Remove();
    }

    /// <summary>
    /// Applies text shading (run-level background color with arbitrary hex color).
    /// Unlike highlight which is limited to Word's 17 named colors, shading supports any hex color.
    /// Uses w:shd element in run properties.
    /// </summary>
    private void ApplyTextShading(XElement rPr, string shading)
    {
        // Handle removal
        if (shading.Equals("none", StringComparison.OrdinalIgnoreCase) || 
            shading.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            rPr.Element(Namespaces.W + "shd")?.Remove();
            return;
        }

        // Normalize color - remove # prefix if present
        var colorValue = shading.TrimStart('#');

        // Validate hex color format (6 characters)
        if (colorValue.Length != 6 || !IsHexString(colorValue))
        {
            throw new InvalidCommandException(
                $"Invalid text_shading color '{shading}'. Use hex format: '#RRGGBB' or 'RRGGBB'");
        }

        // Solid fill shading element, in schema order
        var shdElem = OoxmlOrder.GetOrAdd(rPr, "shd", RPr);
        shdElem.SetAttributeValue(Namespaces.W + "val", "clear");
        shdElem.SetAttributeValue(Namespaces.W + "color", "auto");
        shdElem.SetAttributeValue(Namespaces.W + "fill", colorValue.ToUpperInvariant());
    }

    #endregion

    #region Helper Methods

    /// <summary>
    /// Gets or creates the w:pPr element for a paragraph.
    /// </summary>
    private static XElement GetOrCreateParagraphProperties(XElement paragraph)
    {
        var pPr = paragraph.Element(Namespaces.W + "pPr");
        if (pPr == null)
        {
            pPr = new XElement(Namespaces.W + "pPr");
            paragraph.AddFirst(pPr);
        }
        return pPr;
    }

    /// <summary>
    /// Gets or creates the w:rPr element for a run.
    /// </summary>
    private static XElement GetOrCreateRunProperties(XElement run)
    {
        var rPr = run.Element(Namespaces.W + "rPr");
        if (rPr == null)
        {
            rPr = new XElement(Namespaces.W + "rPr");
            run.AddFirst(rPr);
        }
        return rPr;
    }

    /// <summary>
    /// Converts points to twips (1 point = 20 twips).
    /// </summary>
    private static int TwipsFromPoints(double points) => (int)Math.Round(points * WordUnits.TwipsPerPoint);

    /// <summary>
    /// Checks if a string is valid hexadecimal.
    /// </summary>
    private static bool IsHexString(string str)
    {
        return str.All(c => (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F') || (c >= 'a' && c <= 'f'));
    }

    /// <summary>
    /// Builds a human-readable details string for formatting changes.
    /// </summary>
    private static string BuildFormattingDetails(Command command)
    {
        var parts = new List<string>();

        if (command.Style != null)
            parts.Add($"style={command.Style}");
        if (command.Alignment != null)
            parts.Add($"align={command.Alignment}");
        if (command.Indent != null)
            parts.Add("indent applied");
        if (command.Spacing != null)
            parts.Add("spacing applied");
        if (command.WidowControl.HasValue)
            parts.Add(command.WidowControl.Value ? "widow control on" : "widow control off");
        if (command.Tabs != null)
            parts.Add("tabs applied");
        if (command.ParagraphBorders != null)
            parts.Add("borders applied");
        if (command.ParagraphShading != null)
            parts.Add("shading applied");
        if (command.KeepWithNext.HasValue)
            parts.Add(command.KeepWithNext.Value ? "keep-with-next" : "no-keep-with-next");
        if (command.KeepLinesTogether.HasValue)
            parts.Add(command.KeepLinesTogether.Value ? "keep-lines" : "no-keep-lines");
        if (command.ContextualSpacing.HasValue)
            parts.Add(command.ContextualSpacing.Value ? "contextual-spacing" : "no-contextual-spacing");
        if (command.PageBreakBefore.HasValue)
            parts.Add(command.PageBreakBefore.Value ? "page-break-before" : "no-page-break-before");
        if (command.Bold.HasValue)
            parts.Add(command.Bold.Value ? "bold" : "no-bold");
        if (command.Italic.HasValue)
            parts.Add(command.Italic.Value ? "italic" : "no-italic");
        if (command.Underline != null)
            parts.Add($"underline={command.Underline}");
        if (command.Strike.HasValue)
            parts.Add(command.Strike.Value ? "strike" : "no-strike");
        if (command.DoubleStrike.HasValue)
            parts.Add(command.DoubleStrike.Value ? "double-strike" : "no-double-strike");
        if (command.Subscript.HasValue)
            parts.Add(command.Subscript.Value ? "subscript" : "no-subscript");
        if (command.Superscript.HasValue)
            parts.Add(command.Superscript.Value ? "superscript" : "no-superscript");
        if (command.Color != null)
            parts.Add($"color={command.Color}");
        if (command.Highlight != null)
            parts.Add($"highlight={command.Highlight}");
        if (command.TextShading != null)
            parts.Add($"text_shading={command.TextShading}");
        if (command.FontSize.HasValue)
            parts.Add($"size={command.FontSize.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}pt");
        if (command.Font != null)
            parts.Add($"font={command.Font}");
        if (command.AllCaps.HasValue)
            parts.Add(command.AllCaps.Value ? "all-caps" : "no-all-caps");
        if (command.SmallCaps.HasValue)
            parts.Add(command.SmallCaps.Value ? "small-caps" : "no-small-caps");

        return $"Formatted: {string.Join(", ", parts)}";
    }

    #endregion
}

/// <summary>
/// Determines whether a toggle property (w:b, w:i, w:keepNext, ...) would be on for a run or
/// paragraph without its direct formatting, so that "false" can write an explicit w:val="0"
/// override only when one is needed. Each source (character style chain, paragraph style chain,
/// document defaults) is resolved independently, derived style first, following w:basedOn with a
/// cycle guard. Any source that turns the property on counts; an unnecessary w:val="0" is
/// harmless, while a missing one would leave the property visibly on.
/// </summary>
internal static class StyleToggleResolver
{
    public static bool IsRunPropertyInheritedOn(XDocument? styles, XElement paragraph, XElement run, string propertyName)
    {
        if (styles?.Root == null) return false;
        var characterStyle = run.Element(Namespaces.W + "rPr")?.Element(Namespaces.W + "rStyle")?.Attribute(Namespaces.W + "val")?.Value;
        var paragraphStyle = StyleDefaults.GetParagraphStyleId(paragraph, styles);
        return ChainValue(styles, characterStyle, "rPr", propertyName) == true
            || ChainValue(styles, paragraphStyle, "rPr", propertyName) == true
            || IsOn(styles.Root.Element(Namespaces.W + "docDefaults")?.Element(Namespaces.W + "rPrDefault")
                ?.Element(Namespaces.W + "rPr")?.Element(Namespaces.W + propertyName));
    }

    /// <summary>
    /// Whether the run's character style, the paragraph's style, or the document defaults underline the
    /// text (the nearest w:u in each chain has a value other than "none").
    /// </summary>
    public static bool IsUnderlineInherited(XDocument? styles, XElement paragraph, XElement run)
    {
        if (styles?.Root == null) return false;
        var characterStyle = run.Element(Namespaces.W + "rPr")?.Element(Namespaces.W + "rStyle")?.Attribute(Namespaces.W + "val")?.Value;
        return IsStyleUnderlined(styles, characterStyle)
            || IsStyleUnderlined(styles, StyleDefaults.GetParagraphStyleId(paragraph, styles))
            || Underlines(styles.Root.Element(Namespaces.W + "docDefaults")?.Element(Namespaces.W + "rPrDefault")
                ?.Element(Namespaces.W + "rPr")?.Element(Namespaces.W + "u"));
    }

    /// <summary>Whether style <paramref name="styleId"/> (following basedOn) underlines its text.</summary>
    public static bool IsStyleUnderlined(XDocument? styles, string? styleId)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (styles?.Root != null && styleId != null && visited.Add(styleId))
        {
            var style = styles.Root.Elements(Namespaces.W + "style")
                .FirstOrDefault(s => s.Attribute(Namespaces.W + "styleId")?.Value == styleId);
            if (style == null) return false;
            if (style.Element(Namespaces.W + "rPr")?.Element(Namespaces.W + "u") is { } underline)
                return Underlines(underline);
            styleId = style.Element(Namespaces.W + "basedOn")?.Attribute(Namespaces.W + "val")?.Value;
        }
        return false;
    }

    private static bool Underlines(XElement? underline) =>
        underline != null && underline.Attribute(Namespaces.W + "val")?.Value is not (null or "none");

    public static bool IsParagraphPropertyInheritedOn(XDocument? styles, XElement paragraph, string propertyName) =>
        IsStyleParagraphPropertyOn(styles, StyleDefaults.GetParagraphStyleId(paragraph, styles), propertyName);

    /// <summary>Whether paragraph style <paramref name="styleId"/> (following basedOn) or the document
    /// defaults turn the property on; a null style checks only the defaults.</summary>
    public static bool IsStyleParagraphPropertyOn(XDocument? styles, string? styleId, string propertyName)
    {
        if (styles?.Root == null) return false;
        return ChainValue(styles, styleId, "pPr", propertyName) == true
            || IsOn(styles.Root.Element(Namespaces.W + "docDefaults")?.Element(Namespaces.W + "pPrDefault")
                ?.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + propertyName));
    }

    /// <summary>First explicit value of the property along the basedOn chain, or null when unset.</summary>
    private static bool? ChainValue(XDocument styles, string? styleId, string container, string propertyName)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (styleId != null && visited.Add(styleId))
        {
            var style = styles.Root!.Elements(Namespaces.W + "style")
                .FirstOrDefault(s => s.Attribute(Namespaces.W + "styleId")?.Value == styleId);
            if (style == null) return null;
            var property = style.Element(Namespaces.W + container)?.Element(Namespaces.W + propertyName);
            if (property != null) return IsOn(property);
            styleId = style.Element(Namespaces.W + "basedOn")?.Attribute(Namespaces.W + "val")?.Value;
        }
        return null;
    }

    private static bool IsOn(XElement? property) =>
        property != null && StyleDefaults.IsOn(property.Attribute(Namespaces.W + "val")?.Value);
}
