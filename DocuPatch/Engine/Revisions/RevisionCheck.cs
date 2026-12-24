using System.Text;
using System.Xml.Linq;

namespace DocuPatch.Engine.Revisions;

/// <summary>
/// Proves a merge before it is saved: rejecting the recorded changes must give back the original (other
/// people's pending changes included), and accepting everything must give the ordinary edit's result.
/// </summary>
public static class RevisionCheck
{
    private static readonly XNamespace W = Namespaces.W;

    /// <summary>Null when both hold; otherwise which one failed and where.</summary>
    public static string? Verify(XElement original, XElement after, XElement merged, Func<XElement, bool> recorded)
    {
        var rejected = new XElement(merged);
        RevisionResolver.Resolve(rejected, accept: false, recorded);
        if (Difference(original, rejected) is { } lost) return "rejecting the new changes would not restore the original: " + lost;

        var accepted = new XElement(merged);
        RevisionResolver.Resolve(accepted, accept: true);
        if (Difference(after, accepted) is { } wrong) return "accepting all changes would not give the edited document: " + wrong;
        return null;
    }

    private static string? Difference(XElement expected, XElement actual)
    {
        var a = Lines(expected);
        var b = Lines(actual);
        for (var i = 0; i < Math.Max(a.Count, b.Count); i++)
            if (i >= a.Count || i >= b.Count || a[i] != b[i])
                return $"at '{Short(i < a.Count ? a[i] : "end")}' / '{Short(i < b.Count ? b[i] : "end")}'";
        return null;
    }

    private static string Short(string text) => text.Length <= 400 ? text : text[..400] + "...";

    /// <summary>
    /// One line per block, independent of how text is divided into runs. Position markers and paragraph IDs are
    /// left out: comments and bookmarks are not tracked, and a moved paragraph's deleted copy gets a new ID.
    /// </summary>
    public static List<string> Lines(XElement root)
    {
        var lines = new List<string>();
        Block(root);
        return lines;

        void Block(XElement block)
        {
            if (block.Name == W + "p") { lines.Add(Paragraph(block)); return; }
            var shell = new XElement(block.Name);
            lines.Add("<" + block.Name.LocalName);
            foreach (var child in block.Elements())
            {
                if (child.Name.LocalName is "bookmarkStart" or "bookmarkEnd" or "proofErr" or "permStart" or "permEnd" ||
                    child.Name.LocalName.EndsWith("RangeStart", StringComparison.Ordinal) || child.Name.LocalName.EndsWith("RangeEnd", StringComparison.Ordinal)) continue;
                if (child.Name.LocalName is "p" or "tbl" or "tr" or "tc" or "sdt" or "sdtContent" or "customXml" or "body" or "footnote" or "endnote") Block(child);
                else if (child.HasElements || child.Name.LocalName is not ("trPr" or "tcPr" or "tblPrEx")) lines.Add(Properties(child));
            }
            lines.Add("/" + shell.Name.LocalName);
        }

        static string Paragraph(XElement paragraph)
        {
            if (InlineAtoms.HasSimpleField(paragraph)) paragraph = InlineAtoms.ExpandSimpleFields(new XElement(paragraph));
            var line = new StringBuilder("p ");
            if (paragraph.Element(W + "pPr") is { } properties) line.Append(Properties(properties));
            string? last = null;
            InlineAtom? previous = null;
            foreach (var atom in InlineAtoms.Split(paragraph).Where(a => !a.IsMarker))
            {
                // Atoms of one run share everything but their text; describing the run once keeps this linear.
                if (previous?.Run != null && previous.Run == atom.Run)
                {
                    line.Append(atom.Key.Replace("delInstrText", "instrText"));
                    continue;
                }
                previous = atom;
                var context = string.Concat(atom.Path.Select(p => InlineAtoms.IsRevision(p)
                    ? $"[{p.Name.LocalName} {p.Attribute(W + "author")?.Value} {p.Attribute(W + "date")?.Value}]"
                    : $"[{p.Name.LocalName}]")) + (atom.RunProperties is { } run ? Properties(run) : "");
                if (context != last) line.Append('{').Append(context).Append('}');
                last = context;
                line.Append(atom.Key.Replace("delInstrText", "instrText"));
            }
            return line.ToString();
        }

        // Empty properties mean the same as none.
        static string Properties(XElement properties)
        {
            var copy = new XElement(properties);
            foreach (var empty in copy.DescendantsAndSelf().Where(e => e.Name == W + "rPr" && !e.HasElements && e.Parent != null).ToList()) empty.Remove();
            foreach (var id in copy.Descendants().Where(e => RevisionResolver.IsChange(e)).Select(e => e.Attribute(W + "id")).ToList()) id?.Remove();
            return copy.HasElements || copy.HasAttributes || copy.Name.LocalName is not ("pPr" or "rPr") ? InlineAtoms.Canonical(copy) : "";
        }
    }
}
