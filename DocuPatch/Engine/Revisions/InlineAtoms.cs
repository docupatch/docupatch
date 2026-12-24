using System.Text;
using System.Xml.Linq;

namespace DocuPatch.Engine.Revisions;

/// <summary>
/// One indivisible piece of a paragraph: a word, a space, a tab, a picture, a field code, or a position
/// marker, with the run properties and the wrappers (link, content control, tracked change) around it.
/// </summary>
internal sealed class InlineAtom
{
    public required XElement Node { get; init; }
    public XElement? Run { get; init; }
    public required XElement[] Path { get; init; }
    public required string Key { get; init; }
    public required bool IsMarker { get; init; }

    /// <summary>Index of the complex field this atom belongs to, or -1.</summary>
    public int Field { get; set; } = -1;
    public bool IsFieldStructure => Node.Name.LocalName is "fldChar" or "instrText" or "delInstrText";

    /// <summary>Already deleted by a pending change, so not part of the text being edited.</summary>
    public bool IsGone => Path.Any(p => p.Name.LocalName is "del" or "moveFrom" or "conflictDel");
    public XElement? RunProperties => Run?.Element(Namespaces.W + "rPr");
    public bool IsSpace => Node.Name == Namespaces.W + "t" && Node.Value.Length > 0 && Node.Value.All(char.IsWhiteSpace);
}

/// <summary>Splits paragraphs into atoms, compares them, and gives markup a form that ignores save noise.</summary>
internal static class InlineAtoms
{
    private static readonly XNamespace W = Namespaces.W;

    private static readonly HashSet<XName> Wrappers =
    [
        W + "hyperlink", W + "smartTag", W + "sdt", W + "fldSimple", W + "dir", W + "bdo", W + "customXml",
        W + "ins", W + "del", W + "moveFrom", W + "moveTo", W + "conflictIns", W + "conflictDel"
    ];

    /// <summary>Wrapper children that describe the wrapper rather than being its content.</summary>
    internal static bool IsWrapperProperty(XElement e) =>
        e.Name == W + "sdtPr" || e.Name == W + "sdtEndPr" || e.Name == W + "smartTagPr" || e.Name == W + "customXmlPr" ||
        e.Name == W + "fldData";

    internal static bool IsRevision(XElement e) => e.Name.LocalName is
        "ins" or "del" or "moveFrom" or "moveTo" or "conflictIns" or "conflictDel" && e.Name.Namespace == W;

    private static bool IsMarkerName(XName name) => name.Namespace == W && (name.LocalName is
        "bookmarkStart" or "bookmarkEnd" or "commentRangeStart" or "commentRangeEnd" or "commentReference" or
        "permStart" or "permEnd" || name.LocalName.EndsWith("RangeStart", StringComparison.Ordinal) ||
        name.LocalName.EndsWith("RangeEnd", StringComparison.Ordinal));

    private static bool IsNoise(XElement e) => e.Name == W + "proofErr" || e.Name == W + "lastRenderedPageBreak";

    public static bool HasSimpleField(XElement paragraph) => paragraph.Descendants(W + "fldSimple").Any();

    /// <summary>
    /// Rewrites w:fldSimple as the equivalent begin/code/separate/end runs. Word cannot record a change to a
    /// simple field: marks inside it cover only its result, so rejecting or accepting would leave the field behind.
    /// </summary>
    public static XElement ExpandSimpleFields(XElement paragraph)
    {
        while (paragraph.Descendants(W + "fldSimple").LastOrDefault() is { } field)
        {
            var format = field.Descendants(W + "r").FirstOrDefault()?.Element(W + "rPr");
            XElement Run(XElement content) => new(W + "r", format == null ? null : new XElement(format), content);
            XElement Mark(string type) => new(W + "fldChar", new XAttribute(W + "fldCharType", type));
            var begin = Mark("begin");
            begin.Add(field.Attributes().Where(a => a.Name == W + "dirty" || a.Name == W + "fldLock"), field.Element(W + "fldData"));
            var content = field.Nodes().Where(n => n is not XElement e || e.Name != W + "fldData").ToList();
            foreach (var node in content) node.Remove();
            field.ReplaceWith(Run(begin),
                Run(new XElement(W + "instrText", new XAttribute(XNamespace.Xml + "space", "preserve"), field.Attribute(W + "instr")?.Value ?? "")),
                Run(Mark("separate")), content, Run(Mark("end")));
        }
        return paragraph;
    }

