using System.Xml.Linq;
using DocuPatch.Models;

namespace DocuPatch.Engine;

/// <summary>
/// Centralized builder for Word run elements.
/// Consolidates duplicated BuildRun logic from various command handlers.
/// </summary>
public static class RunBuilder
{
    /// <summary>
    /// Builds a basic run element from a Run model.
    /// Supports: bold, italic, strike, underline, color.
    /// </summary>
    public static XElement Build(Run run)
    {
        return Build(run, includeFont: false, includeSize: false, includeHighlight: false);
    }

    /// <summary>
    /// Builds a run element with full formatting support.
    /// </summary>
    public static XElement BuildFull(Run run)
    {
        return Build(run, includeFont: true, includeSize: true, includeHighlight: true);
    }

    /// <summary>
    /// Builds a run element with configurable formatting support.
    /// </summary>
    public static XElement Build(Run run, bool includeFont, bool includeSize, bool includeHighlight)
    {
        ValidateText(run.Text, "Text");
        var r = new XElement(Namespaces.W + "r");

        var rPr = new XElement(Namespaces.W + "rPr");

        if (run.Bold)
            rPr.Add(new XElement(Namespaces.W + "b"));
        if (run.Italic)
            rPr.Add(new XElement(Namespaces.W + "i"));
        if (run.Strike)
            rPr.Add(new XElement(Namespaces.W + "strike"));
        if (run.Underline)
            rPr.Add(new XElement(Namespaces.W + "u",
                new XAttribute(Namespaces.W + "val", run.UnderlineStyle ?? "single")));
        if (!string.IsNullOrEmpty(run.Color))
            rPr.Add(new XElement(Namespaces.W + "color",
                new XAttribute(Namespaces.W + "val", run.Color.TrimStart('#'))));
        if (includeFont && !string.IsNullOrEmpty(run.Font))
            rPr.Add(new XElement(Namespaces.W + "rFonts",
                new XAttribute(Namespaces.W + "ascii", run.Font),
                new XAttribute(Namespaces.W + "hAnsi", run.Font)));
        if (includeSize && run.Size.HasValue)
        {
            // Size is in half-points, Word uses half-points
            var size = run.Size.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            rPr.Add(new XElement(Namespaces.W + "sz", new XAttribute(Namespaces.W + "val", size)));
            rPr.Add(new XElement(Namespaces.W + "szCs", new XAttribute(Namespaces.W + "val", size)));
        }
        if (includeHighlight && !string.IsNullOrEmpty(run.Highlight))
            rPr.Add(new XElement(Namespaces.W + "highlight",
                new XAttribute(Namespaces.W + "val", run.Highlight)));

        if (rPr.HasElements)
        {
            OoxmlOrder.Sort(rPr, OoxmlOrder.RunProperties);
            r.Add(rPr);
        }

        AddText(r, run.Text);

        return r;
    }

    /// <summary>
    /// Adds text to a run. Tabs and line breaks become w:tab and w:br: Word shows a line feed
    /// stored inside w:t as a space.
    /// </summary>
    public static void AddText(XElement run, string text)
    {
        if (text.IndexOfAny(['\t', '\r', '\n']) < 0)
        {
            run.Add(TextElement(text));
            return;
        }

        foreach (var part in System.Text.RegularExpressions.Regex.Split(text, @"(\t|\r\n|\r|\n)"))
        {
            if (part.Length == 0) continue;
            run.Add(part switch
            {
                "\t" => new XElement(Namespaces.W + "tab"),
                "\r\n" or "\r" or "\n" => new XElement(Namespaces.W + "br"),
                _ => TextElement(part)
            });
        }
    }

    private static XElement TextElement(string text) => new(Namespaces.W + "t",
        new XAttribute(XNamespace.Xml + "space", "preserve"),
        text);

    #region Field Marker Support

