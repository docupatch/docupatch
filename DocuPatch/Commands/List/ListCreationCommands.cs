using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using DocuPatch.Parsing;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands.List;

/// <summary>
/// Handles list creation operations: add bullet and numbered lists.
/// </summary>
public class ListCreationCommands
{
    private readonly ILogger<ListCreationCommands> _logger;

    public ListCreationCommands(ILogger<ListCreationCommands> logger)
    {
        _logger = logger;
    }

    public void AddBulletList(Command command, CommandContext context, CommandResult result)
    {
        var items = command.Bullet ?? Array.Empty<string>();
        if (items.Length == 0)
            throw new InvalidCommandException("Bullet list must have at least one item");

        var continueFromId = context.ResolveListContinuation(command.ContinueFrom);
        var customBullet = command.BulletChar;
        var levelFormats = ListHelpers.ParseLevelFormats(command.LevelFormats);

        if (command.ContinueFrom != null)
            RejectNewListOptionsWithContinuation(command, continueFromId);
        var style = GetListItemStyle(command, context, continueFromId);
        var styleList = GetStyleListToJoin(command, context, style, continueFromId, numbered: false);
        var indentLevel = command.IndentLevel ?? styleList?.Level ?? 0;
        ListHelpers.ValidateIndentLevel(indentLevel);
        var (effectiveListIndent, effectiveListHanging) = GetNewListIndent(command, context, style);

        int numId;
        if (continueFromId != null)
        {
            numId = GetNumIdFromParagraph(context, continueFromId);
        }
        else if (styleList is { } joined)
        {
            numId = joined.NumId;
        }
        else
        {
            numId = levelFormats.Count > 0 || effectiveListIndent.HasValue || effectiveListHanging.HasValue
                ? ListHelpers.CreateCustomBulletListNum(context, customBullet, levelFormats,
                    effectiveListIndent, effectiveListHanging, _logger)
                : EnsureBulletNumbering(context, customBullet);
            // A new list that starts deeper than level 0 (a nested bullet under a numbered item) shows Word's
            // "•" (or bullet_char) on its starting level, as the Bullets button does; level_formats are kept.
            if (levelFormats.Count == 0)
                ListHelpers.UseLevelZeroBulletOnStartingLevel(context.Structure.Numbering, numId, indentLevel);
        }

        var positionSpec = command.After ?? command.AddAfter ?? command.Before ?? command.AddBefore ?? "last";
        var requestedPosition = command.Before != null || command.AddBefore != null ? "before" : "after";
        var (targetId, resolvedPosition, cursorKey) = context.ResolveInsertionTarget(positionSpec, requestedPosition);

        var partUri = targetId is "first" or "last" ? "document" : context.GetPartNameForElement(context.GetTargetElement(targetId));

        string? firstParaId = null;
        string? lastParaId = null;
        XElement? lastInserted = null;

        foreach (var item in items)
        {
            var paragraph = CreateListParagraph(item, numId, indentLevel, context, style, command, partUri,
                styleSuppliesNumbering: styleList is { } supplied && supplied.Level == indentLevel);

            InsertParagraph(paragraph, targetId, resolvedPosition, lastInserted, context);
            lastInserted = paragraph;

            var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (firstParaId == null)
                firstParaId = paraId;
            lastParaId = paraId;

            if (paraId != null)
                result.CreatedIds.Add(paraId);

            if (paraId != null)
                context.Structure.AllElements[paraId] = (context.GetPartNameForElement(paragraph), paragraph);
        }

        result.CreatedId = firstParaId;
        result.LastListItemId = lastParaId;
        result.InsertionTargetId = cursorKey;
        result.Details = $"Added bullet list with {items.Length} items" + DescribeJoinedStyleList(styleList, style, continueFromId);
        _logger.LogDebug("Added bullet list with {Count} items", items.Length);

        ListHelpers.RemoveTemplatePlaceholder(context, _logger);
    }

