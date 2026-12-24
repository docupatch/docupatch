using System.Text;
using System.Xml.Linq;
using DocuPatch.Engine;

namespace DocuPatch.Views;

/// <summary>
/// Shared parser for extracting table style information from styles.xml.
/// Used by both TablesView (inline with table detail) and StylesView (style catalog).
/// </summary>
public class TableStyleParser
{
    /// <summary>
    /// Parses a table style definition from styles.xml.
    /// </summary>
    public TableStyleInfo? ParseTableStyle(XDocument? styles, string? styleId)
    {
        if (styles == null || string.IsNullOrEmpty(styleId))
            return null;

        var styleElement = styles.Descendants(Namespaces.W + "style")
            .FirstOrDefault(s =>
                s.Attribute(Namespaces.W + "type")?.Value == "table" &&
                s.Attribute(Namespaces.W + "styleId")?.Value == styleId);

        if (styleElement == null)
            return null;

        var info = new TableStyleInfo
        {
            StyleId = styleId,
            Name = styleElement.Element(Namespaces.W + "name")?.Attribute(Namespaces.W + "val")?.Value ?? styleId,
            BasedOn = styleElement.Element(Namespaces.W + "basedOn")?.Attribute(Namespaces.W + "val")?.Value
        };

        // Parse base table properties (tblPr inside style)
        var tblPr = styleElement.Element(Namespaces.W + "tblPr");
        if (tblPr != null)
        {
            ParseTableProperties(tblPr, info.BaseProperties);
        }

        // Parse default cell properties (tcPr inside style - applies to all cells)
        var tcPr = styleElement.Element(Namespaces.W + "tcPr");
        if (tcPr != null)
        {
            info.DefaultCellProperties = ParseCellProperties(tcPr);
        }

        // Parse default paragraph properties (pPr inside style - for text in cells)
        var pPr = styleElement.Element(Namespaces.W + "pPr");
        if (pPr != null)
        {
            info.DefaultParagraphProperties = ParseParagraphProperties(pPr);
        }

        // Parse default run properties (rPr inside style - for text formatting)
        var rPr = styleElement.Element(Namespaces.W + "rPr");
        if (rPr != null)
        {
            info.DefaultRunProperties = ParseRunProperties(rPr);
        }

        // Parse conditional formatting (tblStylePr elements)
        foreach (var tblStylePr in styleElement.Elements(Namespaces.W + "tblStylePr"))
        {
            var condType = tblStylePr.Attribute(Namespaces.W + "type")?.Value;
            if (condType == null) continue;

            var conditionalFormat = new ConditionalTableFormat { Type = condType };

            var condTcPr = tblStylePr.Element(Namespaces.W + "tcPr");
            if (condTcPr != null)
            {
                conditionalFormat.CellProperties = ParseCellProperties(condTcPr);
            }

            var condPPr = tblStylePr.Element(Namespaces.W + "pPr");
            if (condPPr != null)
            {
                conditionalFormat.ParagraphProperties = ParseParagraphProperties(condPPr);
            }

            var condRPr = tblStylePr.Element(Namespaces.W + "rPr");
            if (condRPr != null)
            {
                conditionalFormat.RunProperties = ParseRunProperties(condRPr);
            }

            info.ConditionalFormats[condType] = conditionalFormat;
        }

        return info;
    }

    /// <summary>
    /// Gets all table styles from styles.xml.
    /// </summary>
    public List<TableStyleInfo> GetAllTableStyles(XDocument? styles)
    {
        var result = new List<TableStyleInfo>();
        if (styles == null) return result;

        var tableStyles = styles.Descendants(Namespaces.W + "style")
            .Where(s => s.Attribute(Namespaces.W + "type")?.Value == "table");

        foreach (var styleElement in tableStyles)
        {
            var styleId = styleElement.Attribute(Namespaces.W + "styleId")?.Value;
            if (styleId != null)
            {
                var info = ParseTableStyle(styles, styleId);
                if (info != null)
                    result.Add(info);
            }
        }

        return result;
    }

