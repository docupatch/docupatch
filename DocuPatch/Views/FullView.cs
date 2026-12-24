using System.Text;
using System.Xml.Linq;
using DocuPatch.Commands.Table;
using DocuPatch.Engine;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Views;

/// <summary>
/// FullView: Complete document content in markdown format.
/// Used when agent needs everything.
/// </summary>
public class FullView
{
    /// <summary>
    /// Maximum characters per full-view page. Larger documents are split on block boundaries;
    /// request further pages with the explore <c>page</c> parameter.
    /// </summary>
    public const int MaxPageChars = 60_000;

    private readonly ILogger<FullView>? _logger;
    private DocumentStructure? _currentStructure;
    private ListNumberCalculator? _listNumberCalculator;
    private IndentResolver? _indentResolver;
    private string _defaultStyleId = StyleDefaults.FallbackParagraphStyleId;

    /// <summary>
    /// Output offsets after which a page may end (between blocks, table rows, and annotations), each with
    /// an optional context line (given the page's end offset) for a page that starts there mid-table or
    /// mid-list, so the IDs on that page stay understandable.
    /// </summary>
    private readonly SortedDictionary<int, Func<int, string>?> _pageBreaks = new();

    /// <summary>Header/footer parts already rendered in full (shared parts are shown once).</summary>
    private RenderedParts _renderedParts = new();

    public FullView(ILogger<FullView>? logger = null)
    {
        _logger = logger;
    }

    /// <summary>
    /// Renders full document content organized by sections.
    /// When target is specified, shows detailed formatting info for that element.
    /// </summary>
    public string Render(DocumentStructure structure, string? target = null) => Render(structure, target, null);

    /// <summary>
    /// Renders full document content, split into pages of at most <see cref="MaxPageChars"/> characters
    /// (on block boundaries). <paramref name="page"/> is 1-based; null means the first page.
    /// </summary>
    public string Render(DocumentStructure structure, string? target, int? page)
    {
        // If target specified, render detailed view for that element
        if (!string.IsNullOrEmpty(target))
        {
            return RenderDetailedElement(structure, target);
        }

        var sb = new StringBuilder();
        _currentStructure = structure;
        _listNumberCalculator = new ListNumberCalculator(structure);
        _defaultStyleId = StyleDefaults.GetDefaultParagraphStyleId(structure.Styles);
        _pageBreaks.Clear();
        _renderedParts = new RenderedParts();

        _logger?.LogDebug("Rendering FullView for {FileName} with {SectionCount} sections",
            Path.GetFileName(structure.FilePath), structure.Sections.Count);

        // Header
        sb.AppendLine($"# {Path.GetFileName(structure.FilePath)}");
        sb.AppendLine();

        // Render sections
        if (structure.Sections.Count > 0)
        {
            RenderSections(sb, structure);
        }
        else
        {
            // Fallback: no sections parsed, render body directly
            _logger?.LogWarning("No sections found, falling back to body-only render");
            sb.AppendLine("## Body");
            sb.AppendLine();
            RenderBodyContent(sb, structure.Document);
        }

        MarkPageBreak(sb);
        // Breaks between annotations let long footnote/comment lists span pages.
        AnnotationView.Append(sb, structure, GetFormattedParagraphText,
            title => MarkPageBreak(sb, title == null ? null : _ => $"*({title} continued)*"));

        _logger?.LogDebug("FullView render complete");
        return Paginate(sb, structure, page);
    }

    /// <summary>
    /// Records a possible page end at the current output offset. A plain block boundary wins over a
    /// continuation at the same offset (the next page then starts with a fresh block).
    /// </summary>
    private void MarkPageBreak(StringBuilder sb, Func<int, string>? continuation = null)
    {
        if (continuation == null || !_pageBreaks.ContainsKey(sb.Length))
            _pageBreaks[sb.Length] = continuation;
    }

    /// <summary>
    /// Splits the rendered output on block boundaries into pages no longer than <see cref="MaxPageChars"/>
    /// (a single oversized block forms its own page) and returns the requested page with navigation notes.
    /// </summary>
    private string Paginate(StringBuilder sb, DocumentStructure structure, int? page)
    {
        var requested = page ?? 1;
        if (requested < 1)
            throw new Exceptions.InvalidCommandException("page must be 1 or greater");
        if (sb.Length <= MaxPageChars)
        {
            if (requested > 1)
                throw new Exceptions.InvalidCommandException($"page {requested} does not exist; the full view has 1 page");
            return sb.ToString();
        }

        var pages = new List<(int Start, int End)>();
        var start = 0;
        var lastCut = 0;
        foreach (var offset in _pageBreaks.Keys.Append(sb.Length))
        {
            if (offset <= start) continue;
            if (offset - start > MaxPageChars && lastCut > start)
            {
                pages.Add((start, lastCut));
                start = lastCut;
            }
            lastCut = offset;
        }
        if (start < sb.Length) pages.Add((start, sb.Length));

        if (requested > pages.Count)
            throw new Exceptions.InvalidCommandException(
                $"page {requested} does not exist; the full view has {pages.Count} pages");

        var (pageStart, pageEnd) = pages[requested - 1];
        var output = new StringBuilder();
        if (requested > 1)
        {
            output.AppendLine($"# {Path.GetFileName(structure.FilePath)} (page {requested} of {pages.Count})");
            output.AppendLine();
            if (_pageBreaks.TryGetValue(pageStart, out var continuation) && continuation != null)
            {
                output.AppendLine(continuation(pageEnd));
                output.AppendLine();
            }
        }
        output.Append(sb.ToString(pageStart, pageEnd - pageStart));
        output.AppendLine();
        output.AppendLine(requested < pages.Count
            ? $"*Full view page {requested} of {pages.Count}. Continue with page={requested + 1}.*"
            : $"*Full view page {requested} of {pages.Count} (end of document).*");
        return output.ToString();
    }

