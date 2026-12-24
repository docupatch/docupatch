using System.Text;
using System.Xml.Linq;
using DocuPatch.Commands.Table;
using DocuPatch.Engine;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Views;

/// <summary>
/// TargetsView: Lists all editable element IDs organized by section and type.
/// For agents that know what they want and just need the IDs.
/// </summary>
public class TargetsView
{
    private readonly ILogger<TargetsView>? _logger;
    private DocumentStructure? _currentStructure;

    public TargetsView(ILogger<TargetsView>? logger = null)
    {
        _logger = logger;
    }

    /// <summary>
    /// Renders targets view of the document organized by section.
    /// </summary>
    public string Render(DocumentStructure structure)
    {
        _currentStructure = structure;
        var sb = new StringBuilder();
        sb.AppendLine("# Editable Targets");
        sb.AppendLine();

        _logger?.LogDebug("Rendering TargetsView for {FileName} with {SectionCount} sections",
            Path.GetFileName(structure.FilePath), structure.Sections.Count);

        // Track style usage across the document. Paragraphs without w:pStyle are keyed by "".
        var styleUsage = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        if (structure.Sections.Count > 0)
        {
            RenderSectionTargets(sb, structure, styleUsage);
        }
        else
        {
            // Fallback: no sections parsed
            _logger?.LogWarning("No sections found, falling back to unsectioned render");
            RenderUnsectionedTargets(sb, structure, styleUsage);
        }

        AnnotationView.Append(sb, structure);

        // Add style summary section
        if (styleUsage.Count > 0)
        {
            var defaultStyle = StyleDefaults.GetDefaultParagraphStyleId(structure.Styles);
            sb.AppendLine();
            sb.AppendLine("## Paragraphs by Style");
            sb.AppendLine();
            foreach (var kvp in styleUsage.OrderBy(k => k.Key))
            {
                var styleName = string.IsNullOrEmpty(kvp.Key) ? $"(none/{defaultStyle})" : kvp.Key;
                sb.AppendLine($"- **{styleName}** ({kvp.Value.Count}): {string.Join(", ", kvp.Value.Take(10))}{(kvp.Value.Count > 10 ? $" ... +{kvp.Value.Count - 10} more" : "")}");
            }
            sb.AppendLine();
            sb.AppendLine("*Use `{\"change_style\": \"FROM\", \"to\": \"TO\"}` to batch-change paragraph styles*");
        }

        return sb.ToString();
    }

    private void RenderSectionTargets(StringBuilder sb, DocumentStructure structure, Dictionary<string, List<string>> styleUsage)
    {
        // One ordered pass assigns body blocks (through content controls) to sections.
        var blocksBySection = ViewSections.BodyBlocks(structure).ToLookup(entry => entry.Section, entry => entry.Block);
        var grandTotal = 0;
        var renderedParts = new RenderedParts();

        foreach (var section in structure.Sections)
        {
            var sectionTargets = CollectBlockTargets(blocksBySection[section.Index], styleUsage);
            var headerFooterTargets = CollectHeaderFooterTargets(section, structure, styleUsage, renderedParts);

            sb.AppendLine($"## Section {section.Index}");

            var sectionTotal = RenderTargetGroup(sb, sectionTargets);
            if (section.EndParagraphId != null)
                sb.AppendLine($"Section break paragraph: {section.EndParagraphId} (edit_section target for this section)");
            // Header/footer IDs get their own labeled group so they never read as part of the body group above.
            if (headerFooterTargets.HasContent) sb.AppendLine("Headers/footers:");
            var hfTotal = RenderTargetGroup(sb, headerFooterTargets, "  ");

            grandTotal += sectionTotal + hfTotal;
            sb.AppendLine();

            _logger?.LogDebug("Section {Index}: {BodyCount} body targets, {HFCount} header/footer targets",
                section.Index, sectionTotal, hfTotal);
        }

        sb.AppendLine($"**Section listings: {grandTotal} editable elements (shared headers and footers are listed once)**");
    }

