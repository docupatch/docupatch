using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands;

/// <summary>
/// Handles section-level operations:
/// - Add section break (nextPage, continuous, evenPage, oddPage)
/// - Edit section properties (margins, orientation, columns, page size)
/// - Page numbering format
/// - Line numbering
/// - Page borders
/// 
/// Sections define page layout properties. Each section can have different:
/// - Page size and orientation
/// - Margins
/// - Headers/footers
/// - Columns
/// - Page/line numbering
/// </summary>
public class SectionCommands : ICommandHandler
{
    private readonly ILogger<SectionCommands> _logger;

    public SectionCommands(ILogger<SectionCommands> logger)
    {
        _logger = logger;
    }

    public void Execute(Command command, CommandContext context, CommandResult result)
    {
        var commandType = command.GetCommandType();

        switch (commandType)
        {
            case CommandType.AddSectionBreak:
                AddSectionBreak(command, context, result);
                break;
            case CommandType.EditSection:
                EditSection(command, context, result);
                break;
            default:
                throw new InvalidCommandException($"SectionCommands cannot handle: {commandType}");
        }
    }

    #region Section Break

    /// <summary>
    /// Adds a section break after a paragraph.
    /// Section breaks create new sections with potentially different properties.
    /// </summary>
    private void AddSectionBreak(Command command, CommandContext context, CommandResult result)
    {
        // Support both add_section_break and section_break shortcut
        var targetSpec = command.AddSectionBreak ?? command.SectionBreak;
        var targetId = context.ResolveTargetId(targetSpec!);
        var paragraph = context.GetTargetElement(targetId);
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;
        // Element type validation handled centrally in CommandExecutor.ValidateTargetElementType

        // Get break type: support both "type" and "break_type" properties
        // break_type takes precedence if both are set
        var breakType = command.BreakType ?? command.Type ?? "nextPage";
        ValidateSectionBreakType(breakType);
        breakType = breakType.ToLowerInvariant() switch
        {
            "nextpage" => "nextPage",
            "evenpage" => "evenPage",
            "oddpage" => "oddPage",
            _ => "continuous"
        };

        // w:type on a sectPr describes how THAT section starts (ECMA-376 §17.6.22). Breaking section S
        // after this paragraph yields S1 (ending here, with a new sectPr cloned from S, so it keeps S's
        // own start type and headers) and S2 (the rest, which keeps S's original sectPr). The requested
        // break type therefore belongs on the original sectPr, i.e. the section that follows the break.
        var existingSectPr = paragraph.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "sectPr");
        var followingSectPr = GetFollowingSectionProperties(context, paragraph);

        if (existingSectPr == null)
        {
            // Create new sectPr for the break, cloned from the section being split
            var newSectPr = new XElement(followingSectPr);
            var pPr = paragraph.Element(Namespaces.W + "pPr");
            if (pPr == null)
            {
                pPr = new XElement(Namespaces.W + "pPr");
                paragraph.AddFirst(pPr);
            }
            OoxmlOrder.Insert(pPr, newSectPr, OoxmlOrder.ParagraphProperties);
        }

        // The following section's sectPr may live in a later (protected) section-ending paragraph;
        // changing its start type there is the intended effect of this command.
        ModifySectionProperties(context, followingSectPr, () =>
            OoxmlOrder.GetOrAdd(followingSectPr, "type", OoxmlOrder.SectionProperties)
                .SetAttributeValue(Namespaces.W + "val", breakType));

        context.Writer.MarkDirty(context.Structure, "document");