    public void AddNumberedList(Command command, CommandContext context, CommandResult result)
    {
        var items = command.Numbered ?? Array.Empty<string>();
        if (items.Length == 0)
            throw new InvalidCommandException("Numbered list must have at least one item");

        var startNumber = command.Start;
        var continueFromId = context.ResolveListContinuation(command.ContinueFrom);
        var numberFormat = command.NumberFormat;
        var levelFormats = ListHelpers.ParseLevelFormats(command.LevelFormats);
        var legal = command.Legal ?? false;

        if (command.ContinueFrom != null)
            RejectNewListOptionsWithContinuation(command, continueFromId);
        var style = GetListItemStyle(command, context, continueFromId);
        var styleList = GetStyleListToJoin(command, context, style, continueFromId, numbered: true);
        var indentLevel = command.IndentLevel ?? styleList?.Level ?? 0;
        ListHelpers.ValidateIndentLevel(indentLevel);
        var (effectiveListIndent, effectiveListHanging) = GetNewListIndent(command, context, style);

        int numId;
        if (continueFromId != null)
        {
            numId = GetNumIdFromParagraph(context, continueFromId);
        }
        else if (styleList is { } joined)
        {
            numId = joined.NumId;
        }
        else if (levelFormats.Count > 0 || legal || effectiveListIndent.HasValue || effectiveListHanging.HasValue)
        {
            numId = ListHelpers.CreateCustomNumberedListNum(context, levelFormats, legal, startNumber, indentLevel,
                numberFormat, effectiveListIndent, effectiveListHanging, _logger);
        }
        else
        {
            numId = EnsureNumberedNumbering(context, startNumber, indentLevel, numberFormat);
        }

        // Like Word's Restart Numbering on an item of a style-numbered list: the style's own definition is
        // kept and only the first item gets a new instance of it with a startOverride; the items after it keep
        // their style numbering and count on from the restarted number (instances share the definition's
        // counters). Items at another level than the style's carry a numPr anyway and all use the new instance.
        int? restartNumId = null;
        if (continueFromId == null && startNumber != null && styleList is { } restarted)
        {
            var numbering = context.Structure.Numbering!;
            var abstractNumId = ListHelpers.FindNum(numbering, restarted.NumId) is { } styleNum
                ? ListHelpers.GetNumAbstractNumId(styleNum)
                : null;
            if (abstractNumId is int definition)
                restartNumId = ListHelpers.CreateNumInstance(numbering, definition, context, startNumber.Value, indentLevel);
        }

        var positionSpec = command.After ?? command.AddAfter ?? command.Before ?? command.AddBefore ?? "last";
        var requestedPosition = command.Before != null || command.AddBefore != null ? "before" : "after";
        var (targetId, resolvedPosition, cursorKey) = context.ResolveInsertionTarget(positionSpec, requestedPosition);

        var partUri = targetId is "first" or "last" ? "document" : context.GetPartNameForElement(context.GetTargetElement(targetId));

        string? firstParaId = null;
        string? lastParaId = null;
        XElement? lastInserted = null;

        var atStyleLevel = styleList is { } supplied && supplied.Level == indentLevel;
        for (var index = 0; index < items.Length; index++)
        {
            var restartsHere = restartNumId.HasValue && (index == 0 || !atStyleLevel);
            var paragraph = CreateListParagraph(items[index], restartsHere ? restartNumId!.Value : numId, indentLevel,
                context, style, command, partUri, styleSuppliesNumbering: atStyleLevel && !restartsHere);

            InsertParagraph(paragraph, targetId, resolvedPosition, lastInserted, context);
            lastInserted = paragraph;

            var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (firstParaId == null)
                firstParaId = paraId;
            lastParaId = paraId;

            if (paraId != null)
                result.CreatedIds.Add(paraId);

            if (paraId != null)
                context.Structure.AllElements[paraId] = (context.GetPartNameForElement(paragraph), paragraph);
        }

        result.CreatedId = firstParaId;
        result.LastListItemId = lastParaId;
        result.InsertionTargetId = cursorKey;
        result.Details = $"Added numbered list with {items.Length} items"
            + (restartNumId.HasValue ? $", restarting the list of style '{style}' at {startNumber} (numId {restartNumId})" : "") + DescribeJoinedStyleList(styleList, style, continueFromId);
        _logger.LogDebug("Added numbered list with {Count} items", items.Length);

        ListHelpers.RemoveTemplatePlaceholder(context, _logger);
    }

    #region Private Methods