    /// <summary>
    /// Renders detailed formatting information for a specific element.
    /// Shows all run properties, paragraph properties, and styling details.
    /// </summary>
    private string RenderDetailedElement(DocumentStructure structure, string targetId)
    {
        _logger?.LogDebug("Rendering detailed view for element {TargetId}", targetId);
        _currentStructure = structure;
        _indentResolver = new IndentResolver(structure);

        // Find the element
        if (!structure.AllElements.TryGetValue(targetId, out var entry))
        {
            var available = structure.AllElements.Keys.Take(10).ToList();
            throw new Exceptions.ElementNotFoundException(targetId, available);
        }

        var (part, element) = entry;
        var sb = new StringBuilder();

        // Header
        var elementType = element.Name.LocalName;
        sb.AppendLine($"## Detailed: {targetId} ({elementType})");
        sb.AppendLine();

        // Render based on element type
        if (element.Name == Namespaces.W + "p")
        {
            RenderDetailedParagraph(sb, element);
        }
        else if (element.Name == Namespaces.W + "tbl")
        {
            RenderDetailedTable(sb, element);
        }
        else if (element.Name == Namespaces.W + "tr")
        {
            RenderDetailedTableRow(sb, element);
        }
        else if (element.Name == Namespaces.W + "tc")
        {
            RenderDetailedTableCell(sb, element);
        }
        else
        {
            sb.AppendLine("*Element type does not have detailed formatting view*");
            sb.AppendLine();
            sb.AppendLine($"Raw XML type: `{element.Name}`");
        }

        return sb.ToString();
    }

    private void RenderDetailedParagraph(StringBuilder sb, XElement paragraph)
    {
        // Show paragraph properties
        var pPr = paragraph.Element(Namespaces.W + "pPr");
        sb.AppendLine("### Paragraph Properties");
        if (pPr != null)
        {
            var style = pPr.Element(Namespaces.W + "pStyle")?.Attribute(Namespaces.W + "val")?.Value;
            if (style != null) sb.AppendLine($"- **Style**: {style}");

            var jc = pPr.Element(Namespaces.W + "jc")?.Attribute(Namespaces.W + "val")?.Value;
            if (jc != null) sb.AppendLine($"- **Alignment**: {jc}");

            var outlineLevel = pPr.Element(Namespaces.W + "outlineLvl")?.Attribute(Namespaces.W + "val")?.Value;
            if (outlineLevel != null) sb.AppendLine($"- **Outline Level**: {outlineLevel}");

            var numPr = pPr.Element(Namespaces.W + "numPr");
            if (numPr != null)
            {
                var numId = numPr.Element(Namespaces.W + "numId")?.Attribute(Namespaces.W + "val")?.Value;
                var ilvl = numPr.Element(Namespaces.W + "ilvl")?.Attribute(Namespaces.W + "val")?.Value ?? "0";
                sb.AppendLine($"- **List**: numId={numId}, level={ilvl}");
            }

            var spacing = pPr.Element(Namespaces.W + "spacing");
            if (spacing != null)
            {
                var before = spacing.Attribute(Namespaces.W + "before")?.Value;
                var after = spacing.Attribute(Namespaces.W + "after")?.Value;
                var line = spacing.Attribute(Namespaces.W + "line")?.Value;
                var lineRule = spacing.Attribute(Namespaces.W + "lineRule")?.Value;
                if (before != null || after != null || line != null)
                {
                    var beforePt = before != null ? $"{ViewUnits.TwipsToPoints(before)}pt" : "0";
                    var afterPt = after != null ? $"{ViewUnits.TwipsToPoints(after)}pt" : "0";
                    string lineStr;
                    if (line != null && lineRule is null or "auto" && WordUnits.TryParseNumber(line, out var lineVal))
                        lineStr = ViewUnits.Format(lineVal / 240.0, "F1");
                    else if (line != null)
                        lineStr = $"{ViewUnits.TwipsToPoints(line)}pt";
                    else
                        lineStr = "auto";
                    sb.AppendLine($"- **Spacing**: before={beforePt}, after={afterPt}, line={lineStr}");
                }
            }

            var ind = pPr.Element(Namespaces.W + "ind");
            // Note: We show EFFECTIVE indent below, not the potentially overridden pPr indent
            
            // Show the EFFECTIVE indentation (what Word actually renders)
            var effectiveIndent = _indentResolver!.GetEffectiveIndent(paragraph);
            sb.AppendLine($"- **Indentation (effective)**: {effectiveIndent.ToDetailedString()}");

            // Tab stops
            var tabs = pPr.Element(Namespaces.W + "tabs");
            if (tabs != null)
            {
                var tabStops = tabs.Elements(Namespaces.W + "tab")
                    .Select(t =>
                    {
                        var pos = t.Attribute(Namespaces.W + "pos")?.Value;
                        var tabType = t.Attribute(Namespaces.W + "val")?.Value ?? "left";
                        var leader = t.Attribute(Namespaces.W + "leader")?.Value;
                        
                        // Convert twips to inches for readability
                        var posInches = pos != null ? $"{ViewUnits.TwipsToInches(pos)}in" : "?";
                        var leaderStr = leader != null && leader != "none" ? $", {leader} leader" : "";
                        return $"{posInches} ({tabType}{leaderStr})";
                    })
                    .ToList();
                
                if (tabStops.Count > 0)
                {
                    sb.AppendLine($"- **Tabs**: {string.Join(", ", tabStops)}");
                }
            }
        }
        else
        {
            sb.AppendLine("*No paragraph properties (uses defaults)*");
        }
        sb.AppendLine();

        // Show runs with full formatting detail
        // Use Descendants to find runs even inside wrappers like SDT, smartTag, etc.
        sb.AppendLine("### Runs (Text Segments)");
        var runIndex = 0;
        // Runs of this paragraph only: not text-box paragraphs and not mc:Fallback copies.
        foreach (var run in ViewBlocks.OwnDescendants(paragraph, Namespaces.W + "r"))
        {
            // Skip runs inside hyperlinks - we show those separately; ruby base/guide runs belong to their ruby run
            if (run.Ancestors(Namespaces.W + "hyperlink").Any() || run.Ancestors(Namespaces.W + "ruby").Any())
                continue;

            runIndex++;

            // Check for drawing (image) in this run
            var drawing = run.Element(Namespaces.W + "drawing")
                ?? run.Element(Namespaces.Mc + "AlternateContent")?.Element(Namespaces.Mc + "Choice")?.Element(Namespaces.W + "drawing");
            if (drawing != null)
            {
                sb.AppendLine($"#### Run {runIndex} (Image)");
                RenderDetailedDrawing(sb, drawing);
                sb.AppendLine();
                continue;
            }

            // Text, tabs, breaks, and special characters in document order
            var text = ViewText.GetRunText(run);
            var rPr = run.Element(Namespaces.W + "rPr");

            sb.AppendLine($"#### Run {runIndex}");
            sb.AppendLine($"**Text**: \"{text}\"");
            sb.AppendLine();

            if (rPr != null)
            {
                RenderRunProperties(sb, rPr);
            }
            else
            {
                sb.AppendLine("*No run properties (uses paragraph/style defaults)*");
            }
            sb.AppendLine();
        }

        // Equations are not runs (OMML); text edits and find/replace leave them unchanged.
        var equations = MathText.Equations(paragraph).Where(math => !ViewBlocks.InFallback(math)).ToList();
        if (equations.Count > 0)
        {
            sb.AppendLine("### Equations");
            foreach (var math in equations) sb.AppendLine($"- {ViewText.EquationMarker(math)}");
            sb.AppendLine();
        }

        if (ViewSections.SectionBreakMarker(_currentStructure, paragraph) is { } sectionBreak)
        {
            sb.AppendLine("### Section Break");
            sb.AppendLine($"{sectionBreak}: this paragraph ends a section; target it with edit_section to change that section's layout.");
            sb.AppendLine();
        }

        // Show hyperlinks - use Descendants to find all
        var hyperlinks = ViewBlocks.OwnDescendants(paragraph, Namespaces.W + "hyperlink").ToList();
        if (hyperlinks.Any())
        {
            sb.AppendLine("### Hyperlinks");
            foreach (var hyperlink in hyperlinks)
            {
                var linkText = string.Concat(ViewBlocks.OwnDescendants(paragraph, Namespaces.W + "r")
                    .Where(run => run.Ancestors(Namespaces.W + "hyperlink").FirstOrDefault() == hyperlink)
                    .Select(run => ViewText.GetRunText(run)));
                var rId = hyperlink.Attribute(Namespaces.R + "id")?.Value;
                var anchor = hyperlink.Attribute(Namespaces.W + "anchor")?.Value;
                var url = _currentStructure?.ResolveHyperlinkTarget(hyperlink);

                sb.AppendLine($"- **Text**: \"{linkText}\"");
                if (url != null) sb.AppendLine($"  - URL: {url}");
                if (anchor != null) sb.AppendLine($"  - Anchor: {anchor}");
                if (rId != null) sb.AppendLine($"  - rId: {rId}");
            }
            sb.AppendLine();
        }
    }

