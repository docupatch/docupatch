using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace DocuPatch.Engine;

/// <summary>
/// Shows a list level's text (w:lvlText) readably in results and views. Word's symbol-font bullets are
/// private-use code points (Symbol U+F0B7 is Word's "•", Wingdings U+F0A7 its "▪") that print as nothing
/// outside that font, so they are written as their code point, with the glyph the font draws when known.
/// </summary>
public static class LevelTextDisplay
{
    private static readonly Dictionary<(string Font, char Ch), string> KnownGlyphs = new()
    {
        [("Symbol", '')] = "•",
        [("Symbol", '')] = "§",
        [("Symbol", '')] = "−",
        [("Wingdings", '')] = "▪",
        [("Wingdings", '')] = "■",
        [("Wingdings", '')] = "●",
        [("Wingdings", '')] = "❖",
        [("Wingdings", '')] = "➢",
        [("Wingdings", '')] = "✓",
    };

    /// <summary>
    /// <paramref name="text"/> unchanged when every character prints; otherwise, for a single character,
    /// <c>"•" (U+F0B7, Symbol)</c> when the font's glyph is known or <c>U+F0B7 (Wingdings)</c> when it is not,
    /// and for longer text the text with each non-printing character written as <c>&lt;U+F0B7&gt;</c>.
    /// </summary>
    public static string Describe(string? text, string? font = null)
    {
        if (text == null)
            return "";
        var runes = text.EnumerateRunes().ToList();
        if (runes.All(IsPrintable))
            return text;

        if (runes.Count == 1)
        {
            var code = CodePoint(runes[0]);
            if (font != null && runes[0].IsBmp && KnownGlyphs.TryGetValue((font, (char)runes[0].Value), out var glyph))
                return $"\"{glyph}\" ({code}, {font})";
            return font != null ? $"{code} ({font})" : code;
        }

        var sb = new StringBuilder("\"");
        foreach (var rune in runes)
            sb.Append(IsPrintable(rune) ? rune.ToString() : $"<{CodePoint(rune)}>");
        sb.Append('"');
        if (font != null)
            sb.Append($" ({font})");
        return sb.ToString();
    }

    /// <summary>The font a level's number or bullet uses (w:rPr/w:rFonts ascii, else hAnsi), or null.</summary>
    public static string? LevelFont(XElement? lvl)
    {
        var rFonts = lvl?.Element(Namespaces.W + "rPr")?.Element(Namespaces.W + "rFonts");
        return rFonts?.Attribute(Namespaces.W + "ascii")?.Value ?? rFonts?.Attribute(Namespaces.W + "hAnsi")?.Value;
    }

    private static string CodePoint(Rune rune) => $"U+{rune.Value:X4}";

    private static bool IsPrintable(Rune rune) => Rune.GetUnicodeCategory(rune) switch
    {
        UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse
            or UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator => false,
        UnicodeCategory.SpaceSeparator => rune.Value == ' ',
        _ => true,
    };
}
