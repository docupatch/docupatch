using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DocuPatch.Models;

/// <summary>
/// Reads a paragraph length given as a number in the option's own unit, or as a string with a unit
/// ("0.5in", "1.27cm", "12.7mm", "36pt", "48px", "720twips"). A string without a unit is rejected:
/// "720" could mean twips or inches.
/// </summary>
public abstract partial class LengthJsonConverter : JsonConverter<double?>
{
    /// <summary>Twips per unit of the option's numeric value.</summary>
    protected abstract double TwipsPerUnit { get; }

    /// <summary>Name of the numeric unit, for error messages.</summary>
    protected abstract string UnitName { get; }

    [GeneratedRegex(@"^\s*([+-]?(?:\d+\.?\d*|\.\d+))\s*(in|cm|mm|pt|px|twips)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex LengthRegex();

    public override double? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.Number:
                return reader.GetDouble();
            case JsonTokenType.String:
                var text = reader.GetString() ?? "";
                var match = LengthRegex().Match(text);
                if (!match.Success)
                    throw new JsonException(
                        $"Invalid length '{text}'. Use a number in {UnitName}, or a string with a unit: " +
                        "\"0.5in\", \"1.27cm\", \"12.7mm\", \"36pt\", \"48px\", or \"720twips\"");
                var value = double.Parse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture);
                var twips = value * match.Groups[2].Value.ToLowerInvariant() switch
                {
                    "in" => 1440.0,
                    "cm" => 1440.0 / 2.54,
                    "mm" => 144.0 / 2.54,
                    "pt" => 20.0,
                    "px" => 15.0, // 96 pixels per inch, as Word uses
                    _ => 1.0
                };
                return Math.Round(twips) / TwipsPerUnit;
            default:
                throw new JsonException($"Invalid length: expected a number in {UnitName} or a string with a unit such as \"0.5in\" or \"12pt\"");
        }
    }

    public override void Write(Utf8JsonWriter writer, double? value, JsonSerializerOptions options)
    {
        if (value == null) writer.WriteNullValue();
        else writer.WriteNumberValue(value.Value);
    }
}

/// <summary>Length whose plain numbers are inches (paragraph indents).</summary>
public sealed class InchesLengthConverter : LengthJsonConverter
{
    protected override double TwipsPerUnit => 1440;
    protected override string UnitName => "inches";
}

/// <summary>Length whose plain numbers are points (paragraph spacing before and after).</summary>
public sealed class PointsLengthConverter : LengthJsonConverter
{
    protected override double TwipsPerUnit => 20;
    protected override string UnitName => "points";
}

/// <summary>Line spacing: a number only, since its unit depends on the line rule.</summary>
public sealed class LineSpacingConverter : JsonConverter<double?>
{
    public override double? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.Null => null,
            JsonTokenType.Number => reader.GetDouble(),
            _ => throw new JsonException(
                "Spacing 'line' must be a number: a multiple of single spacing with line_rule auto (1.5 = one and a half lines), " +
                "or points with line_rule exact or atLeast")
        };

    public override void Write(Utf8JsonWriter writer, double? value, JsonSerializerOptions options)
    {
        if (value == null) writer.WriteNullValue();
        else writer.WriteNumberValue(value.Value);
    }
}