    /// <summary>
    /// Collects targets from blocks in order: paragraphs (with their text boxes) and tables
    /// (with rows inside content controls and nested tables).
    /// </summary>
    private TargetCollection CollectBlockTargets(IEnumerable<XElement> blocks, Dictionary<string, List<string>>? styleUsage)
    {
        var targets = new TargetCollection();
        var currentListItems = new List<string>();
        int? currentNumId = null;

        foreach (var element in blocks)
        {
            if (element.Name == Namespaces.W + "p")
            {
                var paraId = element.Attribute(Namespaces.W14 + "paraId")?.Value;
                if (paraId != null)
                {
                    ProcessParagraph(element, paraId, targets, ref currentListItems, ref currentNumId, styleUsage);
                }
                CollectTextBoxTargets(element, targets, styleUsage);
            }
            else if (element.Name == Namespaces.W + "tbl")
            {
                FlushListIfNeeded(targets, ref currentListItems, ref currentNumId);
                ProcessTable(element, targets, styleUsage);
            }
        }

        FlushListIfNeeded(targets, ref currentListItems, ref currentNumId);
        return targets;
    }

    private TargetCollection CollectHeaderFooterTargets(WordSection section, DocumentStructure structure,
        Dictionary<string, List<string>> styleUsage, RenderedParts renderedParts)
    {
        var targets = new TargetCollection();

        // Explicit headers/footers plus applicable ones inherited from an earlier section. A shared part's
        // IDs are listed once (where it is first used); later sections get a one-line reference.
        foreach (var entry in ViewSections.HeadersFooters(structure, section))
        {
            if (entry.Part == null)
            {
                targets.Notes.Add(entry.Title);
                continue;
            }

            if (renderedParts.Claim(entry.Part, section.Index) is int listedIn)
            {
                targets.Notes.Add(entry.ReferenceTitle(listedIn, "IDs listed above"));
                continue;
            }

            // Styles are counted once per part (where its IDs are listed).
            var partTargets = CollectPartTargets(entry.Part, styleUsage);

            // Prefix with part type for clarity
            var prefix = entry.InheritedFrom is int source ? $"{entry.Kind}, inherited from section {source}" : entry.Kind;
            foreach (var h in partTargets.Headings) targets.Headings.Add($"{h} ({prefix})");
            foreach (var p in partTargets.Paragraphs) targets.Paragraphs.Add($"{p} ({prefix})");
            foreach (var t in partTargets.TextBoxes) targets.TextBoxes.Add($"{t} ({prefix})");
            foreach (var t in partTargets.Tables) targets.Tables.Add(t);
            foreach (var t in partTargets.WrappedTables) targets.WrappedTables.Add(t);
            foreach (var l in partTargets.Lists) targets.Lists.Add(l);
        }

        return targets;
    }

    private TargetCollection CollectPartTargets(HeaderFooterPart part, Dictionary<string, List<string>>? styleUsage = null)
    {
        // Headers use w:hdr, footers use w:ftr; content controls (e.g. "Page X of Y") are seen through
        return part.Content.Root == null
            ? new TargetCollection()
            : CollectBlockTargets(ViewBlocks.Blocks(part.Content.Root), styleUsage);
    }

    /// <summary>Paragraphs and tables inside text boxes anchored in a paragraph (from mc:Choice only).</summary>
    private void CollectTextBoxTargets(XElement paragraph, TargetCollection targets, Dictionary<string, List<string>>? styleUsage)
    {
        foreach (var textBox in ViewBlocks.TextBoxes(paragraph))
        {
            foreach (var block in ViewBlocks.Blocks(textBox))
            {
                if (block.Name == Namespaces.W + "tbl")
                {
                    ProcessTable(block, targets, styleUsage);
                    continue;
                }

                var id = block.Attribute(Namespaces.W14 + "paraId")?.Value;
                if (id == null) continue;
                targets.TextBoxes.Add(id);
                TrackStyle(block, id, styleUsage);
                CollectTextBoxTargets(block, targets, styleUsage);
            }
        }
    }

    private void ProcessParagraph(XElement paragraph, string paraId, TargetCollection targets,
        ref List<string> currentListItems, ref int? currentNumId, Dictionary<string, List<string>>? styleUsage = null)
    {
        var isHeading = OutlineLevelResolver.GetHeadingLevel(paragraph, _currentStructure?.Styles).HasValue;
        var numPr = paragraph.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "numPr");

        // Track style usage (only for non-heading, non-list paragraphs)
        if (numPr == null && !isHeading)
        {
            TrackStyle(paragraph, paraId, styleUsage);
        }

