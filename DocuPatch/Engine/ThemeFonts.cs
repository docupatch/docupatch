using System.Xml.Linq;

namespace DocuPatch.Engine;

/// <summary>
/// The document theme's heading (major) and body (minor) Latin fonts, which Word's Design > Fonts changes
/// and which styles and document defaults reference through w:rFonts w:asciiTheme/w:hAnsiTheme
/// ("majorHAnsi", "minorHAnsi", ...) instead of a font name.
/// </summary>
public static class ThemeFonts
{
    private static readonly XNamespace A = Namespaces.A;

    /// <summary>The a:latin element of the theme's major (heading) or minor (body) font, or null.</summary>
    public static XElement? Latin(XDocument? theme, bool heading) =>
        theme?.Root?.Element(A + "themeElements")?.Element(A + "fontScheme")?
            .Element(A + (heading ? "majorFont" : "minorFont"))?.Element(A + "latin");

    public static string? HeadingFont(XDocument? theme) => Latin(theme, heading: true)?.Attribute("typeface")?.Value;

    public static string? BodyFont(XDocument? theme) => Latin(theme, heading: false)?.Attribute("typeface")?.Value;

    /// <summary>
    /// How <paramref name="rFonts"/> chooses its Latin font: "theme heading font (Georgia)", "theme body font
    /// (Verdana)", or the font name it sets directly; null when it sets neither. A theme reference
    /// (w:asciiTheme) outranks w:ascii, as in Word.
    /// </summary>
    public static string? Describe(XElement? rFonts, XDocument? theme)
    {
        if (rFonts == null)
            return null;
        var themeRef = rFonts.Attribute(Namespaces.W + "asciiTheme")?.Value ?? rFonts.Attribute(Namespaces.W + "hAnsiTheme")?.Value;
        if (themeRef != null)
        {
            var heading = themeRef.StartsWith("major", StringComparison.OrdinalIgnoreCase);
            var name = heading ? HeadingFont(theme) : BodyFont(theme);
            return $"theme {(heading ? "heading" : "body")} font{(name != null ? $" ({name})" : "")}";
        }
        return rFonts.Attribute(Namespaces.W + "ascii")?.Value ?? rFonts.Attribute(Namespaces.W + "hAnsi")?.Value;
    }

    /// <summary>
    /// The w:asciiTheme value a <c>font</c> option means when it names a theme font: Word's own "+Headings" and
    /// "+Body" (what its Font box accepts), or "theme_heading" / "theme_body"; null for an ordinary font name.
    /// </summary>
    public static string? ThemeReference(string? font) => font?.Trim().ToLowerInvariant() switch
    {
        "+headings" or "theme_heading" or "theme heading" => "majorHAnsi",
        "+body" or "theme_body" or "theme body" => "minorHAnsi",
        _ => null,
    };

    /// <summary>
    /// Points <paramref name="rFonts"/> at a theme font when <paramref name="font"/> names one, as Word does for
    /// "+Headings"/"+Body" (measured in Word 16: w:asciiTheme and w:hAnsiTheme set, w:ascii and w:hAnsi removed,
    /// East Asian and complex-script settings kept). Returns false for an ordinary font name, changing nothing.
    /// </summary>
    public static bool TryApplyThemeFont(XElement rFonts, string? font)
    {
        if (ThemeReference(font) is not { } reference)
            return false;
        rFonts.Attribute(Namespaces.W + "ascii")?.Remove();
        rFonts.Attribute(Namespaces.W + "hAnsi")?.Remove();
        rFonts.SetAttributeValue(Namespaces.W + "asciiTheme", reference);
        rFonts.SetAttributeValue(Namespaces.W + "hAnsiTheme", reference);
        return true;
    }

    /// <summary>Whether <paramref name="rFonts"/> sets a Latin font by name without a theme reference.</summary>
    public static bool SetsFixedFont(XElement? rFonts) =>
        rFonts != null
        && rFonts.Attribute(Namespaces.W + "asciiTheme") == null && rFonts.Attribute(Namespaces.W + "hAnsiTheme") == null
        && (rFonts.Attribute(Namespaces.W + "ascii") != null || rFonts.Attribute(Namespaces.W + "hAnsi") != null);
}
