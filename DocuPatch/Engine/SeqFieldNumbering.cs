using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace DocuPatch.Engine;

/// <summary>
/// Computes the cached results of SEQ fields (Figure 1, Figure 2, ...) as Word would show them after
/// updating fields, so an inserted caption number is right before the user presses F9. Fields are
/// numbered in document order per identifier (case-insensitive), honouring \c (repeat), \r n
/// (reset to n), \s n (restart after a heading of level n or higher), and the \* arabic, roman, and
/// alphabetic formats. Fields whose result DocuPatch cannot reproduce (another format, \h, a
/// bookmark argument, a result spanning paragraphs) keep their cached text; they still count.
/// </summary>
public static partial class SeqFieldNumbering
{
    private static readonly XNamespace W = Namespaces.W;

    [GeneratedRegex(@"^Heading([1-9])$")]
    private static partial Regex HeadingStyleRegex();

    /// <summary>
    /// Recomputes the cached result of every SEQ field with <paramref name="identifier"/> in the part
    /// that contains <paramref name="anyElement"/>. Returns the paragraphs whose field results changed.
    /// </summary>
    public static List<XElement> Renumber(XElement anyElement, string identifier)
    {
        var root = anyElement.AncestorsAndSelf().Last();
        var events = new List<object>(); // Field or heading level (int)
        var open = new Stack<FieldResults.Field>();
        foreach (var node in root.Descendants())
        {
            if (node.Name == W + "p" && HeadingLevel(node) is int level)
                events.Add(level);
            else if (node.Name == W + "fldSimple")
            {
                var simple = new FieldResults.Field { Begin = node, Simple = true };
                simple.Instruction.Append(node.Attribute(W + "instr")?.Value);
                events.Add(simple);
            }
            else if (node.Name == W + "fldChar")
            {
                switch (node.Attribute(W + "fldCharType")?.Value)
                {
                    case "begin":
                        var field = new FieldResults.Field { Begin = node };
                        open.Push(field);
                        events.Add(field);
                        break;
                    case "separate" when open.Count > 0:
                        open.Peek().Separate ??= node;
                        break;
                    case "end" when open.Count > 0:
                        open.Pop().End = node;
                        break;
                }
            }
            else if (node.Name == W + "instrText" && open.Count > 0 && open.Peek().Separate == null)
                open.Peek().Instruction.Append(node.Value);
        }

        var changed = new List<XElement>();
        int counter = 0, minHeading = int.MaxValue;
        foreach (var item in events)
        {
            if (item is int headingLevel)
            {
                minHeading = Math.Min(minHeading, headingLevel);
                continue;
            }
            var field = (FieldResults.Field)item;
            if (Parse(field.Instruction.ToString(), identifier) is not { } seq)
                continue;
            int? value;
            if (seq.ResetTo is int reset) value = counter = reset;
            else if (seq.Repeat) value = counter;
            else
            {
                if (seq.HeadingLevel is int restartLevel && minHeading <= restartLevel) counter = 0;
                value = seq.Bookmark ? null : ++counter;
            }
            minHeading = int.MaxValue;
            if (value is int number && !seq.Hidden && !seq.Bookmark && Format(number, seq.Format) is { } text &&
                FieldResults.TrySetResult(field, text, out var differed) && differed && field.Paragraph is { } paragraph)
                changed.Add(paragraph);
        }
        return changed;
    }

    /// <summary>
    /// True when <paramref name="instruction"/> is a SEQ field whose number DocuPatch reproduces (no \h,
    /// bookmark argument, numeric picture, or unsupported format); its result is then kept current by <see cref="Renumber"/>.
    /// </summary>
    public static bool IsReproducible(string instruction) =>
        Identifier(instruction) is { } identifier &&
        Parse(instruction, identifier) is { Hidden: false, Bookmark: false } seq && Format(1, seq.Format) != null;

    /// <summary>The SEQ identifier of <paramref name="instruction"/>, or null for another field.</summary>
    public static string? Identifier(string instruction)
    {
        var tokens = Regex.Matches(instruction, "\"[^\"]*\"|\\S+").Select(m => m.Value.Trim('"')).ToList();
        return tokens.Count >= 2 && tokens[0].Equals("SEQ", StringComparison.OrdinalIgnoreCase) && !tokens[1].StartsWith('\\')
            ? tokens[1] : null;
    }

