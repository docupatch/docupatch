using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands.List;

/// <summary>
/// Handles direct abstractNum editing and bulk list operations: EditAbstractNum, EditListsWhere.
/// </summary>
public class ListDefinitionCommands
{
    private readonly ILogger<ListDefinitionCommands> _logger;

    public ListDefinitionCommands(ILogger<ListDefinitionCommands> logger)
    {
        _logger = logger;
    }

    public void EditAbstractNum(Command command, CommandContext context, CommandResult result)
    {
        var abstractNumId = command.EditAbstractNum!.Value;
        var targetLevel = command.IndentLevel ?? 0;
        ListHelpers.ValidateIndentLevel(targetLevel);
        ListHelpers.ValidateNumberFormat(command.NumberFormat);
        ListHelpers.RejectNumberFormatWithBulletChar(command);

        var numbering = context.Structure.Numbering;
        if (numbering == null)
            throw new InvalidCommandException("Document has no numbering definitions");

        var abstractNum = numbering.Root!.Elements(Namespaces.W + "abstractNum")
            .FirstOrDefault(a => a.Attribute(Namespaces.W + "abstractNumId")?.Value == abstractNumId.ToString());

        if (abstractNum == null)
            throw new InvalidCommandException($"AbstractNum {abstractNumId} not found. Use explore(view='lists') to see available IDs.");

        var lvl = abstractNum.Elements(Namespaces.W + "lvl")
            .FirstOrDefault(l => l.Attribute(Namespaces.W + "ilvl")?.Value == targetLevel.ToString());

        if (lvl == null)
            throw new InvalidCommandException($"Level {targetLevel} not found in abstractNum {abstractNumId}");

        var leftsBefore = ListHelpers.CaptureIndentedLevelLefts(abstractNum, command, targetLevel);
        var changes = ApplyLevelChanges(lvl, command, targetLevel);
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

        result.Details = (changes.Count > 0
            ? $"Edited abstractNum {abstractNumId} level {targetLevel}: {string.Join(", ", changes)}" +
              ListHelpers.DescribeShiftedLevels(shiftedLevels)
            : $"No changes made to abstractNum {abstractNumId} level {targetLevel}")
            + (command.Start != null
                ? ListHelpers.DescribeOtherStartOverrides(numbering, abstractNumId, targetLevel, null)
                : "")
            + ListHelpers.FormatDirectIndentWarning(unmovedParagraphs.Distinct().ToList(), $"abstractNum {abstractNumId}");
        _logger.LogDebug("Edited abstractNum {AbstractNumId} level {Level}: {Changes}",
            abstractNumId, targetLevel, string.Join(", ", changes));
    }