    /// <param name="styleSuppliesNumbering">The style already numbers the paragraph at this list and level,
    /// so no direct numPr is written (one would make the level's indent outrank the style's).</param>
    private XElement CreateListParagraph(string content, int numId, int indentLevel, CommandContext context, string? style = null, Command? command = null, string partUri = "document",
        bool styleSuppliesNumbering = false)
    {
        var (paraId, textId) = context.IdRegistry.GenerateParaIds();

        var paragraph = new XElement(Namespaces.W + "p",
            new XAttribute(Namespaces.W14 + "paraId", paraId),
            new XAttribute(Namespaces.W14 + "textId", textId));

        var pPr = new XElement(Namespaces.W + "pPr");

        if (!string.IsNullOrEmpty(style))
        {
            pPr.Add(new XElement(Namespaces.W + "pStyle",
                new XAttribute(Namespaces.W + "val", style)));
        }

        if (!styleSuppliesNumbering)
        {
            pPr.Add(new XElement(Namespaces.W + "numPr",
                new XElement(Namespaces.W + "ilvl",
                    new XAttribute(Namespaces.W + "val", indentLevel)),
                new XElement(Namespaces.W + "numId",
                    new XAttribute(Namespaces.W + "val", numId))));
        }

        if (pPr.HasElements)
            paragraph.Add(pPr);

        var runs = MarkdownParser.Parse(content);
        foreach (var run in runs)
        {
            paragraph.Add(CommandHelpers.BuildInlineContent(run, command, context, partUri));
        }

        return paragraph;
    }

    private void InsertParagraph(
        XElement paragraph,
        string targetId,
        string position,
        XElement? lastInserted,
        CommandContext context)
    {
        var body = context.Reader.GetBody(context.Structure);

        if (lastInserted != null)
        {
            lastInserted.AddAfterSelf(paragraph);
        }
        else if (targetId == "first")
        {
            body.AddFirst(paragraph);
        }
        else if (targetId == "last")
        {
            var sectPr = body.Element(Namespaces.W + "sectPr");
            if (sectPr != null)
                sectPr.AddBeforeSelf(paragraph);
            else
                body.Add(paragraph);
        }
        else
        {
            var anchor = context.GetTargetElement(targetId);

            // Use helper to escape SDT containers and handle table rows
            anchor = CommandHelpers.GetInsertionAnchor(anchor);

            if (position == "before")
                anchor.AddBeforeSelf(paragraph);
            else
                anchor.AddAfterSelf(paragraph);
        }
    }