    private void RenderRunProperties(StringBuilder sb, XElement rPr)
    {
        sb.AppendLine("**Formatting**:");
        
        // Font
        var rFonts = rPr.Element(Namespaces.W + "rFonts");
        if (rFonts != null)
        {
            var ascii = rFonts.Attribute(Namespaces.W + "ascii")?.Value;
            var hAnsi = rFonts.Attribute(Namespaces.W + "hAnsi")?.Value;
            var cs = rFonts.Attribute(Namespaces.W + "cs")?.Value;
            sb.AppendLine($"- Font: {ascii ?? hAnsi ?? cs ?? "default"}");
        }

        // Size
        var sz = rPr.Element(Namespaces.W + "sz")?.Attribute(Namespaces.W + "val")?.Value;
        if (sz != null)
        {
            // Word stores sizes in half-points
            sb.AppendLine($"- Size: {ViewUnits.HalfPointsToPoints(sz)}pt");
        }

        // Bold
        var bold = rPr.Element(Namespaces.W + "b");
        if (bold != null)
        {
            var val = bold.Attribute(Namespaces.W + "val")?.Value;
            sb.AppendLine($"- Bold: {(StyleDefaults.IsOn(val) ? "on" : "off")}");
        }

        // Italic
        var italic = rPr.Element(Namespaces.W + "i");
        if (italic != null)
        {
            var val = italic.Attribute(Namespaces.W + "val")?.Value;
            sb.AppendLine($"- Italic: {(StyleDefaults.IsOn(val) ? "on" : "off")}");
        }

        // Underline
        var underline = rPr.Element(Namespaces.W + "u");
        if (underline != null)
        {
            var val = underline.Attribute(Namespaces.W + "val")?.Value ?? "single";
            sb.AppendLine($"- Underline: {val}");
        }

        // Strikethrough
        var strike = rPr.Element(Namespaces.W + "strike");
        if (strike != null) sb.AppendLine($"- Strikethrough: {OnOff(strike)}");

        var dstrike = rPr.Element(Namespaces.W + "dstrike");
        if (dstrike != null) sb.AppendLine($"- Double Strikethrough: {OnOff(dstrike)}");

        // Color
        var color = rPr.Element(Namespaces.W + "color");
        if (ThemeColors.Describe(color) is { } colorText)
            sb.AppendLine(color!.Attribute(Namespaces.W + "themeColor") != null
                ? $"- Color: theme {colorText}"
                : $"- Color: {colorText}");

        // Highlight
        var highlight = rPr.Element(Namespaces.W + "highlight");
        if (highlight != null)
        {
            var val = highlight.Attribute(Namespaces.W + "val")?.Value;
            sb.AppendLine($"- Highlight: {val}");
        }

        // Shading (background color)
        var shd = rPr.Element(Namespaces.W + "shd");
        if (shd != null)
        {
            var fill = shd.Attribute(Namespaces.W + "fill")?.Value;
            if (fill != null && fill != "auto")
                sb.AppendLine($"- Background: #{fill}");
        }

        // Subscript/Superscript
        var vertAlign = rPr.Element(Namespaces.W + "vertAlign");
        if (vertAlign != null)
        {
            var val = vertAlign.Attribute(Namespaces.W + "val")?.Value;
            sb.AppendLine($"- Vertical Align: {val}");
        }

        // Caps
        var caps = rPr.Element(Namespaces.W + "caps");
        if (caps != null) sb.AppendLine($"- All Caps: {OnOff(caps)}");

        var smallCaps = rPr.Element(Namespaces.W + "smallCaps");
        if (smallCaps != null) sb.AppendLine($"- Small Caps: {OnOff(smallCaps)}");

        // Character style
        var rStyle = rPr.Element(Namespaces.W + "rStyle")?.Attribute(Namespaces.W + "val")?.Value;
        if (rStyle != null) sb.AppendLine($"- Character Style: {rStyle}");
    }

