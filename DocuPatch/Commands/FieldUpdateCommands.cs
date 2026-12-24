using System.Globalization;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands;

/// <summary>
/// update_fields: recomputes the cached results of the fields DocuPatch can compute exactly without laying out
/// pages (dates, document properties, revision number, bookmark references, SEQ numbers), so files read
/// without Word show current values. Fields that depend on page layout (TOC, PAGE, PAGEREF, ...) are left for
/// Word and reported, as is every field DocuPatch cannot reproduce.
/// </summary>
public partial class FieldCommands
{
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";

    /// <summary>Results that depend on where page breaks fall, which only Word knows.</summary>
    private static readonly HashSet<string> LayoutFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "TOC", "PAGE", "NUMPAGES", "SECTIONPAGES", "PAGEREF", "STYLEREF", "TOA", "INDEX"
    };

    /// <summary>Fields whose displayed text is content (a link's text, a form field's value) or that display nothing; never rewritten or reported.</summary>
    private static readonly HashSet<string> ContentFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "HYPERLINK", "FORMTEXT", "FORMCHECKBOX", "FORMDROPDOWN", "MACROBUTTON", "GOTOBUTTON",
        "XE", "TC", "TA", "RD", "PRIVATE", "ADDIN", "SET"
    };

    /// <summary>Field (or DOCPROPERTY name) to its core property.</summary>
    private static readonly Dictionary<string, XName> PropertyFields = new(StringComparer.OrdinalIgnoreCase)
    {
        ["TITLE"] = Dc + "title",
        ["SUBJECT"] = Dc + "subject",
        ["AUTHOR"] = Dc + "creator",
        ["KEYWORDS"] = CorePropertyStamp.Cp + "keywords",
        ["COMMENTS"] = Dc + "description",
        ["CATEGORY"] = CorePropertyStamp.Cp + "category",
    };

    private static readonly HashSet<string> TextFormats = new(StringComparer.OrdinalIgnoreCase) { "Upper", "Lower", "Caps", "FirstCap" };

    private const string CannotCompute = "DocuPatch does not compute this field type";
    private const string NotRewritable = "the result spans paragraphs or holds more than plain text";
    private const string Nested = "it contains other fields";

    private void UpdateFields(Command command, CommandContext context, CommandResult result)
    {
        var spec = command.UpdateFields!;
        XElement? target = null;
        string? targetId = null;
        if (!spec.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            targetId = context.ResolveTargetId(spec);
            target = context.GetTargetElement(targetId);
            targetId = target.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;
        }

        var updated = new List<string>();
        var leftForWord = new List<string>();
        var skipped = new Dictionary<string, List<string>>();
        var changedParagraphs = new HashSet<XElement>();
        var culture = DocumentCulture(context);
        var core = context.Structure.CoreProperties?.Root;

        List<XElement> roots = target != null
            ? [target.AncestorsAndSelf().Last()]
            : context.Structure.ContentParts().Select(part => part.Content.Root).OfType<XElement>().ToList();
        foreach (var root in roots)
        {
            var sequences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in FieldResults.Scan(root))
            {
                if (field.Inner || (target != null && field.Begin != target && !field.Begin.Ancestors().Contains(target)) ||
                    field.Begin.Ancestors().Any(a => a.Name == Namespaces.W + "del" || a.Name == Namespaces.W + "moveFrom"))
                    continue;
                var name = field.Name;
                if (name.Length == 0 || ContentFields.Contains(name))
                    continue;
                if (LayoutFields.Contains(name))
                {
                    leftForWord.Add(name);
                    continue;
                }
                if (field.ContainsFields)
                {
                    Skip(name, Nested);
                    continue;
                }

                var instruction = field.Instruction.ToString();
                if (name == "SEQ")
                {
                    if (!SeqFieldNumbering.IsReproducible(instruction)) Skip(name, CannotCompute);
                    else if (!FieldResults.CanSetResult(field)) Skip(name, NotRewritable);
                    else
                    {
                        sequences.Add(SeqFieldNumbering.Identifier(instruction)!);
                        updated.Add(name);
                    }
                    continue;
                }

                var (value, reason) = ComputeResult(name, instruction, context, core, culture);
                if (value == null)
                {
                    Skip(name, reason!);
                    continue;
                }
                if (!FieldResults.TrySetResult(field, value, out var differed))
                {
                    Skip(name, NotRewritable);
                    continue;
                }
                updated.Add(name);
                if (differed && field.Paragraph is { } paragraph)
                    changedParagraphs.Add(paragraph);
            }
            foreach (var identifier in sequences)
                changedParagraphs.UnionWith(SeqFieldNumbering.Renumber(root, identifier));
        }

        // Fields outside the targeted paragraph (renumbered SEQ fields, or every field for "all") are intended changes.
        ReleaseRenumbered(changedParagraphs, context);

        result.ModifiedId = targetId;
        var scope = targetId != null ? $" in {targetId}" : "";
        if (updated.Count + leftForWord.Count + skipped.Count == 0)
        {
            result.Details = $"No fields to update{scope}";
            return;
        }
        var details = new List<string>();
        details.Add(updated.Count > 0
            ? $"Updated {updated.Count} field(s){scope}: {Summarize(updated)} ({changedParagraphs.Count} paragraph(s) changed)"
            : $"Updated no fields{scope}");
        if (leftForWord.Count > 0)
            details.Add($"Left for Word: {Summarize(leftForWord)}. Their results depend on page layout, which only Word knows; " +
                        "Word refreshes them when it updates fields (F9, or References > Update Table for a table of contents)");
        foreach (var (why, names) in skipped)
            details.Add($"Not updated: {Summarize(names)} ({why})");
        result.Details = string.Join(". ", details);
        _logger.LogInformation("update_fields{Scope}: updated {Updated}, left for Word {Layout}, skipped {Skipped}",
            scope, updated.Count, leftForWord.Count, skipped.Values.Sum(v => v.Count));

        void Skip(string fieldName, string why)
        {
            if (!skipped.TryGetValue(why, out var names)) skipped[why] = names = [];
            names.Add(fieldName.Length > 0 ? fieldName : "(empty)");
        }
    }

    /// <summary>"DATE ×2, TITLE" in first-seen order.</summary>
    private static string Summarize(IEnumerable<string> names) => string.Join(", ",
        names.GroupBy(n => n).Select(g => g.Count() > 1 ? $"{g.Key} ×{g.Count()}" : g.Key));

    /// <summary>The result Word shows after updating the field, or null with the reason DocuPatch cannot reproduce it.</summary>
    private static (string? Value, string? Reason) ComputeResult(string name, string instruction, CommandContext context,
        XElement? core, CultureInfo culture)
    {
        var tokens = FieldTokens(instruction);

        if (FieldDateFormatter.IsDateField(name))
        {
            if (!ReadSwitches(tokens, 1, picture: true, textFormats: false, hyperlink: false, out _))
                return (null, "it uses a switch DocuPatch does not reproduce");
            DateTime? value = name switch
            {
                "DATE" or "TIME" => DateTime.Now,
                "CREATEDATE" => DocumentCreated(context) is { } created
                    ? new DateTime(created.Year, created.Month, created.Day, created.Hour, created.Minute, 0, created.Kind)
                    : null,
                "SAVEDATE" => core != null ? context.Structure.SaveTimeUtc().ToLocalTime() : null,
                "PRINTDATE" => CoreDate(core, CorePropertyStamp.Cp + "lastPrinted"),
                _ => null
            };
            if (value == null)
                return (null, name switch
                {
                    "PRINTDATE" => "the document has no print date",
                    "CREATEDATE" => "the document has no creation date",
                    _ => "the document has no properties part"
                });
            return (FieldDateFormatter.FormatValue(instruction, value.Value, culture), null);
        }

        if (name == "REVNUM")
        {
            if (core == null) return (null, "the document has no properties part");
            if (!ReadSwitches(tokens, 1, picture: false, textFormats: false, hyperlink: false, out _))
                return (null, "it uses a switch DocuPatch does not reproduce");
            // The revision the file is saved with: this save counts one more.
            return (CorePropertyStamp.NextRevision(core).ToString(CultureInfo.InvariantCulture), null);
        }

        if (PropertyFields.ContainsKey(name) || name == "DOCPROPERTY")
        {
            var argumentCount = name == "DOCPROPERTY" ? 1 : 0;
            var propertyName = name == "DOCPROPERTY" ? (tokens.Count > 1 && !tokens[1].StartsWith('\\') ? tokens[1] : null) : name;
            if (propertyName == null || !PropertyFields.TryGetValue(propertyName, out var property))
                return (null, "it names a property DocuPatch does not read");
            // A property field with text after its name sets the property when Word updates it.
            if (!ReadSwitches(tokens, 1 + argumentCount, picture: false, textFormats: true, hyperlink: false, out var format))
                return (null, "it sets the property or uses a switch DocuPatch does not reproduce");
            return (ApplyTextFormat(core?.Element(property)?.Value ?? "", format), null);
        }

        // REF bookmark, or a bare bookmark name (Word treats it as REF); "=" starts a formula.
        var isRef = name == "REF";
        if (isRef || (!WordFieldNames.Contains(name) && !name.StartsWith('=')))
        {
            var bookmark = isRef ? (tokens.Count > 1 && !tokens[1].StartsWith('\\') ? tokens[1] : null) : tokens[0];
            if (bookmark == null)
                return (null, "it names no bookmark");
            if (!ReadSwitches(tokens, isRef ? 2 : 1, picture: false, textFormats: true, hyperlink: true, out var format))
                return (null, "it uses a switch DocuPatch does not reproduce");
            return BookmarkText(context, bookmark) is { } text
                ? (ApplyTextFormat(text, format), null)
                : (null, "its bookmark is missing or spans paragraphs");
        }

        return (null, CannotCompute);
    }

    /// <summary>
    /// True when every token from <paramref name="start"/> is a switch whose effect DocuPatch reproduces:
    /// \* MERGEFORMAT or CHARFORMAT, a date picture (\@), a text case format (\* Upper, Lower, Caps, FirstCap), or \h.
    /// </summary>
    private static bool ReadSwitches(List<string> tokens, int start, bool picture, bool textFormats, bool hyperlink, out string? textFormat)
    {
        textFormat = null;
        for (var i = start; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (picture && token == "\\@" && i + 1 < tokens.Count) { i++; continue; }
            if (hyperlink && token.Equals("\\h", StringComparison.OrdinalIgnoreCase)) continue;
            if (token == "\\*" && i + 1 < tokens.Count)
            {
                var format = tokens[++i];
                if (format.Equals("MERGEFORMAT", StringComparison.OrdinalIgnoreCase) ||
                    format.Equals("CHARFORMAT", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (textFormats && textFormat == null && TextFormats.Contains(format)) { textFormat = format; continue; }
            }
            return false;
        }
        return true;
    }

    private static string ApplyTextFormat(string text, string? format)
    {
        if (format == null || text.Length == 0) return text;
        if (format.Equals("Upper", StringComparison.OrdinalIgnoreCase)) return text.ToUpperInvariant();
        if (format.Equals("Lower", StringComparison.OrdinalIgnoreCase)) return text.ToLowerInvariant();
        if (format.Equals("FirstCap", StringComparison.OrdinalIgnoreCase)) return char.ToUpperInvariant(text[0]) + text[1..];
        // Caps: the first letter of each word.
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (i == 0 || char.IsWhiteSpace(chars[i - 1]))
                chars[i] = char.ToUpperInvariant(chars[i]);
        return new string(chars);
    }

    /// <summary>A W3CDTF core property date in local time, or null.</summary>
    private static DateTime? CoreDate(XElement? core, XName name) =>
        DateTime.TryParse(core?.Element(name)?.Value, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var value)
            ? value.ToLocalTime()
            : null;
}
