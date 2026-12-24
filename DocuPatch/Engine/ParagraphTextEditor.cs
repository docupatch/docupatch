using System.Xml.Linq;
using DocuPatch.Exceptions;

namespace DocuPatch.Engine;

/// <summary>Text-node edits retain runs and never silently cross structural boundaries.</summary>
public static class ParagraphTextEditor
{
    private static readonly HashSet<string> Boundaries = new(StringComparer.Ordinal)
    {
        "tab", "ptab", "br", "cr", "noBreakHyphen", "sym", "drawing", "pict", "object", "fldChar", "instrText",
        "bookmarkStart", "bookmarkEnd", "commentRangeStart", "commentRangeEnd",
        "commentReference", "footnoteReference", "endnoteReference", "footnoteRef", "endnoteRef", "pgNum"
    };

    public static List<XElement> TextNodes(XElement paragraph) => paragraph.Descendants(Namespaces.W + "t")
        .Where(t => t.Ancestors(Namespaces.W + "p").FirstOrDefault() == paragraph).ToList();

    public static void SetText(XElement node, string text)
    {
        node.Value = text;
        node.SetAttributeValue(XNamespace.Xml + "space", "preserve");
    }

    // Full replacements preserve uniform formatting, or the intersection of properties
    // across mixed runs. Markdown and explicit command properties override this base.
    public static XElement? CommonRunProperties(XElement paragraph)
    {
        var runs = TextNodes(paragraph).Where(t => t.Value.Length > 0)
            .Select(t => t.Parent).OfType<XElement>().Distinct().ToList();
        if (runs.Count == 0) return null;
        var first = runs[0].Element(Namespaces.W + "rPr");
        if (first == null) return null;
        var common = new XElement(first);
        foreach (var run in runs.Skip(1))
        {
            var properties = run.Element(Namespaces.W + "rPr");
            foreach (var property in common.Elements().ToList())
                if (!XNode.DeepEquals(property, properties?.Element(property.Name))) property.Remove();
            foreach (var attribute in common.Attributes().ToList())
                if (properties?.Attribute(attribute.Name)?.Value != attribute.Value) attribute.Remove();
        }
        // Replacement text is not a link (Markdown links carry their own style), so it must not look like one.
        RemoveHyperlinkStyle(common);
        return common.HasElements || common.HasAttributes ? common : null;
    }

    /// <summary>Removes the Hyperlink character style from run properties (text outside a link must not look like one).</summary>
    public static void RemoveHyperlinkStyle(XElement? runProperties) =>
        runProperties?.Elements(Namespaces.W + "rStyle")
            .Where(style => style.Attribute(Namespaces.W + "val")?.Value == "Hyperlink").Remove();

    /// <summary>
    /// Formatting new text placed next to <paramref name="textNode"/> but outside any link takes from
    /// it: the run's properties without the Hyperlink style. Word gives text typed after a link
    /// plain formatting rather than the link's look.
    /// </summary>
    private static XElement? OutsideLinkProperties(XElement? textNode)
    {
        if (textNode?.Parent?.Element(Namespaces.W + "rPr") is not { } properties)
            return null;
        var copy = new XElement(properties);
        RemoveHyperlinkStyle(copy);
        return copy.HasElements || copy.HasAttributes ? copy : null;
    }

    public static void InheritRunProperties(XElement content, XElement? properties)
    {
        if (properties == null) return;
        foreach (var run in content.DescendantsAndSelf(Namespaces.W + "r"))
        {
            var direct = run.Element(Namespaces.W + "rPr");
            var merged = new XElement(properties);
            if (direct != null)
            {
                foreach (var attribute in direct.Attributes()) merged.SetAttributeValue(attribute.Name, attribute.Value);
                foreach (var property in direct.Elements())
                    OoxmlOrder.Set(merged, new XElement(property), OoxmlOrder.RunProperties);
                direct.Remove();
            }
            run.AddFirst(merged);
        }
    }