        if (numPr != null && !isHeading
            && numPr.Element(Namespaces.W + "numId")?.Attribute(Namespaces.W + "val")?.Value != "0")
        {
            // List item
            var numIdStr = numPr.Element(Namespaces.W + "numId")?.Attribute(Namespaces.W + "val")?.Value;
            var numIdInt = ViewUnits.ParseIntOrDefault(numIdStr, 0);

            if (currentNumId != numIdInt && currentListItems.Count > 0)
            {
                // Flush previous list with its numId
                targets.Lists.Add((currentListItems[0], new List<string>(currentListItems), currentNumId ?? 0));
                currentListItems.Clear();
            }

            currentNumId = numIdInt;
            currentListItems.Add(paraId);
        }
        else
        {
            // Not a list item - flush any pending list
            FlushListIfNeeded(targets, ref currentListItems, ref currentNumId);

            if (isHeading)
            {
                targets.Headings.Add(paraId);
            }
            else
            {
                targets.Paragraphs.Add(paraId);
            }
        }

        // Check for images owned by this paragraph (not text-box paragraphs or mc:Fallback copies)
        var imageCount = ViewText.CountImages(paragraph);
        if (imageCount > 0)
        {
            targets.Images.Add((paraId, imageCount));
        }
    }

    private void TrackStyle(XElement paragraph, string paraId, Dictionary<string, List<string>>? styleUsage)
    {
        if (styleUsage == null) return;
        var styleKey = GetParagraphStyle(paragraph) ?? "";  // Empty string means the default paragraph style
        if (!styleUsage.TryGetValue(styleKey, out var idList))
        {
            idList = new List<string>();
            styleUsage[styleKey] = idList;
        }
        idList.Add(paraId);
    }

    private void ProcessTable(XElement table, TargetCollection targets, Dictionary<string, List<string>>? styleUsage = null)
    {
        // Rows inside row-level content controls are rows too
        var rows = ViewBlocks.Rows(table).ToList();
        var rowIds = rows
            .Select(r => r.Attribute(Namespaces.W14 + "paraId")?.Value)
            .Where(id => id != null)
            .Cast<string>()
            .ToList();

        // Check complexity
        var isComplex = table.Descendants(Namespaces.W + "gridSpan").Any() ||
                        table.Descendants(Namespaces.W + "vMerge").Any();

        // Rows inside row-level content controls cannot be targeted by row/cell/column commands (the edit
        // side rejects them), so such a table lists its cell paragraphs instead of row targets.
        var wrappedNote = ViewBlocks.WrappedRowsNote(table);
        var cellParagraphIds = new List<string>();
        if (wrappedNote != null)
        {
            targets.WrappedTables.Add((rowIds.FirstOrDefault() ?? "no-id", cellParagraphIds, wrappedNote));
        }
        else if (rowIds.Count > 0)
        {
            targets.Tables.Add((rowIds[0], rowIds, isComplex));
        }

        var nestedTables = new List<XElement>();
        var tableImages = 0;
        foreach (var row in rows)
        {
            foreach (var cell in TableHelpers.GetRowCells(row))
            {
                foreach (var block in ViewBlocks.Blocks(cell))
                {
                    if (block.Name == Namespaces.W + "tbl")
                    {
                        nestedTables.Add(block);
                        continue;
                    }

                    tableImages += ViewText.CountImages(block);
                    var paraId = block.Attribute(Namespaces.W14 + "paraId")?.Value;
                    if (paraId != null)
                    {
                        TrackStyle(block, paraId, styleUsage);
                        if (wrappedNote != null) cellParagraphIds.Add(paraId);
                    }
                    CollectTextBoxTargets(block, targets, styleUsage);
                }
            }
        }

        // Check for images in table cells
        if (tableImages > 0 && rowIds.Count > 0)
        {
            targets.Images.Add((rowIds[0], tableImages));
        }

        // Nested tables are listed as tables of their own (their rows are editable targets)
        foreach (var nested in nestedTables)
        {
            ProcessTable(nested, targets, styleUsage);
        }
    }

    private void FlushListIfNeeded(TargetCollection targets, ref List<string> currentListItems, ref int? currentNumId)
    {
        if (currentListItems.Count > 0 && currentNumId.HasValue)
        {
            targets.Lists.Add((currentListItems[0], new List<string>(currentListItems), currentNumId.Value));
            currentListItems = new List<string>();
            currentNumId = null;
        }
    }

    private int RenderTargetGroup(StringBuilder sb, TargetCollection targets, string indent = "")
    {
        var count = 0;

        if (targets.Headings.Count > 0)
        {
            sb.AppendLine($"{indent}Headings: {string.Join(", ", targets.Headings)}");
            count += targets.Headings.Count;
        }

        if (targets.Paragraphs.Count > 0)
        {
            sb.AppendLine($"{indent}Paragraphs: {string.Join(", ", targets.Paragraphs)}");
            count += targets.Paragraphs.Count;
        }

        if (targets.TextBoxes.Count > 0)
        {
            sb.AppendLine($"{indent}Text box paragraphs: {string.Join(", ", targets.TextBoxes)}");
            count += targets.TextBoxes.Count;
        }

        if (targets.Tables.Count > 0)
        {
            sb.AppendLine($"{indent}Tables:");
            foreach (var (firstRowId, rowIds, isComplex) in targets.Tables)
            {
                var complexInfo = isComplex ? " (merged/complex)" : "";
                sb.AppendLine($"{indent}  {firstRowId}: Rows: {string.Join(", ", rowIds)}{complexInfo}");
                count += rowIds.Count;
            }
        }

        if (targets.WrappedTables.Count > 0)
        {
            sb.AppendLine($"{indent}Tables with rows in content controls (no row targets):");
            foreach (var (firstRowId, paragraphIds, note) in targets.WrappedTables)
            {
                sb.AppendLine($"{indent}  {firstRowId}: Cell paragraphs: {(paragraphIds.Count > 0 ? string.Join(", ", paragraphIds) : "(none with IDs)")}");
                sb.AppendLine($"{indent}    {note}");
                count += paragraphIds.Count;
            }
        }

        if (targets.Lists.Count > 0)
        {
            sb.AppendLine($"{indent}Lists:");
            foreach (var (firstItemId, itemIds, numId) in targets.Lists)
            {
                // Show numId so users can see if lists are connected
                sb.AppendLine($"{indent}  numId={numId}: {string.Join(", ", itemIds)}");
                count += itemIds.Count;
            }
        }

        if (targets.Images.Count > 0)
        {
            sb.AppendLine($"{indent}Images:");
            foreach (var (paraId, imgCount) in targets.Images)
            {
                var countStr = imgCount > 1 ? $" ({imgCount} images)" : "";
                sb.AppendLine($"{indent}  {paraId}{countStr}");
            }
            count += targets.Images.Sum(i => i.Count);
        }

        foreach (var note in targets.Notes)
        {
            sb.AppendLine($"{indent}{note}");
        }

        return count;
    }

    private void RenderUnsectionedTargets(StringBuilder sb, DocumentStructure structure, Dictionary<string, List<string>> styleUsage)
    {
        // Collect all targets
        var body = structure.Document.Root?.Element(Namespaces.W + "body");
        var targets = body != null ? CollectBlockTargets(ViewBlocks.Blocks(body), styleUsage) : new TargetCollection();

        // Process header/footer parts
        foreach (var part in structure.HeaderFooterParts.Values)
        {
            var partTargets = CollectPartTargets(part, styleUsage);
            targets.Headings.AddRange(partTargets.Headings);
            targets.Paragraphs.AddRange(partTargets.Paragraphs);
            targets.TextBoxes.AddRange(partTargets.TextBoxes);
            targets.Tables.AddRange(partTargets.Tables);
            targets.WrappedTables.AddRange(partTargets.WrappedTables);
            targets.Lists.AddRange(partTargets.Lists);
            targets.Images.AddRange(partTargets.Images);
        }

        var total = RenderTargetGroup(sb, targets);

        sb.AppendLine();
        sb.AppendLine($"**Total: {total} editable elements**");
    }

    private string? GetParagraphStyle(XElement paragraph)
    {
        return paragraph
            .Element(Namespaces.W + "pPr")?
            .Element(Namespaces.W + "pStyle")?
            .Attribute(Namespaces.W + "val")?.Value;
    }

    /// <summary>
    /// Internal class to collect targets.
    /// </summary>
    private class TargetCollection
    {
        public List<string> Headings { get; } = new();
        public List<string> Paragraphs { get; } = new();
        public List<string> TextBoxes { get; } = new();
        public List<(string FirstId, List<string> Ids, bool IsComplex)> Tables { get; } = new();
        /// <summary>Tables with rows in content controls: cell paragraph IDs and the explanation.</summary>
        public List<(string FirstId, List<string> ParagraphIds, string Note)> WrappedTables { get; } = new();
        /// <summary>One-line notes (shared header/footer references, blank first-page headers).</summary>
        public List<string> Notes { get; } = new();
        public List<(string FirstId, List<string> Ids, int NumId)> Lists { get; } = new();
        public List<(string ParaId, int Count)> Images { get; } = new();

        public bool HasContent =>
            Headings.Count > 0 || Paragraphs.Count > 0 || TextBoxes.Count > 0 || Tables.Count > 0 ||
            WrappedTables.Count > 0 || Notes.Count > 0 || Lists.Count > 0 || Images.Count > 0;
    }
}