    /// <summary>
    /// New items use an explicit style, or else match the item whose list they continue, or else get List
    /// Paragraph, as Word gives a Normal paragraph when its Bullets or Numbering button is pressed.
    /// </summary>
    private static string? GetListItemStyle(Command command, CommandContext context, string? continueFromId)
    {
        if (command.Style != null) return Style.StyleHelpers.ResolveParagraphStyleId(context.Structure.Styles, command.Style);
        if (continueFromId == null) return ListHelpers.EnsureListParagraphStyle(context);

        var element = context.GetTargetElement(context.ResolveTargetId(continueFromId));
        return element.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "pStyle")?.Attribute(Namespaces.W + "val")?.Value;
    }

    /// <summary>Options given on the command that shape a new list's definition or numbering.</summary>
    private static List<string> NewListOptions(Command command)
    {
        var options = new List<string>();
        if (command.Start != null) options.Add("start");
        if (command.NumberFormat != null) options.Add("number_format");
        if (command.Legal != null) options.Add("legal");
        if (command.LevelFormats != null) options.Add("level_formats");
        if (command.ListIndent != null) options.Add("list_indent");
        if (command.ListHanging != null) options.Add("list_hanging");
        if (command.BulletChar != null) options.Add("bullet_char");
        if (command.BulletPreset != null) options.Add("bullet_preset");
        return options;
    }

    /// <summary>
    /// The list the items' paragraph style supplies, when the items should join it rather than get a list of
    /// their own: a new list in a style that numbers or bullets its paragraphs the same way (List Bullet, a
    /// custom list style), unless options shape a new list; or a continuation of an item that gets its
    /// numbering from that style. Joined items carry no direct numPr at the style's level, so the style's
    /// indent keeps positioning them (a direct numPr makes the level's indent outrank the style's).
    /// </summary>
    private static (int NumId, int Level)? GetStyleListToJoin(Command command, CommandContext context, string? style,
        string? continueFromId, bool numbered)
    {
        if (string.IsNullOrEmpty(style))
            return null;

        if (continueFromId != null)
        {
            var item = context.GetTargetElement(context.ResolveTargetId(continueFromId));
            var direct = item.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "numPr");
            return direct == null && ListHelpers.GetStyleNumberingInfo(context, style) is { } info
                ? (info.numId, info.level)
                : null;
        }

        // `start` on a numbered list in a numbered list style restarts the style's list (see AddNumberedList)
        // rather than defining a new list, so it does not rule out joining.
        var options = NewListOptions(command).Where(option => !(numbered && option == "start")).ToList();
        return options.Count == 0 ? ListHelpers.GetStyleListOfKind(context, style, numbered) : null;
    }

    private static string DescribeJoinedStyleList((int NumId, int Level)? styleList, string? style, string? continueFromId) =>
        styleList is { } joined && continueFromId == null
            ? $" in the list of style '{style}' (numId {joined.NumId})"
            : "";

    /// <summary>
    /// continue_from adds items to an existing list, whose definition and numbering stay as they are, so
    /// options that would shape a new list are rejected instead of being ignored.
    /// </summary>
    private static void RejectNewListOptionsWithContinuation(Command command, string? continueFromId)
    {
        if (continueFromId == null)
        {
            throw new InvalidCommandException(
                $"continue_from '{command.ContinueFrom}' has no list item to continue: nothing was added earlier in this batch",
                "Use the paragraph ID of an item of the list to continue (from explore), or omit continue_from to start a new list.");
        }

        var options = NewListOptions(command);
        if (options.Count == 0)
            return;

        throw new InvalidCommandException(
            $"continue_from adds items to an existing list and cannot be combined with {string.Join(", ", options)}",
            "Change the existing list with edit_list_level (format, start, indent), or omit continue_from to start a new list.");
    }

    /// <summary>
    /// Level-0 left and hanging indent for a new list's definition: explicit list_indent/list_hanging, or
    /// else Word's placement 0.5in right of the indent of the item's style before it became a list item.
    /// Null means Word's default geometry; when only the base moves, the hanging stays null so each level
    /// keeps Word's own (0.25in, or 0.125in on roman levels).
    /// </summary>
    private static (int? Indent, int? Hanging) GetNewListIndent(Command command, CommandContext context, string? style)
    {
        var listIndent = command.ListIndent != null ? ListHelpers.ParseSizeToTwips(command.ListIndent) : (int?)null;
        var listHanging = command.ListHanging != null ? ListHelpers.ParseSizeToTwips(command.ListHanging) : (int?)null;
        var baseIndent = ListHelpers.GetListBaseIndent(context, style);
        return (listIndent ?? (baseIndent != 0 ? baseIndent + 720 : null), listHanging);
    }

    private int GetNumIdFromParagraph(CommandContext context, string paraId)
    {
        var resolvedId = context.ResolveTargetId(paraId);
        var element = context.GetTargetElement(resolvedId);
        var numPr = element.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "numPr");
        var numIdAttr = numPr?.Element(Namespaces.W + "numId")?.Attribute(Namespaces.W + "val");

        // An item in a list style (bullet or numbered with that style) has no numPr of its own.
        var styleId = element.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "pStyle")?.Attribute(Namespaces.W + "val")?.Value;
        if (numIdAttr == null && !string.IsNullOrEmpty(styleId) && ListHelpers.GetStyleNumberingInfo(context, styleId) is { } styleNumbering)
            return styleNumbering.numId;

        if (numIdAttr == null)
            ListHelpers.RequireListParagraph(element, resolvedId, context, "list continuation");

        return int.Parse(numIdAttr!.Value);
    }

    private int EnsureBulletNumbering(CommandContext context, string? customBullet = null) =>
        ListHelpers.CreateBulletListNum(context, customBullet, _logger);

    private int EnsureNumberedNumbering(CommandContext context, int? startNumber, int startLevel, string? numberFormat = null) =>
        ListHelpers.CreateNumberedListNum(context, startNumber, startLevel, numberFormat, _logger);

    #endregion
}
