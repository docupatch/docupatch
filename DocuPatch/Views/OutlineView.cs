using System.Text;
using System.Xml.Linq;
using DocuPatch.Commands.Table;
using DocuPatch.Engine;
using DocuPatch.Models;

namespace DocuPatch.Views;

/// <summary>
/// OutlineView: Minimal token view showing document structure with IDs.
/// Target: ~150 tokens for typical document.
/// Shows headings, paragraph summaries, and container elements (tables, lists).
/// Now section-aware: groups content by section and shows header/footer associations.
/// </summary>
public class OutlineView
{
    private bool _hasElementsWithoutIds = false;
    private DocumentStructure? _currentStructure;
    private ListNumberCalculator? _listNumberCalculator;
    private IndentResolver? _indentResolver;
    
    // Indent tracking for anomaly detection
    private EffectiveIndent? _lastHeadingIndent;
    private EffectiveIndent? _lastParagraphIndent;
    private bool _inListSequence;
    private bool _inHeaderFooter;  // Skip anomaly detection in headers/footers
    private string _defaultStyleId = StyleDefaults.FallbackParagraphStyleId;
    private ILookup<int, XElement>? _blocksBySection;

    /// <summary>
    /// Renders outline view of the document.
    /// </summary>
    public string Render(DocumentStructure structure)
    {
        _hasElementsWithoutIds = false;
        _currentStructure = structure;
        _listNumberCalculator = new ListNumberCalculator(structure);
        _indentResolver = new IndentResolver(structure);
        _defaultStyleId = StyleDefaults.GetDefaultParagraphStyleId(structure.Styles);
        // One ordered pass assigns body blocks (through content controls) to sections.
        _blocksBySection = ViewSections.BodyBlocks(structure).ToLookup(entry => entry.Section, entry => entry.Block);
        _lastHeadingIndent = null;
        _lastParagraphIndent = null;
        _inListSequence = false;
        _inHeaderFooter = false;
        var sb = new StringBuilder();

        // Header with section count
        var sectionInfo = structure.Sections.Count > 1 ? $" ({structure.Sections.Count} sections)" : "";
        sb.AppendLine($"# {Path.GetFileName(structure.FilePath)}{sectionInfo}");
        sb.AppendLine();

        // Render sections
        if (structure.Sections.Count == 1)
        {
            // Single section: just show outline without section header
            sb.AppendLine("## Outline");
            RenderSectionContent(sb, structure, structure.Sections[0], 0);
        }
        else
        {
            // Multiple sections: show each with its properties
            foreach (var section in structure.Sections)
            {
                RenderSectionHeader(sb, section);
                RenderSectionContent(sb, structure, section, 0);
                sb.AppendLine();
            }
        }

        // Headers and Footers (grouped by type, showing section usage)
        RenderHeadersFooters(sb, structure);

        // Stats
        sb.AppendLine();
        RenderStats(sb, structure);

        return sb.ToString();
    }

    /// <summary>
    /// Renders a section header with properties.
    /// </summary>
    private void RenderSectionHeader(StringBuilder sb, WordSection section)
    {
        var props = section.GetDescription();
        var propsStr = string.IsNullOrEmpty(props) ? "" : $" — {props}";
        sb.AppendLine($"## Section {section.Index}{propsStr}");
    }

    /// <summary>
    /// Renders content for a specific section.
    /// </summary>
    private void RenderSectionContent(StringBuilder sb, DocumentStructure structure, WordSection section, int indent)
    {
        // Render paragraphs and tables (content controls already flattened) that belong to this section
        foreach (var element in _blocksBySection?[section.Index] ?? Enumerable.Empty<XElement>())
        {
            RenderElement(sb, element, structure, indent);
        }
    }

    /// <summary>
    /// Renders headers and footers with section context.
    /// </summary>
    private void RenderHeadersFooters(StringBuilder sb, DocumentStructure structure)
    {
        if (structure.HeaderFooterParts.Count == 0)
            return;

        sb.AppendLine();
        sb.AppendLine("## Headers & Footers");

        // Group by header vs footer, then by usage type
        var headers = structure.HeaderFooterParts.Values
            .Where(p => p.PartType == "header" && p.UsedBySections.Count > 0)
            .OrderBy(p => p.UsedBySections.Values.FirstOrDefault() ?? "z")
            .ToList();

        var footers = structure.HeaderFooterParts.Values
            .Where(p => p.PartType == "footer" && p.UsedBySections.Count > 0)
            .OrderBy(p => p.UsedBySections.Values.FirstOrDefault() ?? "z")
            .ToList();

        foreach (var part in headers.Concat(footers))
        {
            var displayName = part.GetDisplayName();
            var sectionContext = part.GetSectionContext(structure.Sections.Count);
            var contextStr = string.IsNullOrEmpty(sectionContext) ? "" : $" [{sectionContext}]";

            sb.AppendLine($"### {displayName}{contextStr}");
            RenderHeaderFooterContent(sb, part.Content, 0);
        }
    }