    private static string OnOff(XElement toggle) =>
        StyleDefaults.IsOn(toggle.Attribute(Namespaces.W + "val")?.Value) ? "on" : "off";

    /// <summary>
    /// Renders detailed drawing (image) information for the detailed element view.
    /// </summary>
    private void RenderDetailedDrawing(StringBuilder sb, XElement drawing)
    {
        var inline = drawing.Element(Namespaces.Wp + "inline");
        var anchor = drawing.Element(Namespaces.Wp + "anchor");
        var container = inline ?? anchor;
        
        if (container == null)
        {
            sb.AppendLine("**Type**: Unknown drawing format");
            return;
        }

        var imgType = anchor != null ? "Floating" : "Inline";
        sb.AppendLine($"**Type**: {imgType}");
        
        // Size (extent)
        var extent = container.Element(Namespaces.Wp + "extent");
        if (extent != null)
        {
            var cx = extent.Attribute("cx")?.Value;
            var cy = extent.Attribute("cy")?.Value;
            
            if (cx != null && cy != null && 
                long.TryParse(cx, out var cxEmu) && 
                long.TryParse(cy, out var cyEmu))
            {
                var widthIn = cxEmu / 914400.0;
                var heightIn = cyEmu / 914400.0;
                sb.AppendLine($"**Size**: {widthIn:F2}\" × {heightIn:F2}\" ({cxEmu} × {cyEmu} EMU)");
            }
        }
        
        // Doc properties
        var docPr = container.Element(Namespaces.Wp + "docPr");
        if (docPr != null)
        {
            var id = docPr.Attribute("id")?.Value;
            var name = docPr.Attribute("name")?.Value;
            var descr = docPr.Attribute("descr")?.Value;
            
            if (id != null) sb.AppendLine($"**ID**: {id}");
            if (!string.IsNullOrEmpty(name)) sb.AppendLine($"**Name**: {name}");
            if (!string.IsNullOrEmpty(descr)) sb.AppendLine($"**Alt Text**: {descr}");
        }
        
        // Floating position info
        if (anchor != null)
        {
            sb.AppendLine();
            sb.AppendLine("**Position Properties**:");
            
            var behindDoc = anchor.Attribute("behindDoc")?.Value == "1";
            var allowOverlap = anchor.Attribute("allowOverlap")?.Value == "1";
            var layoutInCell = anchor.Attribute("layoutInCell")?.Value == "1";
            var locked = anchor.Attribute("locked")?.Value == "1";
            
            sb.AppendLine($"- Behind text: {behindDoc}");
            sb.AppendLine($"- Allow overlap: {allowOverlap}");
            if (layoutInCell) sb.AppendLine($"- Layout in cell: {layoutInCell}");
            if (locked) sb.AppendLine($"- Locked: {locked}");
            
            var positionH = anchor.Element(Namespaces.Wp + "positionH");
            if (positionH != null)
            {
                var relFrom = positionH.Attribute("relativeFrom")?.Value;
                var posOffset = positionH.Element(Namespaces.Wp + "posOffset")?.Value;
                var align = positionH.Element(Namespaces.Wp + "align")?.Value;
                
                if (align != null)
                    sb.AppendLine($"- Horizontal: {align} relative to {relFrom}");
                else if (posOffset != null && int.TryParse(posOffset, out var offsetEmu))
                    sb.AppendLine($"- Horizontal: {offsetEmu / 914400.0:F2}\" from {relFrom}");
            }
            
            var positionV = anchor.Element(Namespaces.Wp + "positionV");
            if (positionV != null)
            {
                var relFrom = positionV.Attribute("relativeFrom")?.Value;
                var posOffset = positionV.Element(Namespaces.Wp + "posOffset")?.Value;
                var align = positionV.Element(Namespaces.Wp + "align")?.Value;
                
                if (align != null)
                    sb.AppendLine($"- Vertical: {align} relative to {relFrom}");
                else if (posOffset != null && int.TryParse(posOffset, out var offsetEmu))
                    sb.AppendLine($"- Vertical: {offsetEmu / 914400.0:F2}\" from {relFrom}");
            }
            
            // Wrap type
            var wrapTypes = new[] { "wrapNone", "wrapSquare", "wrapTight", "wrapThrough", "wrapTopAndBottom" };
            foreach (var wrapType in wrapTypes)
            {
                var wrap = anchor.Element(Namespaces.Wp + wrapType);
                if (wrap != null)
                {
                    sb.AppendLine($"- Text wrap: {wrapType.Replace("wrap", "")}");
                    break;
                }
            }
        }
        
        // Try to get image relationship info
        var blip = drawing.Descendants(Namespaces.A + "blip").FirstOrDefault();
        if (blip != null)
        {
            var rEmbed = blip.Attribute(Namespaces.R + "embed")?.Value;
            var rLink = blip.Attribute(Namespaces.R + "link")?.Value;
            
            if (rEmbed != null) sb.AppendLine($"**Embedded**: rId={rEmbed}");
            if (rLink != null) sb.AppendLine($"**Linked**: rId={rLink}");
        }
    }

