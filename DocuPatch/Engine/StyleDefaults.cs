using System.Xml.Linq;

namespace DocuPatch.Engine;

/// <summary>
/// Resolves the document's default styles. A paragraph without w:pStyle uses the paragraph style
/// marked w:default="1", whose ID is "Normal" in English templates but differs in localized ones
/// (for example "Standard" in German).
/// </summary>
public static class StyleDefaults
{
    public const string FallbackParagraphStyleId = "Normal";

    /// <summary>Style ID of the default style of <paramref name="type"/>, or null when none is marked.</summary>
    public static string? GetDefaultStyleId(XDocument? styles, string type)
    {
        return styles?.Root?.Elements(Namespaces.W + "style")
            .FirstOrDefault(s => s.Attribute(Namespaces.W + "type")?.Value == type &&
                s.Attribute(Namespaces.W + "default") is { } isDefault && IsOn(isDefault.Value))
            ?.Attribute(Namespaces.W + "styleId")?.Value;
    }

    /// <summary>Style ID applied to paragraphs without w:pStyle.</summary>
    public static string GetDefaultParagraphStyleId(XDocument? styles) =>
        GetDefaultStyleId(styles, "paragraph") ?? FallbackParagraphStyleId;

    /// <summary>Effective paragraph style ID: the explicit w:pStyle, or the document default.</summary>
    public static string GetParagraphStyleId(XElement paragraph, XDocument? styles) =>
        paragraph.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "pStyle")?.Attribute(Namespaces.W + "val")?.Value
        ?? GetDefaultParagraphStyleId(styles);

    /// <summary>True for OOXML on/off values that mean "on" (including an absent value).</summary>
    public static bool IsOn(string? value) => value is null or "1" or "true" or "on";
}