    private sealed record SeqInstruction(bool Repeat, int? ResetTo, int? HeadingLevel, bool Hidden, bool Bookmark, string? Format);

    /// <summary>Parses " SEQ id [bookmark] [switches] " for the identifier; null for any other field.</summary>
    private static SeqInstruction? Parse(string instruction, string identifier)
    {
        var tokens = Regex.Matches(instruction, "\"[^\"]*\"|\\S+").Select(m => m.Value.Trim('"')).ToList();
        if (tokens.Count < 2 || !tokens[0].Equals("SEQ", StringComparison.OrdinalIgnoreCase) ||
            !tokens[1].Equals(identifier, StringComparison.OrdinalIgnoreCase))
            return null;
        bool repeat = false, hidden = false, bookmark = false;
        int? resetTo = null, headingLevel = null;
        string? format = null;
        for (var i = 2; i < tokens.Count; i++)
        {
            var token = tokens[i];
            string? Next() => i + 1 < tokens.Count ? tokens[++i] : null;
            int? NextNumber() => int.TryParse(Next(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
            switch (token.ToLowerInvariant())
            {
                case "\\c": repeat = true; break;
                case "\\h": hidden = true; break;
                case "\\n": break;
                case "\\r": resetTo = NextNumber(); if (resetTo == null) bookmark = true; break;
                case "\\s": headingLevel = NextNumber(); if (headingLevel == null) bookmark = true; break;
                case "\\*":
                    var name = Next();
                    if (name != null && !name.Equals("MERGEFORMAT", StringComparison.OrdinalIgnoreCase) &&
                        !name.Equals("CHARFORMAT", StringComparison.OrdinalIgnoreCase))
                        format = name;
                    break;
                default:
                    // A bookmark argument or a numeric picture (\#): the result cannot be reproduced here.
                    bookmark = true;
                    if (token.StartsWith('\\')) Next();
                    break;
            }
        }
        return new SeqInstruction(repeat, resetTo, headingLevel, hidden, bookmark, format);
    }

    private static string? Format(int number, string? format)
    {
        if (format == null || format.Equals("Arabic", StringComparison.OrdinalIgnoreCase))
            return number.ToString(CultureInfo.InvariantCulture);
        if (number <= 0)
            return null;
        return format switch
        {
            "ROMAN" => Roman(number),
            "roman" => Roman(number).ToLowerInvariant(),
            "ALPHABETIC" => Alphabetic(number),
            "alphabetic" => Alphabetic(number).ToLowerInvariant(),
            _ => null
        };
    }

    private static string Roman(int number)
    {
        if (number >= 4000) return number.ToString(CultureInfo.InvariantCulture);
        string[] thousands = ["", "M", "MM", "MMM"], hundreds = ["", "C", "CC", "CCC", "CD", "D", "DC", "DCC", "DCCC", "CM"],
            tens = ["", "X", "XX", "XXX", "XL", "L", "LX", "LXX", "LXXX", "XC"], ones = ["", "I", "II", "III", "IV", "V", "VI", "VII", "VIII", "IX"];
        return thousands[number / 1000] + hundreds[number / 100 % 10] + tens[number / 10 % 10] + ones[number % 10];
    }

    /// <summary>Word's alphabetic numbering: A..Z, then AA..ZZ, AAA..., the letter repeated.</summary>
    private static string Alphabetic(int number) => new((char)('A' + (number - 1) % 26), (number - 1) / 26 + 1);

    private static int? HeadingLevel(XElement paragraph)
    {
        var pPr = paragraph.Element(W + "pPr");
        if (int.TryParse(pPr?.Element(W + "outlineLvl")?.Attribute(W + "val")?.Value, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var outline) && outline is >= 0 and <= 8)
            return outline + 1;
        var match = HeadingStyleRegex().Match(pPr?.Element(W + "pStyle")?.Attribute(W + "val")?.Value ?? "");
        return match.Success ? match.Groups[1].Value[0] - '0' : null;
    }
}
