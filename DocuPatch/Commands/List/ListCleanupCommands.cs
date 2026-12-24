using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands.List;

/// <summary>
/// Handles list cleanup and management operations: normalize, reassign, delete, prune, consolidate, renumber, create abstractNum.
/// </summary>
public class ListCleanupCommands
{
    private readonly ILogger<ListCleanupCommands> _logger;

    public ListCleanupCommands(ILogger<ListCleanupCommands> logger)
    {
        _logger = logger;
    }

    public void NormalizeListHierarchy(Command command, CommandContext context, CommandResult result)
    {
        var numbering = context.Structure.Numbering;
        if (numbering?.Root == null)
            throw new InvalidCommandException("Document has no numbering definitions");

        int abstractNumId;
        var target = command.NormalizeListHierarchy;

        if (target is JsonElement jsonElement)
        {
            if (jsonElement.ValueKind == JsonValueKind.Number)
            {
                abstractNumId = jsonElement.GetInt32();
            }
            else if (jsonElement.ValueKind == JsonValueKind.String)
            {
                var paraId = jsonElement.GetString()!;
                abstractNumId = GetAbstractNumIdFromParagraph(context, paraId);
            }
            else
            {
                throw new InvalidCommandException(
                    "normalize_list_hierarchy expects an abstractNumId (number) or paragraph ID (string)");
            }
        }
        else if (target is int intVal)
        {
            abstractNumId = intVal;
        }
        else if (target is string strVal)
        {
            abstractNumId = GetAbstractNumIdFromParagraph(context, strVal);
        }
        else
        {
            throw new InvalidCommandException(
                "normalize_list_hierarchy expects an abstractNumId (number) or paragraph ID (string)");
        }

        var baseIndent = command.BaseIndent ?? "0.5in";
        var increment = command.Increment ?? "0.5in";
        var baseIndentTwips = ListHelpers.ParseSizeToTwips(baseIndent);
        var incrementTwips = ListHelpers.ParseSizeToTwips(increment);

        var abstractNum = numbering.Root.Elements(Namespaces.W + "abstractNum")
            .FirstOrDefault(an => an.Attribute(Namespaces.W + "abstractNumId")?.Value == abstractNumId.ToString());

        if (abstractNum == null)
            throw new InvalidCommandException($"abstractNum {abstractNumId} not found", "Use explore(view:'lists') to see the abstractNum IDs.");

        var changes = new List<string>();
        foreach (var lvl in abstractNum.Elements(Namespaces.W + "lvl"))
        {
            var ilvlStr = lvl.Attribute(Namespaces.W + "ilvl")?.Value;
            if (!int.TryParse(ilvlStr, out var ilvl)) continue;

            var expectedIndent = baseIndentTwips + (ilvl * incrementTwips);

            var ind = ListHelpers.GetOrAddLevelIndent(lvl);

            var currentLeft = ListHelpers.ReadLevelLeftIndent(lvl) ?? 0;

            // Only the left indents are normalized (moving a numbering tab stop with them); a level's own
            // hanging indent is kept, such as the 0.125in of Word's roman levels or the 0.5in of
            // style-linked heading levels. A level without one gets Word's 0.25in (no more than the step).
            ListHelpers.SetLevelLeftIndent(ind, expectedIndent);
            if (ind.Attribute(Namespaces.W + "hanging") == null && ind.Attribute(Namespaces.W + "firstLine") == null)
                ind.SetAttributeValue(Namespaces.W + "hanging", Math.Min(360, incrementTwips));

            if (currentLeft != expectedIndent)
            {
                changes.Add($"level {ilvl}: {currentLeft / 1440.0:F2}in → {expectedIndent / 1440.0:F2}in");
            }
        }

        context.Structure.DirtyParts.Add("numbering");

        result.Details = changes.Count > 0
            ? $"Normalized abstractNum {abstractNumId}: {string.Join(", ", changes)}"
            : $"abstractNum {abstractNumId} already normalized";

        _logger.LogDebug("Normalized abstractNum {AbstractNumId} to base={BaseIndent}, increment={Increment}",
            abstractNumId, baseIndent, increment);
    }