        result.ModifiedId = paraId;
        result.Details = existingSectPr == null
            ? $"Added {breakType} section break after {paraId}"
            : $"Paragraph {paraId} already ends a section; set the following section to start with a {breakType} break";
        _logger.LogDebug("Added section break type={Type} after {ParaId}", breakType, paraId);
    }

    /// <summary>
    /// Applies a change to a sectPr. When the sectPr belongs to a section-ending paragraph that is not a
    /// target of this batch, the paragraph's safety fingerprint is re-baselined after the intended change,
    /// but only if the paragraph was otherwise untouched, so unrelated modifications are still detected.
    /// </summary>
    internal static void ModifySectionProperties(CommandContext context, XElement sectPr, Action change)
    {
        var owner = sectPr.Ancestors(Namespaces.W + "p").FirstOrDefault();
        var ownerId = owner?.Attribute(Namespaces.W14 + "paraId")?.Value;
        var guard = new SafetyGuard(Microsoft.Extensions.Logging.Abstractions.NullLogger<SafetyGuard>.Instance);
        var rebaseline = ownerId != null &&
            context.Session.Fingerprints.TryGetValue(ownerId, out var stored) &&
            stored == guard.ComputeFingerprint(owner!);
        change();
        if (rebaseline)
            context.Session.Fingerprints[ownerId!] = guard.ComputeFingerprint(owner!);
    }

    /// <summary>
    /// Validates the section break type.
    /// </summary>
    private static void ValidateSectionBreakType(string type)
    {
        var validTypes = new[] { "nextpage", "continuous", "evenpage", "oddpage" };
        if (!validTypes.Contains(type.ToLowerInvariant()))
        {
            throw new InvalidCommandException(
                $"Invalid section break type: '{type}'. Valid types: nextPage, continuous, evenPage, oddPage");
        }
    }

    /// <summary>
    /// Gets the sectPr of the section that will follow a break placed after <paramref name="paragraph"/>:
    /// the next section-ending paragraph's sectPr, or the body's final sectPr (created with defaults
    /// when the document has none, so the break type has somewhere to live).
    /// </summary>
    private XElement GetFollowingSectionProperties(CommandContext context, XElement paragraph)
    {
        var body = context.Reader.GetBody(context.Structure);
        // Same rule as explore's section numbering: body-level paragraphs, including those inside
        // block-level content controls or custom XML; never table cells, text boxes, or other parts.
        if (!SectionBreaks.IsBodyBlock(paragraph))
            throw new InvalidCommandException("Section breaks require a paragraph at block level of the main document body (not in a table, text box, header, or note)");
        var sectPr = SectionBreaks.BreakParagraphs(body)
            .Where(p => p.IsAfter(paragraph))
            .Select(p => p.Element(Namespaces.W + "pPr")!.Element(Namespaces.W + "sectPr"))
            .FirstOrDefault() ?? body.Element(Namespaces.W + "sectPr");

        if (sectPr != null)
            return sectPr;

        sectPr = CreateDefaultSectionProperties();
        body.Add(sectPr);
        return sectPr;
    }

    /// <summary>
    /// Creates default section properties for Letter size paper.
    /// </summary>
    private static XElement CreateDefaultSectionProperties()
    {
        return new XElement(Namespaces.W + "sectPr",
            new XElement(Namespaces.W + "pgSz",
                new XAttribute(Namespaces.W + "w", "12240"),  // 8.5 inches in twips
                new XAttribute(Namespaces.W + "h", "15840")), // 11 inches in twips
            new XElement(Namespaces.W + "pgMar",
                new XAttribute(Namespaces.W + "top", "1440"),    // 1 inch
                new XAttribute(Namespaces.W + "right", "1440"),
                new XAttribute(Namespaces.W + "bottom", "1440"),
                new XAttribute(Namespaces.W + "left", "1440"),
                new XAttribute(Namespaces.W + "header", "720"),
                new XAttribute(Namespaces.W + "footer", "720"),
                new XAttribute(Namespaces.W + "gutter", "0")));
    }

    #endregion

    #region Edit Section

    /// <summary>
    /// Edits section properties for a specific section.
    /// The target is the paragraph containing the sectPr, or "document" for the final section.
    /// </summary>
    private void EditSection(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.EditSection!);

        XElement sectPr;
        string targetDescription;

        if (targetId.Equals("document", StringComparison.OrdinalIgnoreCase))
        {
            // Edit the document's final section properties
            var body = context.Reader.GetBody(context.Structure);
            sectPr = body.Element(Namespaces.W + "sectPr")
                ?? throw new InvalidCommandException("Document has no section properties");
            targetDescription = "document";
        }
        else
        {
            // Edit section properties in a specific paragraph
            var paragraph = context.GetTargetElement(targetId);
            var pPr = paragraph.Element(Namespaces.W + "pPr");
            sectPr = pPr?.Element(Namespaces.W + "sectPr")
                ?? throw new InvalidCommandException(
                    $"Paragraph {targetId} does not contain section properties",
                    "Section properties are only in paragraphs that end a section (have a section break)");
            targetDescription = targetId;
        }

        // Apply modifications
        var changes = new List<string>();

        // Margins
        if (command.Margins != null)
        {
            ApplyMargins(sectPr, command.Margins);
            changes.Add("margins");
        }

        // Orientation
        if (!string.IsNullOrEmpty(command.Orientation))
        {
            ApplyOrientation(sectPr, command.Orientation);
            changes.Add("orientation");
        }

        // Columns
        if (command.Columns.HasValue)
        {
            ApplyColumns(sectPr, command.Columns.Value);
            changes.Add($"columns={command.Columns.Value}");
        }

        // Page size (from command.Width and command.Height if provided)
        if (!string.IsNullOrEmpty(command.Width) || !string.IsNullOrEmpty(command.Height))
        {
            ApplyPageSize(sectPr, command.Width, command.Height);
            changes.Add("page size");
        }

        // Page numbering
        if (command.PageNumbers != null)
        {
            ApplyPageNumbers(sectPr, command.PageNumbers);
            changes.Add("page numbering");
        }

        // Line numbering
        if (command.LineNumbers != null)
        {
            ApplyLineNumbers(sectPr, command.LineNumbers);
            changes.Add("line numbering");
        }

        // Page borders
        if (command.PageBorders != null)
        {
            ApplyPageBorders(sectPr, command.PageBorders);
            changes.Add("page borders");
        }

        context.Writer.MarkDirty(context.Structure, "document");

        result.ModifiedId = targetId;
        result.Details = $"Updated section {targetDescription}: {string.Join(", ", changes)}";
        _logger.LogDebug("Edited section {Target}: {Changes}", targetDescription, string.Join(", ", changes));
    }

    /// <summary>
    /// Applies margin settings to section properties.
    /// </summary>
    private void ApplyMargins(XElement sectPr, object marginsObj)
    {
        // Parse margins from JSON object before mutating anything
        var values = new List<(string Side, int Twips)>();
        if (marginsObj is System.Text.Json.JsonElement json)
        {
            CommandHelpers.RequireKnownKeys(json, "margins", "top", "bottom", "left", "right", "header", "footer", "gutter");
            foreach (var property in json.EnumerateObject())
            {
                var side = property.Name;
                // Top and bottom margins are signed (ST_SignedTwipsMeasure): a negative value lets text
                // overlap the header/footer.
                values.Add((side, ParseMarginValue(CommandHelpers.JsonText(property.Value), $"{side} margin",
                    allowNegative: side is "top" or "bottom")));
            }
        }

        var pgMar = sectPr.Element(Namespaces.W + "pgMar");
        if (pgMar == null)
        {
            // CT_PageMar requires all of its attributes; start from Word's defaults.
            pgMar = new XElement(Namespaces.W + "pgMar",
                new XAttribute(Namespaces.W + "top", "1440"), new XAttribute(Namespaces.W + "right", "1440"),
                new XAttribute(Namespaces.W + "bottom", "1440"), new XAttribute(Namespaces.W + "left", "1440"),
                new XAttribute(Namespaces.W + "header", "720"), new XAttribute(Namespaces.W + "footer", "720"),
                new XAttribute(Namespaces.W + "gutter", "0"));
            OoxmlOrder.Insert(sectPr, pgMar, OoxmlOrder.SectionProperties);
        }

        foreach (var (side, twips) in values)
            pgMar.SetAttributeValue(Namespaces.W + side, twips);
    }

    /// <summary>
    /// Applies page orientation (portrait or landscape).
    /// </summary>
    private void ApplyOrientation(XElement sectPr, string orientation)
    {
        var normalized = orientation.ToLowerInvariant();
        if (normalized != "portrait" && normalized != "landscape")
        {
            throw new InvalidCommandException(
                $"Invalid orientation: '{orientation}'. Valid values: portrait, landscape");
        }

        var pgSz = sectPr.Element(Namespaces.W + "pgSz");
        if (pgSz == null)
        {
            pgSz = new XElement(Namespaces.W + "pgSz",
                new XAttribute(Namespaces.W + "w", "12240"),
                new XAttribute(Namespaces.W + "h", "15840"));
            OoxmlOrder.Insert(sectPr, pgSz, OoxmlOrder.SectionProperties);
        }

        if (normalized == "landscape")
        {
            // Swap width and height, add orient attribute
            var w = pgSz.Attribute(Namespaces.W + "w")?.Value ?? "12240";
            var h = pgSz.Attribute(Namespaces.W + "h")?.Value ?? "15840";

            // Only swap if currently portrait (h > w)
            if (ParseStoredTwips(h) > ParseStoredTwips(w))
            {
                pgSz.SetAttributeValue(Namespaces.W + "w", h);
                pgSz.SetAttributeValue(Namespaces.W + "h", w);
            }
            pgSz.SetAttributeValue(Namespaces.W + "orient", "landscape");
        }
        else // portrait
        {
            var w = pgSz.Attribute(Namespaces.W + "w")?.Value ?? "12240";
            var h = pgSz.Attribute(Namespaces.W + "h")?.Value ?? "15840";

            // Only swap if currently landscape (w > h)
            if (ParseStoredTwips(w) > ParseStoredTwips(h))
            {
                pgSz.SetAttributeValue(Namespaces.W + "w", h);
                pgSz.SetAttributeValue(Namespaces.W + "h", w);
            }
            pgSz.Attribute(Namespaces.W + "orient")?.Remove();
        }
    }

    /// <summary>
    /// Applies column settings to section.
    /// </summary>
    private void ApplyColumns(XElement sectPr, int columnCount)
    {
        if (columnCount < 1 || columnCount > 10)
        {
            throw new InvalidCommandException(
                $"Invalid column count: {columnCount}. Must be between 1 and 10.");
        }

        var cols = OoxmlOrder.GetOrAdd(sectPr, "cols", OoxmlOrder.SectionProperties);

        cols.SetAttributeValue(Namespaces.W + "num", columnCount);

        // Add default space between columns if more than 1
        if (columnCount > 1)
        {
            cols.SetAttributeValue(Namespaces.W + "space", "720"); // 0.5 inch
        }
    }

    /// <summary>
    /// Applies page size settings.
    /// </summary>
    private void ApplyPageSize(XElement sectPr, string? width, string? height)
    {
        int? widthTwips = !string.IsNullOrEmpty(width) ? ParseSizeValue(width, "page width") : null;
        int? heightTwips = !string.IsNullOrEmpty(height) ? ParseSizeValue(height, "page height") : null;
        if (widthTwips <= 0 || heightTwips <= 0)
            throw new InvalidCommandException("Page width and height must be greater than zero");

        var pgSz = sectPr.Element(Namespaces.W + "pgSz");
        if (pgSz == null)
        {
            pgSz = new XElement(Namespaces.W + "pgSz",
                new XAttribute(Namespaces.W + "w", "12240"),
                new XAttribute(Namespaces.W + "h", "15840"));
            OoxmlOrder.Insert(sectPr, pgSz, OoxmlOrder.SectionProperties);
        }

        if (widthTwips.HasValue)
            pgSz.SetAttributeValue(Namespaces.W + "w", widthTwips.Value);

        if (heightTwips.HasValue)
            pgSz.SetAttributeValue(Namespaces.W + "h", heightTwips.Value);
    }

    /// <summary>
    /// Parses a margin value (e.g., "1in", "2.5cm") to twips.
    /// </summary>
    private static int ParseMarginValue(string? value, string propertyName, bool allowNegative = false)
    {
        return ParseSizeValue(value, propertyName, allowNegative);
    }

    /// <summary>
    /// Parses a size value with the shared length syntax (WordUnits.ParseTwips) and Word's section range.
    /// Invalid or out-of-range values are rejected.
    /// </summary>
    private static int ParseSizeValue(string? value, string propertyName = "size", bool allowNegative = false)
    {
        var twips = WordUnits.ParseTwips(value, propertyName, allowNegative: true);
        if ((twips < 0 && !allowNegative) || Math.Abs(twips) > 31680)
            throw new InvalidCommandException($"{propertyName} '{value}' is out of range",
                allowNegative
                    ? "Word supports values from -22 to 22 inches (±31680 twips)."
                    : "Word supports section sizes from 0 to 22 inches (31680 twips).");
        return twips;
    }

    /// <summary>Reads an existing twips attribute value, treating malformed values as zero.</summary>
    private static int ParseStoredTwips(string value) =>
        int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0;

    /// <summary>
    /// Applies page numbering settings to section.
    /// </summary>
    private void ApplyPageNumbers(XElement sectPr, object pageNumbersObj)
    {
        if (pageNumbersObj is System.Text.Json.JsonElement json)
        {
            // Check for false to remove
            if (json.ValueKind == System.Text.Json.JsonValueKind.False)
            {
                sectPr.Element(Namespaces.W + "pgNumType")?.Remove();
                return;
            }

            CommandHelpers.RequireKnownKeys(json, "page_numbers", "start", "format");

            string? formatValue = null;
            if (json.TryGetProperty("format", out var format))
            {
                formatValue = (format.ValueKind == System.Text.Json.JsonValueKind.String ? format.GetString() : null)?.ToLowerInvariant() switch
                {
                    "decimal" => "decimal",
                    "upperroman" => "upperRoman",
                    "lowerroman" => "lowerRoman",
                    "upperletter" => "upperLetter",
                    "lowerletter" => "lowerLetter",
                    _ => throw new InvalidCommandException($"Invalid page number format '{CommandHelpers.JsonText(format)}'",
                        "Use decimal, upperRoman, lowerRoman, upperLetter, or lowerLetter.")
                };
            }

            // CT_SectPr order: pgNumType follows pgMar/paperSrc/pgBorders/lnNumType and precedes cols.
            var pgNumType = OoxmlOrder.GetOrAdd(sectPr, "pgNumType", OoxmlOrder.SectionProperties);

            if (json.TryGetProperty("start", out var start))
                pgNumType.SetAttributeValue(Namespaces.W + "start", CommandHelpers.JsonInt(start, "page_numbers start"));

            if (formatValue != null)
                pgNumType.SetAttributeValue(Namespaces.W + "fmt", formatValue);
        }
    }

    /// <summary>
    /// Applies line numbering settings to section.
    /// </summary>
    private void ApplyLineNumbers(XElement sectPr, object lineNumbersObj)
    {
        if (lineNumbersObj is System.Text.Json.JsonElement json)
        {
            // Check for false to remove
            if (json.ValueKind == System.Text.Json.JsonValueKind.False)
            {
                sectPr.Element(Namespaces.W + "lnNumType")?.Remove();
                return;
            }

            CommandHelpers.RequireKnownKeys(json, "line_numbers", "count_by", "start", "restart", "distance");

            string? restartValue = null;
            if (json.TryGetProperty("restart", out var restart))
            {
                restartValue = (restart.ValueKind == System.Text.Json.JsonValueKind.String ? restart.GetString() : null)?.ToLowerInvariant() switch
                {
                    "continuous" => "continuous",
                    "newpage" => "newPage",
                    "newsection" => "newSection",
                    _ => throw new InvalidCommandException($"Invalid line number restart '{CommandHelpers.JsonText(restart)}'",
                        "Use continuous, newPage, or newSection.")
                };
            }
            int? distanceTwips = json.TryGetProperty("distance", out var distance)
                ? ParseSizeValue(CommandHelpers.JsonText(distance), "line number distance") : null;

            var lnNumType = OoxmlOrder.GetOrAdd(sectPr, "lnNumType", OoxmlOrder.SectionProperties);

            if (json.TryGetProperty("count_by", out var countBy))
                lnNumType.SetAttributeValue(Namespaces.W + "countBy", CommandHelpers.JsonInt(countBy, "line_numbers count_by"));

            if (json.TryGetProperty("start", out var start))
                lnNumType.SetAttributeValue(Namespaces.W + "start", CommandHelpers.JsonInt(start, "line_numbers start"));

            if (restartValue != null)
                lnNumType.SetAttributeValue(Namespaces.W + "restart", restartValue);

            if (distanceTwips.HasValue)
                lnNumType.SetAttributeValue(Namespaces.W + "distance", distanceTwips.Value);
        }
    }

    /// <summary>
    /// Applies page border settings to section.
    /// </summary>
    private void ApplyPageBorders(XElement sectPr, object pageBordersObj)
    {
        if (pageBordersObj is System.Text.Json.JsonElement json)
        {
            // Check for false to remove
            if (json.ValueKind == System.Text.Json.JsonValueKind.False)
            {
                sectPr.Element(Namespaces.W + "pgBorders")?.Remove();
                return;
            }

            CommandHelpers.RequireKnownKeys(json, "page_borders", "style", "color", "width", "offset", "sides");
            var hasSides = json.TryGetProperty("sides", out var sides);
            if (hasSides)
            {
                CommandHelpers.RequireKnownKeys(sides, "page_borders sides", "top", "left", "bottom", "right");
                foreach (var side in sides.EnumerateObject())
                    CommandHelpers.RequireKnownKeys(side.Value, $"page_borders {side.Name} side", "style", "color", "width", "offset");
            }

            // Get common properties
            var style = "single";
            var color = "auto";
            var sz = 4; // Default size in eighths of a point
            var space = 24; // Default space in points

            if (json.TryGetProperty("style", out var styleEl))
                style = ParseBorderStyle(styleEl);
            if (json.TryGetProperty("color", out var colorEl))
                color = ParseBorderColor(colorEl);
            if (json.TryGetProperty("width", out var widthEl))
                sz = ParseBorderWidth(CommandHelpers.JsonText(widthEl));
            if (json.TryGetProperty("offset", out var offsetEl))
                space = ParseSizeValue(CommandHelpers.JsonText(offsetEl), "border offset") / 20; // Convert twips to points

            // Build every side first so an invalid value leaves any existing borders intact
            var borderEls = CreatePageBorders(hasSides ? sides : null, style, color, sz, space);

            var pgBorders = sectPr.Element(Namespaces.W + "pgBorders");
            if (pgBorders == null)
            {
                pgBorders = OoxmlOrder.GetOrAdd(sectPr, "pgBorders", OoxmlOrder.SectionProperties);
            }
            else
            {
                pgBorders.RemoveAll();
            }

            pgBorders.Add(borderEls);
        }
    }

    /// <summary>
    /// Creates the four page border elements, applying any per-side settings over the defaults.
    /// </summary>
    private static List<XElement> CreatePageBorders(System.Text.Json.JsonElement? sides,
        string defaultStyle, string defaultColor, int defaultSz, int defaultSpace)
    {
        var borders = new List<XElement>();
        foreach (var side in new[] { "top", "left", "bottom", "right" })
        {
            var style = defaultStyle;
            var color = defaultColor;
            var sz = defaultSz;
            var space = defaultSpace;

            if (sides?.TryGetProperty(side, out var sideEl) == true)
            {
                if (sideEl.TryGetProperty("style", out var s)) style = ParseBorderStyle(s);
                if (sideEl.TryGetProperty("color", out var c)) color = ParseBorderColor(c);
                if (sideEl.TryGetProperty("width", out var w)) sz = ParseBorderWidth(CommandHelpers.JsonText(w));
                if (sideEl.TryGetProperty("offset", out var o)) space = ParseSizeValue(CommandHelpers.JsonText(o), "border offset") / 20;
            }

            borders.Add(CreateBorderElement(side, style, color, sz, space));
        }
        return borders;
    }

    private static string ParseBorderStyle(System.Text.Json.JsonElement value) =>
        CommandHelpers.NormalizeBorderStyle(CommandHelpers.JsonText(value) ?? "");

    private static string ParseBorderColor(System.Text.Json.JsonElement value) =>
        CommandHelpers.NormalizeColor(CommandHelpers.JsonText(value) ?? "");

    /// <summary>
    /// Creates a border element for a specific side.
    /// </summary>
    private static XElement CreateBorderElement(string side, string style, string color, int sz, int space)
    {
        return new XElement(Namespaces.W + side,
            new XAttribute(Namespaces.W + "val", style),
            new XAttribute(Namespaces.W + "sz", sz),
            new XAttribute(Namespaces.W + "space", space),
            new XAttribute(Namespaces.W + "color", color));
    }

    /// <summary>
    /// Parses border width to eighths of a point.
    /// </summary>
    private static int ParseBorderWidth(string? value)
    {
        var text = value?.Trim().ToLowerInvariant() ?? "";
        var factor = 1.0; // Assume raw eighths of a point
        if (text.EndsWith("pt", StringComparison.Ordinal)) { factor = 8; text = text[..^2]; } // 8 eighths per point
        else if (text.EndsWith("in", StringComparison.Ordinal)) { factor = 576; text = text[..^2]; } // 72 points * 8 eighths per inch

        if (text.Length == 0 || !WordUnits.TryParseNumber(text, out var number) || number < 0)
            throw new InvalidCommandException($"Invalid border width '{value}'",
                "Use points such as '0.5pt' or a whole number of eighths of a point.");
        var eighths = Math.Round(number * factor, MidpointRounding.AwayFromZero);
        if (eighths > 255)
            throw new InvalidCommandException($"Border width '{value}' is out of range");
        return (int)eighths;
    }

    #endregion
}
