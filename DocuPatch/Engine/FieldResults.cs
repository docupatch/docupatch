using System.Text;
using System.Xml.Linq;

namespace DocuPatch.Engine;

/// <summary>
/// Finds the fields of a part (complex w:fldChar begin/separate/end fields and w:fldSimple) and rewrites
/// a field's cached result: the text a reader sees until Word updates the field.
/// </summary>
public static class FieldResults
{
    private static readonly XNamespace W = Namespaces.W;

    public sealed class Field
    {
        public required XElement Begin { get; init; }
        public StringBuilder Instruction { get; } = new();
        public XElement? Separate { get; set; }
        public XElement? End { get; set; }
        public bool Simple { get; init; }
        /// <summary>The field lies inside another field (its instruction or its result).</summary>
        public bool Inner { get; set; }
        /// <summary>Another field lies inside this one.</summary>
        public bool ContainsFields { get; set; }

        /// <summary>The field type, upper case (the instruction's first word), or "" for an empty instruction.</summary>
        public string Name
        {
            get
            {
                var instruction = Instruction.ToString().Trim();
                var end = instruction.IndexOfAny([' ', '\t', '\\']);
                return (end < 0 ? instruction : instruction[..end]).ToUpperInvariant();
            }
        }

        public XElement? Paragraph => Begin.Ancestors(W + "p").FirstOrDefault();
    }

    /// <summary>Every field in <paramref name="root"/>, in document order, with nesting marked.</summary>
    public static List<Field> Scan(XElement root)
    {
        var fields = new List<Field>();
        var open = new Stack<Field>();
        foreach (var node in root.Descendants())
        {
            if (node.Name == W + "fldSimple")
            {
                var simple = new Field { Begin = node, Simple = true };
                simple.Instruction.Append(node.Attribute(W + "instr")?.Value);
                MarkNesting(simple, open);
                fields.Add(simple);
            }
            else if (node.Name == W + "fldChar")
            {
                switch (node.Attribute(W + "fldCharType")?.Value)
                {
                    case "begin":
                        var field = new Field { Begin = node };
                        MarkNesting(field, open);
                        open.Push(field);
                        fields.Add(field);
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
        return fields;
    }

    private static void MarkNesting(Field field, Stack<Field> open)
    {
        foreach (var outer in open)
            outer.ContainsFields = true;
        var simpleAncestor = field.Begin.Ancestors(W + "fldSimple").FirstOrDefault();
        if (open.Count > 0 || simpleAncestor != null)
            field.Inner = true;
    }

    /// <summary>
    /// Writes <paramref name="text"/> as the field's result, in the formatting of its first result run.
    /// Returns false, changing nothing, when the result cannot be rewritten safely: a complex field without
    /// a separator or end, a result that spans paragraphs, or a result holding anything but plain text runs
    /// (another field, a tab, a picture, a tracked change). <paramref name="changed"/> tells whether the text differed.
    /// </summary>
    public static bool TrySetResult(Field field, string text, out bool changed)
    {
        changed = false;
        if (!TryResultRuns(field, out var runs, out var anchor))
            return false;
        var texts = runs.SelectMany(r => r.Elements(W + "t")).ToList();
        if (string.Concat(texts.Select(t => t.Value)) == text)
            return true;
        if (texts.Count == 0)
        {
            if (anchor == null) return false;
            anchor.AddAfterSelf(new XElement(W + "r", TextElement(text)));
        }
        else
        {
            texts[0].ReplaceWith(TextElement(text));
            foreach (var extra in texts.Skip(1)) extra.Remove();
            runs.Where(r => !r.Elements(W + "t").Any() && r.Elements().All(c => c.Name == W + "rPr")).Remove();
        }
        changed = true;
        return true;
    }

    /// <summary>True when <see cref="TrySetResult"/> could rewrite the field's result.</summary>
    public static bool CanSetResult(Field field) => TryResultRuns(field, out _, out var anchor) &&
        (anchor != null || field.Begin.Elements(W + "r").Elements(W + "t").Any());

    private static XElement TextElement(string text) =>
        text.Length > 0 && (char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1]))
            ? new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), text)
            : new XElement(W + "t", text);

    private static bool TryResultRuns(Field field, out List<XElement> runs, out XElement? anchor)
    {
        runs = [];
        anchor = null;
        if (field.Simple)
        {
            runs = field.Begin.Elements(W + "r").ToList();
            return field.Begin.Elements().All(e => e.Name == W + "r") &&
                   runs.All(r => r.Elements().All(c => c.Name == W + "rPr" || c.Name == W + "t"));
        }
        if (field.Separate == null || field.End == null) return false;
        var separateRun = field.Separate.Parent;
        var endRun = field.End.Parent;
        if (separateRun?.Parent == null || separateRun.Parent != endRun?.Parent) return false;
        runs = separateRun.ElementsAfterSelf().TakeWhile(e => e != endRun).ToList();
        if (runs.Any(r => r.Name != W + "r" || r.Elements().Any(c => c.Name != W + "rPr" && c.Name != W + "t")))
            return false;
        anchor = separateRun;
        return true;
    }
}
