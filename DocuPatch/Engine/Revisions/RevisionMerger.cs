using System.Globalization;
using System.Xml.Linq;
using DocuPatch.Exceptions;

namespace DocuPatch.Engine.Revisions;

/// <summary>
/// Turns an ordinary edit into tracked changes. It takes a part as it was on disk (with any pending changes),
/// the clean view the commands started from, and the same view after the commands ran, and builds the part to
/// save: untouched content exactly as it was, and each difference recorded as a change by <c>author</c>.
/// Commands never see or write revision markup.
/// </summary>
public sealed class RevisionMerger
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XName ParaId = Namespaces.W14 + "paraId";

    private readonly string _author;
    private readonly string _date;
    private readonly Func<string> _newParaId;
    private readonly Func<XElement, bool> _markerRemoved;
    private readonly Dictionary<string, bool> _listStyles = new(StringComparer.Ordinal);
    private int _nextId;
    private HashSet<string> _markersAfter = [];
    private HashSet<string> _idsAfter = [];

    /// <param name="author">Name recorded on each change.</param>
    /// <param name="date">Time recorded on each change (UTC).</param>
    /// <param name="firstId">First unused w:id for revision marks.</param>
    /// <param name="newParaId">Supplies unused paragraph IDs, for deleted copies of moved content.</param>
    /// <param name="markerRemoved">Whether a command asked for this bookmark or comment marker to go. Others that
    /// vanished with deleted content stay until that deletion is accepted.</param>
    public RevisionMerger(string author, DateTime date, int firstId, Func<string> newParaId, Func<XElement, bool>? markerRemoved = null)
    {
        _author = author;
        _date = date.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        _nextId = firstId;
        _newParaId = newParaId;
        _markerRemoved = markerRemoved ?? (_ => false);
    }

    /// <summary>The w:id values of the changes this merge recorded.</summary>
    public HashSet<string> RecordedIds { get; } = new(StringComparer.Ordinal);
    /// <summary>Whether a paragraph style puts its paragraphs in a list.</summary>
    public Func<string, bool> IsListStyle { get; init; } = _ => false;
    public int NextId => _nextId;
    public bool IsRecorded(XElement change) => change.Attribute(W + "id")?.Value is { } id && RecordedIds.Contains(id);

    /// <summary>Builds the root to save. None of the inputs are modified.</summary>
    public XElement Merge(XElement original, XElement before, XElement after)
    {
        if (Same(before, after)) return new XElement(original);
        _markersAfter = after.Descendants().Where(IsMarker).Select(MarkerKey).ToHashSet(StringComparer.Ordinal);
        _idsAfter = ParagraphIds(after);
        var result = Container(original, before, after);
        MarkControls(result);
        KeepListsTogether(result);
        return result;
    }

    /// <summary>
    /// A content control that was added or deleted with everything in it needs range marks of its own; without
    /// them Word would leave an empty control when the change is rejected or accepted.
    /// </summary>
    private void MarkControls(XElement root)
    {
        foreach (var control in root.Descendants(W + "sdt").Where(c => c.Element(W + "sdtContent") != null).ToList())
        {
            var content = control.Element(W + "sdtContent")!;
            foreach (var (kind, range) in new[] { ("ins", "customXmlIns"), ("del", "customXmlDel") })
            {
                var marks = content.Descendants(W + kind).Where(IsRecorded).ToHashSet();
                if (marks.Count == 0 ||
                    !content.Descendants(W + "r").All(r => r.Ancestors().TakeWhile(a => a != control).Any(marks.Contains)) ||
                    !content.Descendants(W + "p").All(p => p.Element(W + "pPr")?.Element(W + "rPr")?.Elements(W + kind).Any(marks.Contains) == true)) continue;
                var id = SplitId();
                control.AddBeforeSelf(new XElement(W + (range + "RangeStart"), new XAttribute(W + "id", id), new XAttribute(W + "author", _author), new XAttribute(W + "date", _date)));
                control.AddAfterSelf(new XElement(W + (range + "RangeEnd"), new XAttribute(W + "id", id)));
                break;
            }
        }
    }

    /// <summary>
    /// When an unnumbered paragraph is inserted in front of a list item and later rejected, Word restarts the list
    /// at that item, unless the inserted paragraph is also recorded as having had the item's formatting. Word
    /// writes that record itself when such a paragraph is typed.
    /// </summary>
    private void KeepListsTogether(XElement root)
    {
        foreach (var item in root.Descendants(W + "p").Where(p => IsListItem(p.Element(W + "pPr"))).ToList())
        {
            var format = item.Element(W + "pPr")!;
            for (var previous = item.ElementsBeforeSelf().LastOrDefault(e => !IsMarker(e));
                 previous?.Name == W + "p" && previous.Element(W + "pPr") is { } own && own.Element(W + "rPr")?.Elements(W + "ins").Any(IsRecorded) == true;
                 previous = previous.ElementsBeforeSelf().LastOrDefault(e => !IsMarker(e)))
            {
                if (IsListItem(own) || own.Element(W + "pPrChange") != null) continue;
                var change = Change("pPrChange");
                change.Add(new XElement(W + "pPr", format.Elements().Where(e => e.Name.LocalName is not ("rPr" or "sectPr" or "pPrChange")).Select(e => new XElement(e))));
                own.Add(change); // always the last child
            }
        }
    }

    private bool IsListItem(XElement? properties)
    {
        if (properties?.Element(W + "numPr")?.Element(W + "numId")?.Attribute(W + "val")?.Value is { } list) return list != "0";
        if (properties?.Element(W + "pStyle")?.Attribute(W + "val")?.Value is not { } style) return false;
        if (!_listStyles.TryGetValue(style, out var numbered)) _listStyles[style] = numbered = IsListStyle(style);
        return numbered;
    }

    #region Blocks

    private static bool Same(XElement a, XElement b) => InlineAtoms.Canonical(a) == InlineAtoms.Canonical(b);

    private static string? Key(XElement block)
    {
        var local = block.Name.LocalName;
        if (local is "p" or "tr") return $"{local}:{block.Attribute(ParaId)?.Value}";
        if (local is "tbl" or "tc" or "sdt" or "customXml")
        {
            var id = block.Descendants().Select(e => e.Attribute(ParaId)?.Value).FirstOrDefault(v => v != null);
            return id == null ? $"{local}:{InlineAtoms.Canonical(block)}" : $"{local}:{id}";
        }
        if (block.Parent?.Name.LocalName is "footnotes" or "endnotes" or "comments") return $"{local}:{block.Attribute(W + "id")?.Value}";
        return local == "sectPr" ? local : $"{local}:{InlineAtoms.Canonical(block)}";
    }

    private static bool IsProperties(XElement e) => e.Name.LocalName is
        "tblPr" or "tblGrid" or "trPr" or "tcPr" or "tblPrEx" or "sdtPr" or "sdtEndPr" or "customXmlPr";

    private XElement Container(XElement original, XElement before, XElement after)
    {
        var result = new XElement(original.Name, original.Attributes());
        Properties(result, original, before, after);

        var old = original.Elements().Where(e => !IsProperties(e)).ToList();
        var clean = before.Elements().Where(e => !IsProperties(e)).ToList();
        var edited = after.Elements().Where(e => !IsProperties(e)).ToList();
        var cleanByKey = Index(clean);
        var editedKeys = edited.Select(e => BlockKey(e, cleanByKey)).ToList();
        var oldKeys = old.Select(e => BlockKey(e, cleanByKey)).ToList();
        var match = SequenceMatch.Longest(oldKeys, editedKeys, old.Select(Weight).ToList());
        var kept = match.Where(m => m >= 0).ToHashSet();

        var next = 0;
        for (var i = 0; i < old.Count; i++)
        {
            var block = old[i];
            if (match[i] < 0)
            {
                if (IsMarker(block))
                {
                    if (!_markerRemoved(block) && !_markersAfter.Contains(MarkerKey(block))) result.Add(new XElement(block));
                }
                else if (!cleanByKey.ContainsKey(oldKeys[i]))
                {
                    result.Add(new XElement(block)); // already gone from the clean view: someone's pending deletion
                }
                else
                {
                    result.Add(Deleted(block));
                }
                continue;
            }

            for (; next < match[i]; next++) result.Add(Inserted(edited[next]));
            next = match[i] + 1;
            result.Add(Matched(block, cleanByKey.GetValueOrDefault(oldKeys[i]) ?? block, edited[match[i]]));
        }
        for (; next < edited.Count; next++) result.Add(Inserted(edited[next]));
        return result;
    }

    /// <summary>
    /// What it costs a reader to see a block marked as moved. When a paragraph changes places with a table, the
    /// paragraph is the one to mark.
    /// </summary>
    private static int Weight(XElement block) => IsMarker(block) ? 1 : block.Name.LocalName is "tbl" or "sdt" or "customXml"
        ? 1000 * Math.Clamp(block.Descendants(W + "p").Count(), 1, 1000)
        : 1000;

    private static Dictionary<string, XElement> Index(IEnumerable<XElement> blocks)
    {
        var index = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var block in blocks) index.TryAdd(Key(block)!, block);
        return index;
    }

    /// <summary>
    /// The key a block is matched by. A table, cell, or wrapper is named after its first paragraph or row,
    /// which an edit can remove, so any shared one identifies it.
    /// </summary>
    private static string BlockKey(XElement block, Dictionary<string, XElement> clean)
    {
        var key = Key(block)!;
        if (clean.ContainsKey(key) || block.Name.LocalName is not ("tbl" or "tc" or "sdt" or "customXml")) return key;
        var ids = block.Descendants().Select(e => e.Attribute(ParaId)?.Value).OfType<string>().ToHashSet();
        foreach (var (candidate, element) in clean)
            if (element.Name == block.Name && element.Descendants().Any(e => e.Attribute(ParaId)?.Value is { } id && ids.Contains(id)))
                return candidate;
        return key;
    }

    private XElement Matched(XElement original, XElement before, XElement after)
    {
        if (Same(before, after)) return new XElement(original);
        switch (original.Name.LocalName)
        {
            case "p": return Paragraph(original, before, after);
            case "sectPr": return SectionProperties(original, after);
            case "sdt":
                RequireSame(original.Element(W + "sdtPr"), after.Element(W + "sdtPr"), "a content control's settings");
                var control = new XElement(original.Name, original.Attributes(), original.Elements().Where(e => e.Name != W + "sdtContent").Select(e => new XElement(e)));
                control.Add(Container(original.Element(W + "sdtContent")!, before.Element(W + "sdtContent")!, after.Element(W + "sdtContent")!));
                return control;
            case "tbl" or "tr" or "tc" or "customXml" or "footnote" or "endnote" or "comment":
                return Container(original, before, after);
            default:
                throw Untrackable($"this change to <{original.Name.LocalName}> content");
        }
    }

    private XElement Inserted(XElement block)
    {
        var copy = new XElement(block);
        if (IsMarker(block)) return copy;
        Mark(copy, "ins");
        return copy;
    }

    private static HashSet<string> ParagraphIds(XElement root) =>
        root.DescendantsAndSelf().Select(e => e.Attribute(ParaId)?.Value).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

    private XElement Deleted(XElement block)
    {
        if (block.Name == W + "sectPr") throw Untrackable("removing a section");
        var copy = new XElement(block);
        Mark(copy, "del");
        // Moved content (here, or to another cell or container) keeps its ID in its new place; two elements
        // must not share one.
        foreach (var element in copy.DescendantsAndSelf().Where(e => e.Attribute(ParaId)?.Value is { } id && _idsAfter.Contains(id)).ToList())
            element.SetAttributeValue(ParaId, _newParaId());
        return copy;
    }

    /// <summary>Marks a whole block, with everything in it, as inserted or deleted.</summary>
    private void Mark(XElement block, string kind)
    {
        switch (block.Name.LocalName)
        {
            case "p":
                MarkParagraph(block, kind);
                break;
            case "tr":
                var properties = block.Element(W + "trPr");
                if (properties == null)
                {
                    properties = new XElement(W + "trPr");
                    if (block.Element(W + "tblPrEx") is { } exceptions) exceptions.AddAfterSelf(properties);
                    else block.AddFirst(properties);
                }
                if (kind == "ins" || properties.Element(W + "del") == null)
                    OoxmlOrder.Insert(properties, Change(kind), OoxmlOrder.RowProperties);
                foreach (var child in block.Elements().Where(e => !IsProperties(e)).ToList()) Mark(child, kind);
                break;
            case "tbl" or "tc" or "customXml" or "sdtContent" or "footnote" or "endnote":
                foreach (var child in block.Elements().Where(e => !IsProperties(e)).ToList()) Mark(child, kind);
                break;
            case "sdt":
                if (block.Element(W + "sdtContent") is { } content) Mark(content, kind);
                break;
            default:
                if (!IsMarker(block)) throw Untrackable($"{(kind == "ins" ? "adding" : "deleting")} <{block.Name.LocalName}> content");
                break;
        }
    }

    private void MarkParagraph(XElement paragraph, string kind)
    {
        if (paragraph.Element(W + "pPr")?.Element(W + "sectPr") != null)
            throw Untrackable($"{(kind == "ins" ? "adding" : "deleting")} a section break");
        var atoms = InlineAtoms.Split(InlineAtoms.ExpandSimpleFields(paragraph));
        var writer = new InlineWriter(this);
        foreach (var atom in atoms)
        {
            if (atom.IsMarker)
            {
                // Comment marks stay on both copies of moved text; TrackedEdit then gives the new copy a comment of its own.
                if (kind == "del" && (_markerRemoved(atom.Node) || !IsCommentMark(atom.Node) && _markersAfter.Contains(MarkerKey(atom.Node)))) continue;
                writer.Add(atom, atom.Path, atom.Node.Name == W + "commentReference" && !atom.IsGone ? kind : null, null);
            }
            else writer.Add(atom, atom.Path, atom.IsGone ? null : kind, null);
        }
        ReplaceContent(paragraph, writer.Finish());

        var mark = MarkProperties(paragraph);
        if (kind == "ins" || mark.Element(W + "del") == null && mark.Element(W + "moveFrom") == null)
            OoxmlOrder.Insert(mark, Change(kind), OoxmlOrder.RunProperties);
    }

    /// <summary>
    /// A comment that went with deleted text is deleted with it: its reference goes inside the deletion, as in
    /// Word, so accepting removes the comment and rejecting keeps it.
    /// </summary>
    private static string? LostMarkerKind(InlineAtom marker) =>
        marker.Node.Name == W + "commentReference" && !marker.IsGone ? "del" : null;

    private static XElement MarkProperties(XElement paragraph)
    {
        var properties = paragraph.Element(W + "pPr");
        if (properties == null) paragraph.AddFirst(properties = new XElement(W + "pPr"));
        return OoxmlOrder.GetOrAdd(properties, "rPr", OoxmlOrder.ParagraphProperties);
    }

    private static void ReplaceContent(XElement paragraph, IEnumerable<XElement> content)
    {
        paragraph.Nodes().Where(n => n is not XElement e || e.Name != W + "pPr").ToList().ForEach(n => n.Remove());
        paragraph.Add(content);
    }

    #endregion

    #region Paragraphs

    private XElement Paragraph(XElement original, XElement before, XElement after)
    {
        var old = InlineAtoms.Split(original);
        var live = old.Where(a => !a.IsGone).ToList();
        var clean = InlineAtoms.Split(before);
        // A pending deletion of the paragraph mark above joins that paragraph's text into this one's clean view.
        if (!live.Where(a => !a.IsMarker).Select(a => a.Key).SequenceEqual(clean.Where(a => !a.IsMarker).Select(a => a.Key)))
            throw Conflict("The paragraph being edited is joined to the one before it by a pending deletion", after);

        var edited = InlineAtoms.Split(after);
        var match = InlineAtoms.Match(live, edited);
        static bool InSimpleField(InlineAtom atom) => atom.Path.Append(atom.Node).Any(e => e.Name == W + "fldSimple");
        if (live.Where((_, i) => match[i] < 0).Any(InSimpleField) || edited.Where((_, j) => !match.Contains(j)).Any(InSimpleField))
            return Paragraph(InlineAtoms.ExpandSimpleFields(new XElement(original)), InlineAtoms.ExpandSimpleFields(new XElement(before)),
                InlineAtoms.ExpandSimpleFields(new XElement(after)));

        // A picture or shape is one atom; replacing it because of text inside it would hide what changed.
        var textBoxes = live.Where((_, i) => match[i] < 0).SelectMany(a => ParagraphIds(a.Node)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (textBoxes.Count > 0 && edited.Where((_, j) => !match.Contains(j)).Any(a => ParagraphIds(a.Node).Overlaps(textBoxes)))
            throw Untrackable("a change inside a text box");

        var wrappers = new Dictionary<XElement, XElement>();
        for (var i = 0; i < live.Count; i++)
        {
            if (match[i] < 0) continue;
            var from = edited[match[i]].Path;
            var to = live[i].Path.Where(p => !InlineAtoms.IsRevision(p)).ToArray();
            for (var k = 0; k < Math.Min(from.Length, to.Length); k++) wrappers.TryAdd(from[k], to[k]);
        }

        var here = edited.Where(a => a.IsMarker).Select(a => MarkerKey(a.Node)).ToHashSet(StringComparer.Ordinal);
        var writer = new InlineWriter(this);
        var next = 0;
        var index = -1;
        foreach (var atom in old)
        {
            if (atom.IsGone) { writer.Add(atom, atom.Path, null, null); continue; }
            index++;
            if (match[index] < 0)
            {
                if (!atom.IsMarker) writer.Add(atom, atom.Path, "del", null);
                else if (!_markerRemoved(atom.Node) && !(IsCommentMark(atom.Node) ? here : _markersAfter).Contains(MarkerKey(atom.Node))) writer.Add(atom, atom.Path, LostMarkerKind(atom), null);
                continue;
            }
            for (; next < match[index]; next++) Insert(edited[next]);
            var kept = edited[next++];
            writer.Add(atom, atom.Path, null, atom.IsMarker ? null : ChangedRunProperties(atom, kept, after));
        }
        for (; next < edited.Count; next++) Insert(edited[next]);

        var result = new XElement(original.Name, original.Attributes());
        if (ParagraphProperties(original, after) is { } properties) result.Add(properties);
        result.Add(writer.Finish());
        return result;

        void Insert(InlineAtom atom) =>
            writer.Add(atom, atom.Path.Select(p => wrappers.GetValueOrDefault(p) ?? p).ToArray(), atom.IsMarker ? null : "ins", null);
    }

    /// <summary>New run properties with the old ones recorded, or null when the formatting did not change.</summary>
    private XElement? ChangedRunProperties(InlineAtom old, InlineAtom edited, XElement paragraph) =>
        old.Run == null ? null : WithChange(old.RunProperties, edited.RunProperties, "rPr", OoxmlOrder.RunProperties, paragraph);

    private XElement? WithChange(XElement? old, XElement? edited, string name, IReadOnlyList<string> order, XElement where)
    {
        var recorded = W + (name + "Change");
        var previous = Bare(old, name);
        var current = Bare(edited, name);
        if (Same(previous, current)) return null;
        if (old?.Element(recorded) != null)
            throw Conflict("This formatting already has a pending change", where);
        var result = new XElement(current);
        if (old != null) foreach (var mark in old.Elements().Where(InlineAtoms.IsRevision)) OoxmlOrder.Insert(result, new XElement(mark), order);
        var change = Change(name + "Change");
        change.Add(previous);
        OoxmlOrder.Insert(result, change, order);
        return result;
    }

    /// <summary>The properties a change record covers: no revision marks, change records, or save noise.</summary>
    private static XElement Bare(XElement? properties, string name)
    {
        var bare = new XElement(W + name, properties?.Attributes().Where(a => !InlineAtoms.IsSaveNoise(a.Name)));
        foreach (var child in properties?.Elements() ?? [])
        {
            if (child.Name.LocalName is "ins" or "del" or "moveFrom" or "moveTo" or "cellIns" or "cellDel" or "cellMerge" ||
                child.Name.LocalName.EndsWith("Change", StringComparison.Ordinal)) continue;
            if (name == "pPr" && child.Name.LocalName is "rPr" or "sectPr" && name == "pPr") continue;
            bare.Add(new XElement(child));
        }
        return bare;
    }

    private XElement? ParagraphProperties(XElement original, XElement after)
    {
        var old = original.Element(W + "pPr");
        var edited = after.Element(W + "pPr");
        var result = WithChange(old, edited, "pPr", OoxmlOrder.ParagraphProperties, after);
        if (result == null)
        {
            result = old == null ? new XElement(W + "pPr") : new XElement(old);
            result.Elements(W + "rPr").Remove();
            result.Elements(W + "sectPr").Remove();
        }

        var oldMark = old?.Element(W + "rPr");
        var mark = WithChange(oldMark, edited?.Element(W + "rPr"), "rPr", OoxmlOrder.RunProperties, after)
                   ?? (oldMark == null ? null : new XElement(oldMark));
        if (mark != null) OoxmlOrder.Insert(result, mark, OoxmlOrder.ParagraphProperties);

        var oldSection = old?.Element(W + "sectPr");
        var newSection = edited?.Element(W + "sectPr");
        if (oldSection == null != (newSection == null)) throw Untrackable(oldSection == null ? "adding a section break" : "deleting a section break");
        if (oldSection != null) OoxmlOrder.Insert(result, SectionProperties(oldSection, newSection!), OoxmlOrder.ParagraphProperties);
        return result.HasElements || result.HasAttributes ? result : null;
    }

    #endregion

    #region Table, row, cell, and section properties

    private void Properties(XElement result, XElement original, XElement before, XElement after)
    {
        foreach (var (name, order) in new (string, IReadOnlyList<string>)[]
                 {
                     ("tblPrEx", OoxmlOrder.TableProperties), ("tblPr", OoxmlOrder.TableProperties), ("tblGrid", ["gridCol", "tblGridChange"]),
                     ("trPr", OoxmlOrder.RowProperties), ("tcPr", OoxmlOrder.CellProperties)
                 })
        {
            var old = original.Element(W + name);
            var edited = after.Element(W + name);
            if (old == null && edited == null) continue;
            var changed = WithChange(old, edited, name, order, after);
            if (changed != null && name == "tblGrid" && changed.Element(W + "tblGridChange") is { } grid)
            {
                // This one record has no author or date in the schema.
                grid.Attribute(W + "author")?.Remove();
                grid.Attribute(W + "date")?.Remove();
            }
            if (changed != null && name == "trPr") // CT_TrPr keeps insertion and deletion marks too
                foreach (var mark in old?.Elements().Where(InlineAtoms.IsRevision) ?? [])
                    if (changed.Element(mark.Name) == null) OoxmlOrder.Insert(changed, new XElement(mark), order);
            if (changed != null && name == "tcPr")
                foreach (var mark in old?.Elements().Where(e => e.Name.LocalName is "cellIns" or "cellDel" or "cellMerge") ?? [])
                    OoxmlOrder.Insert(changed, new XElement(mark), order);
            if ((changed ?? old) is { } properties) result.Add(changed ?? new XElement(properties));
        }
        foreach (var other in original.Elements().Where(e => e.Name.LocalName is "sdtPr" or "sdtEndPr" or "customXmlPr"))
            result.Add(new XElement(other));

        if (original.Name == W + "tr")
        {
            var pending = original.Elements(W + "tc").Where(c => c.Element(W + "tcPr")?.Element(W + "cellDel") != null).ToHashSet();
            var cells = original.Elements(W + "tc").Count(c => !pending.Contains(c));
            if (cells != after.Elements(W + "tc").Count() ||
                !before.Elements(W + "tc").Select(Span).SequenceEqual(after.Elements(W + "tc").Select(Span)))
                throw Untrackable("adding, deleting, or merging table columns or cells");
        }
    }

    private static string Span(XElement cell) =>
        (cell.Element(W + "tcPr")?.Element(W + "gridSpan")?.Attribute(W + "val")?.Value ?? "1") + "/" +
        (cell.Element(W + "tcPr")?.Element(W + "vMerge") is { } merge ? merge.Attribute(W + "val")?.Value ?? "continue" : "");

    private XElement SectionProperties(XElement original, XElement after)
    {
        static string References(XElement section) => string.Concat(section.Elements()
            .Where(e => e.Name.LocalName is "headerReference" or "footerReference").Select(InlineAtoms.Canonical).Order(StringComparer.Ordinal));
        if (References(original) != References(after)) throw Untrackable("adding or removing a header or footer");

        XElement Settings(XElement section) => new(section.Name, section.Attributes().Where(a => !InlineAtoms.IsSaveNoise(a.Name)), section.Elements()
            .Where(e => e.Name.LocalName is not ("headerReference" or "footerReference" or "sectPrChange")).Select(e => new XElement(e)));
        var previous = Settings(original);
        if (Same(previous, Settings(after))) return new XElement(original);
        if (original.Element(W + "sectPrChange") != null) throw Conflict("This section's page setup already has a pending change", after);
        var result = new XElement(after);
        var change = Change("sectPrChange");
        change.Add(previous);
        OoxmlOrder.Insert(result, change, OoxmlOrder.SectionProperties);
        return result;
    }

    private static void RequireSame(XElement? a, XElement? b, string what)
    {
        if (a == null != (b == null) || a != null && !Same(a, b!)) throw Untrackable($"changing {what}");
    }

    #endregion

    #region Records, markers, and errors

    internal XElement Change(string name)
    {
        var id = (_nextId++).ToString(CultureInfo.InvariantCulture);
        RecordedIds.Add(id);
        return new XElement(W + name, new XAttribute(W + "id", id), new XAttribute(W + "author", _author), new XAttribute(W + "date", _date));
    }

    /// <summary>A second copy of someone's change that an edit in its middle split in two.</summary>
    internal string SplitId() => (_nextId++).ToString(CultureInfo.InvariantCulture);

    private static bool IsMarker(XElement e) => e.Name.Namespace == W && (e.Name.LocalName is
        "bookmarkStart" or "bookmarkEnd" or "commentRangeStart" or "commentRangeEnd" or "commentReference" or "permStart" or "permEnd" or "proofErr" ||
        e.Name.LocalName.EndsWith("RangeStart", StringComparison.Ordinal) || e.Name.LocalName.EndsWith("RangeEnd", StringComparison.Ordinal));

    private static bool IsCommentMark(XElement e) => e.Name.LocalName is "commentRangeStart" or "commentRangeEnd" or "commentReference";

    private static string MarkerKey(XElement e) => $"{e.Name.LocalName}:{e.Attribute(W + "id")?.Value}";

    internal static DocuPatchException Untrackable(string what) => new(
        $"Word cannot record {what} as a tracked change in a way DocuPatch supports",
        "CHANGE_NOT_TRACKABLE",
        "Make this change in a separate edit without track changes, or leave it out. Nothing was changed.");

    private static DocuPatchException Conflict(string what, XElement where) => new(
        $"{what} (paragraph {where.AncestorsAndSelf().Select(e => e.Attribute(ParaId)?.Value).FirstOrDefault(v => v != null) ?? "unknown"})",
        "PENDING_CHANGE_CONFLICT",
        "Accept or reject that pending change first, then retry. Nothing was changed.");

    #endregion

    /// <summary>Writes atoms back as runs, reusing wrappers and joining neighbours that match.</summary>
    private sealed class InlineWriter(RevisionMerger owner)
    {
        private readonly XElement _root = new(W + "root");
        private readonly List<(XElement Source, XElement Output)> _open = [];
        private readonly HashSet<XElement> _used = [];
        private (string Kind, XElement Output)? _change;
        private (XElement? Source, string Properties, XElement Output)? _run;

        public void Add(InlineAtom atom, XElement[] path, string? kind, XElement? properties)
        {
            var shared = 0;
            while (shared < path.Length && shared < _open.Count && _open[shared].Source == path[shared]) shared++;
            if (shared < _open.Count || shared < path.Length)
            {
                _open.RemoveRange(shared, _open.Count - shared);
                _change = null;
                _run = null;
            }
            for (; shared < path.Length; shared++)
            {
                var source = path[shared];
                var output = new XElement(source.Name, source.Attributes(), source.Elements().Where(InlineAtoms.IsWrapperProperty).Select(e => new XElement(e)));
                if (!_used.Add(source) && InlineAtoms.IsRevision(source)) output.SetAttributeValue(W + "id", owner.SplitId());
                Current.Add(output);
                if (source.Name == W + "sdt")
                {
                    var content = new XElement(W + "sdtContent");
                    if (output.Element(W + "sdtEndPr") is { } end) end.AddAfterSelf(content); else output.Add(content);
                }
                _open.Add((source, output));
            }

            if (_change?.Kind != kind) { _change = null; _run = null; }
            if (kind != null && _change == null)
            {
                var change = owner.Change(kind);
                Current.Add(change);
                _change = (kind, change);
            }

            var node = new XElement(atom.Node);
            if (atom.Run == null) { (_change?.Output ?? Current).Add(node); _run = null; return; }

            var runProperties = properties ?? atom.RunProperties;
            // Neighbours share a run, and its one change record, when everything but record numbers agrees.
            var signature = properties == null ? "" : InlineAtoms.Canonical(Bare(properties, "rPr")) + "|" + InlineAtoms.Canonical(properties.Element(W + "rPrChange")!.Elements().First());
            if (_run is not { } run || run.Source != atom.Run || run.Properties != signature)
            {
                var output = new XElement(W + "r", atom.Run.Attributes());
                if (runProperties != null) output.Add(new XElement(runProperties));
                (_change?.Output ?? Current).Add(output);
                _run = run = (atom.Run, signature, output);
            }

            var deleted = kind == "del" || atom.IsGone;
            if (deleted && node.Name == W + "t") node.Name = W + "delText";
            if (deleted && node.Name == W + "instrText") node.Name = W + "delInstrText";
            if (run.Output.Elements().LastOrDefault() is { } last && last.Name == node.Name && node.Name.LocalName is "t" or "delText" && last?.Name == node.Name)
                last.Value += node.Value;
            else run.Output.Add(node);
        }

        private XElement Current => _open.Count == 0 ? _root
            : _open[^1].Output.Element(W + "sdtContent") ?? _open[^1].Output;

        public List<XElement> Finish()
        {
            var content = _root.Elements().ToList();
            foreach (var element in content) element.Remove();
            return content;
        }
    }
}
