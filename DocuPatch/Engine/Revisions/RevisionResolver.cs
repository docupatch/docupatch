using System.Xml.Linq;

namespace DocuPatch.Engine.Revisions;

/// <summary>
/// Accepts or rejects tracked changes in one part, for all changes or those a filter selects.
/// Works on markup only: it never touches cached state, relationships, or comments.
/// </summary>
public static class RevisionResolver
{
    private static readonly XNamespace W = Namespaces.W;

    /// <summary>Property-change elements: each holds the previous properties of its parent.</summary>
    private static readonly HashSet<XName> PropertyChanges =
    [
        W + "pPrChange", W + "rPrChange", W + "sectPrChange", W + "tblPrChange", W + "tblPrExChange",
        W + "tblGridChange", W + "trPrChange", W + "tcPrChange"
    ];

    /// <summary>
    /// Children of a properties element that its change record does not cover. Rejecting a property change
    /// restores the recorded properties and keeps these.
    /// </summary>
    private static readonly Dictionary<XName, HashSet<XName>> NotRecorded = new()
    {
        [W + "pPr"] = [W + "rPr", W + "sectPr"],
        [W + "rPr"] = [W + "ins", W + "del", W + "moveFrom", W + "moveTo"],
        [W + "sectPr"] = [W + "headerReference", W + "footerReference"],
        [W + "trPr"] = [W + "ins", W + "del"],
        [W + "tcPr"] = [W + "cellIns", W + "cellDel", W + "cellMerge"]
    };

    private static readonly Dictionary<XName, IReadOnlyList<string>> PropertyOrder = new()
    {
        [W + "pPr"] = OoxmlOrder.ParagraphProperties, [W + "rPr"] = OoxmlOrder.RunProperties,
        [W + "sectPr"] = OoxmlOrder.SectionProperties, [W + "trPr"] = OoxmlOrder.RowProperties,
        [W + "tcPr"] = OoxmlOrder.CellProperties
    };

    /// <summary>Every element that records a change (range markers are not changes themselves).</summary>
    public static IEnumerable<XElement> Changes(XElement root) => root.Descendants().Where(IsChange);

    public static bool IsChange(XElement e) =>
        PropertyChanges.Contains(e.Name) || IsInsertion(e) || IsDeletion(e) ||
        e.Name == W + "cellIns" || e.Name == W + "cellDel" || e.Name == W + "cellMerge" || e.Name == W + "numberingChange";

    private static bool IsInsertion(XElement e) =>
        e.Name == W + "ins" || e.Name == W + "moveTo" || e.Name == W + "conflictIns";

    private static bool IsDeletion(XElement e) =>
        e.Name == W + "del" || e.Name == W + "moveFrom" || e.Name == W + "conflictDel";

    /// <summary>A mark on a paragraph mark or row (inside its properties) rather than a content wrapper.</summary>
    private static bool IsPropertyMark(XElement e) => e.Parent?.Name == W + "rPr" || e.Parent?.Name == W + "trPr";

    /// <summary>
    /// Accepts or rejects the changes <paramref name="select"/> picks (all when null), in place.
    /// Returns how many change records were resolved.
    /// </summary>
    public static int Resolve(XElement root, bool accept, Func<XElement, bool>? select = null)
    {
        // Chosen up front: rejecting a property change replaces the elements around it.
        var chosen = Changes(root).Where(e => select?.Invoke(e) ?? true).ToHashSet();
        ResolveMoveRanges(root, chosen, all: select == null);
        ResolveControls(root, chosen, accept, all: select == null);
        if (chosen.Count == 0) return 0;

        // Property changes first: a paragraph or row that is about to disappear costs nothing extra, and
        // the marks below are then read from the final properties.
        foreach (var change in chosen.Where(e => PropertyChanges.Contains(e.Name)).ToList())
        {
            if (accept) change.Remove();
            else RestoreProperties(change);
        }
        foreach (var change in chosen.Where(e => e.Name == W + "numberingChange").ToList()) change.Remove();

        ResolveContent(chosen, accept);
        ResolveCells(chosen, accept);
        ResolveRows(chosen, accept);
        ResolveParagraphMarks(root, chosen, accept);
        return chosen.Count;
    }

    private static bool Attached(XElement e, XElement root) => e == root || e.Ancestors().Contains(root);