    public void EditListsWhere(Command command, CommandContext context, CommandResult result)
    {
        var numbering = context.Structure.Numbering;
        if (numbering == null)
            throw new InvalidCommandException("Document has no numbering definitions");

        var filter = ParseListFilter(command.EditListsWhere);
        if (filter.Style != null && context.Structure.Styles != null
            && Style.StyleHelpers.FindStyleByIdOrName(context.Structure.Styles, filter.Style) is { } filterStyle)
            filter.Style = filterStyle.Attribute(Namespaces.W + "styleId")?.Value ?? filter.Style;
        var isPreview = command.Preview == true;

        if (command.ReassignTo.HasValue)
        {
            if (filter.Level.HasValue)
                throw new InvalidCommandException(
                    "edit_lists_where level selects the list level to edit and cannot be combined with reassign_to, which moves whole lists");
            EditListsWhereReassign(command, context, result, filter, isPreview);
            return;
        }

        var matches = FindMatchingListLevels(context, filter);

        if (matches.Count == 0)
        {
            result.Details = "No list levels matched the filter criteria.";
            return;
        }

        var newIndent = command.SetIndent != null ? ListHelpers.ParseSizeToTwips(command.SetIndent) : (int?)null;
        var newHanging = command.ListHanging != null ? ListHelpers.ParseSizeToTwips(command.ListHanging) : (int?)null;
        var newFormat = command.NumberFormat;
        ListHelpers.ValidateNumberFormat(newFormat);
        ListHelpers.RejectNumberFormatWithBulletChar(command);
        var newBullet = command.BulletChar;

        if (newIndent == null && newHanging == null && newFormat == null && newBullet == null)
        {
            throw new InvalidCommandException(
                "edit_lists_where requires at least one change: set_indent, list_hanging, number_format, bullet_char, or reassign_to");
        }

        var sb = new System.Text.StringBuilder();
        var changeCount = 0;
        var unmovedParagraphs = new List<string>();
        var levelDeltas = new Dictionary<int, Dictionary<int, int>>();

        // Each matching list changes on one level (level 0 unless the filter names one); deeper levels move by
        // the same amount as that level's left indent, as Word's Increase/Decrease Indent moves a whole list.
        foreach (var match in matches)
        {
            var lvl = ListHelpers.GetListLevel(numbering, match.AbstractNumId, match.Level);
            if (lvl == null) continue;

            if (!levelDeltas.TryGetValue(match.AbstractNumId, out var deltas))
                levelDeltas[match.AbstractNumId] = deltas = new Dictionary<int, int>();
            deltas[match.Level] = newIndent.HasValue && ListHelpers.ReadLevelLeftIndent(lvl) is { } oldLeft
                ? newIndent.Value - oldLeft
                : 0;

            if (isPreview)
            {
                sb.AppendLine($"  • AbstractNum {match.AbstractNumId}, level {match.Level} (style: {match.Style ?? "none"})");
                if (newIndent != null)
                    sb.AppendLine($"      indent: {match.CurrentIndent / 1440.0:F2}in → {newIndent.Value / 1440.0:F2}in (deeper levels move by the same amount)");
                if (newHanging != null)
                    sb.AppendLine($"      hanging: → {newHanging.Value / 1440.0:F2}in");
                if (newFormat != null)
                    sb.AppendLine($"      format: → {newFormat}");
                if (newBullet != null)
                    sb.AppendLine($"      bullet: → {newBullet}");
            }
            else
            {
                if (newIndent != null || newHanging != null)
                    SetLevelIndent(ListHelpers.GetOrAddLevelIndent(lvl), newIndent, newHanging);

                if (newFormat != null)
                    ListHelpers.SetLevelNumberFormat(lvl, newFormat);

                if (newBullet != null)
                    ListHelpers.SetLevelBulletChar(lvl, newBullet);

                changeCount++;
            }

            if (newIndent != null || newHanging != null)
            {
                unmovedParagraphs.AddRange(ListHelpers.FindDirectIndentOverrides(context.Structure,
                    match.AbstractNumId, match.Level, IndentAttributesFor(newIndent != null, newHanging != null)));
            }
        }

        var warning = ListHelpers.FormatDirectIndentWarning(unmovedParagraphs.Distinct().ToList(), "the matched levels");
        if (isPreview)
        {
            result.Details = $"PREVIEW: Would modify {matches.Count} list level(s):\n\n{sb}\nRun without preview:true to apply." + warning;
        }
        else
        {
            // Unmatched deeper levels move with the matched level above them, keeping each list's hierarchy.
            var shiftedCount = 0;
            foreach (var (abstractNumId, deltas) in levelDeltas)
            {
                if (ListHelpers.FindAbstractNum(numbering, abstractNumId) is { } abstractNum)
                    shiftedCount += ListHelpers.ShiftUnsetLevels(abstractNum, deltas).Count;
            }

            context.Structure.DirtyParts.Add("numbering");
            result.Details = $"Modified {changeCount} list level(s) matching filter." +
                (shiftedCount > 0 ? $" {shiftedCount} deeper level(s) moved by the same amount to keep the hierarchy." : "") +
                warning;
            _logger.LogInformation("Bulk edited {Count} list levels", changeCount);
        }
    }

    private static void SetLevelIndent(XElement ind, int? left, int? hanging)
    {
        if (left.HasValue)
            ListHelpers.SetLevelLeftIndent(ind, left.Value);
        if (hanging.HasValue)
        {
            ind.Attribute(Namespaces.W + "firstLine")?.Remove();
            ind.SetAttributeValue(Namespaces.W + "hanging", hanging.Value);
        }
    }

    private static string[] IndentAttributesFor(bool left, bool hanging) =>
        (left ? new[] { "left", "start" } : Array.Empty<string>())
        .Concat(hanging ? new[] { "hanging", "firstLine" } : Array.Empty<string>())
        .ToArray();

    #region Private Methods

