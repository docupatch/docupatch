using System.Xml.Linq;

namespace DocuPatch.Engine;

/// <summary>
/// Complex fields (w:fldChar begin / separate / end) may span several paragraphs: a table of
/// contents starts in its first paragraph and ends in its last. These helpers find where such a
/// field is open so edits never leave an orphan field character, which makes Word show raw field
/// code text or silently turn the field into static text.
/// </summary>
public static class FieldStructure
{
    private static readonly XName FldChar = Namespaces.W + "fldChar";

    private static string? Type(XElement fldChar) => fldChar.Attribute(Namespaces.W + "fldCharType")?.Value;

    /// <summary>Number of complex fields open where <paramref name="element"/> starts, counted from the start of its part.</summary>
    public static int DepthBefore(XElement element)
    {
        var root = element.AncestorsAndSelf().Last();
        var depth = 0;
        foreach (var node in root.DescendantsAndSelf())
        {
            if (node == element)
                return depth;
            if (node.Name != FldChar)
                continue;
            var type = Type(node);
            if (type == "begin") depth++;
            else if (type == "end" && depth > 0) depth--;
        }
        return depth;
    }

    /// <summary>True when the element contains a field begin, separate, or end whose partner lies outside it.</summary>
    public static bool HasUnmatchedFieldCharacters(XElement element)
    {
        var depth = 0;
        foreach (var fldChar in element.Descendants(FldChar))
        {
            var type = Type(fldChar);
            if (type == "begin") depth++;
            else if (type is "separate" or "end" && depth == 0) return true;
            else if (type == "end") depth--;
        }
        return depth != 0;
    }

    /// <summary>True when the element is inside a field that starts before it, or holds one end of a field that crosses its boundary.</summary>
    public static bool IsPartOfSpanningField(XElement element) =>
        HasUnmatchedFieldCharacters(element) || DepthBefore(element) > 0;

    /// <summary>
    /// Field characters in the given parts that have no partner: a begin without an end, or a
    /// separate or end without an open begin. Compared by element identity, so orphans already present
    /// at batch start can be told apart from those an edit introduced.
    /// </summary>
    public static HashSet<XElement> CollectOrphans(IEnumerable<XDocument> parts)
    {
        var orphans = new HashSet<XElement>();
        foreach (var part in parts)
        {
            var open = new Stack<XElement>();
            foreach (var fldChar in part.Descendants(FldChar))
            {
                switch (Type(fldChar))
                {
                    case "begin":
                        open.Push(fldChar);
                        break;
                    case "separate" when open.Count == 0:
                        orphans.Add(fldChar);
                        break;
                    case "end" when open.Count == 0:
                        orphans.Add(fldChar);
                        break;
                    case "end":
                        open.Pop();
                        break;
                }
            }
            orphans.UnionWith(open);
        }
        return orphans;
    }

    /// <summary>Paragraph ID (w14:paraId) of the paragraph holding a field character, for error messages.</summary>
    public static string Describe(XElement fldChar)
    {
        var paragraph = fldChar.Ancestors(Namespaces.W + "p").FirstOrDefault();
        var id = paragraph?.Attribute(Namespaces.W14 + "paraId")?.Value ?? "(no ID)";
        return $"field {Type(fldChar)} in paragraph {id}";
    }
}