    /// <summary>
    /// Replaces every match in the paragraph. With <paramref name="buildContent"/>, each match
    /// becomes newly built inline content (tabs, fields, links) instead of plain text.
    /// </summary>
    public static void Replace(XElement paragraph, string find, string replacement,
        Func<IReadOnlyList<XElement>>? buildContent = null)
    {
        if (find.Length == 0) throw new InvalidCommandException("Replacement search text must not be empty");
        RunBuilder.ValidateText(find, "Search text");
        RunBuilder.ValidateText(replacement, "Replacement text");
        var nodes = TextNodes(paragraph);
        var text = string.Concat(nodes.Select(n => n.Value));
        var positions = new List<(XElement Node, int Start, int End)>();
        int offset = 0;
        foreach (var node in nodes)
        {
            positions.Add((node, offset, offset + node.Value.Length));
            offset += node.Value.Length;
        }
        var matches = new List<(int Start, int Length)>();
        for (int start = 0; start <= text.Length - find.Length;)
        {
            var index = text.IndexOf(find, start, StringComparison.Ordinal);
            if (index < 0) break;
            var touched = positions.Where(p => p.End > index && p.Start < index + find.Length).ToList();
            if (HasBoundary(paragraph, touched[0].Node, touched[^1].Node))
                throw new InvalidCommandException("Replacement crosses a field, annotation, link, or non-text boundary; use a smaller text range");
            matches.Add((index, find.Length));
            start = index + find.Length;
        }
        if (matches.Count == 0)
        {
            if (MathText.FindTouchesEquation(paragraph, find))
                throw new InvalidCommandException(
                    "Text to replace is inside or crosses an equation; equations (shown as [EQUATION: …] in explore) are not editable text",
                    "Replace only the text outside the equation, or delete the paragraph and insert a new equation with add_math");
            // Explore shows line breaks, tabs, non-breaking hyphens, and symbols as characters, but they are
            // separate elements in the paragraph and cannot be part of a text replacement.
            if (DisplayText(paragraph).Contains(find, StringComparison.Ordinal))
                throw new InvalidCommandException(
                    "Text to replace spans a line break, tab, non-breaking hyphen, or symbol",
                    "Replace the text on each side separately, or replace the whole paragraph with {\"edit\":ID,\"text\":...}");
            throw new DocuPatchException($"Text to replace was not found: {find}", "TEXT_NOT_FOUND");
        }

        // Right-to-left keeps the original offsets valid. Replacement inherits the
        // first matched run; all unaffected text retains its original run properties.
        foreach (var match in matches.AsEnumerable().Reverse())
        {
            var touched = positions.Where(p => p.End > match.Start && p.Start < match.Start + match.Length).ToList();
            // Soft hyphens are invisible (explore omits them), so a match may span them; drop those inside it.
            if (touched.Count > 1)
                paragraph.Descendants(Namespaces.W + "softHyphen")
                    .Where(h => h.IsAfter(touched[0].Node) && h.IsBefore(touched[^1].Node)).ToList()
                    .ForEach(h => h.Remove());
            for (int i = 0; i < touched.Count; i++)
            {
                var item = touched[i];
                int localStart = Math.Max(0, match.Start - item.Start);
                int localEnd = Math.Min(item.End - item.Start, match.Start + match.Length - item.Start);
                SetText(item.Node, item.Node.Value[..localStart] + (i == 0 && buildContent == null ? replacement : "") + item.Node.Value[localEnd..]);
            }
            if (buildContent != null)
            {
                var content = buildContent();
                InheritRunProperties(content, touched[0].Node);
                PlaceInText(touched[0].Node, Math.Max(0, match.Start - touched[0].Start), content);
            }
        }
    }

    /// <summary>Paragraph text as explore renders it, including breaks, tabs, hyphens, and symbols.</summary>
    private static string DisplayText(XElement paragraph)
    {
        var text = new System.Text.StringBuilder();
        foreach (var element in paragraph.Descendants())
        {
            if (element.Ancestors(Namespaces.W + "p").FirstOrDefault() != paragraph) continue;
            switch (element.Name.LocalName)
            {
                case "t" when element.Name == Namespaces.W + "t": text.Append(element.Value); break;
                case "br" or "cr": text.Append('\n'); break;
                case "tab": if (element.Parent?.Name == Namespaces.W + "r") text.Append('\t'); break;
                case "noBreakHyphen": text.Append('-'); break;
                case "sym" when int.TryParse(element.Attribute(Namespaces.W + "char")?.Value,
                        System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture,
                        out var code) && code is > 0 and <= 0xFFFF:
                    text.Append((char)code);
                    break;
            }
        }
        return text.ToString();
    }

