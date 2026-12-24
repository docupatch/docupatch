namespace DocuPatch.Models;

/// <summary>
/// Represents a text run with optional formatting.
/// </summary>
public class Run
{
    public string Text { get; set; } = "";
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    public bool Underline { get; set; }
    public string? UnderlineStyle { get; set; }  // "single", "double", "wave", etc.
    public bool Strike { get; set; }
    public string? Color { get; set; }            // "#RRGGBB"
    public string? Highlight { get; set; }        // "yellow", "green", etc.
    public int? Size { get; set; }                // Half-points
    public string? Font { get; set; }
    public bool Superscript { get; set; }
    public bool Subscript { get; set; }
    public string? Hyperlink { get; set; }        // URL for hyperlink
    public string? HyperlinkTooltip { get; set; } // Link title ([text](url "title")), shown by Word as the ScreenTip
    public string? TabType { get; set; }          // null=text, "tab"=regular tab, "ptab:center"/"ptab:right"/"ptab:left"=positional tab
    public bool NoFieldExpansion { get; set; }    // Plain text: never expand {PAGE}-style markers (escaped braces)
}