    public static List<InlineAtom> Split(XElement paragraph)
    {
        var atoms = new List<InlineAtom>();
        Walk(paragraph, [], atoms);

        var open = new Stack<int>();
        var fields = 0;
        foreach (var atom in atoms)
        {
            var type = atom.Node.Name == W + "fldChar" ? atom.Node.Attribute(W + "fldCharType")?.Value : null;
            if (type == "begin") open.Push(fields++);
            if (open.Count > 0) atom.Field = open.Last(); // the outermost field
            if (type == "end" && open.Count > 0) open.Pop();
        }
        return atoms;
    }

    private static void Walk(XElement container, XElement[] path, List<InlineAtom> atoms)
    {
        foreach (var child in container.Elements())
        {
            if (child.Name == W + "pPr" || IsWrapperProperty(child) || IsNoise(child)) continue;
            if (child.Name == W + "r") { SplitRun(child, path, atoms); continue; }
            if (Wrappers.Contains(child.Name))
            {
                var content = child.Name == W + "sdt" ? child.Element(W + "sdtContent") : child;
                var before = atoms.Count;
                if (content != null) Walk(content, [.. path, child], atoms);
                if (atoms.Count == before && !IsRevision(child)) atoms.Add(Create(child, null, path));
                continue;
            }
            atoms.Add(Create(child, null, path));
        }
    }