    /// <summary>
    /// Renders content from a header or footer document.
    /// Headers use w:hdr as root, footers use w:ftr.
    /// </summary>
    private void RenderHeaderFooterContent(StringBuilder sb, XDocument doc, int indent)
    {
        var root = doc.Root;
        if (root == null) return;

        _inHeaderFooter = true;  // Skip anomaly detection for header/footer content
        
        // Headers have w:hdr root, footers have w:ftr root
        // Content is direct children, not inside w:body; content controls are seen through
        foreach (var element in ViewBlocks.Blocks(root))
        {
            RenderElement(sb, element, null, indent);
        }
        
        _inHeaderFooter = false;
    }

    private void RenderElement(StringBuilder sb, XElement element, DocumentStructure? structure, int indent)
    {
        var indentStr = new string(' ', indent * 2);
        var paraId = element.Attribute(Namespaces.W14 + "paraId")?.Value;

        if (element.Name == Namespaces.W + "p")
        {
            RenderParagraph(sb, element, paraId, indentStr);
        }
        else if (element.Name == Namespaces.W + "tbl")
        {
            RenderTable(sb, element, indentStr);
        }
        else
        {
            // Content controls and other block wrappers
            foreach (var block in ViewBlocks.BlocksOf(element))
            {
                RenderElement(sb, block, structure, indent);
            }
        }
    }

    private void RenderParagraph(StringBuilder sb, XElement paragraph, string? paraId, string indent)
    {
        var style = GetParagraphStyle(paragraph);
        var text = ViewText.SingleLine(GetParagraphText(paragraph).Trim());
        var isHeading = OutlineLevelResolver.GetHeadingLevel(paragraph, _currentStructure?.Styles).HasValue;

        // Check for images, text boxes, and shapes
        var imageInfo = GetImageInfo(paragraph);

        // Check for breaks
        var breaks = new List<string>();
        if (ViewBlocks.OwnDescendants(paragraph, Namespaces.W + "br").Any(br => br.Attribute(Namespaces.W + "type")?.Value == "page"))
            breaks.Add("[PAGE BREAK]");

        var sectionBreak = ViewSections.SectionBreakMarker(_currentStructure, paragraph);
        if (sectionBreak != null)
            breaks.Add(sectionBreak);

        var id = paraId ?? "no-id";
        var breakMarker = breaks.Count > 0 ? " " + string.Join(" ", breaks) : "";

        // Skip empty paragraphs unless they have special significance (headings, figures, breaks).
        // A break-only paragraph keeps its ID: a section-ending one is the edit_section target.
        if (string.IsNullOrEmpty(text) && !isHeading && imageInfo == null)
        {
            if (breaks.Count == 0) return;
            if (paraId == null) _hasElementsWithoutIds = true;
            sb.AppendLine(sectionBreak != null
                ? $"{indent}- [{id}]{breakMarker}"
                : $"{indent}  - [{id}]{breakMarker}");
            return;
        }

        if (paraId == null) _hasElementsWithoutIds = true;
        
        // Calculate effective indent using IndentResolver (gets the REAL rendered indent)
        var effectiveIndent = _indentResolver!.GetEffectiveIndent(paragraph);
        var indentStr = effectiveIndent.ToCompactString();
        var anomaly = DetectIndentAnomaly(effectiveIndent, isHeading, IsListItem(paragraph), style);
        var anomalyMarker = anomaly ? " 🚩" : "";
        
        // Get numId for list items
        var numId = GetNumId(paragraph);
        var numIdStr = numId != null ? $"n{numId}" : "";
        
        // Get style tag (abbreviated)
        var styleTag = GetStyleTag(style);
        
        if (isHeading)
        {
            var summary = Truncate(text, 50);
            // Check if this heading has a calculated number (style-linked numbering)
            var headingNumber = "";
            if (paraId != null && _listNumberCalculator != null)
            {
                var listNum = _listNumberCalculator.GetListNumber(paraId);
                if (listNum != null)
                {
                    headingNumber = listNum.DisplayNumber + " ";
                }
            }
            var imgMarker = imageInfo != null ? $" {imageInfo}" : "";
            sb.AppendLine($"{indent}- [{id}] {headingNumber}{style}: \"{summary}\"{imgMarker}{breakMarker}  {indentStr}{anomalyMarker}");
            _lastHeadingIndent = effectiveIndent;
            _lastParagraphIndent = null;
            _inListSequence = false;
        }
        else if (IsListItem(paragraph))
        {
            // Show list items with type indicator, numId, style, and indent
            var summary = Truncate(text, 30);
            var listType = GetListTypeMarker(paragraph);
            var meta = BuildMetaString(indentStr, numIdStr, styleTag);
            var imgMarker = imageInfo != null ? $" {imageInfo}" : "";
            sb.AppendLine($"{indent}  {listType} [{id}] \"{summary}\"{imgMarker}  {meta}{anomalyMarker}");
            if (breaks.Count > 0) sb.AppendLine($"{indent}  - [{id}]{breakMarker}");
            _inListSequence = true;
        }
        else
        {
            var summary = Truncate(text, 35);
            var imgMarker = imageInfo != null ? $" {imageInfo}" : "";
            if (!string.IsNullOrEmpty(summary) || imageInfo != null)
            {
                var meta = BuildMetaString(indentStr, null, styleTag);
                var displayText = !string.IsNullOrEmpty(summary) ? $"\"{summary}\"{imgMarker}" : imageInfo;
                sb.AppendLine($"{indent}  - [{id}] {displayText}{breakMarker}  {meta}{anomalyMarker}");
            }
            _lastParagraphIndent = effectiveIndent;
            _inListSequence = false;
        }
    }
    