    private static bool HasBoundary(XElement paragraph, XElement first, XElement last)
    {
        // Do not change field results that Word will replace on update, including the result of a
        // field (such as a table of contents) that started in an earlier paragraph.
        int fieldDepth = FieldStructure.DepthBefore(paragraph);
        bool inside = false;
        var owner = first.Ancestors().FirstOrDefault(e => e.Name == Namespaces.W + "hyperlink" || e.Name == Namespaces.W + "fldSimple");
        foreach (var element in paragraph.Descendants())
        {
            if (element.Name == Namespaces.W + "fldChar")
            {
                var type = element.Attribute(Namespaces.W + "fldCharType")?.Value;
                if (type == "begin") fieldDepth++;
                if (type == "end") fieldDepth = Math.Max(0, fieldDepth - 1);
            }
            if (element == first) inside = true;
            if (!inside) continue;
            if (fieldDepth > 0 || element.Ancestors(Namespaces.W + "fldSimple").Any()) return true;
            if (element.Name.Namespace == Namespaces.W && Boundaries.Contains(element.Name.LocalName)) return true;
            if (element.Name == Namespaces.M + "oMath" || element.Name == Namespaces.M + "oMathPara") return true;
            if (element.Name == Namespaces.W + "t" &&
                element.Ancestors().FirstOrDefault(e => e.Name == Namespaces.W + "hyperlink" || e.Name == Namespaces.W + "fldSimple") != owner)
                return true;
            if (element == last) return false;
        }
        return false;
    }

    public static void Insert(XElement paragraph, string text, string position)
    {
        RunBuilder.ValidateText(text, "Inserted text");
        var nodes = TextNodes(paragraph);
        if (position is "start" or "end")
        {
            var nearest = position == "start" ? nodes.FirstOrDefault() : nodes.LastOrDefault();
            PlaceAtEdge(paragraph, [TextRun(text, OutsideLinkProperties(nearest))], position);
            return;
        }
        var located = LocateText(paragraph, nodes, position);
        if (located == null) { Insert(paragraph, text, "end"); return; }
        var (node, offset) = located.Value;
        if (LinkEdge(node, offset) is { } edge)
        {
            PlaceBesideLink(edge, [TextRun(text, OutsideLinkProperties(node))]);
            return;
        }
        SetText(node, node.Value[..offset] + text + node.Value[offset..]);
    }

    private static XElement TextRun(string text, XElement? properties)
    {
        var run = new XElement(Namespaces.W + "r", new XElement(Namespaces.W + "t"));
        SetText(run.Element(Namespaces.W + "t")!, text);
        InheritRunProperties(run, properties);
        return run;
    }

    /// <summary>
    /// A text index at the very start or end of a link's text is a position beside the link, not in
    /// it: Word does not extend a link with text typed at its edge. Returns the link and side, or null.
    /// </summary>
    private static (XElement Link, bool After)? LinkEdge(XElement node, int offset)
    {
        if (node.Ancestors(Namespaces.W + "hyperlink").FirstOrDefault() is not { } link)
            return null;
        var linkText = link.Descendants(Namespaces.W + "t").ToList();
        if (offset == node.Value.Length && linkText.LastOrDefault() == node)
            return (link, true);
        if (offset == 0 && linkText.FirstOrDefault() == node)
            return (link, false);
        return null;
    }

    private static void PlaceBesideLink((XElement Link, bool After) edge, IReadOnlyList<XElement> content)
    {
        if (edge.After) edge.Link.AddAfterSelf(content);
        else edge.Link.AddBeforeSelf(content);
    }

