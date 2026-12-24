using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DocuPatch.Exceptions;
using DocuPatch.Models;

namespace DocuPatch.Engine;

/// <summary>
/// The document theme's color scheme (Word's Design > Colors) and the colors that refer to it. A theme
/// reference (w:themeColor with optional w:themeTint/w:themeShade, or w:themeFill...) outranks the hex value
/// stored beside it, which Word keeps only as a cached copy for other readers. Measured in Word 16 via COM:
/// changing a scheme color rewrites the a:clrScheme entry (a system color becomes a:srgbClr) and recomputes
/// every cached hex value that refers to it, applying tint/shade to the HSL luminance.
/// </summary>
public static class ThemeColors
{
    private static readonly XNamespace A = Namespaces.A;
    private static readonly XNamespace W = Namespaces.W;

    /// <summary>Scheme slots by option name (snake_case) and the a:clrScheme element each one is.</summary>
    public static readonly IReadOnlyDictionary<string, string> SchemeSlots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["dark1"] = "dk1", ["light1"] = "lt1", ["dark2"] = "dk2", ["light2"] = "lt2",
        ["accent1"] = "accent1", ["accent2"] = "accent2", ["accent3"] = "accent3",
        ["accent4"] = "accent4", ["accent5"] = "accent5", ["accent6"] = "accent6",
        ["hyperlink"] = "hlink", ["followed_hyperlink"] = "folHlink",
    };

    // Theme color names text can use, mapped to Word's w:themeColor spelling.
    private static readonly Dictionary<string, string> TextThemeColors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["text1"] = "text1", ["background1"] = "background1", ["text2"] = "text2", ["background2"] = "background2",
        ["dark1"] = "dark1", ["light1"] = "light1", ["dark2"] = "dark2", ["light2"] = "light2",
        ["accent1"] = "accent1", ["accent2"] = "accent2", ["accent3"] = "accent3",
        ["accent4"] = "accent4", ["accent5"] = "accent5", ["accent6"] = "accent6",
        ["hyperlink"] = "hyperlink", ["followed_hyperlink"] = "followedHyperlink", ["followedHyperlink"] = "followedHyperlink",
    };

    // w:themeColor values that settings w:clrSchemeMapping redirects (Word's default mapping shown).
    private static readonly Dictionary<string, (string MappingAttribute, string Default)> MappedNames = new(StringComparer.Ordinal)
    {
        ["text1"] = ("t1", "dark1"), ["background1"] = ("bg1", "light1"),
        ["text2"] = ("t2", "dark2"), ["background2"] = ("bg2", "light2"),
    };

    private static readonly Regex SpecPattern = new(@"^\s*([A-Za-z_]+[0-9]?)\s*(?:\s(lighter|darker)\s+(\d{1,2})\s*%)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>A text color that follows the theme: the w:themeColor name and optional tint/shade byte.</summary>
    public sealed record ThemeColorSpec(string ThemeColor, string? Tint, string? Shade);

    /// <summary>Whether <paramref name="value"/> names a theme color ("accent1", "text1 lighter 40%", ...).</summary>
    public static bool IsThemeColorSpec(string? value) =>
        value != null && SpecPattern.Match(value) is { Success: true } match && TextThemeColors.ContainsKey(match.Groups[1].Value);

    /// <summary>
    /// Parses a theme color option: a name (text1, background1, text2, background2, accent1–accent6, hyperlink,
    /// followed_hyperlink, dark1/light1/dark2/light2), optionally "lighter N%" or "darker N%" as in Word's color
    /// gallery ("accent1 lighter 40%" = Accent 1, Lighter 40%).
    /// </summary>
    public static ThemeColorSpec ParseSpec(string value)
    {
        var match = SpecPattern.Match(value);
        if (!match.Success || !TextThemeColors.TryGetValue(match.Groups[1].Value, out var name))
            throw new InvalidCommandException($"Invalid theme color '{value}'",
                "Use a theme color name (text1, background1, text2, background2, accent1-accent6, hyperlink, " +
                "followed_hyperlink), optionally with 'lighter N%' or 'darker N%', or a hex color such as '1F4E79'.");
        if (!match.Groups[2].Success)
            return new ThemeColorSpec(name, null, null);

        var percent = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        if (percent is < 1 or > 99)
            throw new InvalidCommandException($"Invalid theme color '{value}': the percentage must be 1-99");
        // Word stores Lighter 40% as themeTint 99 (0.6 of full) and Darker 25% as themeShade BF (0.75).
        var factor = ((int)Math.Floor((100 - percent) / 100.0 * 255)).ToString("X2", CultureInfo.InvariantCulture);
        return match.Groups[2].Value.Equals("lighter", StringComparison.OrdinalIgnoreCase)
            ? new ThemeColorSpec(name, factor, null)
            : new ThemeColorSpec(name, null, factor);
    }

    /// <summary>The hex color a w:themeColor name currently has in the theme (following clrSchemeMapping), or null.</summary>
    public static string? SchemeHex(DocumentStructure structure, string themeColor)
    {
        var slotName = themeColor;
        if (MappedNames.TryGetValue(themeColor, out var mapped))
            slotName = structure.Settings?.Root?.Element(W + "clrSchemeMapping")?.Attribute(W + mapped.MappingAttribute)?.Value
                ?? mapped.Default;
        var slot = slotName switch
        {
            "dark1" => "dk1", "light1" => "lt1", "dark2" => "dk2", "light2" => "lt2",
            "hyperlink" => "hlink", "followedHyperlink" => "folHlink",
            _ => slotName,
        };
        return SlotHex(Scheme(structure.Theme)?.Element(A + slot));
    }

    /// <summary>
    /// A w:color element as the color option would name it: "accent1 darker 25% (#0F4761)" for a theme color,
    /// "#1F4E79" for a hex color, or null for none/auto.
    /// </summary>
    public static string? Describe(XElement? color)
    {
        if (color == null)
            return null;
        var val = color.Attribute(W + "val")?.Value;
        var hex = val != null && !val.Equals("auto", StringComparison.OrdinalIgnoreCase) ? $"#{val.ToUpperInvariant()}" : null;
        var themeColor = color.Attribute(W + "themeColor")?.Value;
        if (themeColor == null)
            return hex;
        var name = themeColor == "followedHyperlink" ? "followed_hyperlink" : themeColor;
        string Percent(string attribute) =>
            int.TryParse(color.Attribute(W + attribute)?.Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b)
                ? $"{Math.Round((1 - b / 255.0) * 100):0}%"
                : "";
        if (color.Attribute(W + "themeTint") != null) name += $" lighter {Percent("themeTint")}";
        if (color.Attribute(W + "themeShade") != null) name += $" darker {Percent("themeShade")}";
        return hex != null ? $"{name} ({hex})" : name;
    }

    /// <summary>The theme's a:clrScheme element, or null.</summary>
    public static XElement? Scheme(XDocument? theme) =>
        theme?.Root?.Element(A + "themeElements")?.Element(A + "clrScheme");

    /// <summary>The hex color of a scheme slot (a:srgbClr val, or a system color's lastClr).</summary>
    public static string? SlotHex(XElement? slot) =>
        slot?.Element(A + "srgbClr")?.Attribute("val")?.Value?.ToUpperInvariant()
        ?? slot?.Element(A + "sysClr")?.Attribute("lastClr")?.Value?.ToUpperInvariant();

    /// <summary>
    /// The color Word shows for a theme color with an optional tint or shade byte: the tint moves the HSL
    /// luminance toward white (L·t + 1 − t) and the shade scales it (L·s). Matches Word 16's cached values
    /// exactly in most measured cases and otherwise within one step of one channel.
    /// </summary>
    public static string Apply(string hex, string? tint, string? shade)
    {
        if (tint == null && shade == null)
            return hex.ToUpperInvariant();
        var rgb = int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var (h, s, l) = ToHsl((rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255);
        if (tint != null && int.TryParse(tint, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var t))
            l = l * (t / 255.0) + (1 - t / 255.0);
        if (shade != null && int.TryParse(shade, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var sh))
            l *= sh / 255.0;
        var (r, g, b) = FromHsl(h, s, Math.Clamp(l, 0, 1));
        return $"{r:X2}{g:X2}{b:X2}";
    }

    /// <summary>
    /// Rewrites every cached hex value that refers to the theme (text, underline, border, and shading colors in
    /// the document, headers, footers, notes, comments, styles, and numbering) from the current scheme, as Word
    /// does after Design > Colors changes. Returns how many values changed; their parts are marked dirty.
    /// </summary>
    public static int RefreshCachedColors(DocumentStructure structure)
    {
        var parts = structure.ContentParts().ToList();
        if (structure.Styles != null) parts.Add(("styles", structure.Styles));
        if (structure.Numbering != null) parts.Add(("numbering", structure.Numbering));

        var changed = 0;
        foreach (var (part, content) in parts)
        {
            var partChanged = false;
            foreach (var element in content.Descendants())
            {
                partChanged |= Refresh(structure, element, "themeColor", element.Name == W + "color" ? "val" : "color", "themeTint", "themeShade", ref changed);
                partChanged |= Refresh(structure, element, "themeFill", "fill", "themeFillTint", "themeFillShade", ref changed);
            }
            if (partChanged)
                structure.DirtyParts.Add(part);
        }
        return changed;
    }

    private static bool Refresh(DocumentStructure structure, XElement element, string themeAttribute, string valueAttribute,
        string tintAttribute, string shadeAttribute, ref int changed)
    {
        var themeColor = element.Attribute(W + themeAttribute)?.Value;
        if (themeColor == null || SchemeHex(structure, themeColor) is not { } hex)
            return false;
        var value = Apply(hex, element.Attribute(W + tintAttribute)?.Value, element.Attribute(W + shadeAttribute)?.Value);
        if (string.Equals(element.Attribute(W + valueAttribute)?.Value, value, StringComparison.OrdinalIgnoreCase))
            return false;
        element.SetAttributeValue(W + valueAttribute, value);
        changed++;
        return true;
    }

    /// <summary>
    /// Writes a text color element for <paramref name="hex"/>, adding the command's theme reference when its
    /// color named a theme color, and otherwise removing any theme reference (it would outrank the hex value).
    /// </summary>
    public static void ApplyToColorElement(XElement color, Command? command)
    {
        foreach (var attribute in new[] { "themeColor", "themeTint", "themeShade" })
            color.Attribute(W + attribute)?.Remove();
        if (command?.ThemeColorSpec is not { } spec)
            return;
        color.SetAttributeValue(W + "themeColor", spec.ThemeColor);
        if (spec.Tint != null) color.SetAttributeValue(W + "themeTint", spec.Tint);
        if (spec.Shade != null) color.SetAttributeValue(W + "themeShade", spec.Shade);
    }

    /// <summary>
    /// Before a command runs: a <c>color</c> that names a theme color is replaced by the theme's current hex
    /// value (what other readers show), and the theme reference is kept on the command for the writers.
    /// </summary>
    public static void ResolveCommandColor(Command command, DocumentStructure structure)
    {
        if (!IsThemeColorSpec(command.Color))
            return;
        var spec = ParseSpec(command.Color!);
        var hex = SchemeHex(structure, spec.ThemeColor)
            ?? throw new InvalidCommandException($"Theme color '{command.Color}' needs a document theme, and this document has none",
                "Use a hex color such as '1F4E79'.");
        command.Color = Apply(hex, spec.Tint, spec.Shade);
        command.ThemeColorSpec = spec;
    }

    private static (double H, double S, double L) ToHsl(int r, int g, int b)
    {
        double rf = r / 255.0, gf = g / 255.0, bf = b / 255.0;
        var max = Math.Max(rf, Math.Max(gf, bf));
        var min = Math.Min(rf, Math.Min(gf, bf));
        var l = (max + min) / 2;
        var d = max - min;
        if (d == 0)
            return (0, 0, l);
        var s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        double h;
        if (max == rf) h = (gf - bf) / d % 6;
        else if (max == gf) h = (bf - rf) / d + 2;
        else h = (rf - gf) / d + 4;
        h /= 6;
        if (h < 0) h += 1;
        return (h, s, l);
    }

    private static (int R, int G, int B) FromHsl(double h, double s, double l)
    {
        if (s == 0)
        {
            var gray = Channel(l);
            return (gray, gray, gray);
        }
        var q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        var p = 2 * l - q;
        return (Channel(Hue(p, q, h + 1.0 / 3)), Channel(Hue(p, q, h)), Channel(Hue(p, q, h - 1.0 / 3)));

        static double Hue(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6) return p + (q - p) * 6 * t;
            if (t < 1.0 / 2) return q;
            if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
            return p;
        }

        // Word truncates (measured: 4472C4 lighter 80% is D9E2F3, not the rounded DAE3F3).
        static int Channel(double value) => Math.Clamp((int)Math.Floor(value * 255 + 1e-9), 0, 255);
    }
}
