using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands.Style;

/// <summary>
/// Handles paragraph style application operations:
/// - change_style: Batch change paragraphs from one style to another
/// - convert: Convert a single paragraph to a different style
/// - match_style: Copy style from one paragraph to another (Format Painter)
/// - clear_direct_formatting: Remove direct formatting overrides
/// - normalize_style: Remove direct formatting from all paragraphs with a specific style
/// </summary>
public class StyleApplicationCommands
{
    private readonly ILogger<StyleApplicationCommands> _logger;

    public StyleApplicationCommands(ILogger<StyleApplicationCommands> logger)
    {
        _logger = logger;
    }

    public void Execute(Command command, CommandContext context, CommandResult result)
    {
        var commandType = command.GetCommandType();

        switch (commandType)
        {
            case CommandType.ChangeStyle:
                ChangeStyleBatch(command, context, result);
                break;
            case CommandType.ConvertStyle:
                ConvertParagraphStyle(command, context, result);
                break;
            case CommandType.MatchStyle:
                MatchStyle(command, context, result);
                break;
            case CommandType.ClearDirectFormatting:
                ClearDirectFormatting(command, context, result);
                break;
            case CommandType.NormalizeStyle:
                NormalizeStyle(command, context, result);
                break;
            default:
                throw new InvalidCommandException($"StyleApplicationCommands cannot handle: {commandType}");
        }
    }

    /// <summary>
    /// Batch changes all paragraphs from one style to another.
    /// Useful for fixing documents where content was created with wrong style.
    /// </summary>
    public void ChangeStyleBatch(Command command, CommandContext context, CommandResult result)
    {
        var fromStyle = command.ChangeStyle!;
        // Note: "to" in JSON maps to command.To (not ToStyle, which would be "to_style" due to snake_case naming)
        var toStyle = command.To;

        if (string.IsNullOrEmpty(toStyle))
        {
            throw new InvalidCommandException(
                "change_style requires 'to' parameter",
                "Example: {\"change_style\": \"Normal\", \"to\": \"Text\"}");
        }

        _logger.LogDebug("[STAGE] StyleCommands.ChangeStyleBatch: from={From}, to={To}", fromStyle, toStyle);

        // Validate the target exists, including the default style (whose ID is "Normal" only in
        // English templates), and write its canonical style ID.
        var styles = context.Structure.Styles;
        toStyle = ResolveTargetParagraphStyle(styles, toStyle);
        var defaultStyleId = StyleDefaults.GetDefaultParagraphStyleId(styles);

        // The source is matched by style ID, also when given as a display name. An ID the document does not
        // define is still accepted while content references it, so stray references can be moved to a real
        // style; anything else is a typo and an error, not "0 paragraphs changed".
        if (string.IsNullOrEmpty(fromStyle))
        {
            // "" selects paragraphs in the default style, as an omitted pStyle does.
        }
        else if (styles != null && StyleHelpers.FindStyleByIdOrName(styles, fromStyle) is { } sourceStyle)
        {
            fromStyle = sourceStyle.Attribute(Namespaces.W + "styleId")?.Value ?? fromStyle;
        }
        else if (!context.Structure.ContentParts().Any(part => part.Content.Descendants(Namespaces.W + "pStyle")
                     .Any(p => string.Equals(p.Attribute(Namespaces.W + "val")?.Value, fromStyle, StringComparison.OrdinalIgnoreCase))))
        {
            throw new StyleNotFoundException(fromStyle,
                styles != null ? StyleHelpers.GetAvailableParagraphStyleIds(styles) : null, "Source style");
        }

        // Find all paragraphs with the source style
        var changedCount = 0;
        var changedIds = new List<string>();

        if (command.InTable != null)
        {
            ChangeStyleInTables(command.InTable, fromStyle, toStyle, defaultStyleId, context, result);
            return;
        }

        // Process main document body
        var body = context.Reader.GetBody(context.Structure);
        changedCount += ChangeStyleInContainer(body, fromStyle, toStyle, changedIds, defaultStyleId);

        // Process header/footer parts
        foreach (var part in context.Structure.HeaderFooterParts.Values)
        {
            if (part.Content.Root != null)
            {
                changedCount += ChangeStyleInContainer(part.Content.Root, fromStyle, toStyle, changedIds, defaultStyleId);
            }
        }

        // Footnotes, endnotes, and comments: only paragraphs that name the style. Their unstyled
        // paragraphs (note separators, for instance) are not "the default style" the caller means.
        var changedNoteParts = new List<string>();
        foreach (var (partName, content) in context.Structure.ContentParts()
                     .Where(part => part.Part is "footnotes" or "endnotes" or "comments"))
        {
            if (content.Root == null || string.IsNullOrEmpty(fromStyle)) continue;
            var changedHere = ChangeStyleInContainer(content.Root, fromStyle, toStyle, changedIds, defaultStyleId, explicitOnly: true);
            if (changedHere > 0) changedNoteParts.Add(partName);
            changedCount += changedHere;
        }

        if (changedCount == 0)
        {
            result.Details = $"No paragraphs found with style '{fromStyle}'";
        }
        else
        {
            context.Structure.DirtyParts.Add("document");
            foreach (var part in context.Structure.HeaderFooterParts.Values)
            {
                context.Structure.DirtyParts.Add($"{part.PartType}:{part.RId}");
            }
            foreach (var partName in changedNoteParts)
                context.Structure.DirtyParts.Add(partName);

            result.Details = $"Changed {changedCount} paragraph(s) from '{fromStyle}' to '{toStyle}'";
            _logger.LogInformation("[STAGE] StyleCommands.ChangeStyleBatch: changed {Count} paragraphs", changedCount);
        }
    }

