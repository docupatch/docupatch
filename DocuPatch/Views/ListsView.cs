using System.Text;
using System.Xml.Linq;
using DocuPatch.Commands.List;
using DocuPatch.Engine;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Views;

/// <summary>
/// ListsView: Diagnostic view for list numbering definitions.
/// Shows all numbering definitions with indent values, paragraph counts, and potential issues.
/// Essential for diagnosing visual indentation problems in documents with lists.
/// </summary>
public class ListsView
{
    private readonly ILogger<ListsView>? _logger;
    private const int TwipsPerInch = 1440;

    public ListsView(ILogger<ListsView>? logger = null)
    {
        _logger = logger;
    }

    /// <summary>
    /// Renders a diagnostic view of all list numbering definitions in the document.
    /// </summary>
    /// <param name="structure">The document structure.</param>
    /// <param name="targetNumId">Optional: focus on a specific numId or paragraph ID.</param>
    /// <param name="includeUnused">If false (default), hides abstractNums with no paragraph usage.</param>
    public string Render(DocumentStructure structure, string? targetNumId = null, bool includeUnused = false)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# List Definitions");
        sb.AppendLine();

        if (structure.Numbering == null)
        {
            sb.AppendLine("*No numbering definitions in this document.*");
            return sb.ToString();
        }

        // Build usage map: which paragraphs use which numId
        var usageMap = BuildListUsageMap(structure);
        var styleLinks = BuildStyleLinkMap(structure);

        // Get all numId → abstractNumId mappings
        var numMappings = GetNumMappings(structure.Numbering);

        // Get all abstractNum definitions
        var abstractNums = GetAbstractNums(structure.Numbering);

        // Group numIds by their abstractNumId for analysis
        var numIdsByAbstract = numMappings
            .GroupBy(m => m.AbstractNumId)
            .ToDictionary(g => g.Key, g => g.Select(m => m.NumId).ToList());

        if (targetNumId != null)
        {
            // Render detail for specific numId
            RenderNumIdDetail(sb, targetNumId, numMappings, abstractNums, usageMap, structure);
        }
        else
        {
            // Render summary of all lists
            RenderListSummary(sb, numMappings, abstractNums, usageMap, styleLinks, structure, includeUnused);

            // Add diagnostic section for potential issues
            RenderDiagnostics(sb, numMappings, abstractNums, usageMap, structure);
        }