    private void RenderDetailedTable(StringBuilder sb, XElement table)
    {
        sb.AppendLine("### Table Properties");
        
        var tblPr = table.Element(Namespaces.W + "tblPr");
        if (tblPr != null)
        {
            var style = tblPr.Element(Namespaces.W + "tblStyle")?.Attribute(Namespaces.W + "val")?.Value;
            if (style != null) sb.AppendLine($"- **Style**: {style}");

            var width = tblPr.Element(Namespaces.W + "tblW");
            if (width != null)
            {
                var w = width.Attribute(Namespaces.W + "w")?.Value;
                var type = width.Attribute(Namespaces.W + "type")?.Value;
                sb.AppendLine($"- **Width**: {w} ({type})");
            }

            var jc = tblPr.Element(Namespaces.W + "jc")?.Attribute(Namespaces.W + "val")?.Value;
            if (jc != null) sb.AppendLine($"- **Alignment**: {jc}");

            var look = tblPr.Element(Namespaces.W + "tblLook");
            if (look != null)
            {
                var firstRow = look.Attribute(Namespaces.W + "firstRow")?.Value == "1";
                var lastRow = look.Attribute(Namespaces.W + "lastRow")?.Value == "1";
                var firstCol = look.Attribute(Namespaces.W + "firstColumn")?.Value == "1";
                var lastCol = look.Attribute(Namespaces.W + "lastColumn")?.Value == "1";
                var bands = look.Attribute(Namespaces.W + "noHBand")?.Value != "1";
                sb.AppendLine($"- **Look**: headerRow={firstRow}, totalRow={lastRow}, firstCol={firstCol}, lastCol={lastCol}, bandedRows={bands}");
            }
        }
        sb.AppendLine();

        // Count structure
        var rows = ViewBlocks.Rows(table).ToList();
        sb.AppendLine("### Structure");
        sb.AppendLine($"- **Rows**: {rows.Count}");
        if (rows.Any())
        {
            var colCount = TableHelpers.GetRowCells(rows.First()).Count;
            sb.AppendLine($"- **Columns**: {colCount}");
        }
        sb.AppendLine();

        // List row IDs for drilling down
        sb.AppendLine("### Row IDs (use for detailed drill-down)");
        foreach (var row in rows)
        {
            var rowId = row.Attribute(Namespaces.W14 + "paraId")?.Value ?? "?";
            var rowCells = TableHelpers.GetRowCells(row);
            var cellCount = rowCells.Count;
            var firstCell = rowCells.FirstOrDefault();
            var firstCellText = firstCell != null ? GetCellText(firstCell) : "";
            if (firstCellText.Length > 30) firstCellText = firstCellText.Substring(0, 30) + "...";
            sb.AppendLine($"- `{rowId}` ({cellCount} cells): \"{firstCellText}\"");
        }
    }

    private void RenderDetailedTableRow(StringBuilder sb, XElement row)
    {
        sb.AppendLine("### Row Properties");
        
        var trPr = row.Element(Namespaces.W + "trPr");
        if (trPr != null)
        {
            var height = trPr.Element(Namespaces.W + "trHeight");
            if (height != null)
            {
                var val = height.Attribute(Namespaces.W + "val")?.Value;
                var rule = height.Attribute(Namespaces.W + "hRule")?.Value;
                sb.AppendLine($"- **Height**: {val} ({rule ?? "auto"})");
            }

            var header = trPr.Element(Namespaces.W + "tblHeader");
            if (header != null) sb.AppendLine("- **Header Row**: yes");

            var cantSplit = trPr.Element(Namespaces.W + "cantSplit");
            if (cantSplit != null) sb.AppendLine("- **Can't Split**: yes");
        }
        else
        {
            sb.AppendLine("*No explicit row properties*");
        }
        sb.AppendLine();

        // List cells
        sb.AppendLine("### Cells");
        var cells = TableHelpers.GetRowCells(row);
        for (int i = 0; i < cells.Count; i++)
        {
            var cell = cells[i];
            var cellId = cell.Attribute(Namespaces.W14 + "paraId")?.Value ?? $"[{i}]";
            var text = GetCellText(cell);
            if (text.Length > 50) text = text.Substring(0, 50) + "...";

            sb.AppendLine($"#### Cell {i + 1} (`{cellId}`)");
            sb.AppendLine($"**Content**: \"{text}\"");

            var tcPr = cell.Element(Namespaces.W + "tcPr");
            if (tcPr != null)
            {
                var width = tcPr.Element(Namespaces.W + "tcW");
                if (width != null)
                {
                    var w = width.Attribute(Namespaces.W + "w")?.Value;
                    var type = width.Attribute(Namespaces.W + "type")?.Value;
                    sb.AppendLine($"- Width: {w} ({type})");
                }

                var vMerge = tcPr.Element(Namespaces.W + "vMerge");
                if (vMerge != null)
                {
                    var val = vMerge.Attribute(Namespaces.W + "val")?.Value ?? "continue";
                    sb.AppendLine($"- Vertical Merge: {val}");
                }

                var gridSpan = tcPr.Element(Namespaces.W + "gridSpan")?.Attribute(Namespaces.W + "val")?.Value;
                if (gridSpan != null) sb.AppendLine($"- Column Span: {gridSpan}");

                var shd = tcPr.Element(Namespaces.W + "shd");
                if (shd != null)
                {
                    var fill = shd.Attribute(Namespaces.W + "fill")?.Value;
                    if (fill != null && fill != "auto") sb.AppendLine($"- Background: #{fill}");
                }

                var vAlign = tcPr.Element(Namespaces.W + "vAlign")?.Attribute(Namespaces.W + "val")?.Value;
                if (vAlign != null) sb.AppendLine($"- Vertical Align: {vAlign}");
            }
            sb.AppendLine();
        }
    }

