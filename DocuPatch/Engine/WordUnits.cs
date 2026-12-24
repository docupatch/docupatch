namespace DocuPatch.Engine;

/// <summary>
/// Named constants for Word document unit conversions.
/// Word uses various internal units that differ from CSS/common measurements.
/// </summary>
public static class WordUnits
{
    /// <summary>
    /// Twips per inch. A twip is 1/20th of a point, or 1/1440th of an inch.
    /// </summary>
    public const int TwipsPerInch = 1440;
    
    /// <summary>
    /// Twips per point. There are 20 twips per point.
    /// </summary>
    public const int TwipsPerPoint = 20;
    
    /// <summary>
    /// EMUs (English Metric Units) per inch.
    /// Used for drawings and images in Office Open XML.
    /// </summary>
    public const int EmusPerInch = 914400;
    
    /// <summary>
    /// EMUs per centimeter.
    /// </summary>
    public const int EmusPerCm = 360000;
    
    /// <summary>
    /// EMUs per point.
    /// </summary>
    public const int EmusPerPoint = 12700;
    
    /// <summary>
    /// Points per inch (standard DPI).
    /// </summary>
    public const int PointsPerInch = 72;
    
    /// <summary>
    /// Half-points per point. Used for font sizes in Word.
    /// </summary>
    public const int HalfPointsPerPoint = 2;
    
    /// <summary>
    /// Default page width in twips (8.5 inches).
    /// </summary>
    public const int DefaultPageWidth = 12240; // 8.5 * 1440
    
    /// <summary>
    /// Default page height in twips (11 inches).
    /// </summary>
    public const int DefaultPageHeight = 15840; // 11 * 1440
    
    /// <summary>
    /// Default margin in twips (1 inch).
    /// </summary>
    public const int DefaultMargin = 1440; // 1 * 1440
    
    /// <summary>
    /// Fiftieths of a percent. Used for table widths (e.g., 5000 = 100%).
    /// </summary>
    public const int PercentageDivisor = 50;
    
    /// <summary>
    /// Full percentage value in Word's pct units.
    /// </summary>
    public const int FullPercentage = 5000;
    
    /// <summary>
    /// Converts inches to twips.
    /// </summary>
    public static int InchesToTwips(double inches) => (int)(inches * TwipsPerInch);
    
    /// <summary>
    /// Converts twips to inches.
    /// </summary>
    public static double TwipsToInches(int twips) => (double)twips / TwipsPerInch;
    
    /// <summary>
    /// Converts points to twips.
    /// </summary>
    public static int PointsToTwips(double points) => (int)(points * TwipsPerPoint);
    
    /// <summary>
    /// Converts twips to points.
    /// </summary>
    public static double TwipsToPoints(int twips) => (double)twips / TwipsPerPoint;
    
    /// <summary>
    /// Converts points to half-points (for font sizes).
    /// </summary>
    public static int PointsToHalfPoints(double points) => (int)(points * HalfPointsPerPoint);
    
    /// <summary>
    /// Converts half-points to points.
    /// </summary>
    public static double HalfPointsToPoints(int halfPoints) => (double)halfPoints / HalfPointsPerPoint;
    
    /// <summary>
    /// Converts inches to EMUs.
    /// </summary>
    public static long InchesToEmus(double inches) => (long)(inches * EmusPerInch);
    
    /// <summary>
    /// Converts EMUs to inches.
    /// </summary>
    public static double EmusToInches(long emus) => (double)emus / EmusPerInch;
    
    /// <summary>
    /// Converts pixels to EMUs at 96 DPI (Windows standard).
    /// </summary>
    public static long PixelsToEmus(int pixels, int dpi = 96) => (long)pixels * EmusPerInch / dpi;
    
    /// <summary>
    /// Converts EMUs to pixels at 96 DPI.
    /// </summary>
    public static int EmusToPixels(long emus, int dpi = 96) => (int)(emus * dpi / EmusPerInch);
    
    /// <summary>
    /// Converts a percentage (0-100) to Word's percentage format (0-5000).
    /// </summary>
    public static int PercentageToWordPct(double percentage) => (int)(percentage * PercentageDivisor);
    
    /// <summary>
    /// Converts Word's percentage format (0-5000) to a percentage (0-100).
    /// </summary>
    public static double WordPctToPercentage(int pct) => (double)pct / PercentageDivisor;