    public void ReassignList(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.ReassignList);
        var element = context.GetTargetElement(targetId);

        if (element.Name.LocalName != "p")
            throw new InvalidCommandException($"Element {targetId} is not a paragraph");

        var pPr = element.Element(Namespaces.W + "pPr");
        var numPr = pPr?.Element(Namespaces.W + "numPr");

        if (numPr == null)
            throw new InvalidCommandException($"Paragraph {targetId} is not in a list");

        var currentNumIdStr = numPr.Element(Namespaces.W + "numId")?.Attribute(Namespaces.W + "val")?.Value;
        if (currentNumIdStr == null || !int.TryParse(currentNumIdStr, out var currentNumId))
            throw new InvalidCommandException($"Paragraph {targetId} has invalid numId");

        int newNumId;
        if (command.ToNumId.HasValue)
        {
            newNumId = command.ToNumId.Value;
            var numbering = context.Structure.Numbering;
            var numExists = numbering?.Root?.Elements(Namespaces.W + "num")
                .Any(n => n.Attribute(Namespaces.W + "numId")?.Value == newNumId.ToString()) ?? false;
            if (!numExists)
                throw new InvalidCommandException($"numId {newNumId} not found");
        }
        else if (command.ToAbstractNum.HasValue)
        {
            newNumId = ListHelpers.GetOrCreateNumIdForAbstractNum(context, command.ToAbstractNum.Value, context.IdRegistry, _logger);
        }
        else
        {
            throw new InvalidCommandException("reassign_list requires either to_num_id or to_abstract_num");
        }

        numPr.Element(Namespaces.W + "numId")!.SetAttributeValue(Namespaces.W + "val", newNumId);

        result.ModifiedId = targetId;
        result.Details = $"Reassigned {targetId} from numId {currentNumId} to {newNumId}";