    private static void SplitRun(XElement run, XElement[] path, List<InlineAtom> atoms)
    {
        foreach (var child in run.Elements())
        {
            if (child.Name == W + "rPr" || IsNoise(child)) continue;
            if (child.Name == W + "t" || child.Name == W + "delText")
                foreach (var piece in Words(child.Value))
                    atoms.Add(Create(new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), piece), run, path));
            else
                atoms.Add(Create(child, run, path));
        }
    }

    private static InlineAtom Create(XElement node, XElement? run, XElement[] path)
    {
        var marker = IsMarkerName(node.Name);
        var key = marker ? $"#{node.Name.LocalName}:{node.Attribute(W + "id")?.Value}"
            : node.Name == W + "t" ? "t:" + node.Value
            : Canonical(node);
        var wrappers = string.Concat(path.Where(p => !IsRevision(p)).Select(p => WrapperSignature(p) + "/"));
        return new InlineAtom { Node = node, Run = run, Path = path, IsMarker = marker, Key = marker ? key : wrappers + key };
    }

    private static string WrapperSignature(XElement wrapper)
    {
        var shell = new XElement(wrapper.Name, wrapper.Attributes(), wrapper.Elements().Where(IsWrapperProperty));
        return Canonical(shell);
    }

    /// <summary>Words, runs of white space, and single punctuation characters (surrogate pairs stay together).</summary>
    private static IEnumerable<string> Words(string text)
    {
        for (var i = 0; i < text.Length;)
        {
            var start = i;
            if (char.IsLetterOrDigit(text[i]))
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || char.GetUnicodeCategory(text[i]) is
                           System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark)) i++;
            else if (char.IsWhiteSpace(text[i]))
                while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            else
            {
                i += char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? 2 : 1;
                while (i < text.Length && (text[i] is '\u200d' or '\ufe0f' || char.IsSurrogate(text[i]) && text[i - 1] == '\u200d'))
                    i += char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? 2 : 1;
            }
            yield return text[start..i];
        }
    }

    /// <summary>
    /// Pairs equal atoms of two sequences: result[i] is the index in <paramref name="after"/> kept for
    /// before[i], or -1. Fields are kept or replaced whole, and a lone space between two changes changes with them.
    /// </summary>
    public static int[] Match(IReadOnlyList<InlineAtom> before, IReadOnlyList<InlineAtom> after)
    {
        var match = SequenceMatch.Longest(before.Select(a => a.Key).ToList(), after.Select(a => a.Key).ToList());

        for (var changed = true; changed;)
        {
            changed = false;
            var broken = new HashSet<(bool Before, int Field)>();
            var taken = match.Where(m => m >= 0).ToHashSet();
            for (var i = 0; i < match.Length; i++)
                if (match[i] < 0 && before[i].IsFieldStructure && before[i].Field >= 0) broken.Add((true, before[i].Field));
            for (var j = 0; j < after.Count; j++)
                if (!taken.Contains(j) && after[j].IsFieldStructure && after[j].Field >= 0) broken.Add((false, after[j].Field));
            for (var i = 0; i < match.Length; i++)
            {
                if (match[i] < 0 || before[i].IsMarker) continue;
                if (!broken.Contains((true, before[i].Field)) && !broken.Contains((false, after[match[i]].Field))) continue;
                match[i] = -1;
                changed = true;
            }
        }

        for (var i = 1; i < match.Length - 1; i++)
        {
            if (match[i] < 0 || !before[i].IsSpace || match[i - 1] >= 0 || match[i + 1] >= 0) continue;
            var j = match[i];
            var taken = match.ToHashSet();
            if (j > 0 && j < after.Count - 1 && !taken.Contains(j - 1) && !taken.Contains(j + 1)) match[i] = -1;
        }
        return match;
    }

    /// <summary>
    /// Markup as text for comparison: attributes sorted, revision-save IDs, text IDs, and namespace
    /// declarations left out.
    /// </summary>
    public static string Canonical(XElement element)
    {
        var text = new StringBuilder();
        Write(element);
        return text.ToString();

        void Write(XElement e)
        {
            text.Append('<').Append(e.Name);
            foreach (var attribute in e.Attributes().Where(a => !a.IsNamespaceDeclaration && !IsSaveNoise(a.Name))
                         .OrderBy(a => a.Name.ToString(), StringComparer.Ordinal))
                text.Append(' ').Append(attribute.Name).Append("=\"").Append(attribute.Value).Append('"');
            text.Append('>');
            foreach (var node in e.Nodes())
            {
                if (node is XElement child) { if (!IsNoise(child)) Write(child); }
                else if (node is XText value && (!string.IsNullOrWhiteSpace(value.Value) || !e.HasElements)) text.Append(value.Value);
            }
            text.Append("</>");
        }
    }

    internal static bool IsSaveNoise(XName name) =>
        name.Namespace == W && name.LocalName.StartsWith("rsid", StringComparison.Ordinal) || name == Namespaces.W14 + "textId";
}

/// <summary>
/// Longest common subsequence with common ends trimmed first. With weights (one per item of the first list, the
/// same for equal items) it is the heaviest one instead.
/// </summary>
internal static class SequenceMatch
{
    private const long LargestTable = 16_000_000;

    public static int[] Longest(IReadOnlyList<string> a, IReadOnlyList<string> b, IReadOnlyList<int>? weights = null)
    {
        var match = new int[a.Count];
        Array.Fill(match, -1);
        int start = 0, endA = a.Count, endB = b.Count;
        while (start < endA && start < endB && a[start] == b[start]) { match[start] = start; start++; }
        while (endA > start && endB > start && a[endA - 1] == b[endB - 1]) match[--endA] = --endB;

        int rows = endA - start, columns = endB - start;
        // Past this size the middle is reported as replaced: correct, only less fine-grained.
        if (rows == 0 || columns == 0 || (long)rows * columns > LargestTable) return match;

        var length = new int[rows + 1, columns + 1];
        for (var i = rows - 1; i >= 0; i--)
            for (var j = columns - 1; j >= 0; j--)
                length[i, j] = a[start + i] == b[start + j] ? length[i + 1, j + 1] + (weights?[start + i] ?? 1) : Math.Max(length[i + 1, j], length[i, j + 1]);
        for (int i = 0, j = 0; i < rows && j < columns;)
        {
            if (a[start + i] == b[start + j]) match[start + i++] = start + j++;
            else if (length[i + 1, j] >= length[i, j + 1]) i++;
            else j++;
        }
        return match;
    }
}