    /// <summary>
    /// Parses a user-supplied number independently of the machine's regional settings.
    /// Command values always use '.' as the decimal separator; a current-culture parse would read
    /// "1.25" as 125 under cultures such as de-DE.
    /// </summary>
    public static bool TryParseNumber(string? text, out double value)
    {
        if (double.TryParse(text?.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out value) && double.IsFinite(value))
            return true;
        value = 0;
        return false;
    }

    /// <summary>Culture-invariant parse that throws <see cref="FormatException"/> on invalid input.</summary>
    public static double ParseNumber(string text) =>
        TryParseNumber(text, out var value) ? value : throw new FormatException($"Invalid number: '{text}'");

    /// <summary>The one length syntax every command accepts, for help and error text.</summary>
    public const string LengthSyntax =
        "a number with a unit (in, cm, mm, pt, px at 96 per inch), for example '0.5in', '1.27cm', '12.7mm', '36pt', " +
        "'48px', or a whole number of twips, with or without the unit ('720twips' or '720' = 0.5in). Use '.' as the decimal separator.";

    private static readonly System.Text.RegularExpressions.Regex LengthPattern = new(
        @"^\s*(?<number>[+-]?(?:\d+(?:\.\d*)?|\.\d+))\s*(?<unit>in|cm|mm|pt|px|twips)?\s*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Parses a user length into twips (unrounded), the single parser behind every size option
    /// (margins, page size, tabs, list indents, table and cell widths, row heights, grid widths,
    /// padding, image sizes and offsets). Units: in, cm, mm, pt, px (96 per inch), and twips; a number without
    /// a unit is twips; twips must be whole, since a fraction such as "0.5" is almost certainly a size
    /// missing its unit. Exponents, NaN, Infinity, and ',' decimals are rejected.
    /// </summary>
    public static double ParseLengthInTwips(string? value, string what)
    {
        var match = LengthPattern.Match(value ?? "");
        if (!match.Success ||
            !double.TryParse(match.Groups["number"].Value, System.Globalization.NumberStyles.AllowLeadingSign |
                System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var number))
            throw new Exceptions.InvalidCommandException($"Invalid {what} '{value}'", $"Use {LengthSyntax}");

        var unit = match.Groups["unit"].Value.ToLowerInvariant();
        if (unit.Length == 0 && match.Groups["number"].Value.Contains('.'))
            throw new Exceptions.InvalidCommandException(
                $"Invalid {what} '{value}': a number without a unit is a whole number of twips",
                $"Add the unit you mean (for example '{match.Groups["number"].Value}in'), or use {LengthSyntax}");
        if (unit == "twips" && match.Groups["number"].Value.Contains('.'))
            throw new Exceptions.InvalidCommandException(
                $"Invalid {what} '{value}': twips are whole numbers",
                $"Round it to a whole number of twips, or use {LengthSyntax}");

        return number * unit switch
        {
            "in" => TwipsPerInch,
            "cm" => TwipsPerInch / 2.54,
            "mm" => TwipsPerInch / 25.4,
            "pt" => TwipsPerPoint,
            "px" => TwipsPerInch / 96.0,
            _ => 1.0
        };
    }

    /// <summary>
    /// <see cref="ParseLengthInTwips"/> rounded to the nearest twip (halves away from zero). Negative
    /// values are rejected unless <paramref name="allowNegative"/>; callers apply their own range limits.
    /// </summary>
    public static int ParseTwips(string? value, string what, bool allowNegative = false)
    {
        var twips = Math.Round(ParseLengthInTwips(value, what), MidpointRounding.AwayFromZero);
        if (!allowNegative && twips < 0)
            throw new Exceptions.InvalidCommandException($"{what} '{value}' must not be negative", $"Use {LengthSyntax}");
        if (twips is > int.MaxValue or < int.MinValue)
            throw new Exceptions.InvalidCommandException($"{what} '{value}' is out of range", $"Use {LengthSyntax}");
        return (int)twips;
    }

    #region String Formatting Helpers

    /// <summary>
    /// Parses a twips string and converts to inches string for display.
    /// Returns "?" if parsing fails.
    /// </summary>
    public static string TwipsToInchesString(string? twips)
    {
        if (twips == null || !int.TryParse(twips, out var t)) return "?";
        return (t / (double)TwipsPerInch).ToString("0.00");
    }

    /// <summary>
    /// Parses a twips string and converts to points string for display.
    /// Returns the original string if parsing fails.
    /// </summary>
    public static string TwipsToPointsString(string? twips)
    {
        if (twips == null) return "?";
        if (int.TryParse(twips, out var t))
            return (t / (double)TwipsPerPoint).ToString("F0");
        return twips;
    }

    /// <summary>
    /// Formats a Word width value (with type) for display.
    /// Handles dxa (twips), pct (percentage), and auto types.
    /// </summary>
    public static string FormatWidth(string? w, string? type)
    {
        if (w == null) return "auto";

        return type switch
        {
            "pct" => int.TryParse(w, out var pct) ? $"{pct / (double)PercentageDivisor:0.0}%" : w,
            "dxa" => int.TryParse(w, out var dxa) ? $"{TwipsToInchesString(w)}\"" : w,
            "auto" => "auto",
            null => int.TryParse(w, out _) ? $"{TwipsToInchesString(w)}\"" : w,
            _ => $"{w} ({type})"
        };
    }

    #endregion
}

/// <summary>
/// Represents the effective (rendered) indentation of a paragraph.
/// This is what Word actually displays, after all overrides are resolved.
/// </summary>
public record EffectiveIndent
{
    /// <summary>Left indent in twips (distance from left margin to paragraph edge).</summary>
    public int Left { get; init; }
    