        return sb.ToString();
    }

    private void RenderListSummary(StringBuilder sb, List<NumMapping> numMappings, 
        Dictionary<int, AbstractNumInfo> abstractNums, Dictionary<int, List<ListUsage>> usageMap,
        Dictionary<int, HashSet<string>> styleLinks,
        DocumentStructure structure, bool includeUnused)
    {
        sb.AppendLine("## List Hierarchies (Abstract Definitions)");
        sb.AppendLine();
        sb.AppendLine("Shows the indent progression for levels 0 → 1 → 2.");
        sb.AppendLine("Use this to spot lists with broken nesting (e.g., flat indentation).");
        sb.AppendLine();

        // Group numIds by AbstractNumId
        var byAbstract = numMappings
            .GroupBy(m => m.AbstractNumId)
            .OrderBy(g => g.Key);

        int usedCount = 0;
        int unusedCount = 0;

        // Every numPr reference prune_unused_lists counts (all parts, tracked previous properties, styles of
        // any type), so the two agree on what is unused.
        var referencedNumIds = ListHelpers.EnumerateNumIdReferences(structure)
            .Select(reference => int.TryParse(reference.NumIdElement.Attribute(Namespaces.W + "val")?.Value, out var id) ? id : -1)
            .Where(id => id > 0)
            .ToHashSet();

        foreach (var group in byAbstract)
        {
            var abstractId = group.Key;
            if (!abstractNums.TryGetValue(abstractId, out var abstractInfo)) continue;

            var numIds = group.Select(m => m.NumId).OrderBy(n => n).ToList();
            var totalUsage = numIds.Sum(id => usageMap.GetValueOrDefault(id, new List<ListUsage>()).Count);
            var linkedStyles = numIds
                .Where(styleLinks.ContainsKey)
                .SelectMany(id => styleLinks[id])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(style => style)
                .ToList();
            var isUsed = totalUsage > 0 || linkedStyles.Count > 0 || numIds.Any(referencedNumIds.Contains);
            
            // Skip unused if not requested
            if (!isUsed)
            {
                unusedCount++;
                if (!includeUnused) continue;
            }
            else
            {
                usedCount++;
            }

            // Build hierarchy string
            var levels = abstractInfo.Levels.OrderBy(l => l.Level).Take(3).ToList();
            var hierarchyParts = new List<string>();
            foreach (var level in levels)
            {
                var indentInches = level.LeftIndent / (double)TwipsPerInch;
                var type = level.IsBullet ? "bull" : "num";
                hierarchyParts.Add($"{indentInches:F2}\" ({type})");
            }
            var hierarchyStr = string.Join(" → ", hierarchyParts);
            if (abstractInfo.Levels.Count > 3) hierarchyStr += " ...";

            var usedIndicator = !isUsed ? " *(unused)*" : "";
            sb.AppendLine($"### AbstractNum {abstractId}{usedIndicator}");
            sb.AppendLine($"- **Hierarchy**: {hierarchyStr}");
            
            // Show numIds with sample paragraph IDs inline
            var numIdParts = new List<string>();
            foreach (var numId in numIds)
            {
                var usage = usageMap.GetValueOrDefault(numId, new List<ListUsage>());
                if (usage.Count > 0)
                {
                    // Show first paragraph ID as sample
                    numIdParts.Add($"{numId} (e.g., `{usage[0].ParaId}`)");
                }
                else if (styleLinks.ContainsKey(numId) || referencedNumIds.Contains(numId))
                {
                    // Referenced only by a style (paragraph or numbering style) or by tracked previous
                    // properties: prune_unused_lists keeps it, so it is not unused.
                    numIdParts.Add(styleLinks.TryGetValue(numId, out var numIdStyles)
                        ? $"{numId} (no items; used by style {string.Join(", ", numIdStyles.Select(s => $"`{s}`"))})"
                        : $"{numId} (no items; still referenced)");
                }
                else
                {
                    numIdParts.Add($"{numId} *(unused)*");
                }
            }
            sb.AppendLine($"- **numIds**: {string.Join(", ", numIdParts)}");
            if (linkedStyles.Count > 0)
                sb.AppendLine($"- **Linked Styles**: {string.Join(", ", linkedStyles.Select(style => $"`{style}`"))}");
            
            sb.AppendLine($"- **Total Paragraphs**: {totalUsage}");
            
            // Show sample text from first usage
            var firstNumId = numIds.FirstOrDefault();
            var firstUsage = usageMap.GetValueOrDefault(firstNumId, new List<ListUsage>());
            if (firstUsage.Count > 0)
            {
                sb.AppendLine($"- **Sample**: \"{Truncate(firstUsage[0].TextPreview, 40)}\"");
            }
            
            // Show edit command hint
            if (totalUsage > 0 && firstUsage.Count > 0)
            {
                sb.AppendLine($"- **Edit**: `{{\"edit_list_level\": \"{firstUsage[0].ParaId}\", \"indent_level\": 0, \"list_indent\": \"X.XXin\"}}`");
            }
            else
            {
                sb.AppendLine($"- **Edit**: `{{\"edit_abstract_num\": {abstractId}, \"indent_level\": 0, \"list_indent\": \"X.XXin\"}}`");
            }
            sb.AppendLine();
        }
        
        // Summary footer
        sb.AppendLine("---");
        sb.AppendLine($"**Summary**: {usedCount} used list definition(s), {unusedCount} unused");
        if (unusedCount > 0 && !includeUnused)
        {
            sb.AppendLine($"*{unusedCount} unused abstractNums hidden. Use `{{\"view\": \"lists\", \"include_unused\": true}}` to show all.*");
        }
        sb.AppendLine();
    }

    private void RenderNumIdDetail(StringBuilder sb, string targetNumId, List<NumMapping> numMappings,
        Dictionary<int, AbstractNumInfo> abstractNums, Dictionary<int, List<ListUsage>> usageMap,
        DocumentStructure structure)
    {
        // A paragraph ID wins over a numId: paragraph IDs are 8 hex digits, and about 2% of them are
        // all decimal digits, which would otherwise be read as a numId.
        var isParagraph = structure.AllElements.ContainsKey(targetNumId);
        if (isParagraph || !int.TryParse(targetNumId, out var numIdInt))
        {
            numIdInt = 0;
            structure.AllElements.TryGetValue(targetNumId, out var para);

            if (para.Element != null)
            {
                // Direct or style-inherited numbering; numId 0 means "not numbered".
                var resolved = ListNumberCalculator.ResolveParagraphNumbering(para.Element, structure.Styles);
                if (resolved is { } numbering)
                {
                    numIdInt = numbering.NumId;
                    sb.AppendLine($"*Paragraph {targetNumId} uses numId={numIdInt}*");
                    sb.AppendLine();
                }
                else
                {
                    sb.AppendLine($"*Paragraph {targetNumId} is not in a list.*");
                    return;
                }
            }
            else
            {
                sb.AppendLine($"*Could not find element or numId: {targetNumId}*");
                return;
            }
        }

        var mapping = numMappings.FirstOrDefault(m => m.NumId == numIdInt);
        if (mapping == null)
        {
            sb.AppendLine($"*numId={numIdInt} not found in numbering definitions.*");
            return;
        }

        if (!abstractNums.TryGetValue(mapping.AbstractNumId, out var abstractInfo))
        {
            sb.AppendLine($"*abstractNumId={mapping.AbstractNumId} not found.*");
            return;
        }

        sb.AppendLine($"## numId={numIdInt} Detail");
        sb.AppendLine();
        sb.AppendLine($"- **abstractNumId**: {mapping.AbstractNumId}");
        sb.AppendLine();

        // Show all levels
        sb.AppendLine("### Level Definitions");
        sb.AppendLine();
        sb.AppendLine("| Level | Style | Type | Indent | Hanging | Symbol/Format |");
        sb.AppendLine("|-------|-------|------|--------|---------|---------------|");

        foreach (var level in abstractInfo.Levels.OrderBy(l => l.Level))
        {
            var typeStr = level.IsBullet ? "bullet" : "numbered";
            var indentStr = $"{level.LeftIndent / (double)TwipsPerInch:F2}in";
            var hangingStr = level.Hanging.HasValue ? $"{level.Hanging.Value / (double)TwipsPerInch:F2}in" : "-";
            var symbolStr = level.IsBullet ? (level.BulletChar == null ? "•" : LevelTextDisplay.Describe(level.BulletChar, level.Font)) : level.NumFormat ?? "decimal";
            
            sb.AppendLine($"| {level.Level} | {level.Style ?? "-"} | {typeStr} | {indentStr} | {hangingStr} | {symbolStr} |");
        }
        sb.AppendLine();

        // Show paragraphs using this list
        var usage = usageMap.GetValueOrDefault(numIdInt, new List<ListUsage>());
        sb.AppendLine($"### Paragraphs Using This List ({usage.Count})");
        sb.AppendLine();

        if (usage.Count == 0)
        {
            sb.AppendLine("*No paragraphs use this numbering definition.*");
        }
        else
        {
            foreach (var item in usage.Take(20))
            {
                var levelInfo = abstractInfo.Levels.FirstOrDefault(l => l.Level == item.IndentLevel);

                var styleNote = "";
                if (levelInfo != null && !item.FromStyle
                    && !IsWordPlacement(structure.Styles, item.Style, item.IndentLevel, levelInfo.LeftIndent, out var expected))
                {
                    styleNote = $" ⚠️ level indent {levelInfo.LeftIndent / (double)TwipsPerInch:F2}in, Word places this style's level {item.IndentLevel} at {expected / (double)TwipsPerInch:F2}in";
                }

                sb.AppendLine($"- [{item.ParaId}] level={item.IndentLevel}, style={item.Style ?? "(none)"}{(item.FromStyle ? " (numbered by its style)" : "")}{styleNote}");
                sb.AppendLine($"  \"{Truncate(item.TextPreview, 50)}\"");
            }

            if (usage.Count > 20)
            {
                sb.AppendLine($"  ... and {usage.Count - 20} more");
            }
        }
        sb.AppendLine();

        // Show fix commands
        sb.AppendLine("### Fix Commands");
        sb.AppendLine();
        
        if (usage.Count > 0)
        {
            var firstParaId = usage[0].ParaId;
            var level0Left = abstractInfo.Levels.FirstOrDefault(l => l.Level == 0)?.LeftIndent ?? 720;
            sb.AppendLine($"To change the level 0 indent (now {level0Left / (double)TwipsPerInch:F2}in; deeper levels move with it), set `list_indent` to the new value:");
            sb.AppendLine($"```json");
            sb.AppendLine($"{{\"edit_list_level\": \"{firstParaId}\", \"indent_level\": 0, \"list_indent\": \"{level0Left / (double)TwipsPerInch:F2}in\"}}");
            sb.AppendLine($"```");
            sb.AppendLine();
            if (usage[0].FromStyle)
                return;

            sb.AppendLine("To move it to where Word's Bullets/Numbering buttons place it for the item's style:");
            sb.AppendLine($"```json");
            sb.AppendLine($"{{\"match_list_indent\": \"{firstParaId}\"}}");
            sb.AppendLine($"```");
            sb.AppendLine();

            sb.AppendLine("To match another list's indent (match_from: an item of that list):");
            sb.AppendLine($"```json");
            sb.AppendLine($"{{\"match_list_indent\": \"{firstParaId}\", \"match_from\": \"OTHER_ITEM_ID\"}}");
            sb.AppendLine($"```");
        }
    }

    /// <summary>
    /// Whether <paramref name="left"/> is a left indent Word's Bullets/Numbering buttons give level
    /// <paramref name="level"/> of a list on a paragraph in <paramref name="styleId"/> (the same rule
    /// fix_all_list_indents applies; List Paragraph allows two placements). <paramref name="expected"/> is
    /// the preferred placement.
    /// </summary>
    private static bool IsWordPlacement(XDocument? styles, string? styleId, int level, int left, out int expected)
    {
        var style = styleId ?? StyleDefaults.GetDefaultParagraphStyleId(styles);
        var placements = ListHelpers.GetListBaseIndents(styles, style)
            .Select(baseIndent => ListHelpers.WordLevelIndent(baseIndent, level))
            .ToList();
        expected = placements[0];
        return placements.Any(placement => Math.Abs(placement - left) <= 10);
    }

    private void RenderDiagnostics(StringBuilder sb, List<NumMapping> numMappings,
        Dictionary<int, AbstractNumInfo> abstractNums, Dictionary<int, List<ListUsage>> usageMap,
        DocumentStructure structure)
    {
        var issues = new List<DiagnosticIssue>();
        var styles = structure.Styles;
        var defaultStyleId = StyleDefaults.GetDefaultParagraphStyleId(styles);

        // Each level a directly numbered paragraph uses should sit where Word's Bullets/Numbering buttons put
        // it for the paragraph's style (the rule fix_all_list_indents applies). Numbering a style supplies
        // (numbered headings) follows the style's own design and is not checked.
        foreach (var mapping in numMappings)
        {
            var usage = usageMap.GetValueOrDefault(mapping.NumId, new List<ListUsage>());
            if (!abstractNums.TryGetValue(mapping.AbstractNumId, out var abstractInfo))
                continue;

            foreach (var group in usage.Where(u => !u.FromStyle)
                         .GroupBy(u => (u.IndentLevel, Style: u.Style ?? defaultStyleId)))
            {
                var (level, style) = group.Key;
                var levelInfo = abstractInfo.Levels.FirstOrDefault(l => l.Level == level);
                if (levelInfo == null || IsWordPlacement(styles, style, level, levelInfo.LeftIndent, out var expected))
                    continue;

                issues.Add(new DiagnosticIssue
                {
                    Description = $"**numId={mapping.NumId}**, level {level}, style '{style}': list indent is " +
                        $"{levelInfo.LeftIndent / 1440.0:F2}in, but Word's Bullets/Numbering place it at {expected / 1440.0:F2}in",
                    ParaId = group.First().ParaId,
                    Level = level,
                    CurrentIndent = levelInfo.LeftIndent,
                    ExpectedIndent = expected,
                    Style = style,
                    // Moving the style is only an option for a style of its own: List Paragraph's indent is not
                    // what Word measures lists from, and the default style moves every paragraph.
                    CanAdjustStyle = !ListHelpers.IsListParagraphStyle(styles, style)
                        && !string.Equals(style, defaultStyleId, StringComparison.OrdinalIgnoreCase)
                        && levelInfo.LeftIndent - (level + 1) * 720 >= 0
                });
            }
        }

        if (issues.Count > 0)
        {
            sb.AppendLine("## ⚠️ Potential Issues Detected");
            sb.AppendLine();
            sb.AppendLine($"Found **{issues.Count} list indentation issue(s)** that may cause visual alignment problems.");
            sb.AppendLine();

            // SMART RECOMMENDATION - one command to fix all
            sb.AppendLine("### 🔧 Recommended Fix");
            sb.AppendLine();
            sb.AppendLine("**Preview first** (see what will change):");
            sb.AppendLine("```json");
            sb.AppendLine("{\"fix_all_list_indents\": true, \"preview\": true}");
            sb.AppendLine("```");
            sb.AppendLine();
            sb.AppendLine("**Apply the fix** (adjusts all list indents to match their paragraph styles):");
            sb.AppendLine("```json");
            sb.AppendLine("{\"fix_all_list_indents\": true}");
            sb.AppendLine("```");
            sb.AppendLine();
            sb.AppendLine("---");
            sb.AppendLine();

            sb.AppendLine("### Issue Details (for reference)");
            sb.AppendLine();
            sb.AppendLine("<details>");
            sb.AppendLine("<summary>Click to expand detailed issue list</summary>");
            sb.AppendLine();
            sb.AppendLine("#### Style/List Indent Mismatches");
            sb.AppendLine();
            sb.AppendLine("These list levels are not where Word's Bullets/Numbering buttons put them: " +
                "*level N indent = style indent + 0.5in × (N + 1)* (List Paragraph counts as its base style, or as itself for a paragraph that already had it)");
            sb.AppendLine();

            foreach (var issue in issues)
            {
                sb.AppendLine($"- {issue.Description}");
                sb.AppendLine();

                sb.AppendLine("  **Option A** - Move the list level to Word's placement (recommended; deeper levels move with it):");
                sb.AppendLine($"  ```json");
                sb.AppendLine($"  {{\"edit_list_level\": \"{issue.ParaId}\", \"indent_level\": {issue.Level}, \"list_indent\": \"{issue.ExpectedIndent / 1440.0:F2}in\"}}");
                sb.AppendLine($"  ```");
                sb.AppendLine();

                if (issue.CanAdjustStyle)
                {
                    // Style indent for which the current list indent is Word's placement (indent values are inches).
                    var styleIndentForCurrentList = issue.CurrentIndent - (issue.Level + 1) * 720;
                    sb.AppendLine("  **Option B** - Move the style instead (this moves every paragraph in the style):");
                    sb.AppendLine($"  ```json");
                    sb.AppendLine(FormattableString.Invariant(
                        $"  {{\"edit_style\": \"{issue.Style}\", \"indent\": {{\"left\": {styleIndentForCurrentList / 1440.0:0.###}}}}}"));
                    sb.AppendLine($"  ```");
                    sb.AppendLine();
                }
            }

            sb.AppendLine("</details>");
            sb.AppendLine();
            sb.AppendLine("---");
            sb.AppendLine();
            sb.AppendLine("### Understanding Word List Indentation");
            sb.AppendLine();
            sb.AppendLine("When you apply a bullet/number to a styled paragraph in Word:");
            sb.AppendLine("1. The paragraph style defines a base left indent (e.g., `Text2` = 0.5in)");
            sb.AppendLine("2. Word places level 0 0.5in to its right (e.g., 1.0in), each deeper level another 0.5in");
            sb.AppendLine("3. The bullet hangs in the gap between the style indent and the list indent");
            sb.AppendLine();
            sb.AppendLine("A Normal paragraph becomes List Paragraph and is measured from Normal (level 0 at 0.5in); " +
                "a paragraph that already had List Paragraph is measured from it (level 0 at 1.0in).");
            sb.AppendLine();
        }
        else
        {
            sb.AppendLine("## ✓ No Issues Detected");
            sb.AppendLine();
            sb.AppendLine("All list indentation appears consistent with paragraph styles.");
        }
    }

    private class DiagnosticIssue
    {
        public string Description { get; set; } = "";
        public string? ParaId { get; set; }
        public int Level { get; set; }
        public int CurrentIndent { get; set; }
        public int ExpectedIndent { get; set; }
        public string? Style { get; set; }
        public bool CanAdjustStyle { get; set; }
    }

    #region Helper Methods

    private Dictionary<int, List<ListUsage>> BuildListUsageMap(DocumentStructure structure)
    {
        var map = new Dictionary<int, List<ListUsage>>();
        var resolve = ListNumberCalculator.CreateParagraphNumberingResolver(structure.Styles);

        foreach (var (paraId, entry) in structure.AllElements)
        {
            var element = entry.Element;
            if (element.Name != Namespaces.W + "p") continue;

            var pPr = element.Element(Namespaces.W + "pPr");
            var style = pPr?.Element(Namespaces.W + "pStyle")?.Attribute(Namespaces.W + "val")?.Value;

            // Direct numbering, or numbering the paragraph style supplies; numId 0 means "not numbered".
            if (resolve(element) is not { } numbering) continue;
            var (numId, ilvl) = numbering;
            var fromStyle = pPr?.Element(Namespaces.W + "numPr")?.Element(Namespaces.W + "numId") == null;

            // Visible text (line breaks, special characters, field results; never deleted or instruction text)
            var text = ViewText.SingleLine(ViewText.GetPlainText(element));

            if (!map.ContainsKey(numId))
                map[numId] = new List<ListUsage>();

            map[numId].Add(new ListUsage
            {
                ParaId = paraId,
                IndentLevel = ilvl,
                Style = style,
                FromStyle = fromStyle,
                TextPreview = text
            });
        }

        return map;
    }

    private Dictionary<int, HashSet<string>> BuildStyleLinkMap(DocumentStructure structure)
    {
        var result = new Dictionary<int, HashSet<string>>();
        if (structure.Styles?.Root == null)
            return result;

        foreach (var style in structure.Styles.Root.Elements(Namespaces.W + "style"))
        {
            if (style.Attribute(Namespaces.W + "type")?.Value is string type && type != "paragraph")
                continue;
            var styleId = style.Attribute(Namespaces.W + "styleId")?.Value;
            if (string.IsNullOrEmpty(styleId)) continue;
            var numbering = ListHelpers.GetStyleNumberingInfo(structure.Styles, styleId);
            if (!numbering.HasValue) continue;
            if (!result.TryGetValue(numbering.Value.numId, out var linkedStyles))
            {
                linkedStyles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                result[numbering.Value.numId] = linkedStyles;
            }
            linkedStyles.Add(styleId);
        }

        return result;
    }

    private List<NumMapping> GetNumMappings(XDocument numbering)
    {
        return numbering.Root!
            .Elements(Namespaces.W + "num")
            .Select(n => new NumMapping
            {
                NumId = int.TryParse(n.Attribute(Namespaces.W + "numId")?.Value, out var nid) ? nid : 0,
                AbstractNumId = int.TryParse(n.Element(Namespaces.W + "abstractNumId")?
                    .Attribute(Namespaces.W + "val")?.Value, out var anid) ? anid : 0
            })
            .Where(m => m.NumId > 0)
            .ToList();
    }

    private Dictionary<int, AbstractNumInfo> GetAbstractNums(XDocument numbering)
    {
        var result = new Dictionary<int, AbstractNumInfo>();

        foreach (var abstractNum in numbering.Root!.Elements(Namespaces.W + "abstractNum"))
        {
            var idStr = abstractNum.Attribute(Namespaces.W + "abstractNumId")?.Value;
            if (idStr == null || !int.TryParse(idStr, out var id)) continue;

            var info = new AbstractNumInfo { AbstractNumId = id };

            foreach (var lvl in abstractNum.Elements(Namespaces.W + "lvl"))
            {
                var levelStr = lvl.Attribute(Namespaces.W + "ilvl")?.Value;
                if (levelStr == null || !int.TryParse(levelStr, out var level)) continue;

                var numFmt = lvl.Element(Namespaces.W + "numFmt")?.Attribute(Namespaces.W + "val")?.Value ?? "bullet";
                var lvlText = lvl.Element(Namespaces.W + "lvlText")?.Attribute(Namespaces.W + "val")?.Value;
                
                var ind = lvl.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "ind");
                var leftStr = ind?.Attribute(Namespaces.W + "start")?.Value ?? ind?.Attribute(Namespaces.W + "left")?.Value;
                var hangingStr = ind?.Attribute(Namespaces.W + "hanging")?.Value;

                info.Levels.Add(new LevelInfo
                {
                    Level = level,
                    Style = lvl.Element(Namespaces.W + "pStyle")?.Attribute(Namespaces.W + "val")?.Value,
                    IsBullet = numFmt == "bullet",
                    NumFormat = numFmt != "bullet" ? numFmt : null,
                    BulletChar = numFmt == "bullet" ? lvlText : null,
                    Font = LevelTextDisplay.LevelFont(lvl),
                    LeftIndent = leftStr != null && int.TryParse(leftStr, out var left) ? left : 720,
                    Hanging = hangingStr != null && int.TryParse(hangingStr, out var hang) ? hang : null
                });
            }

            result[id] = info;
        }

        return result;
    }

    private static string Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (text.Length <= maxLength) return text;
        return text[..(maxLength - 3)] + "...";
    }

    #endregion

    #region Helper Classes

    private class NumMapping
    {
        public int NumId { get; set; }
        public int AbstractNumId { get; set; }
    }

    private class AbstractNumInfo
    {
        public int AbstractNumId { get; set; }
        public List<LevelInfo> Levels { get; } = new();
    }

    private class LevelInfo
    {
        public int Level { get; set; }
        public string? Style { get; set; }
        public bool IsBullet { get; set; }
        public string? NumFormat { get; set; }
        public string? BulletChar { get; set; }
        public string? Font { get; set; }
        public int LeftIndent { get; set; }
        public int? Hanging { get; set; }
    }

    private class ListUsage
    {
        public string ParaId { get; set; } = "";
        public int IndentLevel { get; set; }
        public string? Style { get; set; }
        /// <summary>Numbered by its paragraph style rather than its own numPr.</summary>
        public bool FromStyle { get; set; }
        public string TextPreview { get; set; } = "";
    }

    #endregion
}