    /// <summary>
    /// change_style limited by in_table: only paragraphs (in the source style) of the tables containing the
    /// given row or cell-paragraph IDs change, including paragraphs of tables nested in them.
    /// </summary>
    private void ChangeStyleInTables(IReadOnlyList<string> tableIds, string fromStyle, string toStyle, string defaultStyleId,
        CommandContext context, CommandResult result)
    {
        var tables = new List<XElement>();
        foreach (var id in tableIds)
        {
            var targetId = context.ResolveTargetId(id);
            var element = context.GetTargetElement(targetId);
            var table = Table.TableHelpers.FindTable(element)
                ?? throw new InvalidCommandException($"in_table names {targetId}, which is not in a table",
                    "Give the ID of any row, or of a paragraph in any cell, of each table to change.");
            if (!tables.Contains(table)) tables.Add(table);
        }
        // A table nested in another selected table is already covered by it.
        tables.RemoveAll(table => table.Ancestors(Namespaces.W + "tbl").Any(tables.Contains));

        var changedIds = new List<string>();
        var changedCount = 0;
        foreach (var table in tables)
        {
            var changedHere = ChangeStyleInContainer(table, fromStyle, toStyle, changedIds, defaultStyleId);
            if (changedHere > 0)
                context.Structure.DirtyParts.Add(context.GetPartNameForElement(table.Descendants(Namespaces.W + "tr").First()));
            changedCount += changedHere;
        }

        var where = tables.Count == 1 ? "1 table" : $"{tables.Count} tables";
        result.Details = changedCount == 0
            ? $"No paragraphs found with style '{fromStyle}' in {where}"
            : $"Changed {changedCount} paragraph(s) from '{fromStyle}' to '{toStyle}' in {where}";
        _logger.LogInformation("[STAGE] StyleCommands.ChangeStyleBatch: changed {Count} paragraphs in {Tables} tables",
            changedCount, tables.Count);
    }

