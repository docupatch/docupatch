using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DocuPatch.Engine;

/// <summary>
/// The result Word shows for a date or time field (DATE, TIME, CREATEDATE, SAVEDATE), so that files read
/// without Word (previews, converters, explore) show the date as Word would. Applies the field's
/// <c>\@</c> date-time picture, or else Word's default for the field, as measured in Word 16 (en-US):
/// DATE "M/d/yyyy" (11/9/2026), TIME "h:mm AM/PM" (3:12 PM), CREATEDATE and SAVEDATE
/// "M/d/yyyy h:mm:ss AM/PM" (11/9/2026 3:12:00 PM). The result never depends on the machine's culture.
/// </summary>
public static class FieldDateFormatter
{
    private static readonly CultureInfo DefaultCulture = CultureInfo.GetCultureInfo("en-US");

    private static readonly Dictionary<string, string> DefaultPictures = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DATE"] = "M/d/yyyy",
        ["TIME"] = "h:mm AM/PM",
        ["CREATEDATE"] = "M/d/yyyy h:mm:ss AM/PM",
        ["SAVEDATE"] = "M/d/yyyy h:mm:ss AM/PM",
        ["PRINTDATE"] = "M/d/yyyy h:mm:ss AM/PM",
    };

    /// <summary>
    /// The displayed result for <paramref name="fieldCode"/> when it is a date or time field, else null.
    /// <paramref name="now"/> is the current time; <paramref name="created"/> (the document's creation time,
    /// for CREATEDATE) falls back to it. Month and day names come from <paramref name="culture"/> (en-US by default).
    /// PRINTDATE is not formatted here: it shows when the document was last printed, which "now" is not.
    /// </summary>
    public static string? Format(string fieldCode, DateTime now, DateTime? created = null, CultureInfo? culture = null)
    {
        var name = FieldName(fieldCode);
        if (name.Equals("PRINTDATE", StringComparison.OrdinalIgnoreCase))
            return null;
        var value = name.Equals("CREATEDATE", StringComparison.OrdinalIgnoreCase)
            // Word keeps the creation time to the minute (CREATEDATE shows :00 seconds).
            ? TruncateToMinute(created ?? now)
            : now;
        return FormatValue(fieldCode, value, culture);
    }

    /// <summary>
    /// Formats <paramref name="value"/> (local time) as the result of the date or time field
    /// <paramref name="fieldCode"/> (DATE, TIME, CREATEDATE, SAVEDATE, PRINTDATE): its <c>\@</c> picture or
    /// Word's default for the field. Null for any other field.
    /// </summary>
    public static string? FormatValue(string fieldCode, DateTime value, CultureInfo? culture = null)
    {
        var tokens = Regex.Matches(fieldCode.Trim(), "\"[^\"]*\"|\\S+").Select(m => m.Value).ToList();
        if (tokens.Count == 0 || !DefaultPictures.TryGetValue(tokens[0], out var picture))
            return null;

        var pictureIndex = tokens.FindIndex(token => token == "\\@");
        if (pictureIndex >= 0 && pictureIndex + 1 < tokens.Count)
            picture = tokens[pictureIndex + 1].Trim('"');
        return ApplyPicture(picture, value, culture ?? DefaultCulture);
    }

    /// <summary>True for the field types <see cref="FormatValue"/> formats.</summary>
    public static bool IsDateField(string name) => DefaultPictures.ContainsKey(name);

    private static string FieldName(string fieldCode)
    {
        var trimmed = fieldCode.Trim();
        var end = trimmed.IndexOfAny([' ', '\t', '\\']);
        return end < 0 ? trimmed : trimmed[..end];
    }

    /// <summary>
    /// Formats <paramref name="value"/> with a Word date-time picture: M–MMMM month, d–dddd day, yy/yyyy year,
    /// h/hh 12-hour and H/HH 24-hour hour, m/mm minute, s/ss second, AM/PM (or am/pm, which Word also shows
    /// as "PM"), A/P, and 'quoted' literal text; any other character is copied as is.
    /// </summary>
    public static string ApplyPicture(string picture, DateTime value, CultureInfo culture)
    {
        var names = culture.DateTimeFormat;
        var output = new StringBuilder();
        var i = 0;
        while (i < picture.Length)
        {
            var c = picture[i];
            if (c == '\'')
            {
                var close = picture.IndexOf('\'', i + 1);
                var end = close < 0 ? picture.Length : close;
                output.Append(picture, i + 1, end - i - 1);
                i = end + 1;
                continue;
            }

            if (MatchesAt(picture, i, "AM/PM"))
            {
                output.Append(value.Hour < 12 ? names.AMDesignator : names.PMDesignator);
                i += 5;
                continue;
            }

            if (MatchesAt(picture, i, "A/P"))
            {
                var designator = value.Hour < 12 ? names.AMDesignator : names.PMDesignator;
                var letter = designator.Length > 0 ? designator[0] : (value.Hour < 12 ? 'A' : 'P');
                output.Append(char.IsLower(c) ? char.ToLowerInvariant(letter) : char.ToUpperInvariant(letter));
                i += 3;
                continue;
            }

            var run = 1;
            while (i + run < picture.Length && picture[i + run] == c)
                run++;

            switch (c)
            {
                case 'M':
                    output.Append(run switch
                    {
                        1 => value.Month.ToString(CultureInfo.InvariantCulture),
                        2 => value.Month.ToString("00", CultureInfo.InvariantCulture),
                        3 => names.GetAbbreviatedMonthName(value.Month),
                        _ => names.GetMonthName(value.Month),
                    });
                    break;
                case 'd' or 'D':
                    output.Append(run switch
                    {
                        1 => value.Day.ToString(CultureInfo.InvariantCulture),
                        2 => value.Day.ToString("00", CultureInfo.InvariantCulture),
                        3 => names.GetAbbreviatedDayName(value.DayOfWeek),
                        _ => names.GetDayName(value.DayOfWeek),
                    });
                    break;
                case 'y' or 'Y':
                    output.Append(run <= 2
                        ? (value.Year % 100).ToString("00", CultureInfo.InvariantCulture)
                        : value.Year.ToString("0000", CultureInfo.InvariantCulture));
                    break;
                case 'h':
                    var hour12 = value.Hour % 12 == 0 ? 12 : value.Hour % 12;
                    output.Append(hour12.ToString(run >= 2 ? "00" : "0", CultureInfo.InvariantCulture));
                    break;
                case 'H':
                    output.Append(value.Hour.ToString(run >= 2 ? "00" : "0", CultureInfo.InvariantCulture));
                    break;
                case 'm':
                    output.Append(value.Minute.ToString(run >= 2 ? "00" : "0", CultureInfo.InvariantCulture));
                    break;
                case 's' or 'S':
                    output.Append(value.Second.ToString(run >= 2 ? "00" : "0", CultureInfo.InvariantCulture));
                    break;
                default:
                    output.Append(c, run);
                    break;
            }
            i += run;
        }
        return output.ToString();
    }

    /// <summary>The culture for month and day names: the document's default language when it is a known culture.</summary>
    public static CultureInfo CultureFor(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
            return DefaultCulture;
        try
        {
            return CultureInfo.GetCultureInfo(language);
        }
        catch (CultureNotFoundException)
        {
            return DefaultCulture;
        }
    }

    private static bool MatchesAt(string text, int index, string token) =>
        string.Compare(text, index, token, 0, token.Length, StringComparison.OrdinalIgnoreCase) == 0
        && index + token.Length <= text.Length;

    private static DateTime TruncateToMinute(DateTime value) =>
        new(value.Year, value.Month, value.Day, value.Hour, value.Minute, 0, value.Kind);
}