    private void ParseTableProperties(XElement tblPr, TableProperties props)
    {
        // Borders
        var tblBorders = tblPr.Element(Namespaces.W + "tblBorders");
        if (tblBorders != null)
        {
            props.Borders = ParseBorders(tblBorders);
        }

        // Cell margins (default for all cells)
        var tblCellMar = tblPr.Element(Namespaces.W + "tblCellMar");
        if (tblCellMar != null)
        {
            props.CellMargins = ParseMargins(tblCellMar);
        }

        // Cell spacing
        var tblCellSpacing = tblPr.Element(Namespaces.W + "tblCellSpacing");
        if (tblCellSpacing != null)
        {
            var w = tblCellSpacing.Attribute(Namespaces.W + "w")?.Value;
            if (w != null && int.TryParse(w, out var spacing))
            {
                props.CellSpacing = TwipsToInchesStr(spacing);
            }
        }

        // Table width
        var tblW = tblPr.Element(Namespaces.W + "tblW");
        if (tblW != null)
        {
            var w = tblW.Attribute(Namespaces.W + "w")?.Value;
            var type = tblW.Attribute(Namespaces.W + "type")?.Value ?? "dxa";
            props.Width = FormatWidth(w, type);
        }

        // Alignment
        var jc = tblPr.Element(Namespaces.W + "jc")?.Attribute(Namespaces.W + "val")?.Value;
        if (jc != null)
        {
            props.Alignment = jc;
        }

        // Layout
        var layout = tblPr.Element(Namespaces.W + "tblLayout")?.Attribute(Namespaces.W + "type")?.Value;
        if (layout != null)
        {
            props.Layout = layout;
        }
    }

    private CellProperties ParseCellProperties(XElement tcPr)
    {
        var props = new CellProperties();

        // Shading
        var shd = tcPr.Element(Namespaces.W + "shd");
        if (shd != null)
        {
            var fill = shd.Attribute(Namespaces.W + "fill")?.Value;
            var color = shd.Attribute(Namespaces.W + "color")?.Value;
            var val = shd.Attribute(Namespaces.W + "val")?.Value;

            if (fill != null && fill != "auto")
            {
                props.Shading = $"#{fill}";
            }
            else if (color != null && color != "auto" && val != null && val != "clear")
            {
                props.Shading = $"#{color} ({val})";
            }
        }

        // Vertical alignment
        var vAlign = tcPr.Element(Namespaces.W + "vAlign")?.Attribute(Namespaces.W + "val")?.Value;
        if (vAlign != null)
        {
            props.VerticalAlignment = vAlign;
        }

        // Cell borders
        var tcBorders = tcPr.Element(Namespaces.W + "tcBorders");
        if (tcBorders != null)
        {
            props.Borders = ParseBorders(tcBorders);
        }

        // No wrap
        if (tcPr.Element(Namespaces.W + "noWrap") != null)
        {
            props.NoWrap = true;
        }

        // Cell margins
        var tcMar = tcPr.Element(Namespaces.W + "tcMar");
        if (tcMar != null)
        {
            props.Margins = ParseMargins(tcMar);
        }

        // Cell width
        var tcW = tcPr.Element(Namespaces.W + "tcW");
        if (tcW != null)
        {
            var w = tcW.Attribute(Namespaces.W + "w")?.Value;
            var type = tcW.Attribute(Namespaces.W + "type")?.Value ?? "dxa";
            props.Width = FormatWidth(w, type);
        }

        return props;
    }