    private void EditListsWhereReassign(Command command, CommandContext context, CommandResult result,
        ListFilter filter, bool isPreview)
    {
        var targetAbstractNumId = command.ReassignTo!.Value;

        var numbering = context.Structure.Numbering!;
        var targetExists = numbering.Root!.Elements(Namespaces.W + "abstractNum")
            .Any(an => an.Attribute(Namespaces.W + "abstractNumId")?.Value == targetAbstractNumId.ToString());
        if (!targetExists)
            throw new InvalidCommandException($"Target abstractNumId {targetAbstractNumId} not found");

        var matchingParas = FindMatchingParagraphs(context, filter);

        if (matchingParas.Count == 0)
        {
            result.Details = "No paragraphs matched the filter criteria.";
            return;
        }

        // Each source list instance keeps its own sequence on the target definition. A preview only plans
        // the mapping; it must not add w:num elements, because the batch is saved after a preview too.
        var targetSequences = isPreview ? null : ListHelpers.SnapshotSequences(context.Structure, targetAbstractNumId);
        var numMap = ListHelpers.MapNumsOntoAbstractNum(context, numbering, targetAbstractNumId,
            matchingParas.Select(match => match.NumId), apply: !isPreview);
        string Describe(int numId) => numId == 0 ? "a new list instance" : $"numId {numId}";

        var sb = new System.Text.StringBuilder();
        var changeCount = 0;

        foreach (var (para, paraId, currentNumId, styleName) in matchingParas)
        {
            var targetNumId = numMap[currentNumId];
            if (isPreview)
            {
                sb.AppendLine($"  • {paraId}: numId {currentNumId} → {Describe(targetNumId)} (style: {styleName ?? "none"})");
            }
            else
            {
                var numIdEl = para.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "numPr")?.Element(Namespaces.W + "numId");
                if (numIdEl != null)
                {
                    numIdEl.SetAttributeValue(Namespaces.W + "val", targetNumId);
                    changeCount++;
                }
            }
        }