    private void RenderDetailedTableCell(StringBuilder sb, XElement cell)
    {
        sb.AppendLine("### Cell Properties");
        
        var tcPr = cell.Element(Namespaces.W + "tcPr");
        if (tcPr != null)
        {
            var width = tcPr.Element(Namespaces.W + "tcW");
            if (width != null)
            {
                var w = width.Attribute(Namespaces.W + "w")?.Value;
                var type = width.Attribute(Namespaces.W + "type")?.Value;
                sb.AppendLine($"- **Width**: {w} ({type})");
            }

            var vMerge = tcPr.Element(Namespaces.W + "vMerge");
            if (vMerge != null)
            {
                var val = vMerge.Attribute(Namespaces.W + "val")?.Value ?? "continue";
                sb.AppendLine($"- **Vertical Merge**: {val}");
            }

            var gridSpan = tcPr.Element(Namespaces.W + "gridSpan")?.Attribute(Namespaces.W + "val")?.Value;
            if (gridSpan != null) sb.AppendLine($"- **Column Span**: {gridSpan}");

            var shd = tcPr.Element(Namespaces.W + "shd");
            if (shd != null)
            {
                var fill = shd.Attribute(Namespaces.W + "fill")?.Value;
                if (fill != null && fill != "auto") sb.AppendLine($"- **Background**: #{fill}");
            }

            var vAlign = tcPr.Element(Namespaces.W + "vAlign")?.Attribute(Namespaces.W + "val")?.Value;
            if (vAlign != null) sb.AppendLine($"- **Vertical Align**: {vAlign}");

            var borders = tcPr.Element(Namespaces.W + "tcBorders");
            if (borders != null)
            {
                sb.AppendLine("- **Borders**:");
                foreach (var border in borders.Elements())
                {
                    var side = border.Name.LocalName;
                    var val = border.Attribute(Namespaces.W + "val")?.Value;
                    var sz = border.Attribute(Namespaces.W + "sz")?.Value;
                    var color = border.Attribute(Namespaces.W + "color")?.Value;
                    sb.AppendLine($"  - {side}: {val}, size={sz}, color={color}");
                }
            }
        }
        else
        {
            sb.AppendLine("*No explicit cell properties*");
        }
        sb.AppendLine();

        // Show paragraphs in cell (including those inside content controls); nested tables by ID
        sb.AppendLine("### Cell Content (Paragraphs)");
        var blocks = ViewBlocks.Blocks(cell).ToList();
        var paragraphNumber = 0;
        foreach (var block in blocks)
        {
            if (block.Name == Namespaces.W + "tbl")
            {
                var rows = ViewBlocks.Rows(block).ToList();
                var columns = rows.Count > 0 ? TableHelpers.GetRowCells(rows[0]).Count : 0;
                sb.AppendLine($"#### Nested table (`{ViewBlocks.FirstRowId(block) ?? "no-id"}`, {rows.Count}×{columns})");
                sb.AppendLine();
                continue;
            }

            paragraphNumber++;
            var paraId = block.Attribute(Namespaces.W14 + "paraId")?.Value ?? $"[{paragraphNumber - 1}]";
            sb.AppendLine($"#### Paragraph {paragraphNumber} (`{paraId}`)");
            RenderDetailedParagraph(sb, block);
        }
    }

    private void RenderSections(StringBuilder sb, DocumentStructure structure)
    {
        // One ordered pass assigns every body block (through content controls) to its section.
        var blocksBySection = ViewSections.BodyBlocks(structure).ToLookup(entry => entry.Section, entry => entry.Block);

        foreach (var section in structure.Sections)
        {
            RenderSectionHeader(sb, section, structure);
            MarkPageBreak(sb);
            RenderBlocks(sb, blocksBySection[section.Index]);
            RenderSectionHeadersFooters(sb, section, structure);
        }
    }

    private void RenderSectionHeader(StringBuilder sb, WordSection section, DocumentStructure structure)
    {
        sb.AppendLine($"## Section {section.Index}");
        
        // Section properties
        var props = new List<string>();
        if (!string.IsNullOrEmpty(section.Orientation) && section.Orientation != "portrait")
        {
            props.Add(section.Orientation);
        }
        if (section.Columns > 1)
        {
            props.Add($"{section.Columns} columns");
        }
        if (section.Index == structure.Sections.Count)
        {
            props.Add("final");
        }
        
        if (props.Count > 0)
        {
            sb.AppendLine($"*Properties: {string.Join(", ", props)}*");
        }
        sb.AppendLine();

        _logger?.LogDebug("Rendering Section {Index} with {ElementCount} elements",
            section.Index, section.ElementIds.Count);
    }