    private static void RestoreProperties(XElement change)
    {
        if (change.Parent is not { } current) return;
        change.Remove();
        var previous = change.Elements().FirstOrDefault();

        // The grid's change record sits inside the grid it describes, like the others.
        var kept = NotRecorded.TryGetValue(current.Name, out var names)
            ? current.Elements().Where(e => names.Contains(e.Name)).ToList() : [];
        var restored = previous?.Elements().Where(e => !kept.Any(k => k.Name == e.Name)).Select(e => new XElement(e)).ToList() ?? [];
        current.RemoveNodes();
        current.Add(restored);
        foreach (var element in kept)
        {
            if (PropertyOrder.TryGetValue(current.Name, out var order)) OoxmlOrder.Insert(current, element, order);
            else current.Add(element);
        }
        if (!current.HasElements && !current.HasAttributes && current.Name != W + "tblGrid" && current.Name != W + "sectPr")
            current.Remove();
    }

    private static void ResolveContent(HashSet<XElement> chosen, bool accept)
    {
        // Innermost first, so a deletion inside someone's insertion is settled before the insertion.
        foreach (var wrapper in chosen.Where(e => (IsInsertion(e) || IsDeletion(e)) && !IsPropertyMark(e))
                     .OrderByDescending(e => e.Ancestors().Count()).ToList())
        {
            if (wrapper.Parent is not { } parent) continue;
            if (IsInsertion(wrapper) == accept)
            {
                if (IsDeletion(wrapper) && !wrapper.Ancestors().Any(a => IsDeletion(a) && !IsPropertyMark(a)))
                    RestoreDeletedText(wrapper);
                var nodes = wrapper.Nodes().ToList();
                foreach (var node in nodes) node.Remove(); // moved, not copied: other marks are found by identity
                wrapper.ReplaceWith(nodes);
            }
            else
            {
                wrapper.Remove();
                RemoveEmptied(parent);
            }
        }
    }

    /// <summary>Deleted text and field codes use their own element names; restored content uses the normal ones.</summary>
    internal static void RestoreDeletedText(XElement content)
    {
        foreach (var text in content.Descendants(W + "delText").ToList()) text.Name = W + "t";
        foreach (var code in content.Descendants(W + "delInstrText").ToList()) code.Name = W + "instrText";
    }

    /// <summary>A link, inline wrapper, or outer change left with nothing in it goes with its content.</summary>
    private static void RemoveEmptied(XElement container)
    {
        while (container.Parent is { } parent && !container.Elements().Any(e => e.Name.LocalName != "smartTagPr") &&
               (container.Name == W + "hyperlink" || container.Name == W + "smartTag" || container.Name == W + "fldSimple" ||
                (IsInsertion(container) || IsDeletion(container)) && !IsPropertyMark(container)))
        {
            container.Remove();
            container = parent;
        }
    }

    private static void ResolveCells(HashSet<XElement> chosen, bool accept)
    {
        foreach (var mark in chosen.Where(e => e.Name == W + "cellIns" || e.Name == W + "cellDel").ToList())
        {
            if (mark.Parent?.Parent is not { } cell) continue;
            if (mark.Name == W + "cellIns" == accept) { mark.Remove(); continue; }
            var row = cell.Ancestors(W + "tr").FirstOrDefault();
            cell.Remove();
            if (row != null && !row.Descendants(W + "tc").Any()) RemoveRow(row);
        }

        foreach (var mark in chosen.Where(e => e.Name == W + "cellMerge").ToList())
        {
            if (mark.Parent is not { } properties) continue;
            var value = mark.Attribute(W + (accept ? "vMerge" : "vMergeOrig"))?.Value;
            mark.Remove();
            properties.Element(W + "vMerge")?.Remove();
            if (value is "cont" or "rest")
                OoxmlOrder.Insert(properties, new XElement(W + "vMerge",
                    new XAttribute(W + "val", value == "rest" ? "restart" : "continue")), OoxmlOrder.CellProperties);
        }
    }

    private static void ResolveRows(HashSet<XElement> chosen, bool accept)
    {
        foreach (var mark in chosen.Where(e => e.Parent?.Name == W + "trPr" && (IsInsertion(e) || IsDeletion(e))).ToList())
        {
            var properties = mark.Parent!;
            if (properties.Parent is not { } row) continue;
            if (IsInsertion(mark) != accept) { RemoveRow(row); continue; }
            mark.Remove();
            if (!properties.HasElements && !properties.HasAttributes) properties.Remove();
        }
    }