    /// <summary>
    /// Inserts built inline content (runs, links, math) at start, end, or a text character index,
    /// splitting a run when the index falls inside it.
    /// </summary>
    public static void InsertContent(XElement paragraph, IReadOnlyList<XElement> content, string position,
        bool inheritFormatting = false)
    {
        var nodes = TextNodes(paragraph);
        if (position is "start" or "end")
        {
            var nearest = position == "start" ? nodes.FirstOrDefault() : nodes.LastOrDefault();
            if (inheritFormatting && nearest != null) InheritProperties(content, OutsideLinkProperties(nearest));
            PlaceAtEdge(paragraph, content, position);
            return;
        }
        var located = LocateText(paragraph, nodes, position);
        if (located == null) { PlaceAtEdge(paragraph, content, "end"); return; }
        var (node, offset) = located.Value;
        if (LinkEdge(node, offset) is { } edge)
        {
            if (inheritFormatting) InheritProperties(content, OutsideLinkProperties(node));
            PlaceBesideLink(edge, content);
            return;
        }
        if (inheritFormatting) InheritRunProperties(content, node);
        PlaceInText(node, offset, content);
    }

    private static void InheritRunProperties(IReadOnlyList<XElement> content, XElement textNode)
    {
        var properties = textNode.Parent?.Element(Namespaces.W + "rPr");
        foreach (var item in content) InheritRunProperties(item, properties);
    }

    private static void InheritProperties(IReadOnlyList<XElement> content, XElement? properties)
    {
        foreach (var item in content) InheritRunProperties(item, properties);
    }

    private static void PlaceAtEdge(XElement paragraph, IReadOnlyList<XElement> added, string position)
    {
        var content = paragraph.Elements().Where(e => e.Name != Namespaces.W + "pPr").ToList();
        if (position == "start")
        {
            // A footnote/endnote paragraph starts with its note mark; text goes after it,
            // matching full replacement.
            var noteLabel = content.FirstOrDefault(IsNoteLabelRun);
            var anchor = content.FirstOrDefault(e => !IsRangeStart(e));
            if (noteLabel != null) noteLabel.AddAfterSelf(added);
            else if (anchor != null) anchor.AddBeforeSelf(added);
            else paragraph.Add(added);
        }
        else
        {
            // A comment's reference mark belongs to its range end, so text goes before both. A
            // footnote or endnote mark is visible content: text typed at the end follows it, as in Word.
            var anchor = content.LastOrDefault(e => !IsRangeEnd(e) && !IsCommentReferenceRun(e));
            if (anchor != null) anchor.AddAfterSelf(added);
            else if (content.Count > 0) content[0].AddBeforeSelf(added);
            else paragraph.Add(added);
        }

        if (added.Count > 0 && FieldStructure.DepthBefore(added[0]) > 0)
            throw new InvalidCommandException(
                $"The {position} of this paragraph is inside a field result (for example a table of contents entry), which Word replaces when the field updates",
                "Add the content to a paragraph outside the field, or use a text index outside the field.");
    }

    /// <summary>Finds the text node and offset for a character index; null when the paragraph has no text nodes.</summary>
    private static (XElement Node, int Offset)? LocateText(XElement paragraph, List<XElement> nodes, string position)
    {
        if (!int.TryParse(position, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var index) ||index < 0 || index > nodes.Sum(n => n.Value.Length))
            throw new InvalidCommandException("Insert position must be start, end, or a valid nonnegative text character index");
        foreach (var node in nodes)
        {
            if (index <= node.Value.Length)
            {
                if (HasBoundary(paragraph, node, node))
                    throw new InvalidCommandException("Cannot insert into a field result; use start or end to insert outside the field");
                if (index > 0 && index < node.Value.Length &&
                    char.IsHighSurrogate(node.Value[index - 1]) && char.IsLowSurrogate(node.Value[index]))
                    throw new InvalidCommandException(
                        "Insert position falls inside a surrogate pair (a character such as an emoji counts as two positions); use the position before or after it");
                return (node, index);
            }
            index -= node.Value.Length;
        }
        return null;
    }