    /// <summary>
    /// Renders paragraphs and tables in order (content controls already flattened by ViewBlocks),
    /// grouping consecutive list items. Each block end is a possible page boundary.
    /// </summary>
    private void RenderBlocks(StringBuilder sb, IEnumerable<XElement> blocks)
    {
        var inList = false;

        foreach (var element in blocks)
        {
            if (element.Name == Namespaces.W + "tbl")
            {
                if (inList)
                {
                    sb.AppendLine();
                    inList = false;
                }
                RenderTable(sb, element);
                MarkPageBreak(sb);
                continue;
            }

            var isListItem = IsListItem(element);
            if (inList && !isListItem)
            {
                sb.AppendLine();
                inList = false;
            }
            else if (!inList && isListItem)
            {
                inList = true;
            }

            RenderParagraph(sb, element, inList);
            MarkPageBreak(sb);
        }

        if (inList) sb.AppendLine();
    }

    private void RenderSectionHeadersFooters(StringBuilder sb, WordSection section, DocumentStructure structure)
    {
        // Explicit headers/footers of this section plus applicable ones inherited ("Link to Previous")
        // from an earlier section; inherited parts are shared, so editing them changes every section using them.
        // A shared part's content is rendered once (where it is first used) and referenced afterwards.
        foreach (var entry in ViewSections.HeadersFooters(structure, section))
        {
            if (entry.Part == null)
            {
                sb.AppendLine($"### {entry.Title}");
                sb.AppendLine();
                continue;
            }

            if (_renderedParts.Claim(entry.Part, section.Index) is int shownIn)
            {
                sb.AppendLine($"### {entry.ReferenceTitle(shownIn, "shown above")}");
                sb.AppendLine();
                continue;
            }

            sb.AppendLine($"### {entry.Title}");
            sb.AppendLine();
            RenderHeaderFooterContent(sb, entry.Part.Content);
            MarkPageBreak(sb);
        }
    }

    private void RenderHeaderFooterContent(StringBuilder sb, XDocument doc)
    {
        if (doc.Root == null) return;

        // Headers use w:hdr as root, footers use w:ftr - content is direct children
        _logger?.LogDebug("Rendering header/footer content with root element: {RootName}", doc.Root.Name.LocalName);
        RenderBlocks(sb, ViewBlocks.Blocks(doc.Root));
    }

    private void RenderBodyContent(StringBuilder sb, XDocument doc)
    {
        var body = doc.Root?.Element(Namespaces.W + "body");
        if (body == null) return;
        RenderBlocks(sb, ViewBlocks.Blocks(body));
    }

    private void RenderParagraph(StringBuilder sb, XElement paragraph, bool inList)
    {
        var pieces = ViewText.GetPieces(paragraph, _currentStructure);
        // A section-ending paragraph is always shown (with its ID) so edit_section can target it.
        if (ViewSections.SectionBreakMarker(_currentStructure, paragraph) is { } sectionBreak)
        {
            if (pieces.Any(piece => piece.Kind != PieceKind.TextBox)) pieces.Add(new TextPiece(PieceKind.Text, " "));
            pieces.Add(new TextPiece(PieceKind.Marker, sectionBreak));
        }
        RenderParagraphLine(sb, paragraph, inList, pieces);
        RenderTextBoxes(sb, pieces, "  ");
    }

    /// <summary>
    /// Renders the paragraphs (with IDs) and tables of text boxes anchored in a paragraph, from
    /// mc:Choice content only, indented below the anchor paragraph.
    /// </summary>
    private void RenderTextBoxes(StringBuilder sb, List<TextPiece> pieces, string indent)
    {
        foreach (var textBox in pieces.Where(piece => piece.Kind == PieceKind.TextBox))
        {
            sb.AppendLine($"{indent}Text box:");
            var blocks = ViewBlocks.Blocks(textBox.Element!).ToList();
            if (blocks.Count == 0) sb.AppendLine($"{indent}  *(empty)*");
            foreach (var block in blocks)
            {
                if (block.Name == Namespaces.W + "tbl") RenderTable(sb, block, indent + "  ");
                else RenderCellParagraph(sb, block, indent + "  ");
            }
            sb.AppendLine();
        }
    }

    private void RenderParagraphLine(StringBuilder sb, XElement paragraph, bool inList, List<TextPiece> pieces)
    {
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? "no-id";
        var style = GetParagraphStyle(paragraph);
        var text = ViewText.ToMarkdown(pieces);

        // Style display - show the style ID, or the document's default paragraph style when none is set
        var styleDisplay = style ?? _defaultStyleId;

        // Handle headings
        var headingLevel = OutlineLevelResolver.GetHeadingLevel(paragraph, _currentStructure?.Styles);
        if (headingLevel.HasValue)
        {
            var level = headingLevel.Value;
            var prefix = new string('#', level + 2); // +2 because # is filename, ## is Body
            
            // Check if this heading has a calculated number (style-linked numbering)
            var headingNumber = "";
            if (paraId != "no-id" && _listNumberCalculator != null)
            {
                var listNum = _listNumberCalculator.GetListNumber(paraId);
                if (listNum != null)
                {
                    headingNumber = listNum.DisplayNumber + " ";
                }
            }
            
            sb.AppendLine($"{prefix} [{paraId}|{styleDisplay}] {headingNumber}{text}");
            sb.AppendLine();
            return;
        }

        // Handle list items
        if (inList)
        {
            // Direct or style-inherited numbering
            var numbering = ListNumberCalculator.ResolveParagraphNumbering(paragraph, _currentStructure?.Styles);
            var numId = numbering?.NumId ?? 0;
            var level = numbering?.Level ?? 0;
            var indent = new string(' ', level * 2);

            var calculatedNumber = paraId != "no-id" ? _listNumberCalculator?.GetListNumber(paraId) : null;
            var listMarker = calculatedNumber == null || calculatedNumber.IsBullet
                ? "-"
                : calculatedNumber.DisplayNumber;
            // Include numId in output so users can see list groupings; line breaks continue under the item
            sb.AppendLine($"{indent}{listMarker} [{paraId}|{styleDisplay}|n{numId}] {text.Replace("\n", "\n" + indent + "  ")}");
            return;
        }

        // Regular paragraph. Empty ones are shown too: every editable ID appears in the full view.
        var display = text.Length == 0 ? "*(empty)*"
            : string.IsNullOrWhiteSpace(text) ? "*(whitespace only)*"
            : text;
        sb.AppendLine($"[{paraId}|{styleDisplay}] {display}");
        sb.AppendLine();
    }