    private static void RemoveRow(XElement row)
    {
        var table = row.Ancestors(W + "tbl").FirstOrDefault();
        var firstId = row.Descendants(W + "p").Select(p => p.Attribute(Namespaces.W14 + "paraId")).FirstOrDefault(a => a != null);
        XElement removable = row;
        while (removable.Parent is { } parent)
        {
            if (parent.Name == W + "sdtContent" && parent.Parent?.Name == W + "sdt" && parent.Elements().Count() == 1)
                removable = parent.Parent;
            else if (parent.Name == W + "customXml" && parent.Elements().Count(e => e.Name != W + "customXmlPr") == 1)
                removable = parent;
            else break;
        }
        if (removable.Parent != null) removable.Remove();
        if (table?.Parent == null || table.Descendants(W + "tr").Any()) return;
        var whole = WholeWrapper(table);
        var container = whole.Parent!;
        var id = table.Descendants(W + "p").Select(p => p.Attribute(Namespaces.W14 + "paraId")).FirstOrDefault(a => a != null) ?? firstId;
        whole.Remove();
        EnsureClosingParagraph(container, id);
    }

    /// <summary>The block, or the content control or custom XML wrapper that holds nothing else.</summary>
    private static XElement WholeWrapper(XElement block)
    {
        while (block.Parent is { } parent && parent.Elements().Count(IsBlock) == 1)
        {
            if (parent.Name == W + "sdtContent" && parent.Parent?.Parent != null) block = parent.Parent;
            else if (parent.Name == W + "customXml" && parent.Parent != null) block = parent;
            else break;
        }
        return block;
    }

    /// <summary>A table cell must end with a paragraph. One added here takes over an ID from the removed table.</summary>
    private static void EnsureClosingParagraph(XElement container, XAttribute? id)
    {
        if (container.Name == W + "tc" && container.Elements().LastOrDefault(IsBlock)?.Name != W + "p")
            container.Add(new XElement(W + "p", id == null ? null : new XAttribute(id)));
    }

    private static void ResolveParagraphMarks(XElement root, HashSet<XElement> chosen, bool accept)
    {
        // Document order: content carried into the next paragraph moves on with it when that one goes too.
        foreach (var mark in root.Descendants().Where(chosen.Contains).Where(e => e.Parent?.Name == W + "rPr" &&
                     e.Parent.Parent?.Name == W + "pPr" && (IsInsertion(e) || IsDeletion(e))).ToList())
        {
            var runProperties = mark.Parent!;
            var paragraph = runProperties.Parent!.Parent;
            if (paragraph?.Parent == null || !Attached(paragraph, root)) continue;

            var keep = IsInsertion(mark) == accept;
            mark.Remove();
            if (keep || !TryJoinNext(paragraph, IsInsertion(mark))) RemoveIfEmpty(runProperties);
        }
    }

    private static void RemoveIfEmpty(XElement runProperties)
    {
        if (runProperties.HasElements || runProperties.HasAttributes) return;
        var paragraphProperties = runProperties.Parent;
        runProperties.Remove();
        if (paragraphProperties is { HasElements: false, HasAttributes: false }) paragraphProperties.Remove();
    }

    /// <summary>
    /// Removes a paragraph's mark: its content joins the next paragraph, which keeps its own properties, as in
    /// Word. With no paragraph to join, an empty one is removed where its container allows it. Returns false
    /// when the paragraph has to stay.
    /// </summary>
    private static bool TryJoinNext(XElement paragraph, bool inserted)
    {
        if (paragraph.Element(W + "pPr")?.Element(W + "sectPr") != null) return false;
        var next = paragraph.ElementsAfterSelf().FirstOrDefault(IsBlock);
        var content = paragraph.Nodes().Where(n => n is not XElement e || e.Name != W + "pPr").ToList();

        if (next?.Name == W + "p")
        {
            foreach (var node in content) node.Remove();
            if (next.Element(W + "pPr") is { } properties) properties.AddAfterSelf(content);
            else next.AddFirst(content);
            paragraph.Remove();
            return true;
        }

        if (content.Any(n => n is not XElement e || !IsPosition(e))) return false;
        var whole = WholeWrapper(paragraph);
        next = whole.ElementsAfterSelf().FirstOrDefault(IsBlock);
        var container = whole.Parent!;
        var previous = whole.ElementsBeforeSelf().LastOrDefault(IsBlock);
        // The last block of a cell, note, or header must be a paragraph.
        // Where the paragraph was an insertion, the text around it stood without it before.
        var last = next == null || next.Name == W + "sectPr";
        var required = inserted
            ? last && previous?.Name == W + "tbl" && container.Name != W + "sdtContent"
            : last && container.Name != W + "body" && container.Name != W + "sdtContent" && (previous == null || !EndsWithParagraph(previous));
        if (required || container.Elements().Count(IsBlock) < 2) return false;
        whole.Remove();
        return true;
    }