    /// <summary>
    /// Gets numId from paragraph's numbering properties.
    /// </summary>
    private string? GetNumId(XElement paragraph)
    {
        // Direct or style-inherited numbering; null when the paragraph is not numbered.
        return ListNumberCalculator.ResolveParagraphNumbering(paragraph, _currentStructure?.Styles)?.NumId.ToString();
    }
    
    /// <summary>
    /// Gets abbreviated style tag for display. Returns empty for the document's default paragraph style.
    /// </summary>
    private string GetStyleTag(string? style)
    {
        if (string.IsNullOrEmpty(style) || style.Equals(_defaultStyleId, StringComparison.OrdinalIgnoreCase))
            return "";
        // Abbreviate long style names
        if (style.Length > 12)
            return style[..10] + "..";
        return style;
    }
    
    /// <summary>
    /// Builds compact metadata string: indent, numId, style.
    /// </summary>
    private static string BuildMetaString(string indent, string? numId, string? style)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(indent) && indent != "0\"") 
            parts.Add(indent);
        if (!string.IsNullOrEmpty(numId)) 
            parts.Add(numId);
        if (!string.IsNullOrEmpty(style)) 
            parts.Add(style);
        return parts.Count > 0 ? string.Join(" ", parts) : "";
    }

    private void RenderTable(StringBuilder sb, XElement table, string indent)
    {
        var rows = ViewBlocks.Rows(table).ToList();
        // Grid columns, not the first row's physical cells (merged cells and gridBefore/gridAfter differ).
        var cols = table.Element(Namespaces.W + "tblGrid")?.Elements(Namespaces.W + "gridCol").Count() ?? 0;

        var firstRowId = rows.FirstOrDefault()?.Attribute(Namespaces.W14 + "paraId")?.Value;
        if (firstRowId == null) _hasElementsWithoutIds = true;
        
        // Get table indent using IndentResolver
        var tableIndent = _indentResolver!.GetTableIndent(table);
        var indentStr = tableIndent.ToCompactString();
        var anomaly = DetectIndentAnomaly(tableIndent, false, false, null);
        var anomalyMarker = anomaly ? " 🚩" : "";
        
        sb.AppendLine($"{indent}- [{firstRowId ?? "no-id"}] Table {rows.Count}×{cols}  {indentStr}{anomalyMarker}");
        _inListSequence = false;
    }

    private string? GetParagraphStyle(XElement paragraph)
    {
        return paragraph
            .Element(Namespaces.W + "pPr")?
            .Element(Namespaces.W + "pStyle")?
            .Attribute(Namespaces.W + "val")?.Value;
    }

    private static string GetParagraphText(XElement paragraph) => ViewText.GetPlainText(paragraph);

    /// <summary>
    /// True when Word renders the paragraph as a list item: its own numPr or its style chain (List Bullet,
    /// List Number, ...) gives it a numbering instance that exists. numId 0 means "no numbering".
    /// </summary>
    private bool IsListItem(XElement paragraph)
    {
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value;
        if (paraId != null && _listNumberCalculator != null)
            return _listNumberCalculator.GetListNumber(paraId) != null;
        return ListNumberCalculator.ResolveParagraphNumbering(paragraph, _currentStructure?.Styles) != null;
    }

    /// <summary>
    /// Gets object information for a paragraph: compact markers like "[IMG 2.5\"×1.5\"]", "[FLOAT …]",
    /// "[TEXTBOX]", or "[SHAPE]", or null if it has none. Text boxes' own paragraphs and mc:Fallback
    /// copies are not counted.
    /// </summary>
    private static string? GetImageInfo(XElement paragraph)
    {
        var markers = ViewText.GetObjectMarkers(paragraph, compact: true);
        return markers.Count > 0 ? string.Join(" ", markers) : null;
    }

    /// <summary>
    /// Detects indent anomalies that might indicate formatting issues.
    /// </summary>
    private bool DetectIndentAnomaly(EffectiveIndent currentIndent, bool isHeading, bool isList, string? styleName)
    {
        // Skip anomaly detection for list items (they have their own indent logic)
        if (isList) return false;
        
        // Skip anomaly detection for headers/footers (different formatting rules)
        if (_inHeaderFooter) return false;
        
        // Skip anomaly detection for TOC styles (they're generated from field codes)
        if (styleName != null && (
            styleName.StartsWith("TOC", StringComparison.OrdinalIgnoreCase) ||
            styleName.Equals("TOCHeading", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        
        // Skip anomaly detection for explicit body text styles (Text, Text2, Text3, etc.)
        // These styles are intentionally indented differently from headings by design
        if (styleName != null && styleName.StartsWith("Text", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        
        // Anomaly 1: Body content indented MORE than the heading above it
        if (!isHeading && _lastHeadingIndent != null)
        {
            // Body text should be at same indent or less than heading (in most docs)
            // Flag if body is indented significantly more (>0.25") than heading
            if (currentIndent.LeftInches > _lastHeadingIndent.LeftInches + 0.25)
            {
                return true;
            }
        }
        
        // Anomaly 2: Sibling paragraphs with inconsistent indents
        if (!isHeading && !_inListSequence && _lastParagraphIndent != null)
        {
            // Two adjacent body paragraphs with different indents (>0.1" difference)
            var diff = Math.Abs(currentIndent.LeftInches - _lastParagraphIndent.LeftInches);
            if (diff > 0.1)
            {
                return true;
            }
        }
        
        return false;
    }

    /// <summary>
    /// Gets a compact list type marker for the outline view.
    /// Uses calculated list numbers for actual "1.", "2.", "a)", etc.
    /// Returns bullet character for bullets.
    /// </summary>
    private string GetListTypeMarker(XElement paragraph)
    {
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value;
        
        // Try to get calculated number from the calculator
        if (paraId != null && _listNumberCalculator != null)
        {
            var listNum = _listNumberCalculator.GetListNumber(paraId);
            if (listNum != null)
            {
                // Bullet glyphs are often Private Use characters of a symbol font (U+F0B7 in Symbol), which
                // do not display as text; show "-" for every bullet, as the full view does.
                return listNum.IsBullet ? "-" : listNum.DisplayNumber;
            }
        }

        // Fallback to basic detection if calculator didn't have it (paragraphs without a paraId)
        var numbering = ListNumberCalculator.ResolveParagraphNumbering(paragraph, _currentStructure?.Styles);
        if (numbering == null || _currentStructure?.Numbering == null)
            return "-";

        var numId = numbering.Value.NumId.ToString();
        var ilvl = numbering.Value.Level.ToString();

        // Find the w:num element
        var numElement = _currentStructure.Numbering.Descendants(Namespaces.W + "num")
            .FirstOrDefault(n => n.Attribute(Namespaces.W + "numId")?.Value == numId);

        if (numElement == null)
            return "-";

        // Get the abstractNumId
        var abstractNumId = numElement.Element(Namespaces.W + "abstractNumId")
            ?.Attribute(Namespaces.W + "val")?.Value;

        if (abstractNumId == null)
            return "-";

        // Find the abstractNum element
        var abstractNum = _currentStructure.Numbering.Descendants(Namespaces.W + "abstractNum")
            .FirstOrDefault(a => a.Attribute(Namespaces.W + "abstractNumId")?.Value == abstractNumId);

        if (abstractNum == null)
            return "-";

        // Find the level definition
        var lvl = abstractNum.Elements(Namespaces.W + "lvl")
            .FirstOrDefault(l => l.Attribute(Namespaces.W + "ilvl")?.Value == ilvl);

        if (lvl == null)
            return "-";

        // Check numFmt to determine if bullet or numbered
        var numFmt = lvl.Element(Namespaces.W + "numFmt")?.Attribute(Namespaces.W + "val")?.Value ?? "bullet";

        if (numFmt == "bullet")
            return "-";

        // Numbered - show abbreviated format (fallback)
        return numFmt switch
        {
            "decimal" => "#.",
            "lowerLetter" => "a)",
            "upperLetter" => "A)",
            "lowerRoman" => "i.",
            "upperRoman" => "I.",
            _ => "#."
        };
    }

    private void RenderStats(StringBuilder sb, DocumentStructure structure)
    {
        var headingCount = 0;
        var paragraphCount = 0;
        var tableCount = 0;
        var listItemCount = 0;
        var imageCount = 0;
        var wordCount = 0;

        // Headings, paragraphs, and list items count top-level blocks only (through content
        // controls); table-cell and text-box paragraphs are not body paragraphs. Every paragraph's
        // own text and images count exactly once; mc:Fallback copies are ignored.
        void CountPart(XElement? root)
        {
            if (root == null) return;

            foreach (var block in ViewBlocks.Blocks(root))
            {
                if (block.Name == Namespaces.W + "tbl")
                {
                    continue;
                }

                if (OutlineLevelResolver.GetHeadingLevel(block, structure.Styles).HasValue)
                {
                    headingCount++;
                }
                else
                {
                    paragraphCount++;
                    // Numbered headings are shown (and counted) as headings, not list items.
                    if (IsListItem(block))
                        listItemCount++;
                }
            }

            tableCount += root.Descendants(Namespaces.W + "tbl").Count(table => !ViewBlocks.InFallback(table));

            foreach (var paragraph in ViewBlocks.AllParagraphs(root))
            {
                imageCount += ViewText.CountImages(paragraph);
                var text = GetParagraphText(paragraph);
                wordCount += text.Split(new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries).Length;
            }
        }

        CountPart(structure.Document.Root?.Element(Namespaces.W + "body"));
        foreach (var part in structure.HeaderFooterParts.Values)
        {
            CountPart(part.Content.Root);
        }

        var parts = new List<string>();
        if (headingCount > 0) parts.Add($"{headingCount} headings");
        if (paragraphCount > 0) parts.Add($"{paragraphCount} paragraphs");
        if (tableCount > 0) parts.Add($"{tableCount} table{(tableCount > 1 ? "s" : "")}");
        if (listItemCount > 0) parts.Add($"{listItemCount} list items");
        if (imageCount > 0) parts.Add($"{imageCount} image{(imageCount > 1 ? "s" : "")}");

        var wordStr = wordCount > 1000 ? $"~{wordCount / 1000:F1}k" : $"~{wordCount}";
        parts.Add($"{wordStr} words");

        sb.AppendLine($"Stats: {string.Join(", ", parts)}");

        // Add style usage hint
        var styleCount = CountStylesUsed(structure);
        if (styleCount > 0)
        {
            sb.AppendLine($"Styles: {styleCount} paragraph styles in use (use view=styles for details)");
        }

        if (_hasElementsWithoutIds)
        {
            sb.AppendLine();
            sb.AppendLine("Note: [no-id] = element lacks w14:paraId (cannot be targeted by ID)");
        }
    }

    /// <summary>
    /// Counts unique paragraph styles used in the document.
    /// </summary>
    private static int CountStylesUsed(DocumentStructure structure)
    {
        var usedStyles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void CollectFromDoc(XDocument doc, string rootElement = "body")
        {
            var root = rootElement == "body"
                ? doc.Root?.Element(Namespaces.W + "body")
                : doc.Root;
            if (root == null) return;

            foreach (var para in root.Descendants(Namespaces.W + "p"))
            {
                var styleId = para.Element(Namespaces.W + "pPr")?
                    .Element(Namespaces.W + "pStyle")?
                    .Attribute(Namespaces.W + "val")?.Value;
                if (styleId != null)
                {
                    usedStyles.Add(styleId);
                }
            }
        }

        CollectFromDoc(structure.Document);
        foreach (var part in structure.HeaderFooterParts.Values)
        {
            CollectFromDoc(part.Content, "hdr");
        }

        return usedStyles.Count;
    }

    private static string Truncate(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (text.Length <= maxLength) return text;
        return text[..(maxLength - 3)] + "...";
    }
}