    /// <summary>
    /// Places content at a text offset. The text node keeps what precedes the offset so earlier
    /// offsets stay valid; the rest of its run moves to a new run after the content.
    /// </summary>
    private static void PlaceInText(XElement node, int offset, IReadOnlyList<XElement> content)
    {
        if (node.Ancestors(Namespaces.W + "hyperlink").Any() &&
            content.Any(item => item.DescendantsAndSelf(Namespaces.W + "hyperlink").Any()))
            throw new InvalidCommandException("A link cannot be placed inside another hyperlink",
                "Use a position outside the link, or edit it with edit_hyperlink.");

        var run = node.Parent!;
        var text = node.Value;
        var following = node.ElementsAfterSelf().ToList();
        if (offset == 0 && !node.ElementsBeforeSelf().Any(e => e.Name != Namespaces.W + "rPr"))
            run.AddBeforeSelf(content);
        else if (offset == text.Length && following.Count == 0)
            run.AddAfterSelf(content);
        else
        {
            var tail = new XElement(run.Name, run.Attributes(), run.Element(Namespaces.W + "rPr"));
            if (offset < text.Length)
            {
                var rest = new XElement(Namespaces.W + "t");
                SetText(rest, text[offset..]);
                tail.Add(rest);
            }
            tail.Add(following);
            following.Remove();
            SetText(node, text[..offset]);
            run.AddAfterSelf(content.Append(tail));
        }
        if (node.Value.Length == 0 && run.Elements().All(e => e == node || e.Name == Namespaces.W + "rPr"))
            run.Remove();
        else if (node.Value.Length == 0)
            node.Remove();
    }

    private static bool IsRangeStart(XElement e) => e.Name == Namespaces.W + "bookmarkStart" || e.Name == Namespaces.W + "commentRangeStart";
    private static bool IsRangeEnd(XElement e) => e.Name == Namespaces.W + "bookmarkEnd" || e.Name == Namespaces.W + "commentRangeEnd";
    private static bool IsReference(XElement e) => e.Name == Namespaces.W + "commentReference" ||
        e.Name == Namespaces.W + "footnoteReference" || e.Name == Namespaces.W + "endnoteReference" ||
        e.Name == Namespaces.W + "footnoteRef" || e.Name == Namespaces.W + "endnoteRef";
    private static bool IsCommentReferenceRun(XElement e) => e.Name == Namespaces.W + "r" &&
        e.Elements().Any(c => c.Name == Namespaces.W + "commentReference");
    private static bool IsNoteLabelRun(XElement e) => e.Name == Namespaces.W + "r" &&
        e.Elements().Any(c => c.Name == Namespaces.W + "footnoteRef" || c.Name == Namespaces.W + "endnoteRef");
    private static bool IsPageOrColumnBreak(XElement e) => e.Name == Namespaces.W + "br" &&
        e.Attribute(Namespaces.W + "type")?.Value is "page" or "column";

    public static (List<XElement> Before, List<XElement> After) PreserveAnnotations(XElement paragraph)
    {
        if (FieldStructure.IsPartOfSpanningField(paragraph))
            throw new InvalidCommandException(
                "Paragraph is part of a field that spans several paragraphs (such as a table of contents); full text replacement would break the field or change a result Word replaces on update",
                "Use find/replace_with or insert/at for text outside the field, or delete all of the field's paragraphs in one batch.");
        var before = new List<XElement>();
        var after = new List<XElement>();
        int total = TextNodes(paragraph).Sum(t => t.Value.Length), offset = 0;
        foreach (var element in paragraph.Descendants())
        {
            if (element.Name == Namespaces.W + "t") offset += element.Value.Length;
            if (!IsRangeStart(element) && !IsRangeEnd(element) && !IsReference(element) && !IsPageOrColumnBreak(element)) continue;
            if (offset != 0 && offset != total)
                throw new InvalidCommandException("Full text replacement would change a partial bookmark, comment, note range, or a page or column break inside the text; use find/replace for this paragraph");
            XElement preserved = new(element);
            if (IsReference(element) || IsPageOrColumnBreak(element))
                preserved = new XElement(Namespaces.W + "r",
                    element.Parent?.Element(Namespaces.W + "rPr") is XElement properties ? new XElement(properties) : null,
                    preserved);
            // Empty bookmarked placeholders expand around the replacement.
            bool noteLabel = element.Name == Namespaces.W + "footnoteRef" || element.Name == Namespaces.W + "endnoteRef";
            bool atEnd = !noteLabel && (total == 0 ? IsRangeEnd(element) || IsReference(element) : offset == total);
            (atEnd ? after : before).Add(preserved);
        }
        return (before, after);
    }
}
