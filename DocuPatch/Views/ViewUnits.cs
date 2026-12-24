using System.Globalization;
using DocuPatch.Engine;

namespace DocuPatch.Views;

/// <summary>
/// Tolerant measure parsing for the explore views. OOXML measures may be bare numbers or
/// universal measures ("1in", "2.5cm", "12pt"), and widths may be percentages ("50%").
/// A value that cannot be parsed is shown raw; a view never fails because of one.
/// </summary>
internal static class ViewUnits
{
    private const double TwipsPerInch = WordUnits.TwipsPerInch;

    private static readonly (string Suffix, double TwipsPerUnit)[] UniversalUnits =
    {
        ("mm", TwipsPerInch / 25.4),
        ("cm", TwipsPerInch / 2.54),
        ("in", TwipsPerInch),
        ("pt", WordUnits.TwipsPerPoint),
        ("pc", 12.0 * WordUnits.TwipsPerPoint),
        ("pi", 12.0 * WordUnits.TwipsPerPoint)
    };

    /// <summary>Parses a twips measure: a bare number of twips or a universal measure.</summary>
    public static bool TryParseTwips(string? value, out double twips)
    {
        twips = 0;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var text = value.Trim();
        foreach (var (suffix, factor) in UniversalUnits)
        {
            if (!text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            if (!WordUnits.TryParseNumber(text[..^suffix.Length], out var amount)) return false;
            twips = amount * factor;
            return true;
        }
        return WordUnits.TryParseNumber(text, out twips);
    }

    /// <summary>Parses a font size in half-points: a bare number of half-points or a universal measure.</summary>
    public static bool TryParseHalfPoints(string? value, out double halfPoints)
    {
        halfPoints = 0;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var text = value.Trim();
        if (WordUnits.TryParseNumber(text, out halfPoints)) return true;
        // 1pt = 20 twips = 2 half-points.
        if (TryParseTwips(text, out var twips))
        {
            halfPoints = twips / 10.0;
            return true;
        }
        return false;
    }

    public static bool TryParseInt(string? value, out int result) =>
        int.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);

    public static int ParseIntOrDefault(string? value, int fallback) =>
        TryParseInt(value, out var result) ? result : fallback;

    /// <summary>Twips measure as inches ("1.00"), or the raw value when it cannot be parsed.</summary>
    public static string TwipsToInches(string? value, string format = "0.00") =>
        TryParseTwips(value, out var twips)
            ? (twips / TwipsPerInch).ToString(format, CultureInfo.InvariantCulture)
            : value ?? "?";

    /// <summary>Twips measure as points ("12"), or the raw value when it cannot be parsed.</summary>
    public static string TwipsToPoints(string? value, string format = "0.#") =>
        TryParseTwips(value, out var twips)
            ? (twips / WordUnits.TwipsPerPoint).ToString(format, CultureInfo.InvariantCulture)
            : value ?? "?";

    /// <summary>Half-point font size as points ("11", "10.5"), or the raw value when it cannot be parsed.</summary>
    public static string HalfPointsToPoints(string? value) =>
        TryParseHalfPoints(value, out var halfPoints)
            ? (halfPoints / 2.0).ToString("0.##", CultureInfo.InvariantCulture)
            : value ?? "?";

    /// <summary>A pct-typed width: fiftieths of a percent, or an explicit percentage such as "50%".</summary>
    public static string PercentWidth(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "?";
        var text = value.Trim();
        if (text.EndsWith('%')) return text;
        return WordUnits.TryParseNumber(text, out var fiftieths)
            ? (fiftieths / WordUnits.PercentageDivisor).ToString("0.0", CultureInfo.InvariantCulture) + "%"
            : text;
    }

    public static string Format(double value, string format) => value.ToString(format, CultureInfo.InvariantCulture);
}