    public int ChangeStyleInContainer(XElement container, string fromStyle, string toStyle, List<string> changedIds,
        string defaultStyleId = StyleDefaults.FallbackParagraphStyleId, bool explicitOnly = false)
    {
        var count = 0;

        foreach (var paragraph in container.Descendants(Namespaces.W + "p"))
        {
            var pPr = paragraph.Element(Namespaces.W + "pPr");
            var currentStyle = pPr?.Element(Namespaces.W + "pStyle")?.Attribute(Namespaces.W + "val")?.Value;

            // Match condition: either explicit style matches OR (no style and looking for the default style/empty)
            bool matches = false;
            if (string.Equals(currentStyle, fromStyle, StringComparison.OrdinalIgnoreCase))
            {
                matches = true;
            }
            else if (!explicitOnly && currentStyle == null && (fromStyle.Equals(defaultStyleId, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(fromStyle)))
            {
                // Paragraphs without explicit pStyle use the document's default paragraph style
                matches = true;
            }

            if (matches)
            {
                // Create pPr if needed
                if (pPr == null)
                {
                    pPr = new XElement(Namespaces.W + "pPr");
                    paragraph.AddFirst(pPr);
                }

                // Update or add pStyle
                var pStyleElement = pPr.Element(Namespaces.W + "pStyle");
                if (pStyleElement != null)
                {
                    pStyleElement.SetAttributeValue(Namespaces.W + "val", toStyle);
                }
                else
                {
                    pPr.AddFirst(new XElement(Namespaces.W + "pStyle",
                        new XAttribute(Namespaces.W + "val", toStyle)));
                }

                var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value;
                if (paraId != null)
                {
                    changedIds.Add(paraId);
                }
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Converts a single paragraph to a different style (in-place style change).
    /// Example: {"convert": "A1B2C3D4", "to": "Heading1"}
    /// </summary>
    public void ConvertParagraphStyle(Command command, CommandContext context, CommandResult result)
    {
        if (command.ConvertIds is { Length: > 1 } ids)
        {
            ConvertParagraphStyles(ids, command.To, context, result);
            return;
        }

        var targetId = context.ResolveTargetId(command.Convert);
        var toStyle = command.To;

        if (string.IsNullOrEmpty(toStyle))
        {
            throw new InvalidCommandException(
                "convert requires 'to' parameter with target style name",
                "Example: {\"convert\": \"A1B2C3D4\", \"to\": \"Heading1\"}");
        }

        _logger.LogDebug("[STAGE] StyleCommands.ConvertParagraphStyle: target={Target}, to={ToStyle}", targetId, toStyle);

        // Get the paragraph
        var element = context.GetTargetElement(targetId);

        if (element.Name.LocalName != "p")
        {
            throw new InvalidCommandException(
                $"Element {targetId} is not a paragraph",
                "The convert command only works on paragraphs");
        }

        // Validate target style exists (the default style too) and use its canonical ID
        var styles = context.Structure.Styles;
        toStyle = ResolveTargetParagraphStyle(styles, toStyle);

        // Get current style for logging and diff display
        var pPr = element.Element(Namespaces.W + "pPr");
        var currentStyle = StyleDefaults.GetParagraphStyleId(element, styles);

        // Track style change for diff display
        result.BeforeStyle = currentStyle;
        result.AfterStyle = toStyle;
        result.ChangeType = Models.ChangeType.StyleChanged;
        result.ElementType = "paragraph";

        // Create pPr if needed
        if (pPr == null)
        {
            pPr = new XElement(Namespaces.W + "pPr");
            element.AddFirst(pPr);
        }

        // Update or add pStyle
        var pStyleElement = pPr.Element(Namespaces.W + "pStyle");
        if (pStyleElement != null)
        {
            pStyleElement.SetAttributeValue(Namespaces.W + "val", toStyle);
        }
        else
        {
            pPr.AddFirst(new XElement(Namespaces.W + "pStyle",
                new XAttribute(Namespaces.W + "val", toStyle)));
        }

        context.Structure.DirtyParts.Add("document");

        result.ModifiedId = targetId;
        result.Details = $"Converted paragraph {targetId} from '{currentStyle}' to '{toStyle}'";
        _logger.LogInformation("[STAGE] StyleCommands.ConvertParagraphStyle: converted {Id} from {From} to {To}", 
            targetId, currentStyle, toStyle);
    }

    /// <summary>
    /// convert given a list of paragraph IDs: every paragraph gets the style. All IDs are checked before any
    /// paragraph changes.
    /// Example: {"convert": ["A1B2C3D4", "E5F6A7B8"], "to": "TableText"}
    /// </summary>
    private void ConvertParagraphStyles(IReadOnlyList<string> ids, string? toStyle, CommandContext context, CommandResult result)
    {
        if (string.IsNullOrEmpty(toStyle))
            throw new InvalidCommandException(
                "convert requires 'to' parameter with target style name",
                "Example: {\"convert\": [\"A1B2C3D4\", \"E5F6A7B8\"], \"to\": \"TableText\"}");

        var paragraphs = new List<(string Id, XElement Paragraph)>();
        foreach (var id in ids)
        {
            var targetId = context.ResolveTargetId(id);
            var element = context.GetTargetElement(targetId);
            if (element.Name.LocalName != "p")
                throw new InvalidCommandException(
                    $"Element {targetId} is not a paragraph",
                    "The convert command only works on paragraphs; for table cells, use the paragraph IDs from explore(view=\"tables\").");
            if (paragraphs.All(p => p.Paragraph != element))
                paragraphs.Add((targetId, element));
        }

        var styles = context.Structure.Styles;
        toStyle = ResolveTargetParagraphStyle(styles, toStyle);

        var changed = 0;
        foreach (var (_, paragraph) in paragraphs)
        {
            if (string.Equals(StyleDefaults.GetParagraphStyleId(paragraph, styles), toStyle, StringComparison.OrdinalIgnoreCase)
                && paragraph.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "pStyle") != null)
                continue;
            Table.TableHelpers.SetParagraphStyle(paragraph, toStyle);
            context.Structure.DirtyParts.Add(context.GetPartNameForElement(paragraph));
            changed++;
        }
        context.Structure.DirtyParts.Add("document");

        result.ModifiedId = paragraphs[0].Id;
        result.AfterStyle = toStyle;
        result.ElementType = "paragraph";
        result.Details = $"Converted {changed} of {paragraphs.Count} paragraph(s) to '{toStyle}'" +
            (changed < paragraphs.Count ? $" ({paragraphs.Count - changed} already had it)" : "");
        _logger.LogInformation("[STAGE] StyleCommands.ConvertParagraphStyle: converted {Count} paragraphs to {To}", changed, toStyle);
    }

    /// <summary>
    /// Copies the paragraph style from one paragraph to another (Format Painter).
    /// Example: {"match_style": "TARGET_ID", "from": "SOURCE_ID"}
    /// </summary>
    public void MatchStyle(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.MatchStyle);
        var sourceId = command.From;

        if (string.IsNullOrEmpty(sourceId))
        {
            throw new InvalidCommandException(
                "match_style requires 'from' parameter with source paragraph ID",
                "Example: {\"match_style\": \"TARGET_ID\", \"from\": \"SOURCE_ID\"}");
        }

        var resolvedSourceId = context.ResolveTargetId(sourceId);

        _logger.LogDebug("[STAGE] StyleCommands.MatchStyle: target={Target}, source={Source}", targetId, resolvedSourceId);

        // Get both paragraphs
        var targetElement = context.GetTargetElement(targetId);
        var sourceElement = context.GetTargetElement(resolvedSourceId);

        if (targetElement.Name.LocalName != "p")
        {
            throw new InvalidCommandException(
                $"Target element {targetId} is not a paragraph",
                "The match_style command only works on paragraphs");
        }

        if (sourceElement.Name.LocalName != "p")
        {
            throw new InvalidCommandException(
                $"Source element {resolvedSourceId} is not a paragraph",
                "The match_style command only works on paragraphs");
        }

        // Get source style
        var sourceStyleId = StyleDefaults.GetParagraphStyleId(sourceElement, context.Structure.Styles);

        // Get target's current style for logging
        var targetPPr = targetElement.Element(Namespaces.W + "pPr");
        var targetCurrentStyle = StyleDefaults.GetParagraphStyleId(targetElement, context.Structure.Styles);

        // Track style change for diff display
        result.BeforeStyle = targetCurrentStyle;
        result.AfterStyle = sourceStyleId;
        result.ChangeType = Models.ChangeType.StyleChanged;
        result.ElementType = "paragraph";

        if (sourceStyleId == targetCurrentStyle)
        {
            result.ModifiedId = targetId;
            result.Details = $"Paragraph {targetId} already has style '{sourceStyleId}'";
            return;
        }

        // Create pPr if needed
        if (targetPPr == null)
        {
            targetPPr = new XElement(Namespaces.W + "pPr");
            targetElement.AddFirst(targetPPr);
        }

        // Update or add pStyle
        var pStyleElement = targetPPr.Element(Namespaces.W + "pStyle");
        if (pStyleElement != null)
        {
            pStyleElement.SetAttributeValue(Namespaces.W + "val", sourceStyleId);
        }
        else
        {
            targetPPr.AddFirst(new XElement(Namespaces.W + "pStyle",
                new XAttribute(Namespaces.W + "val", sourceStyleId)));
        }

        context.Structure.DirtyParts.Add("document");

        result.ModifiedId = targetId;
        result.Details = $"Copied style '{sourceStyleId}' from {resolvedSourceId} to {targetId} (was '{targetCurrentStyle}')";
        _logger.LogInformation("[STAGE] StyleCommands.MatchStyle: copied style '{Style}' from {Source} to {Target}", 
            sourceStyleId, resolvedSourceId, targetId);
    }

    /// <summary>
    /// Clears direct paragraph formatting from a paragraph or all paragraphs.
    /// Direct formatting overrides the paragraph style. This removes those overrides.
    /// Does NOT remove: pStyle (style reference), numPr (list membership), sectPr, framePr, bidi, divId,
    /// cnfStyle, textDirection, pPrChange, and tracked-change marks in the paragraph-mark rPr.
    /// REMOVES: jc, spacing, ind, shading, borders, tabs, paragraph-mark run formatting, etc.
    /// </summary>
    public void ClearDirectFormatting(Command command, CommandContext context, CommandResult result)
    {
        var target = command.ClearDirectFormatting!;
        var isPreview = command.Preview == true;
        // Optional: only clear paragraphs with this style (ID or display name; paragraphs carry the ID)
        var filterStyle = command.Style;
        if (filterStyle != null && context.Structure.Styles != null
            && StyleHelpers.FindStyleByIdOrName(context.Structure.Styles, filterStyle) is { } filterStyleElement)
            filterStyle = filterStyleElement.Attribute(Namespaces.W + "styleId")?.Value ?? filterStyle;

        _logger.LogDebug("[STAGE] StyleCommands.ClearDirectFormatting: target={Target}, preview={Preview}, style={Style}", 
            target, isPreview, filterStyle ?? "any");

        var clearedCount = 0;
        var clearedIds = new List<string>();

        if (target.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            // Clear all paragraphs (optionally filtered by style)
            var body = context.Structure.Document?.Root?.Element(Namespaces.W + "body");
            if (body == null)
            {
                result.Details = "Document body not found.";
                return;
            }

            foreach (var para in body.Descendants(Namespaces.W + "p"))
            {
                var paraId = para.Attribute(Namespaces.W14 + "paraId")?.Value;
                if (paraId == null) continue;

                // Check style filter
                if (filterStyle != null)
                {
                    var currentStyle = StyleDefaults.GetParagraphStyleId(para, context.Structure.Styles);
                    if (!currentStyle.Equals(filterStyle, StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                if (ClearParagraphDirectFormatting(para, isPreview))
                {
                    clearedCount++;
                    if (clearedIds.Count < 10) clearedIds.Add(paraId);
                }
            }
        }
        else
        {
            // Clear single paragraph
            var targetId = context.ResolveTargetId(target);
            var targetElement = context.GetTargetElement(targetId);

            if (targetElement.Name.LocalName != "p")
            {
                throw new InvalidCommandException($"Element {targetId} is not a paragraph");
            }

            if (ClearParagraphDirectFormatting(targetElement, isPreview))
            {
                clearedCount = 1;
                clearedIds.Add(targetId);
            }
        }

        if (isPreview)
        {
            if (clearedCount == 0)
            {
                result.Details = "PREVIEW: No paragraphs with direct formatting found.";
            }
            else
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"PREVIEW: Would clear direct formatting from {clearedCount} paragraph(s):");
                foreach (var id in clearedIds)
                {
                    sb.AppendLine($"  • {id}");
                }
                if (clearedCount > clearedIds.Count)
                {
                    sb.AppendLine($"  ... and {clearedCount - clearedIds.Count} more");
                }
                sb.AppendLine();
                sb.AppendLine("Run without preview:true to apply changes.");
                result.Details = sb.ToString();
            }
        }
        else
        {
            if (clearedCount > 0)
            {
                context.Structure.DirtyParts.Add("document");
            }
            result.ModifiedId = clearedIds.FirstOrDefault();
            result.Details = clearedCount == 0 
                ? "No paragraphs with direct formatting found."
                : $"Cleared direct formatting from {clearedCount} paragraph(s).";
            _logger.LogInformation("[STAGE] StyleCommands.ClearDirectFormatting: cleared {Count} paragraphs", clearedCount);
        }
    }

    /// <summary>
    /// Clears direct formatting from a single paragraph element.
    /// Returns true if any formatting was removed. Structural and revision properties are kept
    /// (see <see cref="StyleHelpers.GetDirectFormattingElements"/>).
    /// </summary>
    public bool ClearParagraphDirectFormatting(XElement para, bool previewOnly)
    {
        var pPr = para.Element(Namespaces.W + "pPr");
        if (pPr == null) return false;

        // Check what would be removed
        var toRemove = StyleHelpers.GetDirectFormattingElements(pPr);

        if (toRemove.Count == 0) return false;

        if (!previewOnly)
        {
            StyleHelpers.RemoveDirectFormatting(pPr, toRemove);
        }

        return true;
    }

    /// <summary>
    /// Resolves a target paragraph style (ID or unambiguous display name) to its style ID. Every target,
    /// including the default style, must exist and be a paragraph style.
    /// </summary>
    private static string ResolveTargetParagraphStyle(XDocument? styles, string toStyle)
    {
        if (styles == null)
            return toStyle;

        var targetStyle = StyleHelpers.FindStyleByIdOrName(styles, toStyle);
        if (targetStyle == null)
        {
            throw new StyleNotFoundException(toStyle, StyleHelpers.GetAvailableParagraphStyleIds(styles), "Target style");
        }

        var type = targetStyle.Attribute(Namespaces.W + "type")?.Value;
        if (type != null && type != "paragraph")
            throw new InvalidCommandException($"Target style '{toStyle}' is a {type} style, not a paragraph style");

        return targetStyle.Attribute(Namespaces.W + "styleId")?.Value ?? toStyle;
    }

    /// <summary>
    /// Normalizes all paragraphs with a specific style by removing direct formatting.
    /// This is a convenience command equivalent to: clear_direct_formatting: "all", style: "StyleName"
    /// </summary>
    public void NormalizeStyle(Command command, CommandContext context, CommandResult result)
    {
        var styleName = command.NormalizeStyle!;
        var isPreview = command.Preview == true;

        _logger.LogDebug("[STAGE] StyleCommands.NormalizeStyle: style={Style}, preview={Preview}", styleName, isPreview);

        // Validate style exists (by ID or display name) and normalize to its ID
        var styles = context.Structure.Styles;
        if (styles != null)
        {
            var styleElement = StyleHelpers.FindStyleByIdOrName(styles, styleName)
                ?? throw new StyleNotFoundException(styleName, StyleHelpers.GetAvailableParagraphStyleIds(styles));
            styleName = styleElement.Attribute(Namespaces.W + "styleId")?.Value ?? styleName;
        }

        var body = context.Structure.Document?.Root?.Element(Namespaces.W + "body");
        if (body == null)
        {
            result.Details = "Document body not found.";
            return;
        }

        var normalizedCount = 0;
        var normalizedIds = new List<string>();
        var directFormattingDetails = new List<string>();

        foreach (var para in body.Descendants(Namespaces.W + "p"))
        {
            var pPr = para.Element(Namespaces.W + "pPr");
            var currentStyle = StyleDefaults.GetParagraphStyleId(para, styles);

            if (!currentStyle.Equals(styleName, StringComparison.OrdinalIgnoreCase))
                continue;

            var paraId = para.Attribute(Namespaces.W14 + "paraId")?.Value ?? "unknown";

            // Find direct formatting (structural and revision properties are kept)
            if (pPr != null)
            {
                var directElements = StyleHelpers.GetDirectFormattingElements(pPr);

                if (directElements.Count > 0)
                {
                    normalizedCount++;
                    if (normalizedIds.Count < 10)
                    {
                        normalizedIds.Add(paraId);
                        directFormattingDetails.Add(
                            $"{paraId}: {string.Join(", ", directElements.Select(e => e.Name.LocalName))}");
                    }

                    if (!isPreview)
                    {
                        StyleHelpers.RemoveDirectFormatting(pPr, directElements);
                    }
                }
            }
        }

        if (isPreview)
        {
            if (normalizedCount == 0)
            {
                result.Details = $"PREVIEW: No paragraphs with style '{styleName}' have direct formatting overrides.";
            }
            else
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"PREVIEW: Would normalize {normalizedCount} paragraph(s) with style '{styleName}':");
                sb.AppendLine();
                foreach (var detail in directFormattingDetails)
                {
                    sb.AppendLine($"  • {detail}");
                }
                if (normalizedCount > normalizedIds.Count)
                {
                    sb.AppendLine($"  ... and {normalizedCount - normalizedIds.Count} more");
                }
                sb.AppendLine();
                sb.AppendLine("Run without preview:true to apply changes.");
                result.Details = sb.ToString();
            }
        }
        else
        {
            if (normalizedCount > 0)
            {
                context.Structure.DirtyParts.Add("document");
            }
            result.ModifiedId = normalizedIds.FirstOrDefault();
            result.Details = normalizedCount == 0
                ? $"No paragraphs with style '{styleName}' have direct formatting overrides."
                : $"Normalized {normalizedCount} paragraph(s) with style '{styleName}' by removing direct formatting.";
            _logger.LogInformation("[STAGE] StyleCommands.NormalizeStyle: normalized {Count} paragraphs with style '{Style}'", 
                normalizedCount, styleName);
        }
    }
}