        _logger.LogDebug("Reassigned {ParaId} from numId {OldNumId} to {NewNumId}",
            targetId, currentNumId, newNumId);
    }

    public void DeleteAbstractNum(Command command, CommandContext context, CommandResult result)
    {
        var abstractNumId = command.DeleteAbstractNum!.Value;
        var numbering = context.Structure.Numbering;

        if (numbering?.Root == null)
            throw new InvalidCommandException("Document has no numbering definitions");

        var abstractNum = numbering.Root.Elements(Namespaces.W + "abstractNum")
            .FirstOrDefault(an => an.Attribute(Namespaces.W + "abstractNumId")?.Value == abstractNumId.ToString());

        if (abstractNum == null)
            throw new InvalidCommandException($"abstractNumId {abstractNumId} not found", "Use explore(view:'lists') to see the abstractNum IDs.");

        var referencingNumIds = numbering.Root.Elements(Namespaces.W + "num")
            .Where(n => ListHelpers.GetNumAbstractNumId(n) == abstractNumId)
            .Select(n => int.TryParse(n.Attribute(Namespaces.W + "numId")?.Value, out var id) ? id : -1)
            .Where(id => id >= 0)
            .ToHashSet();

        // References anywhere: paragraphs in every part, tracked previous properties, and styles.
        var usingParagraphs = new List<string>();
        var usingStyles = new List<string>();
        foreach (var (part, numIdElement) in ListHelpers.EnumerateNumIdReferences(context.Structure))
        {
            if (!int.TryParse(numIdElement.Attribute(Namespaces.W + "val")?.Value, out var numId)
                || !referencingNumIds.Contains(numId))
                continue;

            if (part == "styles")
            {
                usingStyles.Add(numIdElement.Ancestors(Namespaces.W + "style").FirstOrDefault()?
                    .Attribute(Namespaces.W + "styleId")?.Value ?? "(unknown)");
            }
            else
            {
                usingParagraphs.Add(numIdElement.Ancestors(Namespaces.W + "p").FirstOrDefault()?
                    .Attribute(Namespaces.W14 + "paraId")?.Value ?? $"(in {part})");
            }
        }
        usingParagraphs = usingParagraphs.Distinct().ToList();
        usingStyles = usingStyles.Distinct().ToList();

        if (usingParagraphs.Count > 0 || usingStyles.Count > 0)
        {
            throw new InvalidCommandException(
                $"Cannot delete abstractNumId {abstractNumId}: still used by " +
                $"{usingParagraphs.Count} paragraph(s) and {usingStyles.Count} style(s). " +
                $"Reassign or unlink them first. Sample paragraphs: {string.Join(", ", usingParagraphs.Take(3))}; " +
                $"styles: {string.Join(", ", usingStyles.Take(3))}");
        }

        abstractNum.Remove();
        foreach (var num in numbering.Root.Elements(Namespaces.W + "num").ToList())
        {
            if (num.Element(Namespaces.W + "abstractNumId")?
                .Attribute(Namespaces.W + "val")?.Value == abstractNumId.ToString())
            {
                num.Remove();
            }
        }

        context.Structure.DirtyParts.Add("numbering");

        result.Details = $"Deleted abstractNumId {abstractNumId} and {referencingNumIds.Count} associated numId(s)";
        _logger.LogDebug("Deleted abstractNumId {AbstractNumId}", abstractNumId);
    }

    public void PruneUnusedLists(Command command, CommandContext context, CommandResult result)
    {
        var numbering = context.Structure.Numbering;

        if (numbering?.Root == null)
        {
            result.Details = "Document has no numbering definitions";
            return;
        }

        // A list instance is in use when any numPr references it: paragraphs in every part (body, headers,
        // footers, notes, comments), tracked previous paragraph properties (w:pPrChange), and styles.
        var usedNumIds = new HashSet<int>();
        foreach (var (_, numIdElement) in ListHelpers.EnumerateNumIdReferences(context.Structure))
        {
            if (int.TryParse(numIdElement.Attribute(Namespaces.W + "val")?.Value, out var numId))
                usedNumIds.Add(numId);
        }

        var usedAbstractNumIds = new HashSet<int>();
        foreach (var num in numbering.Root.Elements(Namespaces.W + "num"))
        {
            if (int.TryParse(num.Attribute(Namespaces.W + "numId")?.Value, out var numId)
                && usedNumIds.Contains(numId)
                && ListHelpers.GetNumAbstractNumId(num) is { } abstractId)
            {
                usedAbstractNumIds.Add(abstractId);
            }
        }

        foreach (var abstractNum in numbering.Root.Elements(Namespaces.W + "abstractNum"))
        {
            if (abstractNum.Element(Namespaces.W + "numStyleLink") != null
                && int.TryParse(abstractNum.Attribute(Namespaces.W + "abstractNumId")?.Value, out var abstractId))
            {
                usedAbstractNumIds.Add(abstractId);
            }
        }

        var unusedAbstractNums = numbering.Root.Elements(Namespaces.W + "abstractNum")
            .Where(abstractNum => int.TryParse(abstractNum.Attribute(Namespaces.W + "abstractNumId")?.Value, out var id)
                && !usedAbstractNumIds.Contains(id))
            .ToList();
        var unusedNums = numbering.Root.Elements(Namespaces.W + "num")
            .Where(num => int.TryParse(num.Attribute(Namespaces.W + "numId")?.Value, out var id)
                && !usedNumIds.Contains(id))
            .ToList();

        var abstractIds = unusedAbstractNums.Select(a => a.Attribute(Namespaces.W + "abstractNumId")!.Value).ToList();
        var numIds = unusedNums.Select(n => n.Attribute(Namespaces.W + "numId")!.Value).ToList();
        string Ids(List<string> ids) => ids.Count == 0 ? "" : $" ({string.Join(", ", ids)})";

        var preview = command.Preview == true;
        if (preview)
        {
            // Preview reports only; the batch is still saved, so nothing may be removed here.
            result.Details = $"[PREVIEW] Would delete {abstractIds.Count} unused abstractNum(s){Ids(abstractIds)} " +
                $"and {numIds.Count} unused num(s){Ids(numIds)}. Run without preview:true to apply.";
            return;
        }

        foreach (var element in unusedAbstractNums.Concat(unusedNums))
            element.Remove();

        if (abstractIds.Count > 0 || numIds.Count > 0)
            context.Structure.DirtyParts.Add("numbering");

        result.Details = $"Deleted {abstractIds.Count} unused abstractNum(s){Ids(abstractIds)} " +
            $"and {numIds.Count} unused num(s){Ids(numIds)}";

        _logger.LogDebug("Pruned {AbstractCount} abstractNums and {NumCount} nums",
            abstractIds.Count, numIds.Count);
    }

    public void ConsolidateLists(Command command, CommandContext context, CommandResult result)
    {
        var targetAbstractNumId = command.ConsolidateLists!.Value;
        var sourceAbstractNumIds = command.FromAbstractNums?.Distinct().ToArray();

        if (sourceAbstractNumIds == null || sourceAbstractNumIds.Length == 0)
            throw new InvalidCommandException("consolidate_lists requires from_abstract_nums array");

        if (sourceAbstractNumIds.Contains(targetAbstractNumId))
        {
            throw new InvalidCommandException(
                $"consolidate_lists target abstractNum {targetAbstractNumId} is also listed in from_abstract_nums. " +
                "The sources are deleted after their lists move to the target, so the target cannot be a source.",
                $"Remove {targetAbstractNumId} from from_abstract_nums.");
        }

        var numbering = context.Structure.Numbering;
        if (numbering?.Root == null)
            throw new InvalidCommandException("Document has no numbering definitions");

        if (ListHelpers.FindAbstractNum(numbering, targetAbstractNumId) == null)
            throw new InvalidCommandException($"Target abstractNumId {targetAbstractNumId} not found", "Use explore(view:'lists') to see the abstractNum IDs.");

        var missingAbstractNums = sourceAbstractNumIds
            .Where(sourceId => ListHelpers.FindAbstractNum(numbering, sourceId) == null)
            .ToList();
        var presentSources = sourceAbstractNumIds.Except(missingAbstractNums).ToHashSet();

        var sourceNums = numbering.Root.Elements(Namespaces.W + "num")
            .Where(num => ListHelpers.GetNumAbstractNumId(num) is { } abstractId && presentSources.Contains(abstractId))
            .ToList();
        var sourceNumIds = sourceNums
            .Select(num => int.TryParse(num.Attribute(Namespaces.W + "numId")?.Value, out var id) ? id : -1)
            .Where(id => id >= 0)
            .ToList();

        // Give every source list its own instance on the target so separate lists keep separate sequences
        // (and their restarts), then rewrite references in every part, including headers, footers, notes,
        // comments, tracked previous properties and styles. Each rewritten part is marked dirty.
        var targetSequences = ListHelpers.SnapshotSequences(context.Structure, targetAbstractNumId);
        var numMap = ListHelpers.MapNumsOntoAbstractNum(context, numbering, targetAbstractNumId, sourceNumIds, apply: true);
        var rewritten = ListHelpers.RewriteNumIdReferences(context.Structure, numMap);

        var deletedAbstractNums = new List<int>();
        foreach (var sourceId in sourceAbstractNumIds.Where(presentSources.Contains))
        {
            ListHelpers.FindAbstractNum(numbering, sourceId)?.Remove();
            deletedAbstractNums.Add(sourceId);
        }
        foreach (var num in sourceNums)
            num.Remove();

        // The moved lists now share the counters of the target; keep its own lists numbered as they were.
        var restoredSequences = ListHelpers.RestoreSequences(context, numbering, targetSequences);

        context.Structure.DirtyParts.Add("numbering");

        var reassignedCount = rewritten.Where(kv => kv.Key != "styles").Sum(kv => kv.Value);
        var reassignedStyleCount = rewritten.GetValueOrDefault("styles");
        var instances = string.Join(", ", numMap.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}→{kv.Value}"));

        var details = new List<string>();
        details.Add($"Consolidated {deletedAbstractNums.Count} abstractNum(s) into abstractNumId {targetAbstractNumId}");
        details.Add($"Reassigned {reassignedCount} paragraph reference(s)" +
            (numMap.Count > 0 ? $" (numId {instances})" : ""));
        if (rewritten.Keys.Any(part => part != "document" && part != "styles"))
            details.Add($"Updated parts: {string.Join(", ", rewritten.Keys.Where(part => part != "styles"))}");
        if (reassignedStyleCount > 0)
            details.Add($"Reassigned {reassignedStyleCount} style link(s)");
        if (restoredSequences > 0)
            details.Add($"Kept the numbering of {restoredSequences} list sequence(s) already on abstractNumId {targetAbstractNumId}");
        if (missingAbstractNums.Count > 0)
            details.Add($"Skipped {missingAbstractNums.Count} missing abstractNum(s): {string.Join(", ", missingAbstractNums)}");

        result.Details = string.Join(". ", details);

        _logger.LogDebug("Consolidated {SourceCount} abstractNums into {Target}, reassigned {ParaCount} paragraphs",
            deletedAbstractNums.Count, targetAbstractNumId, reassignedCount);
    }

    public void RenumberAbstractNums(Command command, CommandContext context, CommandResult result)
    {
        var numbering = context.Structure.Numbering;
        if (numbering?.Root == null)
        {
            result.Details = "Document has no numbering definitions";
            return;
        }

        var abstractNums = numbering.Root.Elements(Namespaces.W + "abstractNum").ToList();
        if (abstractNums.Count == 0)
        {
            result.Details = "No abstractNums to renumber";
            return;
        }

        var idMapping = new Dictionary<int, int>();
        var sortedAbstractNums = abstractNums
            .Select(an => (Element: an, Id: int.Parse(an.Attribute(Namespaces.W + "abstractNumId")!.Value)))
            .OrderBy(x => x.Id)
            .ToList();

        for (int i = 0; i < sortedAbstractNums.Count; i++)
        {
            idMapping[sortedAbstractNums[i].Id] = i;
        }

        var needsRenumbering = idMapping.Any(kvp => kvp.Key != kvp.Value);
        if (!needsRenumbering)
        {
            result.Details = $"AbstractNums already sequential (0-{abstractNums.Count - 1})";
            return;
        }

        foreach (var abstractNum in abstractNums)
        {
            var oldIdStr = abstractNum.Attribute(Namespaces.W + "abstractNumId")!.Value;
            var oldId = int.Parse(oldIdStr);
            var newId = idMapping[oldId];
            abstractNum.SetAttributeValue(Namespaces.W + "abstractNumId", newId);
        }

        var numElements = numbering.Root.Elements(Namespaces.W + "num").ToList();
        foreach (var num in numElements)
        {
            var abstractNumIdElement = num.Element(Namespaces.W + "abstractNumId");
            if (abstractNumIdElement != null)
            {
                var oldIdStr = abstractNumIdElement.Attribute(Namespaces.W + "val")?.Value;
                if (oldIdStr != null && int.TryParse(oldIdStr, out var oldId) && idMapping.TryGetValue(oldId, out var newId))
                {
                    abstractNumIdElement.SetAttributeValue(Namespaces.W + "val", newId);
                }
            }
        }

        context.Structure.DirtyParts.Add("numbering");

        var remapped = idMapping.Where(kvp => kvp.Key != kvp.Value).ToList();
        result.Details = $"Renumbered {remapped.Count} abstractNum(s) to sequential IDs (0-{abstractNums.Count - 1})";

        _logger.LogDebug("Renumbered {Count} abstractNums: {Mappings}",
            remapped.Count,
            string.Join(", ", remapped.Select(kvp => $"{kvp.Key}→{kvp.Value}")));
    }

    public void CreateAbstractNum(Command command, CommandContext context, CommandResult result)
    {
        var listType = command.CreateAbstractNum!.ToLowerInvariant();
        if (listType != "bullet" && listType != "numbered")
            throw new InvalidCommandException(
                $"Invalid create_abstract_num type '{command.CreateAbstractNum}'. Use 'bullet' or 'numbered'.");

        var numbering = ListHelpers.EnsureNumberingPart(context, context.IdRegistry, _logger);
        var abstractNumId = context.IdRegistry.GenerateAbstractNumId();
        var levelFormats = ListHelpers.ParseLevelFormats(command.LevelFormats);

        XElement abstractNum;
        if (listType == "bullet")
        {
            abstractNum = levelFormats.Count > 0
                ? ListHelpers.CreateCustomBulletAbstractNum(
                    abstractNumId,
                    command.BulletChar,
                    levelFormats,
                    command.ListIndent != null ? ListHelpers.ParseSizeToTwips(command.ListIndent) : null,
                    command.ListHanging != null ? ListHelpers.ParseSizeToTwips(command.ListHanging) : null)
                : ListHelpers.CreateBulletAbstractNum(abstractNumId, command.BulletChar);
        }
        else
        {
            if (levelFormats.Count > 0 || command.Legal == true)
            {
                abstractNum = ListHelpers.CreateCustomMultiLevelAbstractNum(
                    abstractNumId,
                    levelFormats,
                    command.Legal == true,
                    command.NumberFormat,
                    command.ListIndent != null ? ListHelpers.ParseSizeToTwips(command.ListIndent) : null,
                    command.ListHanging != null ? ListHelpers.ParseSizeToTwips(command.ListHanging) : null);
            }
            else
            {
                abstractNum = ListHelpers.CreateNumberedAbstractNum(abstractNumId, command.NumberFormat);
            }
        }

        var definitionHandlesGeometry = levelFormats.Count > 0
            || (listType == "numbered" && command.Legal == true);
        if (!definitionHandlesGeometry && (command.ListIndent != null || command.ListHanging != null))
        {
            var indentTwips = command.ListIndent != null ? ListHelpers.ParseSizeToTwips(command.ListIndent) : 720;
            var hangingTwips = command.ListHanging != null ? ListHelpers.ParseSizeToTwips(command.ListHanging) : 360;

            foreach (var lvl in abstractNum.Elements(Namespaces.W + "lvl"))
            {
                var ilvl = int.Parse(lvl.Attribute(Namespaces.W + "ilvl")!.Value);
                var levelIndent = indentTwips + (ilvl * 720);

                var ind = ListHelpers.GetOrAddLevelIndent(lvl);
                ind.SetAttributeValue(Namespaces.W + "left", levelIndent);
                ind.SetAttributeValue(Namespaces.W + "hanging", hangingTwips);
            }
        }

        ListHelpers.InsertAbstractNum(numbering, abstractNum);

        var numId = context.IdRegistry.GenerateNumId();
        ListHelpers.InsertNum(numbering, ListHelpers.CreateNumElement(numId, abstractNumId));

        StyleNumberingLinker.LinkLevelStyles(context, abstractNumId, numId, levelFormats);

        context.Structure.DirtyParts.Add("numbering");

        result.CreatedId = abstractNumId.ToString();
        result.Details = $"Created {listType} abstractNumId {abstractNumId} (numId {numId})";

        _logger.LogDebug("Created {Type} abstractNumId {AbstractNumId} with numId {NumId}",
            listType, abstractNumId, numId);
    }

    #region Private Methods

    private int GetAbstractNumIdFromParagraph(CommandContext context, string paraId)
    {
        var element = context.GetTargetElement(paraId);

        if (element.Name.LocalName != "p")
            throw new InvalidCommandException($"Element {paraId} is not a paragraph");

        var numPr = element.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "numPr");
        if (numPr == null)
            throw new InvalidCommandException($"Paragraph {paraId} is not in a list");

        var numIdStr = numPr.Element(Namespaces.W + "numId")?.Attribute(Namespaces.W + "val")?.Value;
        if (numIdStr == null || !int.TryParse(numIdStr, out var numId))
            throw new InvalidCommandException($"Paragraph {paraId} has invalid numId");

        var numbering = context.Structure.Numbering;
        if (numbering?.Root == null)
            throw new InvalidCommandException("Document has no numbering definitions");

        var num = numbering.Root.Elements(Namespaces.W + "num")
            .FirstOrDefault(n => n.Attribute(Namespaces.W + "numId")?.Value == numIdStr);

        if (num == null)
            throw new InvalidCommandException($"numId {numId} not found in numbering definitions");

        var abstractIdStr = num.Element(Namespaces.W + "abstractNumId")?.Attribute(Namespaces.W + "val")?.Value;
        if (abstractIdStr == null || !int.TryParse(abstractIdStr, out var abstractId))
            throw new InvalidCommandException($"numId {numId} has invalid abstractNumId reference");

        return abstractId;
    }

    #endregion
}