        var instances = string.Join(", ", numMap.OrderBy(kv => kv.Key)
            .Select(kv => $"{kv.Key} → {(kv.Value == 0 ? "new" : kv.Value.ToString())}"));
        if (isPreview)
        {
            result.Details = $"PREVIEW: Would reassign {matchingParas.Count} paragraph(s) to abstractNum {targetAbstractNumId} " +
                $"(numId {instances}):\n\n{sb}\nRun without preview:true to apply.";
        }
        else
        {
            // The moved lists now share the counters of the target; keep its own lists numbered as they were.
            var restoredSequences = ListHelpers.RestoreSequences(context, numbering, targetSequences!);
            result.Details = $"Reassigned {changeCount} paragraph(s) to abstractNum {targetAbstractNumId} (numId {instances})." +
                (restoredSequences > 0
                    ? $" Kept the numbering of {restoredSequences} list sequence(s) already on abstractNum {targetAbstractNumId}."
                    : "");
            _logger.LogInformation("Bulk reassigned {Count} paragraphs to abstractNum {AbstractNumId}",
                changeCount, targetAbstractNumId);
        }
    }

    private List<(XElement Para, string ParaId, int NumId, string? Style)> FindMatchingParagraphs(
        CommandContext context, ListFilter filter)
    {
        var results = new List<(XElement, string, int, string?)>();
        var numbering = context.Structure.Numbering;
        if (numbering == null) return results;

        var numIdToAbstractNum = new Dictionary<int, int>();
        foreach (var num in numbering.Root!.Elements(Namespaces.W + "num"))
        {
            var numIdStr = num.Attribute(Namespaces.W + "numId")?.Value;
            var absNumIdStr = num.Element(Namespaces.W + "abstractNumId")?.Attribute(Namespaces.W + "val")?.Value;
            if (numIdStr != null && absNumIdStr != null &&
                int.TryParse(numIdStr, out var numId) && int.TryParse(absNumIdStr, out var absNumId))
            {
                numIdToAbstractNum[numId] = absNumId;
            }
        }

        var abstractNumIsBullet = new Dictionary<int, bool>();
        foreach (var abstractNum in numbering.Root.Elements(Namespaces.W + "abstractNum"))
        {
            var absNumIdStr = abstractNum.Attribute(Namespaces.W + "abstractNumId")?.Value;
            if (absNumIdStr != null && int.TryParse(absNumIdStr, out var absNumId))
            {
                var lvl0 = abstractNum.Elements(Namespaces.W + "lvl")
                    .FirstOrDefault(l => l.Attribute(Namespaces.W + "ilvl")?.Value == "0");
                var numFmt = lvl0?.Element(Namespaces.W + "numFmt")?.Attribute(Namespaces.W + "val")?.Value;
                abstractNumIsBullet[absNumId] = numFmt == "bullet";
            }
        }

        var body = context.Structure.Document?.Descendants(Namespaces.W + "body").FirstOrDefault();
        if (body == null) return results;

        foreach (var para in body.Descendants(Namespaces.W + "p"))
        {
            var paraId = para.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (paraId == null) continue;

            var pPr = para.Element(Namespaces.W + "pPr");
            var numPr = pPr?.Element(Namespaces.W + "numPr");
            if (numPr == null) continue;

            var numIdStr = numPr.Element(Namespaces.W + "numId")?.Attribute(Namespaces.W + "val")?.Value;
            if (numIdStr == null || !int.TryParse(numIdStr, out var numId) || numId == 0) continue;

            var styleName = pPr?.Element(Namespaces.W + "pStyle")?.Attribute(Namespaces.W + "val")?.Value;

            if (filter.Style != null)
            {
                if (!string.Equals(styleName, filter.Style, StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            if (filter.AbstractNumId.HasValue)
            {
                if (!numIdToAbstractNum.TryGetValue(numId, out var absNumId) || absNumId != filter.AbstractNumId.Value)
                    continue;
            }

            if (filter.Type != null)
            {
                if (!numIdToAbstractNum.TryGetValue(numId, out var absNumId))
                    continue;
                if (!abstractNumIsBullet.TryGetValue(absNumId, out var isBullet))
                    continue;
                var wantsBullet = filter.Type.Equals("bullet", StringComparison.OrdinalIgnoreCase);
                if (isBullet != wantsBullet)
                    continue;
            }

            if (filter.CurrentIndent.HasValue)
            {
                if (!numIdToAbstractNum.TryGetValue(numId, out var absNumId))
                    continue;
                var lvl = ListHelpers.GetListLevel(numbering, absNumId, 0);
                var currentIndent = (lvl != null ? ListHelpers.ReadLevelLeftIndent(lvl) : null) ?? 720;
                if (Math.Abs(currentIndent - filter.CurrentIndent.Value) > 20)
                    continue;
            }

            results.Add((para, paraId, numId, styleName));
        }

        return results;
    }

    private ListFilter ParseListFilter(object? filterObj)
    {
        var filter = new ListFilter();

        if (filterObj == null)
            return filter;

        if (filterObj is JsonElement jsonEl)
        {
            CommandHelpers.RequireKnownKeys(jsonEl, "edit_lists_where filter",
                "style", "current_indent", "type", "abstract_num_id", "level");
            if (jsonEl.TryGetProperty("style", out var styleProp))
                filter.Style = styleProp.GetString();
            if (jsonEl.TryGetProperty("current_indent", out var indentProp))
                filter.CurrentIndent = ListHelpers.ParseSizeToTwips(CommandHelpers.JsonText(indentProp)!);
            if (jsonEl.TryGetProperty("type", out var typeProp))
            {
                filter.Type = typeProp.ValueKind == JsonValueKind.String ? typeProp.GetString() : null;
                if (filter.Type is not ("bullet" or "numbered"))
                    throw new InvalidCommandException(
                        $"Invalid edit_lists_where type '{CommandHelpers.JsonText(typeProp)}'. Valid values: bullet, numbered");
            }
            if (jsonEl.TryGetProperty("abstract_num_id", out var absNumProp))
            {
                if (!absNumProp.TryGetInt32(out var abstractNumId))
                    throw new InvalidCommandException("edit_lists_where abstract_num_id must be an integer");
                filter.AbstractNumId = abstractNumId;
            }
            if (jsonEl.TryGetProperty("level", out var levelProp))
            {
                if (!levelProp.TryGetInt32(out var level))
                    throw new InvalidCommandException("edit_lists_where level must be an integer from 0-8");
                ListHelpers.ValidateIndentLevel(level, "edit_lists_where level");
                filter.Level = level;
            }
        }

        return filter;
    }

    private List<ListLevelMatch> FindMatchingListLevels(CommandContext context, ListFilter filter)
    {
        var matches = new List<ListLevelMatch>();
        var numbering = context.Structure.Numbering;
        if (numbering == null) return matches;

        var styleUsage = new Dictionary<int, HashSet<string>>();
        var body = context.Structure.Document?.Descendants(Namespaces.W + "body").FirstOrDefault();

        if (body != null)
        {
            foreach (var para in body.Descendants(Namespaces.W + "p"))
            {
                var pPr = para.Element(Namespaces.W + "pPr");
                var numPr = pPr?.Element(Namespaces.W + "numPr");
                if (numPr == null) continue;

                var numIdStr = numPr.Element(Namespaces.W + "numId")?.Attribute(Namespaces.W + "val")?.Value;
                if (numIdStr == null || !int.TryParse(numIdStr, out var numId) || numId == 0) continue;

                var styleName = pPr!.Element(Namespaces.W + "pStyle")?.Attribute(Namespaces.W + "val")?.Value;

                if (!styleUsage.ContainsKey(numId))
                    styleUsage[numId] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                if (!string.IsNullOrEmpty(styleName))
                    styleUsage[numId].Add(styleName);
            }
        }

        if (context.Structure.Styles?.Root != null)
        {
            foreach (var style in context.Structure.Styles.Root.Elements(Namespaces.W + "style"))
            {
                var numPr = style.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "numPr");
                if (numPr == null) continue;

                var numIdStr = numPr.Element(Namespaces.W + "numId")?.Attribute(Namespaces.W + "val")?.Value;
                if (numIdStr == null || !int.TryParse(numIdStr, out var numId) || numId == 0) continue;

                var styleId = style.Attribute(Namespaces.W + "styleId")?.Value;

                if (!styleUsage.ContainsKey(numId))
                    styleUsage[numId] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                if (!string.IsNullOrEmpty(styleId))
                    styleUsage[numId].Add(styleId);
            }
        }

        var processedLevels = new HashSet<string>();

        foreach (var abstractNum in numbering.Root!.Elements(Namespaces.W + "abstractNum"))
        {
            var absNumIdStr = abstractNum.Attribute(Namespaces.W + "abstractNumId")?.Value;
            if (absNumIdStr == null || !int.TryParse(absNumIdStr, out var abstractNumId)) continue;

            if (filter.AbstractNumId.HasValue && filter.AbstractNumId.Value != abstractNumId)
                continue;

            var usingNumIds = numbering.Root.Elements(Namespaces.W + "num")
                .Where(n => n.Element(Namespaces.W + "abstractNumId")?.Attribute(Namespaces.W + "val")?.Value == absNumIdStr)
                .Select(n => int.TryParse(n.Attribute(Namespaces.W + "numId")?.Value, out var id) ? id : 0)
                .Where(id => id > 0)
                .ToList();

            var stylesForAbsNum = usingNumIds
                .Where(styleUsage.ContainsKey)
                .SelectMany(id => styleUsage[id])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (filter.Style != null && !stylesForAbsNum.Any(s =>
                string.Equals(s, filter.Style, StringComparison.OrdinalIgnoreCase)))
                continue;

            var targetLevel = filter.Level ?? 0;
            foreach (var lvl in abstractNum.Elements(Namespaces.W + "lvl"))
            {
                var levelStr = lvl.Attribute(Namespaces.W + "ilvl")?.Value;
                if (levelStr == null || !int.TryParse(levelStr, out var level) || level != targetLevel) continue;

                var levelKey = $"{abstractNumId}:{level}";
                if (processedLevels.Contains(levelKey)) continue;
                processedLevels.Add(levelKey);

                var currentIndent = ListHelpers.ReadLevelLeftIndent(lvl) ?? 720;

                if (filter.CurrentIndent.HasValue && Math.Abs(currentIndent - filter.CurrentIndent.Value) > 20)
                    continue;

                var numFmt = lvl.Element(Namespaces.W + "numFmt")?.Attribute(Namespaces.W + "val")?.Value;
                var isBullet = numFmt == "bullet";
                if (filter.Type != null)
                {
                    var wantsBullet = filter.Type.Equals("bullet", StringComparison.OrdinalIgnoreCase);
                    if (isBullet != wantsBullet) continue;
                }

                matches.Add(new ListLevelMatch
                {
                    AbstractNumId = abstractNumId,
                    Level = level,
                    CurrentIndent = currentIndent,
                    Style = stylesForAbsNum.FirstOrDefault(),
                    IsBullet = isBullet
                });
            }
        }

        return matches;
    }

    private List<string> ApplyLevelChanges(XElement lvl, Command command, int targetLevel)
    {
        var changes = new List<string>();

        if (command.ListIndent != null || command.ListHanging != null)
        {
            var indentTwips = command.ListIndent != null ? ListHelpers.ParseSizeToTwips(command.ListIndent) : (int?)null;
            var hangingTwips = command.ListHanging != null ? ListHelpers.ParseSizeToTwips(command.ListHanging) : (int?)null;
            SetLevelIndent(ListHelpers.GetOrAddLevelIndent(lvl), indentTwips, hangingTwips);
            if (command.ListIndent != null)
                changes.Add($"indent={command.ListIndent}");
            if (command.ListHanging != null)
                changes.Add($"hanging={command.ListHanging}");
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

        return changes;
    }

    #endregion
}