    private static bool EndsWithParagraph(XElement block) => block.Name == W + "p" ||
        (block.Name == W + "sdt" ? block.Element(W + "sdtContent") : block.Name == W + "customXml" ? block : null)?.Elements().LastOrDefault(IsBlock) is { } last && EndsWithParagraph(last);

    private static bool IsPosition(XElement e) => e.Name.LocalName is "bookmarkStart" or "bookmarkEnd" or "commentRangeStart" or "commentRangeEnd" or "proofErr" or "permStart" or "permEnd";

    internal static bool IsBlock(XElement e) =>
        e.Name == W + "p" || e.Name == W + "tbl" || e.Name == W + "sdt" || e.Name == W + "customXml" ||
        e.Name == W + "altChunk" || e.Name == W + "sectPr" || e.Name == Namespaces.Mc + "AlternateContent" ||
        e.Name == W + "ins" || e.Name == W + "del" || e.Name == W + "moveTo" || e.Name == W + "moveFrom";

    /// <summary>
    /// Content controls marked as added or deleted. The control goes when its addition is rejected or its deletion
    /// accepted; what it holds is resolved like any other text.
    /// </summary>
    private static void ResolveControls(XElement root, HashSet<XElement> chosen, bool accept, bool all)
    {
        foreach (var (kind, goes) in new[] { ("customXmlIns", !accept), ("customXmlDel", accept), ("customXmlMoveFrom", accept), ("customXmlMoveTo", !accept) })
        {
            var ends = root.Descendants(W + (kind + "RangeEnd")).ToList();
            foreach (var start in root.Descendants(W + (kind + "RangeStart")).ToList())
            {
                var end = ends.FirstOrDefault(e => e.Attribute(W + "id")?.Value == start.Attribute(W + "id")?.Value);
                var inside = start.ElementsAfterSelf().TakeWhile(e => e != end).ToList();
                if (!all)
                {
                    var changes = inside.SelectMany(e => e.DescendantsAndSelf()).Where(IsChange).ToList();
                    if (changes.Count == 0 || changes.Any(c => !chosen.Contains(c))) continue;
                }
                if (goes && end != null && end.Parent == start.Parent)
                    foreach (var control in inside.Where(e => e.Name == W + "sdt"))
                        {
                        // Moved, not copied: the marks to resolve are found by identity.
                        var content = control.Element(W + "sdtContent")?.Nodes().ToList() ?? [];
                        foreach (var node in content) node.Remove();
                        control.ReplaceWith(content);
                    }
                start.Remove();
                end?.Remove();
            }
            if (all) root.Descendants(W + (kind + "RangeEnd")).Remove();
        }
    }

    /// <summary>
    /// Range markers name a move and hold no content. They go when everything is resolved, or once no
    /// unresolved change of their kind is left between them.
    /// </summary>
    private static void ResolveMoveRanges(XElement root, HashSet<XElement> chosen, bool all)
    {
        foreach (var kind in new[] { "moveFrom", "moveTo" })
        {
            var starts = root.Descendants(W + (kind + "RangeStart")).ToList();
            var ends = root.Descendants(W + (kind + "RangeEnd")).ToList();
            if (all) { starts.Remove(); ends.Remove(); continue; }
            foreach (var start in starts)
            {
                var id = start.Attribute(W + "id")?.Value;
                var end = ends.FirstOrDefault(e => e.Attribute(W + "id")?.Value == id && e.IsAfter(start));
                if (end == null) continue;
                var inside = root.Descendants().SkipWhile(e => e != start).TakeWhile(e => e != end)
                    .Where(e => e.Name == W + kind).ToList();
                if (inside.Count == 0 || inside.Any(e => !chosen.Contains(e))) continue;
                start.Remove();
                end.Remove();
            }
        }
    }
}
