using System.Xml.Linq;

namespace DocuPatch.Engine;

/// <summary>Resolve Word's outline level (1-9), or null for body text.</summary>
public static class OutlineLevelResolver
{
    public static int? GetHeadingLevel(XElement paragraph, XDocument? styles)
    {
        var pPr = paragraph.Element(Namespaces.W + "pPr");
        var direct = pPr?.Element(Namespaces.W + "outlineLvl");
        if (direct != null) return ParseLevel(direct);

        var styleId = pPr?.Element(Namespaces.W + "pStyle")?.Attribute(Namespaces.W + "val")?.Value;
        styleId ??= styles?.Root?.Elements(Namespaces.W + "style")
            .FirstOrDefault(s => s.Attribute(Namespaces.W + "type")?.Value == "paragraph"
                && s.Attribute(Namespaces.W + "default")?.Value is "1" or "true")
            ?.Attribute(Namespaces.W + "styleId")?.Value;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int? builtInLevel = null;
        while (styleId != null && visited.Add(styleId))
        {
            // Retain support for built-in headings whose definitions are omitted.
            if (styleId.StartsWith("Heading", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(styleId[7..], out var level) && level is >= 1 and <= 9)
                builtInLevel ??= level;
            var style = styles?.Root?.Elements(Namespaces.W + "style")
                .FirstOrDefault(s => string.Equals(s.Attribute(Namespaces.W + "styleId")?.Value,
                    styleId, StringComparison.OrdinalIgnoreCase));
            var outline = style?.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "outlineLvl");
            if (outline != null) return ParseLevel(outline);
            styleId = style?.Element(Namespaces.W + "basedOn")?.Attribute(Namespaces.W + "val")?.Value;
        }
        return builtInLevel;
    }

    private static int? ParseLevel(XElement level) =>
        int.TryParse(level.Attribute(Namespaces.W + "val")?.Value, out var value)
            && value is >= 0 and <= 8 ? value + 1 : null;
}