    private static readonly System.Text.RegularExpressions.Regex FieldMarkerRegex = 
        new(@"\{(PAGE|NUMPAGES|DATE|TIME)\}", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Checks if text contains field markers like {PAGE}, {DATE}, etc.
    /// </summary>
    public static bool ContainsFieldMarkers(string text)
    {
        return FieldMarkerRegex.IsMatch(text);
    }

    /// <summary>
    /// Builds runs from a Run object, expanding field markers like {PAGE}, {DATE} into actual field codes.
    /// Returns multiple XElements when field markers are present.
    /// </summary>
    public static IEnumerable<XElement> BuildWithFieldExpansion(Run run)
    {
        if (run.NoFieldExpansion || !ContainsFieldMarkers(run.Text))
        {
            yield return BuildFull(run);
            yield break;
        }

        var text = run.Text;
        var matches = FieldMarkerRegex.Matches(text);
        int lastIndex = 0;

        foreach (System.Text.RegularExpressions.Match match in matches)
        {
            // Add text before field marker
            if (match.Index > lastIndex)
            {
                var textBefore = text.Substring(lastIndex, match.Index - lastIndex);
                var textRun = CloneRunWithText(run, textBefore);
                yield return BuildFull(textRun);
            }

            // Add field runs
            var fieldCode = match.Groups[1].Value;
            foreach (var fieldRun in CreateFieldRuns(fieldCode))
            {
                yield return fieldRun;
            }

            lastIndex = match.Index + match.Length;
        }

        // Add remaining text after last field marker
        if (lastIndex < text.Length)
        {
            var textAfter = text.Substring(lastIndex);
            var textRun = CloneRunWithText(run, textAfter);
            yield return BuildFull(textRun);
        }
    }

    /// <summary>
    /// Creates a copy of a Run with different text, preserving formatting.
    /// </summary>
    private static Run CloneRunWithText(Run source, string newText)
    {
        return new Run
        {
            Text = newText,
            Bold = source.Bold,
            Italic = source.Italic,
            Underline = source.Underline,
            UnderlineStyle = source.UnderlineStyle,
            Strike = source.Strike,
            Color = source.Color,
            Highlight = source.Highlight,
            Size = source.Size,
            Font = source.Font,
            Superscript = source.Superscript,
            Subscript = source.Subscript,
            Hyperlink = source.Hyperlink,
            TabType = source.TabType,
            NoFieldExpansion = source.NoFieldExpansion
        };
    }

    /// <summary>
    /// Rejects text that XML 1.0 (and therefore a .docx part) cannot store: control characters
    /// other than tab, line feed, and carriage return; U+FFFE/U+FFFF; and unpaired surrogates.
    /// Checking where text enters a command gives a clear error instead of a late save failure.
    /// </summary>
    public static void ValidateText(string? text, string description)
    {
        if (string.IsNullOrEmpty(text)) return;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
                continue;
            }
            if (c is '\t' or '\n' or '\r' || (c >= 0x20 && c <= 0xD7FF) || (c >= 0xE000 && c <= 0xFFFD))
                continue;
            var what = char.IsSurrogate(c) ? "an unpaired surrogate" : "a control character";
            throw new Exceptions.InvalidCommandException(
                $"{description} contains {what} (U+{(int)c:X4} at character {i}) that cannot be stored in a Word document",
                "Remove the character; only tab and line breaks are allowed among control characters.");
        }
    }

    /// <summary>
    /// Creates field runs for a field code like PAGE, DATE, etc.
    /// </summary>
    private static IEnumerable<XElement> CreateFieldRuns(string fieldCode)
    {
        // Begin
        yield return new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "fldChar",
                new XAttribute(Namespaces.W + "fldCharType", "begin")));

        // Instruction
        yield return new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "instrText",
                new XAttribute(XNamespace.Xml + "space", "preserve"),
                $" {fieldCode} "));

        // Separate
        yield return new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "fldChar",
                new XAttribute(Namespaces.W + "fldCharType", "separate")));

        // Placeholder value
        yield return new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "t", GetFieldPlaceholder(fieldCode)));

        // End
        yield return new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "fldChar",
                new XAttribute(Namespaces.W + "fldCharType", "end")));
    }

    /// <summary>
    /// Gets a placeholder value for a field code.
    /// </summary>
    private static string GetFieldPlaceholder(string fieldCode)
    {
        return FieldDateFormatter.Format(fieldCode, DateTime.Now) ?? fieldCode switch
        {
            "PAGE" => "1",
            "NUMPAGES" => "1",
            _ => ""
        };
    }

    #endregion
}