    /// <summary>Hanging indent in twips (first line hangs left of subsequent lines).</summary>
    public int Hanging { get; init; }
    
    /// <summary>First-line indent in twips (first line indented right of subsequent lines).</summary>
    public int FirstLine { get; init; }
    
    /// <summary>Right indent in twips.</summary>
    public int Right { get; init; }
    
    /// <summary>Source of the indent: "numbering", "style", "direct", or "default".</summary>
    public string Source { get; init; } = "default";
    
    /// <summary>Additional context (e.g., "numId:5, level:0" for numbering).</summary>
    public string? SourceDetail { get; init; }
    
    /// <summary>Left indent in inches.</summary>
    public double LeftInches => (double)Left / WordUnits.TwipsPerInch;
    
    /// <summary>Hanging indent in inches.</summary>
    public double HangingInches => (double)Hanging / WordUnits.TwipsPerInch;
    
    /// <summary>First-line indent in inches.</summary>
    public double FirstLineInches => (double)FirstLine / WordUnits.TwipsPerInch;
    
    /// <summary>
    /// Where the text actually starts (left minus hanging, or left plus firstLine).
    /// </summary>
    public double TextStartInches => Hanging > 0 
        ? (Left - Hanging) / (double)WordUnits.TwipsPerInch 
        : (Left + FirstLine) / (double)WordUnits.TwipsPerInch;
    
    /// <summary>
    /// Formats for compact display, e.g., "0.5\" hang:0.25\"" or just "0.5\""
    /// </summary>
    public string ToCompactString()
    {
        if (Left == 0 && Hanging == 0 && FirstLine == 0)
            return "0\"";
        
        var parts = new List<string>();
        
        // Always show left indent
        parts.Add(FormatInches(LeftInches));
        
        // Show hanging if present
        if (Hanging > 0)
            parts.Add($"hang:{FormatInches(HangingInches)}");
        
        // Show firstLine if present (rare, but possible)
        if (FirstLine > 0)
            parts.Add($"first:{FormatInches(FirstLineInches)}");
        
        return string.Join(" ", parts);
    }
    
    /// <summary>
    /// Formats for detailed display with source attribution.
    /// </summary>
    public string ToDetailedString()
    {
        var indent = ToCompactString();
        var sourceInfo = string.IsNullOrEmpty(SourceDetail) 
            ? Source 
            : $"{Source} ({SourceDetail})";
        return $"{indent} ← {sourceInfo}";
    }
    
    private static string FormatInches(double inches)
    {
        if (inches == 0) return "0\"";
        // Format to 2 decimal places, trim trailing zeros
        var formatted = inches.ToString("F2").TrimEnd('0').TrimEnd('.');
        return $"{formatted}\"";
    }
}