    private void RenderTable(StringBuilder sb, XElement table, string indent = "")
    {
        // Rows inside row-level content controls are rows too
        var rows = ViewBlocks.Rows(table).ToList();
        if (rows.Count == 0) return;

        var firstRowId = rows[0].Attribute(Namespaces.W14 + "paraId")?.Value ?? "no-id";
        sb.AppendLine($"{indent}[{firstRowId}] Table:");
        if (ViewBlocks.WrappedRowsNote(table) is { } wrappedNote)
            sb.AppendLine($"{indent}*{wrappedNote}*");
        sb.AppendLine();

        // Top-level tables may span full-view pages between rows; a page that starts mid-table repeats
        // which table and rows it shows. (Nested and text-box tables stay with their row.)
        var breakable = indent.Length == 0;
        var rowEnds = new int[rows.Count];

        // Render table with full paragraph details inside cells
        // This gives MCP users visibility into the paragraph IDs they need for editing.
        // Cell indices follow TableHelpers.GetRowCells, which the edit side uses for ROW_ID[index].
        for (int rowIdx = 0; rowIdx < rows.Count; rowIdx++)
        {
            if (breakable && rowIdx > 0)
            {
                var nextRow = rowIdx;
                MarkPageBreak(sb, pageEnd => TableContinuation(firstRowId, nextRow, rowEnds, pageEnd));
            }

            var row = rows[rowIdx];
            var rowId = row.Attribute(Namespaces.W14 + "paraId")?.Value ?? "no-id";
            var cells = TableHelpers.GetRowCells(row);

            sb.AppendLine($"{indent}**Row {rowIdx}** `[{rowId}]`");

            for (int cellIdx = 0; cellIdx < cells.Count; cellIdx++)
            {
                // Paragraphs inside cell-level content controls and nested tables are cell content too
                var blocks = ViewBlocks.Blocks(cells[cellIdx]).ToList();

                sb.AppendLine($"{indent}  Cell [{cellIdx}]:");

                if (blocks.Count == 0)
                {
                    sb.AppendLine($"{indent}    *(empty)*");
                }
                else
                {
                    foreach (var block in blocks)
                    {
                        if (block.Name == Namespaces.W + "tbl")
                        {
                            RenderTable(sb, block, indent + "    ");
                        }
                        else
                        {
                            RenderCellParagraph(sb, block, indent + "    ");
                        }
                    }
                }
            }
            sb.AppendLine();
            rowEnds[rowIdx] = sb.Length;
        }
    }

    /// <summary>Context line for a full-view page that starts at row <paramref name="firstRow"/> of a table.</summary>
    private static string TableContinuation(string tableId, int firstRow, int[] rowEnds, int pageEnd)
    {
        var lastRow = firstRow;
        while (lastRow + 1 < rowEnds.Length && rowEnds[lastRow + 1] <= pageEnd) lastRow++;
        var rows = lastRow > firstRow ? $"rows {firstRow}–{lastRow}" : $"row {firstRow}";
        return $"*(table [{tableId}] continued, {rows} of rows 0–{rowEnds.Length - 1})*";
    }

    /// <summary>
    /// Renders a paragraph inside a table cell or text box with full details (ID, style, formatting).
    /// This gives MCP users the same visibility into cell paragraphs as paragraphs outside tables.
    /// </summary>
    private void RenderCellParagraph(StringBuilder sb, XElement paragraph, string indent = "    ")
    {
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? "no-id";
        var style = GetParagraphStyle(paragraph);
        var pieces = ViewText.GetPieces(paragraph, _currentStructure);
        var text = ViewText.ToMarkdown(pieces);
        var styleDisplay = style ?? _defaultStyleId;

        // Show paragraph ID, style, and text - same format as regular paragraphs
        // but indented for cell context
        if (string.IsNullOrWhiteSpace(text))
        {
            sb.AppendLine($"{indent}[{paraId}|{styleDisplay}] *(empty)*");
        }
        else
        {
            sb.AppendLine($"{indent}[{paraId}|{styleDisplay}] {text.Replace("\n", "\n" + indent + "  ")}");
        }
        RenderTextBoxes(sb, pieces, indent + "  ");
    }

    private string GetFormattedParagraphText(XElement paragraph) =>
        ViewText.ToMarkdown(ViewText.GetPieces(paragraph, _currentStructure));

    private string? GetParagraphStyle(XElement paragraph)
    {
        return paragraph
            .Element(Namespaces.W + "pPr")?
            .Element(Namespaces.W + "pStyle")?
            .Attribute(Namespaces.W + "val")?.Value;
    }

    /// <summary>
    /// Gets the text content of a table cell by concatenating all paragraph text.
    /// Used for detailed views where we show a summary of cell content.
    /// </summary>
    private string GetCellText(XElement cell)
    {
        // Includes paragraphs inside cell-level content controls and nested tables
        return ViewText.SingleLine(ViewText.GetContainerText(cell));
    }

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
}