    private ParagraphProperties ParseParagraphProperties(XElement pPr)
    {
        var props = new ParagraphProperties();

        // Alignment
        var jc = pPr.Element(Namespaces.W + "jc")?.Attribute(Namespaces.W + "val")?.Value;
        if (jc != null)
        {
            props.Alignment = jc;
        }

        // Spacing
        var spacing = pPr.Element(Namespaces.W + "spacing");
        if (spacing != null)
        {
            var parts = new List<string>();
            var before = spacing.Attribute(Namespaces.W + "before")?.Value;
            var after = spacing.Attribute(Namespaces.W + "after")?.Value;
            var line = spacing.Attribute(Namespaces.W + "line")?.Value;
            var lineRule = spacing.Attribute(Namespaces.W + "lineRule")?.Value;

            if (before != null && int.TryParse(before, out var b))
                parts.Add($"before:{b / 20}pt");
            if (after != null && int.TryParse(after, out var a))
                parts.Add($"after:{a / 20}pt");
            if (line != null && lineRule == "auto" && double.TryParse(line, out var lineVal))
            {
                var lineSpacing = lineVal / 240.0;
                parts.Add($"line:{lineSpacing:F1}");
            }
            else if (line != null && int.TryParse(line, out var l))
            {
                parts.Add($"line:{l / 20}pt");
            }

            if (parts.Count > 0)
                props.Spacing = string.Join(", ", parts);
        }

        // Indentation
        var ind = pPr.Element(Namespaces.W + "ind");
        if (ind != null)
        {
            var parts = new List<string>();
            var left = ind.Attribute(Namespaces.W + "left")?.Value;
            var right = ind.Attribute(Namespaces.W + "right")?.Value;
            var firstLine = ind.Attribute(Namespaces.W + "firstLine")?.Value;
            var hanging = ind.Attribute(Namespaces.W + "hanging")?.Value;

            if (left != null && int.TryParse(left, out var l))
                parts.Add($"left:{TwipsToInchesStr(l)}\"");
            if (right != null && int.TryParse(right, out var r))
                parts.Add($"right:{TwipsToInchesStr(r)}\"");
            if (firstLine != null && int.TryParse(firstLine, out var f))
                parts.Add($"firstLine:{TwipsToInchesStr(f)}\"");
            if (hanging != null && int.TryParse(hanging, out var h))
                parts.Add($"hanging:{TwipsToInchesStr(h)}\"");

            if (parts.Count > 0)
                props.Indentation = string.Join(", ", parts);
        }

        return props;
    }

    private RunProperties ParseRunProperties(XElement rPr)
    {
        var props = new RunProperties();

        // Font
        var rFonts = rPr.Element(Namespaces.W + "rFonts");
        if (rFonts != null)
        {
            props.Font = rFonts.Attribute(Namespaces.W + "ascii")?.Value
                ?? rFonts.Attribute(Namespaces.W + "hAnsi")?.Value;
        }

        // Font size
        var sz = rPr.Element(Namespaces.W + "sz")?.Attribute(Namespaces.W + "val")?.Value;
        if (sz != null && int.TryParse(sz, out var size))
        {
            props.FontSize = size / 2.0; // Half-points to points
        }

        // Bold
        var b = rPr.Element(Namespaces.W + "b");
        if (b != null)
        {
            var val = b.Attribute(Namespaces.W + "val")?.Value;
            props.Bold = val != "0" && val != "false";
        }

        // Italic
        var i = rPr.Element(Namespaces.W + "i");
        if (i != null)
        {
            var val = i.Attribute(Namespaces.W + "val")?.Value;
            props.Italic = val != "0" && val != "false";
        }

        // Color
        var color = rPr.Element(Namespaces.W + "color")?.Attribute(Namespaces.W + "val")?.Value;
        if (color != null && color != "auto")
        {
            props.Color = $"#{color}";
        }

        // Underline
        var u = rPr.Element(Namespaces.W + "u");
        if (u != null)
        {
            var val = u.Attribute(Namespaces.W + "val")?.Value;
            if (val != null && val != "none")
                props.Underline = val;
        }

        // All caps
        if (rPr.Element(Namespaces.W + "caps") != null)
        {
            props.AllCaps = true;
        }

        // Small caps
        if (rPr.Element(Namespaces.W + "smallCaps") != null)
        {
            props.SmallCaps = true;
        }

        return props;
    }

    private BorderProperties ParseBorders(XElement bordersElement)
    {
        var props = new BorderProperties();

        props.Top = ParseBorderSide(bordersElement.Element(Namespaces.W + "top"));
        props.Bottom = ParseBorderSide(bordersElement.Element(Namespaces.W + "bottom"));
        props.Left = ParseBorderSide(bordersElement.Element(Namespaces.W + "left"));
        props.Right = ParseBorderSide(bordersElement.Element(Namespaces.W + "right"));
        props.InsideH = ParseBorderSide(bordersElement.Element(Namespaces.W + "insideH"));
        props.InsideV = ParseBorderSide(bordersElement.Element(Namespaces.W + "insideV"));

        return props;
    }

