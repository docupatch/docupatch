using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands.List;

/// <summary>
/// Handles list modification operations: remove, set, edit list items/levels, match indent, fix all.
/// </summary>
public class ListModificationCommands
{
    private readonly ILogger<ListModificationCommands> _logger;

    public ListModificationCommands(ILogger<ListModificationCommands> logger)
    {
        _logger = logger;
    }

    public void RemoveList(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.RemoveList);
        var element = context.GetTargetElement(targetId);

        if (element.Name.LocalName != "p")
            throw new InvalidCommandException($"Element {targetId} is not a paragraph");

        var pPr = element.Element(Namespaces.W + "pPr");
        var numPr = pPr?.Element(Namespaces.W + "numPr");

        if (ListNumberCalculator.ResolveParagraphNumbering(element, context.Structure.Styles) == null)
        {
            result.Details = $"Paragraph {targetId} has no list formatting to remove";
            return;
        }

        numPr?.Remove();

        // Word turns List Paragraph back into Normal when bullets or numbering are switched off, so the
        // former item lines up with body text instead of keeping List Paragraph's 0.5in indent.
        var pStyle = pPr?.Element(Namespaces.W + "pStyle");
        var resetStyle = ListHelpers.IsListParagraphStyle(context.Structure.Styles, pStyle?.Attribute(Namespaces.W + "val")?.Value);
        if (resetStyle)
            pStyle!.Remove();

        // Numbering the paragraph style supplies (numbered headings, List Number, ...) would take over once
        // the direct numPr is gone. Word switches it off for this paragraph with numId 0 (measured in Word 16:
        // the Numbering button and RemoveNumbers on a style-numbered Heading 1 or Heading 2 both write
        // <w:numPr><w:ilvl w:val="0"/><w:numId w:val="0"/></w:numPr>, ilvl 0 even for the level-1 heading).
        var styleNumbering = ListNumberCalculator.ResolveParagraphNumbering(element, context.Structure.Styles);
        if (styleNumbering.HasValue)
            ListHelpers.SetParagraphNumbering(element, 0, 0);