    private BorderSide? ParseBorderSide(XElement? borderElement)
    {
        if (borderElement == null) return null;

        var val = borderElement.Attribute(Namespaces.W + "val")?.Value;
        if (val == null || val == "nil" || val == "none") return null;

        var side = new BorderSide { Style = val };

        var sz = borderElement.Attribute(Namespaces.W + "sz")?.Value;
        if (sz != null && int.TryParse(sz, out var size))
        {
            side.Width = size / 8.0; // Eighths of a point
        }

        var color = borderElement.Attribute(Namespaces.W + "color")?.Value;
        if (color != null && color != "auto")
        {
            side.Color = $"#{color}";
        }

        return side;
    }

    private MarginProperties ParseMargins(XElement marginElement)
    {
        var props = new MarginProperties();

        var top = marginElement.Element(Namespaces.W + "top");
        if (top != null)
        {
            var w = top.Attribute(Namespaces.W + "w")?.Value;
            if (w != null && int.TryParse(w, out var t))
                props.Top = TwipsToInchesStr(t);
        }

        var bottom = marginElement.Element(Namespaces.W + "bottom");
        if (bottom != null)
        {
            var w = bottom.Attribute(Namespaces.W + "w")?.Value;
            if (w != null && int.TryParse(w, out var b))
                props.Bottom = TwipsToInchesStr(b);
        }

        var left = marginElement.Element(Namespaces.W + "left") ?? marginElement.Element(Namespaces.W + "start");
        if (left != null)
        {
            var w = left.Attribute(Namespaces.W + "w")?.Value;
            if (w != null && int.TryParse(w, out var l))
                props.Left = TwipsToInchesStr(l);
        }

        var right = marginElement.Element(Namespaces.W + "right") ?? marginElement.Element(Namespaces.W + "end");
        if (right != null)
        {
            var w = right.Attribute(Namespaces.W + "w")?.Value;
            if (w != null && int.TryParse(w, out var r))
                props.Right = TwipsToInchesStr(r);
        }

        return props;
    }

    private static string TwipsToInchesStr(int twips) => WordUnits.TwipsToInchesString(twips.ToString());

    private static string FormatWidth(string? w, string? type) => WordUnits.FormatWidth(w, type);