        result.ModifiedId = targetId;
        result.Details = $"Removed list formatting from {targetId}" +
            (resetStyle ? " and reset List Paragraph to the default style" : "") +
            (styleNumbering is { } styleNum
                ? $" (its style numbers it with numId {styleNum.NumId}; numId 0 switches that off for this paragraph)"
                : "");
        _logger.LogDebug("Removed list formatting from {ParaId}", targetId);
    }

    public void SetList(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.SetList);
        var element = context.GetTargetElement(targetId);

        if (element.Name.LocalName != "p")
            throw new InvalidCommandException($"Element {targetId} is not a paragraph");

        var numberFormat = command.NumberFormat;
        var bulletChar = command.BulletChar;

        // Like Word: the list is placed 0.5in right of the paragraph's own indent (its direct indent, else its
        // style's), the direct indent is dropped so the list level positions the item, and a Normal paragraph
        // becomes List Paragraph while any other style is kept.
        var styles = context.Structure.Styles;
        var requestedStyle = command.Style != null
            ? Style.StyleHelpers.ResolveParagraphStyleId(styles, command.Style)
            : null;
        var listType = ResolveSetListType(command, context, requestedStyle);
        var currentStyle = element.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "pStyle")?
            .Attribute(Namespaces.W + "val")?.Value;
        var isNumbered = listType == "numbered";

        // Like Word, Bullets or Numbering on a paragraph right next to a list of the same kind joins that
        // list (measured in Word 16 for the paragraph before and after a bullet and a numbered list; a list of
        // the other kind is never joined). Options that define a new list (start, number_format, bullet_char)
        // always begin one.
        var defineNewList = isNumbered
            ? command.Start != null || !string.IsNullOrEmpty(numberFormat)
            : !string.IsNullOrEmpty(bulletChar);
        // A requested style that numbers or bullets its paragraphs the same way (List Bullet, a custom list
        // style) supplies the list, as applying that style does in Word; a direct numPr to a new list would
        // make the level's indent outrank the style's own.
        // `start` alone on such a numbered style restarts the style's list, as Word's Restart Numbering does:
        // the paragraph gets a new instance of the style's own definition with a startOverride.
        var restartsStyleList = isNumbered && command.Start != null && string.IsNullOrEmpty(numberFormat);
        var styleList = defineNewList && !restartsStyleList
            ? null
            : ListHelpers.GetStyleListOfKind(context, requestedStyle, isNumbered);
        var indentLevel = command.IndentLevel ?? styleList?.Level ?? 0;
        ListHelpers.ValidateIndentLevel(indentLevel);
        var adjacentNumId = defineNewList || styleList != null ? null : GetAdjacentListNumId(element, context, isNumbered);

        var (clearedIndent, directLeft) = ListHelpers.ClearDirectListIndent(element);
        int numId;
        int? restartNumId = null;
        if (styleList is { } joined && restartsStyleList
            && ListHelpers.FindNum(context.Structure.Numbering!, joined.NumId) is { } styleNum
            && ListHelpers.GetNumAbstractNumId(styleNum) is int definition)
        {
            numId = ListHelpers.CreateNumInstance(context.Structure.Numbering!, definition, context,
                command.Start!.Value, indentLevel);
            restartNumId = numId;
        }
        else if (styleList is { } styleSupplied)
        {
            numId = styleSupplied.NumId;
        }
        else if (adjacentNumId is int adjacent)
        {
            numId = adjacent;
        }
        else
        {
            // A paragraph that already has List Paragraph is measured from List Paragraph's own indent, so its
            // level 0 lands at 1.0in (Word 16); a Normal paragraph that becomes List Paragraph starts from Normal.
            var effectiveStyle = requestedStyle ?? StyleDefaults.GetParagraphStyleId(element, styles);
            var alreadyListParagraph = ListHelpers.IsListParagraphStyle(styles, currentStyle)
                && ListHelpers.IsListParagraphStyle(styles, effectiveStyle);
            var baseIndent = directLeft ?? (alreadyListParagraph
                ? ListHelpers.GetStyleLeftIndent(context, currentStyle)
                : ListHelpers.GetListBaseIndent(context, effectiveStyle));
            // Only the base moves; each level keeps Word's own hanging indent (0.125in on roman levels).
            var listIndent = baseIndent != 0 ? baseIndent + 720 : (int?)null;

            if (isNumbered)
            {
                numId = listIndent.HasValue
                    ? ListHelpers.CreateCustomNumberedListNum(context, new List<LevelFormatSpec>(), false,
                        command.Start, indentLevel, numberFormat, listIndent, null, _logger)
                    : EnsureNumberedNumbering(context, command.Start, indentLevel, numberFormat);
            }
            else
            {
                numId = listIndent.HasValue
                    ? ListHelpers.CreateCustomBulletListNum(context, bulletChar, new List<LevelFormatSpec>(),
                        listIndent, null, _logger)
                    : EnsureBulletNumbering(context, bulletChar);
                // Like Word's Bullets button on an item deeper than level 0: "•" (or bullet_char) on that level.
                ListHelpers.UseLevelZeroBulletOnStartingLevel(context.Structure.Numbering, numId, indentLevel);
            }
        }

        var pPr = ListHelpers.GetOrAddParagraphProperties(element);

        var style = requestedStyle
            ?? (ListHelpers.TakesListParagraphStyle(context, currentStyle) ? ListHelpers.EnsureListParagraphStyle(context) : null);
        if (style != null)
        {
            OoxmlOrder.Set(pPr, new XElement(Namespaces.W + "pStyle",
                new XAttribute(Namespaces.W + "val", style)), OoxmlOrder.ParagraphProperties);
        }

        if (styleList is { } supplied && supplied.Level == indentLevel && restartNumId == null)
            pPr.Element(Namespaces.W + "numPr")?.Remove();
        else
            ListHelpers.SetParagraphNumbering(element, numId, indentLevel);

        result.ModifiedId = targetId;
        result.Details = $"Set {targetId} to {listType} list" +
            (restartNumId is int restart
                ? $", restarting the list of style '{requestedStyle}' at {command.Start} (numId {restart})"
                : styleList is { } styleListInfo ? $", joining the list of style '{requestedStyle}' (numId {styleListInfo.NumId})" : "") +
            (adjacentNumId.HasValue ? $", joining the adjacent list (numId {adjacentNumId})" : "") +
            (clearedIndent ? " (its direct indent was replaced by the list indent)" : "");
        _logger.LogDebug("Set {ParaId} to {ListType} list", targetId, listType);
    }

    /// <summary>
    /// set_list's list kind, "bullet" or "numbered". An explicit <c>type</c> wins. Without one, a list style
    /// in <c>style</c> (List Number, List Bullet, a custom list style) gives its own kind, as applying it does
    /// in Word; otherwise number_format or start means numbered, and the default is bullet. Options of the
    /// other kind than the style's, or of both kinds, need an explicit type.
    /// </summary>
    private static string ResolveSetListType(Command command, CommandContext context, string? requestedStyle)
    {
        if (command.Type != null)
        {
            return command.Type.Trim().ToLowerInvariant() switch
            {
                "bullet" or "bullets" => "bullet",
                "numbered" or "number" or "numbering" => "numbered",
                _ => throw new InvalidCommandException(
                    $"Invalid set_list type '{command.Type}'",
                    "Use \"bullet\" or \"numbered\", or omit type to take it from a list style in `style`"),
            };
        }

        var numberedOptions = new List<string>();
        if (command.NumberFormat != null) numberedOptions.Add("number_format");
        if (command.Start != null) numberedOptions.Add("start");
        var bulletOptions = new List<string>();
        if (command.BulletChar != null) bulletOptions.Add("bullet_char");
        if (command.BulletPreset != null) bulletOptions.Add("bullet_preset");
        if (numberedOptions.Count > 0 && bulletOptions.Count > 0)
        {
            throw new InvalidCommandException(
                $"set_list cannot combine {string.Join(", ", numberedOptions)} (numbered) with {string.Join(", ", bulletOptions)} (bullet)",
                "Set type to \"bullet\" or \"numbered\" and keep only that kind's options");
        }

        var styleKind = ListHelpers.GetStyleListOfKind(context, requestedStyle, numbered: true) != null ? "numbered"
            : ListHelpers.GetStyleListOfKind(context, requestedStyle, numbered: false) != null ? "bullet"
            : null;
        var optionKind = numberedOptions.Count > 0 ? "numbered" : bulletOptions.Count > 0 ? "bullet" : null;
        if (styleKind != null && optionKind != null && styleKind != optionKind)
        {
            var options = string.Join(", ", optionKind == "numbered" ? numberedOptions : bulletOptions);
            throw new InvalidCommandException(
                $"Style '{requestedStyle}' is a {styleKind} list style, but {options} is a {optionKind} option",
                $"Set type to \"{optionKind}\" to start a separate {optionKind} list in that style, or drop {options} to join the style's list");
        }

        return styleKind ?? optionKind ?? "bullet";
    }

    public void EditListItem(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.EditListItem);
        var element = context.GetTargetElement(targetId);

        if (element.Name.LocalName != "p")
            throw new InvalidCommandException($"Element {targetId} is not a paragraph");

        var pPr = element.Element(Namespaces.W + "pPr");
        var numPr = pPr?.Element(Namespaces.W + "numPr");
        var inheritedStyleNumbering = numPr == null
            ? GetInheritedStyleNumbering(element, context)
            : null;

        if (numPr == null)
        {
            if (inheritedStyleNumbering.HasValue && command.RestartNumbering == true)
            {
                numPr = ListHelpers.SetParagraphNumbering(element,
                    inheritedStyleNumbering.Value.numId,
                    inheritedStyleNumbering.Value.level);
            }
            else
            {
                ListHelpers.RequireListParagraph(element, targetId, context, "edit_list_item");
            }
        }

        var numPrSafe = numPr!;
        var changes = new List<string>();

        if (command.IndentLevel.HasValue)
        {
            ListHelpers.ValidateIndentLevel(command.IndentLevel.Value);
            var ilvl = numPrSafe.Element(Namespaces.W + "ilvl");
            if (ilvl != null)
            {
                ilvl.SetAttributeValue(Namespaces.W + "val", command.IndentLevel.Value);
            }
            else
            {
                numPrSafe.AddFirst(new XElement(Namespaces.W + "ilvl",
                    new XAttribute(Namespaces.W + "val", command.IndentLevel.Value)));
            }
            changes.Add($"level={command.IndentLevel.Value}");
            // Word drops a direct indent when an item changes level, so the item moves to the new level's position.
            if (ListHelpers.ClearDirectListIndent(element).Removed)
                changes.Add("direct indent cleared");
        }

        if (command.RestartNumbering == true)
        {
            var startVal = command.Start ?? 1;
            var currentNumId = int.Parse(numPrSafe.Element(Namespaces.W + "numId")!
                .Attribute(Namespaces.W + "val")!.Value);
            var currentLevel = int.Parse(numPrSafe.Element(Namespaces.W + "ilvl")?
                .Attribute(Namespaces.W + "val")?.Value ?? "0");

            // Like Word's Restart Numbering, only this item gets the new instance. The instances share the
            // definition's counters, so later items (including style-numbered headings) continue from the
            // restarted number (measured in Word 16: restarting the second Heading 1 gives 1, 1.1, 2, 2.1).
            var newNumId = CreateNumInstanceWithRestart(context, currentNumId, currentLevel, startVal);
            numPrSafe.Element(Namespaces.W + "numId")!.SetAttributeValue(Namespaces.W + "val", newNumId);
            changes.Add($"restart at {startVal}");
        }

        result.ModifiedId = targetId;
        result.Details = changes.Count > 0
            ? $"Edited list item {targetId}: {string.Join(", ", changes)}"
            : $"No changes made to {targetId}";
        _logger.LogDebug("Edited list item {ParaId}: {Changes}", targetId, string.Join(", ", changes));
    }

    private static (int numId, int level)? GetInheritedStyleNumbering(
        XElement paragraph,
        CommandContext context)
    {
        var styleId = paragraph.Element(Namespaces.W + "pPr")?
            .Element(Namespaces.W + "pStyle")?
            .Attribute(Namespaces.W + "val")?.Value;
        return string.IsNullOrEmpty(styleId)
            ? null
            : ListHelpers.GetStyleNumberingInfo(context, styleId);
    }

    public void EditListLevel(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.EditListLevel);
        var element = context.GetTargetElement(targetId);

        if (element.Name.LocalName != "p")
            throw new InvalidCommandException($"Element {targetId} is not a paragraph");

        var pPr = element.Element(Namespaces.W + "pPr");
        var numPr = pPr?.Element(Namespaces.W + "numPr");

        int numId;
        int targetLevel;
        string numberingSource;

        if (numPr != null)
        {
            var numIdAttr = numPr.Element(Namespaces.W + "numId")?.Attribute(Namespaces.W + "val");
            if (numIdAttr == null)
                throw new InvalidCommandException($"Paragraph {targetId} has no numId");

            numId = int.Parse(numIdAttr.Value);
            targetLevel = command.IndentLevel
                ?? int.Parse(numPr.Element(Namespaces.W + "ilvl")?.Attribute(Namespaces.W + "val")?.Value ?? "0");
            numberingSource = "paragraph";
        }
        else
        {
            var styleName = pPr?.Element(Namespaces.W + "pStyle")?.Attribute(Namespaces.W + "val")?.Value;
            var styleNumInfo = !string.IsNullOrEmpty(styleName) ? ListHelpers.GetStyleNumberingInfo(context, styleName) : null;

            if (styleNumInfo == null)
            {
                throw new InvalidCommandException(
                    $"Paragraph {targetId} is not in a list and its style has no linked numbering. " +
                    $"Use set_list to add list formatting first.");
            }

            numId = styleNumInfo.Value.numId;
            targetLevel = command.IndentLevel ?? styleNumInfo.Value.level;
            numberingSource = $"style '{styleName}'";
        }

        ListHelpers.ValidateIndentLevel(targetLevel);

        var numbering = context.Structure.Numbering;
        if (numbering == null)
            throw new InvalidCommandException("Document has no numbering definitions");

        var numElement = numbering.Root!.Elements(Namespaces.W + "num")
            .FirstOrDefault(n => n.Attribute(Namespaces.W + "numId")?.Value == numId.ToString());

        if (numElement == null)
            throw new InvalidCommandException($"Numbering definition {numId} not found");

        var abstractNumIdAttr = numElement.Element(Namespaces.W + "abstractNumId")?.Attribute(Namespaces.W + "val");
        if (abstractNumIdAttr == null)
            throw new InvalidCommandException($"Numbering {numId} has no abstractNumId");

        var abstractNumId = int.Parse(abstractNumIdAttr.Value);

        var abstractNum = numbering.Root!.Elements(Namespaces.W + "abstractNum")
            .FirstOrDefault(a => a.Attribute(Namespaces.W + "abstractNumId")?.Value == abstractNumId.ToString());

        if (abstractNum == null)
            throw new InvalidCommandException($"Abstract numbering {abstractNumId} not found");

        var lvl = abstractNum.Elements(Namespaces.W + "lvl")
            .FirstOrDefault(l => l.Attribute(Namespaces.W + "ilvl")?.Value == targetLevel.ToString());

        if (lvl == null)
            throw new InvalidCommandException($"Level {targetLevel} not found in numbering definition");

        var leftsBefore = ListHelpers.CaptureIndentedLevelLefts(abstractNum, command, targetLevel);
        var changes = ApplyLevelChanges(lvl, command, targetLevel);
        var startNote = "";
        if (command.Start != null)
        {
            // A startOverride on the item's own list instance outranks the definition's start, so it is
            // updated too; other instances that override this level keep their own start.
            if (ListHelpers.SetStartOverride(numElement, targetLevel, command.Start.Value))
                changes.Add($"numId {numId} startOverride={command.Start.Value}");
            startNote = ListHelpers.DescribeOtherStartOverrides(numbering, abstractNumId, targetLevel, numId);
        }
        var unmovedParagraphs = new List<string>();
        if (command.ListIndent != null || command.ListHanging != null)
        {
            unmovedParagraphs.AddRange(ListHelpers.FindDirectIndentOverrides(context.Structure, abstractNumId,
                targetLevel, IndentAttributesFor(command.ListIndent != null, command.ListHanging != null)));
        }

        foreach (var levelFormat in ListHelpers.ParseLevelFormats(command.LevelFormats))
        {
            var formatLevel = ListHelpers.GetListLevel(numbering, abstractNumId, levelFormat.Level)
                ?? throw new InvalidCommandException(
                    $"Level {levelFormat.Level} not found in abstractNum {abstractNumId}");
            changes.AddRange(ListHelpers.ApplyLevelFormatChanges(formatLevel, levelFormat));
            if (levelFormat.Indent != null || levelFormat.Hanging != null)
            {
                unmovedParagraphs.AddRange(ListHelpers.FindDirectIndentOverrides(context.Structure, abstractNumId,
                    levelFormat.Level, IndentAttributesFor(levelFormat.Indent != null, levelFormat.Hanging != null)));
            }
            if (!string.IsNullOrEmpty(levelFormat.Style))
            {
                StyleNumberingLinker.SetLevelStyle(
                    context, abstractNumId, levelFormat.Level, levelFormat.Style, _logger);
                changes.Add($"level {levelFormat.Level} style={levelFormat.Style}");
            }
        }

        if (command.LevelStyle != null)
        {
            StyleNumberingLinker.SetLevelStyle(
                context, abstractNumId, targetLevel, command.LevelStyle, _logger);
            var styleId = ListHelpers.ParseLevelStyle(command.LevelStyle, out var unlink);
            changes.Add(unlink ? "style link removed" : $"style={styleId}");
        }

        var shiftedLevels = ListHelpers.KeepLevelHierarchy(abstractNum, leftsBefore);
        context.Structure.DirtyParts.Add("numbering");

        result.ModifiedId = targetId;
        var sourceInfo = numberingSource == "paragraph" ? "" : $" (numbering from {numberingSource})";
        result.Details = (changes.Count > 0
            ? $"Edited abstractNum {abstractNumId} level {targetLevel}{sourceInfo}: {string.Join(", ", changes)}" +
              ListHelpers.DescribeShiftedLevels(shiftedLevels)
            : $"No changes made to abstractNum {abstractNumId} level {targetLevel}")
            + startNote
            + ListHelpers.FormatDirectIndentWarning(unmovedParagraphs.Distinct().ToList(),
                $"abstractNum {abstractNumId}");
        _logger.LogDebug("Edited abstractNum {AbstractNumId} level {Level} for {ParaId}: {Changes}",
            abstractNumId, targetLevel, targetId, string.Join(", ", changes));
    }

    public void MatchListIndent(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.MatchListIndent);
        var targetElement = context.GetTargetElement(targetId);

        if (targetElement.Name.LocalName != "p")
            throw new InvalidCommandException($"Element {targetId} is not a paragraph");

        var targetNumPr = targetElement.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "numPr");
        if (targetNumPr == null)
            ListHelpers.RequireListParagraph(targetElement, targetId, context, "match_list_indent");

        var numbering = context.Structure.Numbering;
        if (numbering == null)
            throw new InvalidCommandException("Document has no numbering definitions");

        var targetNumPrSafe = targetNumPr!;
        var targetNumId = int.Parse(targetNumPrSafe.Element(Namespaces.W + "numId")!.Attribute(Namespaces.W + "val")!.Value);
        var targetLevel = int.Parse(targetNumPrSafe.Element(Namespaces.W + "ilvl")?.Attribute(Namespaces.W + "val")?.Value ?? "0");

        var targetAbstractNumId = GetAbstractNumIdForNum(numbering, targetNumId);
        var targetLvl = ListHelpers.GetListLevel(numbering, targetAbstractNumId, targetLevel);

        if (targetLvl == null)
            throw new InvalidCommandException($"List level {targetLevel} not found for numId {targetNumId}");

        var oldLeft = ListHelpers.ReadLevelLeftIndent(targetLvl);
        var oldIndent = oldLeft?.ToString() ?? "unset";

        int newIndent;
        int? newHanging = null;
        string sourceDescription;

        if (!string.IsNullOrEmpty(command.MatchFrom))
        {
            var sourceId = context.ResolveTargetId(command.MatchFrom);
            var sourceElement = context.GetTargetElement(sourceId);

            var sourceNumPr = sourceElement.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "numPr");
            if (sourceNumPr == null)
                ListHelpers.RequireListParagraph(sourceElement, sourceId, context, "match_list_indent (source)");

            var sourceNumPrSafe = sourceNumPr!;
            var sourceNumId = int.Parse(sourceNumPrSafe.Element(Namespaces.W + "numId")!.Attribute(Namespaces.W + "val")!.Value);
            var sourceLevel = int.Parse(sourceNumPrSafe.Element(Namespaces.W + "ilvl")?.Attribute(Namespaces.W + "val")?.Value ?? "0");

            var (srcIndent, srcHanging) = GetListLevelIndent(numbering, sourceNumId, sourceLevel);
            newIndent = srcIndent;
            newHanging = srcHanging;
            sourceDescription = $"paragraph {sourceId}";
        }
        else
        {
            // Same rule as fix_all_list_indents: Word's placement for the item's style, 0.5in per level. A
            // level already at a placement Word itself produces for the style (List Paragraph has two) keeps it.
            var style = StyleDefaults.GetParagraphStyleId(targetElement, context.Structure.Styles);
            var baseIndents = ListHelpers.GetListBaseIndents(context.Structure.Styles, style);
            var baseIndent = baseIndents
                .Where(b => oldLeft is { } current && Math.Abs(ExpectedLevelIndent(b, targetLevel) - current) <= 10)
                .DefaultIfEmpty(baseIndents[0])
                .First();
            newIndent = ExpectedLevelIndent(baseIndent, targetLevel);
            sourceDescription = DescribeExpectedIndent(style, baseIndent, targetLevel);
        }

        var ind = ListHelpers.GetOrAddLevelIndent(targetLvl);

        ListHelpers.SetLevelLeftIndent(ind, newIndent);
        if (newHanging.HasValue)
        {
            ind.Attribute(Namespaces.W + "firstLine")?.Remove();
            ind.SetAttributeValue(Namespaces.W + "hanging", newHanging.Value);
        }

        var shiftedLevels = ListHelpers.KeepLevelHierarchy(targetLvl.Parent!,
            new Dictionary<int, int?> { [targetLevel] = oldLeft });
        context.Structure.DirtyParts.Add("numbering");

        var unmoved = ListHelpers.FindDirectIndentOverrides(context.Structure, targetAbstractNumId, targetLevel,
            IndentAttributesFor(true, newHanging.HasValue));
        result.ModifiedId = targetId;
        result.Details = $"Changed list indent from {oldIndent} to {newIndent} twips ({newIndent / 1440.0:F2}in) based on {sourceDescription}"
            + ListHelpers.DescribeShiftedLevels(shiftedLevels)
            + ListHelpers.FormatDirectIndentWarning(unmoved, $"abstractNum {targetAbstractNumId} level {targetLevel}");
        _logger.LogDebug("Matched list indent for {ParaId}: {OldIndent} → {NewIndent} ({Source})",
            targetId, oldIndent, newIndent, sourceDescription);
    }

    public void FixAllListIndents(Command command, CommandContext context, CommandResult result)
    {
        var numbering = context.Structure.Numbering;
        if (numbering == null)
        {
            result.Details = "No numbering definitions found - document has no lists.";
            return;
        }

        var isPreview = command.Preview == true;
        var fixes = new List<string>();
        var fixDetails = new List<(int abstractNumId, int level, int oldIndent, int newIndent, string reason)>();
        var conflicts = new List<string>();
        var unmovedParagraphs = new List<string>();

        var body = context.Structure.Document?.Descendants(Namespaces.W + "body").FirstOrDefault();
        if (body == null)
        {
            result.Details = "Document body not found.";
            return;
        }

        // Every paragraph on a level votes for that level's indent, so the result does not depend on which
        // paragraph comes first. A level whose paragraphs' styles want different indents is left alone.
        // A style can allow more than one placement (List Paragraph: see ListHelpers.GetListBaseIndents).
        var expectations = new Dictionary<(int AbstractNumId, int Level), Dictionary<string, IReadOnlyList<int>>>();
        var baseIndents = new Dictionary<string, IReadOnlyList<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var para in body.Descendants(Namespaces.W + "p"))
        {
            var pPr = para.Element(Namespaces.W + "pPr");
            var numPr = pPr?.Element(Namespaces.W + "numPr");
            if (numPr == null) continue;

            var numIdEl = numPr.Element(Namespaces.W + "numId");
            var ilvlEl = numPr.Element(Namespaces.W + "ilvl");
            if (numIdEl == null) continue;

            var numIdStr = numIdEl.Attribute(Namespaces.W + "val")?.Value;
            if (!int.TryParse(numIdStr, out var numId) || numId == 0) continue;
            if (!int.TryParse(ilvlEl?.Attribute(Namespaces.W + "val")?.Value ?? "0", out var level)) continue;

            var num = ListHelpers.FindNum(numbering, numId);
            if (num == null || ListHelpers.GetNumAbstractNumId(num) is not { } abstractNumId) continue;

            var styleName = StyleDefaults.GetParagraphStyleId(para, context.Structure.Styles);
            if (!baseIndents.TryGetValue(styleName, out var styleBases))
                baseIndents[styleName] = styleBases = ListHelpers.GetListBaseIndents(context.Structure.Styles, styleName);

            if (!expectations.TryGetValue((abstractNumId, level), out var byStyle))
                expectations[(abstractNumId, level)] = byStyle = new Dictionary<string, IReadOnlyList<int>>(StringComparer.OrdinalIgnoreCase);
            byStyle.TryAdd(styleName, styleBases);
        }

        var levelDeltas = new Dictionary<int, Dictionary<int, int>>();
        foreach (var ((abstractNumId, level), byStyle) in expectations)
        {
            var lvl = ListHelpers.GetListLevel(numbering, abstractNumId, level);
            if (lvl == null) continue;

            if (!levelDeltas.TryGetValue(abstractNumId, out var deltas))
                levelDeltas[abstractNumId] = deltas = new Dictionary<int, int>();
            deltas[level] = 0;

            // The current indent is fine when it is a placement Word makes for every style on the level (List
            // Paragraph has two). A fix only ever moves a level to the styles' common preferred placement.
            var currentIndent = ListHelpers.ReadLevelLeftIndent(lvl) ?? 720;
            if (byStyle.Values.All(bases => bases.Any(b => Math.Abs(currentIndent - ExpectedLevelIndent(b, level)) <= 10)))
                continue;

            var preferred = byStyle.Values.Select(bases => ExpectedLevelIndent(bases[0], level)).Distinct().ToList();
            if (preferred.Count > 1)
            {
                conflicts.Add($"AbstractNum {abstractNumId}, level {level}: styles " +
                    string.Join(", ", byStyle.Select(pair => $"'{pair.Key}' ({ExpectedLevelIndent(pair.Value[0], level) / 1440.0:F2}in)")) +
                    " expect different indents");
                continue;
            }

            var expectedIndent = preferred[0];
            fixDetails.Add((abstractNumId, level, currentIndent, expectedIndent,
                DescribeExpectedIndent(byStyle.Keys.First(), expectedIndent - (level + 1) * 720, level)));
            unmovedParagraphs.AddRange(ListHelpers.FindDirectIndentOverrides(
                context.Structure, abstractNumId, level, IndentAttributesFor(true, false)));

            if (!isPreview)
            {
                ListHelpers.SetLevelLeftIndent(ListHelpers.GetOrAddLevelIndent(lvl), expectedIndent);
                deltas[level] = expectedIndent - currentIndent;
                fixes.Add($"AbstractNum {abstractNumId}, level {level}: {currentIndent} → {expectedIndent} twips");
            }
        }

        // Levels no paragraph uses move with the nearest used level above them, keeping the hierarchy.
        if (!isPreview)
        {
            foreach (var (abstractNumId, deltas) in levelDeltas)
            {
                if (ListHelpers.FindAbstractNum(numbering, abstractNumId) is { } abstractNum)
                    ListHelpers.ShiftUnsetLevels(abstractNum, deltas);
            }
        }

        var conflictNote = conflicts.Count == 0
            ? ""
            : "\nLeft unchanged (paragraphs on one level use styles that need different indents; give them one style or separate lists):\n  " +
              string.Join("\n  ", conflicts);

        if (fixDetails.Count == 0)
        {
            result.Details = (conflicts.Count == 0
                ? "No list indent mismatches found - all lists are correctly aligned."
                : "No list indents changed.") + conflictNote;
            return;
        }

        var warning = ListHelpers.FormatDirectIndentWarning(unmovedParagraphs.Distinct().ToList(), "the adjusted levels")
            + conflictNote;
        if (isPreview)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"PREVIEW: Would fix {fixDetails.Count} list level(s):");
            sb.AppendLine();
            foreach (var (absId, lvl, old, expected, reason) in fixDetails)
            {
                sb.AppendLine($"  • AbstractNum {absId}, level {lvl}:");
                sb.AppendLine($"      Current: {old} twips ({old / 1440.0:F2}in)");
                sb.AppendLine($"      Expected: {expected} twips ({expected / 1440.0:F2}in)");
                sb.AppendLine($"      Based on: {reason}");
            }
            sb.AppendLine();
            sb.AppendLine("Run without preview:true to apply these changes.");
            result.Details = sb + warning;
        }
        else
        {
            context.Structure.DirtyParts.Add("numbering");
            result.Details = $"Fixed {fixes.Count} list level indent(s):\n" + string.Join("\n", fixes) + warning;
            _logger.LogInformation("Fixed {Count} list level indents", fixes.Count);
        }
    }

    #region Private Methods

    /// <summary>
    /// Expected left indent for a list level: Word's base indent for the paragraph's style (see
    /// <see cref="ListHelpers.GetListBaseIndent"/>) plus 0.5in for each level (level 0 → +0.5in, level 1 →
    /// +1.0in, ...), matching what Word's Bullets and Numbering buttons produce.
    /// </summary>
    private static int ExpectedLevelIndent(int baseIndent, int level) => ListHelpers.WordLevelIndent(baseIndent, level);

    private static string DescribeExpectedIndent(string style, int baseIndent, int level) =>
        $"style '{style}' (list base {baseIndent / 1440.0:F2}in) + 0.5in × {level + 1}";

    private static string[] IndentAttributesFor(bool left, bool hanging) =>
        (left ? new[] { "left", "start" } : Array.Empty<string>())
        .Concat(hanging ? new[] { "hanging", "firstLine" } : Array.Empty<string>())
        .ToArray();

    private int EnsureBulletNumbering(CommandContext context, string? customBullet = null) =>
        ListHelpers.CreateBulletListNum(context, customBullet, _logger);

    /// <summary>
    /// numId of the list the paragraph joins: the immediately preceding sibling paragraph's list, else the
    /// immediately following one's, when that paragraph is a directly numbered item of the same kind
    /// (bullet or numbered).
    /// </summary>
    private static int? GetAdjacentListNumId(XElement paragraph, CommandContext context, bool numbered)
    {
        var numbering = context.Structure.Numbering;
        if (numbering == null) return null;

        int? SameKindNumId(XElement? neighbour)
        {
            if (neighbour?.Name != Namespaces.W + "p") return null;
            var numIdValue = neighbour.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "numPr")
                ?.Element(Namespaces.W + "numId")?.Attribute(Namespaces.W + "val")?.Value;
            if (!int.TryParse(numIdValue, out var numId) || numId == 0) return null;

            var abstractNumId = ListHelpers.FindNum(numbering, numId) is { } num ? ListHelpers.GetNumAbstractNumId(num) : null;
            var abstractNum = abstractNumId is int id ? ListHelpers.FindAbstractNum(numbering, id) : null;
            return abstractNum != null && ListHelpers.IsBulletAbstractNum(abstractNum) != numbered ? numId : null;
        }

        return SameKindNumId(paragraph.ElementsBeforeSelf().LastOrDefault())
            ?? SameKindNumId(paragraph.ElementsAfterSelf().FirstOrDefault());
    }

    private int EnsureNumberedNumbering(CommandContext context, int? startNumber, int startLevel, string? numberFormat = null) =>
        ListHelpers.CreateNumberedListNum(context, startNumber, startLevel, numberFormat, _logger);

    private int CreateNumInstanceWithRestart(CommandContext context, int currentNumId, int level, int startVal)
    {
        var numbering = ListHelpers.EnsureNumberingPart(context, context.IdRegistry, _logger);

        var currentNum = ListHelpers.FindNum(numbering, currentNumId)
            ?? throw new InvalidCommandException($"Numbering definition {currentNumId} not found");
        var abstractNumId = ListHelpers.GetNumAbstractNumId(currentNum)
            ?? throw new InvalidCommandException($"Numbering {currentNumId} has no abstractNumId");

        return ListHelpers.CreateNumInstance(numbering, abstractNumId, context, startVal, level);
    }

    private List<string> ApplyLevelChanges(XElement lvl, Command command, int targetLevel)
    {
        ListHelpers.ValidateNumberFormat(command.NumberFormat);
        ListHelpers.RejectNumberFormatWithBulletChar(command);
        var changes = new List<string>();

        if (command.ListIndent != null || command.ListHanging != null)
        {
            var ind = ListHelpers.GetOrAddLevelIndent(lvl);

            if (command.ListIndent != null)
            {
                var indentTwips = ListHelpers.ParseSizeToTwips(command.ListIndent);
                ListHelpers.SetLevelLeftIndent(ind, indentTwips);
                changes.Add($"indent={command.ListIndent}");
            }

            if (command.ListHanging != null)
            {
                var hangingTwips = ListHelpers.ParseSizeToTwips(command.ListHanging);
                ind.Attribute(Namespaces.W + "firstLine")?.Remove();
                ind.SetAttributeValue(Namespaces.W + "hanging", hangingTwips);
                changes.Add($"hanging={command.ListHanging}");
            }
        }

        if (command.NumberFormat != null)
        {
            ListHelpers.SetLevelNumberFormat(lvl, command.NumberFormat);
            changes.Add($"format={command.NumberFormat}");
        }

        if (command.BulletChar != null)
        {
            ListHelpers.SetLevelBulletChar(lvl, command.BulletChar);
            changes.Add($"bullet={LevelTextDisplay.Describe(command.BulletChar, LevelTextDisplay.LevelFont(lvl))}");
        }

        if (command.Start != null)
        {
            ListHelpers.SetLevelStart(lvl, command.Start.Value);
            changes.Add($"start={command.Start.Value}");
        }

        var levelFormats = ListHelpers.ParseLevelFormats(command.LevelFormats);
        var targetLevelFormat = levelFormats.FirstOrDefault(lf => lf.Level == targetLevel);
        if (targetLevelFormat?.Alignment != null)
        {
            var lvlJc = lvl.Element(Namespaces.W + "lvlJc");
            if (lvlJc != null)
            {
                lvlJc.SetAttributeValue(Namespaces.W + "val", targetLevelFormat.Alignment.ToLowerInvariant());
                changes.Add($"alignment={targetLevelFormat.Alignment}");
            }
        }

        return changes;
    }

    private (int Left, int? Hanging) GetListLevelIndent(XDocument numbering, int numId, int level)
    {
        var abstractNumId = GetAbstractNumIdForNum(numbering, numId);
        var lvl = ListHelpers.GetListLevel(numbering, abstractNumId, level);

        if (lvl == null)
            return (720, 360);

        var ind = lvl.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "ind");
        var leftStr = ind?.Attribute(Namespaces.W + "start")?.Value ?? ind?.Attribute(Namespaces.W + "left")?.Value;
        var hangingStr = ind?.Attribute(Namespaces.W + "hanging")?.Value;

        var left = leftStr != null && int.TryParse(leftStr, out var l) ? l : 720;
        var hanging = hangingStr != null && int.TryParse(hangingStr, out var h) ? h : (int?)null;

        return (left, hanging);
    }

    private int GetAbstractNumIdForNum(XDocument numbering, int numId)
    {
        var numElement = numbering.Root!.Elements(Namespaces.W + "num")
            .FirstOrDefault(n => n.Attribute(Namespaces.W + "numId")?.Value == numId.ToString());

        if (numElement == null)
            throw new InvalidCommandException($"Numbering definition {numId} not found");

        var abstractNumIdAttr = numElement.Element(Namespaces.W + "abstractNumId")?.Attribute(Namespaces.W + "val");
        if (abstractNumIdAttr == null)
            throw new InvalidCommandException($"Numbering {numId} has no abstractNumId");

        return int.Parse(abstractNumIdAttr.Value);
    }

    #endregion
}