    /// <summary>
    /// Renders a table style as markdown, suitable for embedding in either view.
    /// </summary>
    public string RenderStyleDetail(TableStyleInfo style, bool includeHeader = true)
    {
        var sb = new StringBuilder();

        if (includeHeader)
        {
            sb.AppendLine($"## Style: `{style.StyleId}`");
            sb.AppendLine();
            sb.AppendLine($"- **Name:** {style.Name}");
            if (style.BasedOn != null)
                sb.AppendLine($"- **Based On:** `{style.BasedOn}`");
            sb.AppendLine();
        }

        // Base table properties
        if (style.BaseProperties.HasAnyProperty)
        {
            sb.AppendLine("### Table Defaults");
            RenderTableProperties(sb, style.BaseProperties);
            sb.AppendLine();
        }

        // Default cell properties
        if (style.DefaultCellProperties != null && style.DefaultCellProperties.HasAnyProperty)
        {
            sb.AppendLine("### Cell Defaults");
            RenderCellProperties(sb, style.DefaultCellProperties);
            sb.AppendLine();
        }

        // Default text formatting
        if (style.DefaultRunProperties != null && style.DefaultRunProperties.HasAnyProperty)
        {
            sb.AppendLine("### Text Defaults");
            RenderRunProperties(sb, style.DefaultRunProperties);
            sb.AppendLine();
        }

        // Conditional formatting
        if (style.ConditionalFormats.Count > 0)
        {
            sb.AppendLine("### Conditional Formatting");
            sb.AppendLine();

            foreach (var kvp in style.ConditionalFormats.OrderBy(k => GetConditionOrder(k.Key)))
            {
                var condName = GetConditionDisplayName(kvp.Key);
                sb.AppendLine($"**{condName}:**");
                
                var cond = kvp.Value;
                var parts = new List<string>();

                if (cond.CellProperties?.Shading != null)
                    parts.Add($"shading {cond.CellProperties.Shading}");
                
                if (cond.CellProperties?.Borders != null)
                {
                    var borderDesc = DescribeBorders(cond.CellProperties.Borders);
                    if (borderDesc != null)
                        parts.Add(borderDesc);
                }

                if (cond.RunProperties?.Bold == true)
                    parts.Add("bold");
                if (cond.RunProperties?.Italic == true)
                    parts.Add("italic");
                if (cond.RunProperties?.Color != null)
                    parts.Add($"color {cond.RunProperties.Color}");
                if (cond.RunProperties?.FontSize.HasValue == true)
                    parts.Add($"{cond.RunProperties.FontSize}pt");

                if (cond.ParagraphProperties?.Alignment != null)
                    parts.Add($"align {cond.ParagraphProperties.Alignment}");

                if (parts.Count > 0)
                    sb.AppendLine($"  {string.Join(", ", parts)}");
                else
                    sb.AppendLine("  (inherits base formatting)");
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>
    /// Renders a compact summary of style defaults, suitable for inline display.
    /// </summary>
    public string RenderStyleSummary(TableStyleInfo style)
    {
        var parts = new List<string>();

        // Borders
        if (style.BaseProperties.Borders != null)
        {
            var borderDesc = DescribeBorders(style.BaseProperties.Borders);
            if (borderDesc != null)
                parts.Add($"borders: {borderDesc}");
        }

        // Cell padding
        if (style.BaseProperties.CellMargins != null)
        {
            var margins = style.BaseProperties.CellMargins;
            if (margins.Top != null || margins.Left != null)
            {
                parts.Add($"padding: {margins.Top ?? margins.Left}\"");
            }
        }

        // Conditional formatting summary
        if (style.ConditionalFormats.Count > 0)
        {
            var condTypes = style.ConditionalFormats.Keys
                .Select(GetConditionDisplayName)
                .Take(3)
                .ToList();
            
            if (condTypes.Count > 0)
            {
                var more = style.ConditionalFormats.Count > 3 ? $" +{style.ConditionalFormats.Count - 3} more" : "";
                parts.Add($"conditional: {string.Join(", ", condTypes)}{more}");
            }
        }

        return parts.Count > 0 ? string.Join("; ", parts) : "(no special formatting)";
    }

    private void RenderTableProperties(StringBuilder sb, TableProperties props)
    {
        if (props.Borders != null)
        {
            var borderDesc = DescribeBordersDetailed(props.Borders);
            if (borderDesc != null)
                sb.AppendLine($"- **Borders:** {borderDesc}");
        }

        if (props.CellMargins != null)
        {
            var margins = props.CellMargins;
            var marginParts = new List<string>();
            if (margins.Top != null) marginParts.Add($"top:{margins.Top}\"");
            if (margins.Bottom != null) marginParts.Add($"bottom:{margins.Bottom}\"");
            if (margins.Left != null) marginParts.Add($"left:{margins.Left}\"");
            if (margins.Right != null) marginParts.Add($"right:{margins.Right}\"");
            
            if (marginParts.Count > 0)
                sb.AppendLine($"- **Cell Padding:** {string.Join(", ", marginParts)}");
        }

        if (props.CellSpacing != null)
            sb.AppendLine($"- **Cell Spacing:** {props.CellSpacing}\"");

        if (props.Width != null)
            sb.AppendLine($"- **Width:** {props.Width}");

        if (props.Alignment != null)
            sb.AppendLine($"- **Alignment:** {props.Alignment}");

        if (props.Layout != null)
            sb.AppendLine($"- **Layout:** {props.Layout}");
    }

    private void RenderCellProperties(StringBuilder sb, CellProperties props)
    {
        if (props.Shading != null)
            sb.AppendLine($"- **Shading:** {props.Shading}");

        if (props.VerticalAlignment != null)
            sb.AppendLine($"- **Vertical Align:** {props.VerticalAlignment}");

        if (props.Borders != null)
        {
            var borderDesc = DescribeBordersDetailed(props.Borders);
            if (borderDesc != null)
                sb.AppendLine($"- **Borders:** {borderDesc}");
        }

        if (props.NoWrap)
            sb.AppendLine("- **No Wrap:** Yes");

        if (props.Margins != null)
        {
            var margins = props.Margins;
            var marginParts = new List<string>();
            if (margins.Top != null) marginParts.Add($"top:{margins.Top}\"");
            if (margins.Bottom != null) marginParts.Add($"bottom:{margins.Bottom}\"");
            if (margins.Left != null) marginParts.Add($"left:{margins.Left}\"");
            if (margins.Right != null) marginParts.Add($"right:{margins.Right}\"");
            
            if (marginParts.Count > 0)
                sb.AppendLine($"- **Margins:** {string.Join(", ", marginParts)}");
        }
    }

    private void RenderRunProperties(StringBuilder sb, RunProperties props)
    {
        if (props.Font != null)
            sb.AppendLine($"- **Font:** {props.Font}");

        if (props.FontSize.HasValue)
            sb.AppendLine($"- **Size:** {props.FontSize}pt");

        var formatting = new List<string>();
        if (props.Bold) formatting.Add("bold");
        if (props.Italic) formatting.Add("italic");
        if (props.AllCaps) formatting.Add("all caps");
        if (props.SmallCaps) formatting.Add("small caps");
        if (props.Underline != null) formatting.Add($"underline ({props.Underline})");
        
        if (formatting.Count > 0)
            sb.AppendLine($"- **Formatting:** {string.Join(", ", formatting)}");

        if (props.Color != null)
            sb.AppendLine($"- **Color:** {props.Color}");
    }

    private string? DescribeBorders(BorderProperties borders)
    {
        var allSame = borders.Top?.Style == borders.Bottom?.Style &&
                      borders.Top?.Style == borders.Left?.Style &&
                      borders.Top?.Style == borders.Right?.Style;

        if (allSame && borders.Top != null)
        {
            return borders.Top.Style;
        }

        var parts = new List<string>();
        if (borders.Top != null) parts.Add($"top:{borders.Top.Style}");
        if (borders.Bottom != null) parts.Add($"bottom:{borders.Bottom.Style}");
        if (borders.Left != null) parts.Add($"left:{borders.Left.Style}");
        if (borders.Right != null) parts.Add($"right:{borders.Right.Style}");
        if (borders.InsideH != null) parts.Add($"insideH:{borders.InsideH.Style}");
        if (borders.InsideV != null) parts.Add($"insideV:{borders.InsideV.Style}");

        return parts.Count > 0 ? string.Join(", ", parts) : null;
    }

    private string? DescribeBordersDetailed(BorderProperties borders)
    {
        var parts = new List<string>();

        void AddBorder(string name, BorderSide? border)
        {
            if (border == null) return;
            var desc = border.Style;
            if (border.Width.HasValue)
                desc += $" {border.Width:0.#}pt";
            if (border.Color != null)
                desc += $" {border.Color}";
            parts.Add($"{name}:{desc}");
        }

        AddBorder("top", borders.Top);
        AddBorder("bottom", borders.Bottom);
        AddBorder("left", borders.Left);
        AddBorder("right", borders.Right);
        AddBorder("insideH", borders.InsideH);
        AddBorder("insideV", borders.InsideV);

        return parts.Count > 0 ? string.Join(", ", parts) : null;
    }

    private string GetConditionDisplayName(string type)
    {
        return type switch
        {
            "firstRow" => "Header Row",
            "lastRow" => "Total Row",
            "firstCol" => "First Column",
            "lastCol" => "Last Column",
            "band1Horz" => "Odd Rows",
            "band2Horz" => "Even Rows",
            "band1Vert" => "Odd Columns",
            "band2Vert" => "Even Columns",
            "neCell" => "Top-Right Cell",
            "nwCell" => "Top-Left Cell",
            "seCell" => "Bottom-Right Cell",
            "swCell" => "Bottom-Left Cell",
            "wholeTable" => "Whole Table",
            _ => type
        };
    }

    private int GetConditionOrder(string type)
    {
        return type switch
        {
            "wholeTable" => 0,
            "firstRow" => 1,
            "lastRow" => 2,
            "firstCol" => 3,
            "lastCol" => 4,
            "band1Horz" => 5,
            "band2Horz" => 6,
            "band1Vert" => 7,
            "band2Vert" => 8,
            _ => 99
        };
    }
}

#region Model Classes

/// <summary>
/// Complete information about a table style.
/// </summary>
public class TableStyleInfo
{
    public string StyleId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? BasedOn { get; set; }
    
    public TableProperties BaseProperties { get; set; } = new();
    public CellProperties? DefaultCellProperties { get; set; }
    public ParagraphProperties? DefaultParagraphProperties { get; set; }
    public RunProperties? DefaultRunProperties { get; set; }
    
    public Dictionary<string, ConditionalTableFormat> ConditionalFormats { get; } = new();
}

/// <summary>
/// Table-level properties from a style.
/// </summary>
public class TableProperties
{
    public BorderProperties? Borders { get; set; }
    public MarginProperties? CellMargins { get; set; }
    public string? CellSpacing { get; set; }
    public string? Width { get; set; }
    public string? Alignment { get; set; }
    public string? Layout { get; set; }

    public bool HasAnyProperty =>
        Borders != null || CellMargins != null || CellSpacing != null ||
        Width != null || Alignment != null || Layout != null;
}

/// <summary>
/// Cell-level properties.
/// </summary>
public class CellProperties
{
    public string? Shading { get; set; }
    public string? VerticalAlignment { get; set; }
    public BorderProperties? Borders { get; set; }
    public bool NoWrap { get; set; }
    public MarginProperties? Margins { get; set; }
    public string? Width { get; set; }

    public bool HasAnyProperty =>
        Shading != null || VerticalAlignment != null || Borders != null ||
        NoWrap || Margins != null || Width != null;
}

/// <summary>
/// Paragraph properties.
/// </summary>
public class ParagraphProperties
{
    public string? Alignment { get; set; }
    public string? Spacing { get; set; }
    public string? Indentation { get; set; }

    public bool HasAnyProperty =>
        Alignment != null || Spacing != null || Indentation != null;
}

/// <summary>
/// Run (character) properties.
/// </summary>
public class RunProperties
{
    public string? Font { get; set; }
    public double? FontSize { get; set; }
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    public string? Color { get; set; }
    public string? Underline { get; set; }
    public bool AllCaps { get; set; }
    public bool SmallCaps { get; set; }

    public bool HasAnyProperty =>
        Font != null || FontSize.HasValue || Bold || Italic ||
        Color != null || Underline != null || AllCaps || SmallCaps;
}

/// <summary>
/// Border properties for a table or cell.
/// </summary>
public class BorderProperties
{
    public BorderSide? Top { get; set; }
    public BorderSide? Bottom { get; set; }
    public BorderSide? Left { get; set; }
    public BorderSide? Right { get; set; }
    public BorderSide? InsideH { get; set; }
    public BorderSide? InsideV { get; set; }
}

/// <summary>
/// A single border side.
/// </summary>
public class BorderSide
{
    public string Style { get; set; } = "single";
    public double? Width { get; set; }  // In points
    public string? Color { get; set; }
}

/// <summary>
/// Margin/padding properties.
/// </summary>
public class MarginProperties
{
    public string? Top { get; set; }
    public string? Bottom { get; set; }
    public string? Left { get; set; }
    public string? Right { get; set; }
}

/// <summary>
/// Conditional formatting for a specific table region.
/// </summary>
public class ConditionalTableFormat
{
    public string Type { get; set; } = "";
    public CellProperties? CellProperties { get; set; }
    public ParagraphProperties? ParagraphProperties { get; set; }
    public RunProperties? RunProperties { get; set; }
}

#endregion
