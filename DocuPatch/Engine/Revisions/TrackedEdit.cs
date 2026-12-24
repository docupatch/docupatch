using System.Globalization;
using System.Xml.Linq;
using DocuPatch.Exceptions;
using DocuPatch.Models;

namespace DocuPatch.Engine.Revisions;

/// <summary>
/// One edit batch saved as tracked changes. <see cref="Begin"/> records the document before the commands run;
/// <see cref="Apply"/> replaces each edited part with its tracked form just before the save. After Apply the
/// structure holds revision markup, so the caller must drop it from the cache.
/// </summary>
public sealed class TrackedEdit
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly string[] Notes = ["footnotes", "endnotes"];

    /// <summary>Parts whose existing entries Word does not track; adding entries (a new list, a built-in style) is fine.</summary>
    private static readonly Dictionary<string, string> AdditiveParts = new()
    {
        ["styles"] = "changing an existing style", ["numbering"] = "changing an existing list definition",
        ["settings"] = "changing document settings", ["theme"] = "changing theme fonts or colors",
        ["core"] = "changing document properties"
    };

    private readonly DocumentStructure _structure;
    private readonly string _author;
    private readonly Dictionary<string, XElement> _before = new(StringComparer.Ordinal);
    private readonly Dictionary<string, XElement> _definitions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, XElement> _commentMetadata = new(StringComparer.Ordinal);

    private TrackedEdit(DocumentStructure structure, string author)
    {
        _structure = structure;
        _author = author;
        foreach (var (part, content) in structure.ContentParts()) _before[part] = new XElement(content.Root!);
        foreach (var (part, content) in Definitions(structure)) _definitions[part] = new XElement(content.Root!);
        foreach (var (part, content) in structure.CommentMetadata) _commentMetadata[part] = new XElement(content.Root!);
    }

    public static TrackedEdit Begin(DocumentStructure structure, string author) => new(structure, author);

    private static IEnumerable<(string Part, XDocument Content)> Definitions(DocumentStructure structure)
    {
        if (structure.Styles?.Root != null) yield return ("styles", structure.Styles);
        if (structure.Numbering?.Root != null) yield return ("numbering", structure.Numbering);
        if (structure.Settings?.Root != null) yield return ("settings", structure.Settings);
        if (structure.Theme?.Root != null) yield return ("theme", structure.Theme);
        if (structure.CoreProperties?.Root != null) yield return ("core", structure.CoreProperties);
    }

    /// <summary>Writes the batch as tracked changes. Returns how many were recorded.</summary>
    /// <param name="removedComments">IDs of comments a command deleted on purpose.</param>
    /// <param name="removedBookmarks">Names of bookmarks a command deleted on purpose.</param>
    /// <param name="newParaId">Supplies unused paragraph IDs.</param>
    public int Apply(IReadOnlySet<string> removedComments, IReadOnlySet<string> removedBookmarks, Func<string> newParaId)
    {
        RequireOnlyAddedDefinitions();

        var bookmarkIds = _before.Values.SelectMany(root => root.Descendants(W + "bookmarkStart"))
            .Where(b => removedBookmarks.Contains(b.Attribute(W + "name")?.Value ?? ""))
            .Select(b => b.Attribute(W + "id")?.Value).ToHashSet();
        bool Removed(XElement marker) => marker.Name.LocalName switch
        {
            "bookmarkStart" or "bookmarkEnd" => bookmarkIds.Contains(marker.Attribute(W + "id")?.Value),
            "commentRangeStart" or "commentRangeEnd" or "commentReference" => removedComments.Contains(marker.Attribute(W + "id")?.Value ?? ""),
            _ => false
        };
        var merger = new RevisionMerger(_author, DateTime.UtcNow, FirstFreeId(), newParaId, Removed)
        {
            IsListStyle = style => Commands.List.ListHelpers.GetStyleNumberingInfo(_structure.Styles, style) is { numId: not 0 }
        };

        foreach (var (part, content) in _structure.ContentParts().ToList())
        {
            if (part == "comments" || Array.IndexOf(Notes, part) >= 0) continue;
            if (!_before.TryGetValue(part, out var before)) continue; // a new header or footer: its section reference is refused
            Replace(part, content, Tracked(merger, part, Original(part), before, content.Root!));
        }
        foreach (var part in Notes) ApplyNotes(merger, part);
        ApplyComments(removedComments);
        SeparateMovedAnnotations(merger, newParaId);
        KeepUsedRelationships();
        return merger.RecordedIds.Count;
    }

    private XElement Original(string part) => _structure.OriginalContent.TryGetValue(part, out var original) ? original : _before[part];

    private static XElement Tracked(RevisionMerger merger, string part, XElement original, XElement before, XElement after)
    {
        XElement merged;
        if (part == "document")
        {
            var others = original.Elements().Where(e => e.Name != W + "body").Select(InlineAtoms.Canonical);
            if (!others.SequenceEqual(after.Elements().Where(e => e.Name != W + "body").Select(InlineAtoms.Canonical)))
                throw RevisionMerger.Untrackable("changing the page background");
            merged = new XElement(after.Name, after.Attributes(), original.Nodes().Where(n => n is not XElement e || e.Name != W + "body"),
                merger.Merge(original.Element(W + "body")!, before.Element(W + "body")!, after.Element(W + "body")!));
        }
        else
        {
            merged = merger.Merge(original, before, after);
            // Commands may have declared a namespace their content needs.
            foreach (var declaration in after.Attributes().Where(a => a.IsNamespaceDeclaration && merged.Attribute(a.Name) == null)) merged.Add(new XAttribute(declaration));
        }
        if (RevisionCheck.Verify(original, after, merged, merger.IsRecorded) is { } problem)
            throw new DocuPatchException(
                $"The edit could not be recorded as tracked changes without side effects in {part} ({problem})",
                "TRACKING_CHECK_FAILED",
                "Nothing was saved. Try smaller edits, or make this one without track changes. This may be a DocuPatch bug; please report it.");
        return merged;
    }

    /// <summary>
    /// Text inside a kept note is tracked. A new or deleted note is tracked through its reference in the body, so
    /// a deleted note's text stays in the package until the deletion is accepted.
    /// </summary>
    private void ApplyNotes(RevisionMerger merger, string part)
    {
        var content = _structure.ContentParts().FirstOrDefault(p => p.Part == part).Content;
        if (content?.Root == null || !_before.TryGetValue(part, out var before)) return;
        var original = Original(part);
        var kind = W + part[..^1];
        XElement? Find(XElement root, string? id) => root.Elements(kind).FirstOrDefault(e => e.Attribute(W + "id")?.Value == id);

        var merged = new XElement(content.Root.Name, content.Root.Attributes());
        foreach (var note in original.Elements())
        {
            var id = note.Attribute(W + "id")?.Value;
            merged.Add(note.Name == kind && Find(content.Root, id) is { } after && Find(before, id) is { } clean
                ? Tracked(merger, part, note, clean, after) : new XElement(note));
        }
        foreach (var note in content.Root.Elements(kind).Where(n => Find(original, n.Attribute(W + "id")?.Value) == null)) merged.Add(new XElement(note));
        Replace(part, content, merged);
    }

    /// <summary>Comments are not tracked. One that only went because its text was deleted stays until that is accepted.</summary>
    private void ApplyComments(IReadOnlySet<string> removed)
    {
        if (_structure.Comments?.Root is not { } after || !_before.TryGetValue("comments", out var before)) return;
        var original = Original("comments");
        static string? Id(XElement e) => e.Attribute(W + "id")?.Value;
        var restored = new HashSet<string>(StringComparer.Ordinal);
        var merged = new XElement(after.Name, after.Attributes());
        foreach (var comment in original.Elements())
        {
            var edited = after.Elements().FirstOrDefault(e => e.Name == comment.Name && Id(e) == Id(comment));
            if (edited != null)
            {
                var clean = before.Elements().First(e => e.Name == comment.Name && Id(e) == Id(comment));
                merged.Add(new XElement(InlineAtoms.Canonical(clean) == InlineAtoms.Canonical(edited) ? comment : edited));
            }
            else if (!removed.Contains(Id(comment) ?? ""))
            {
                merged.Add(new XElement(comment));
                restored.UnionWith(comment.Descendants().Select(e => e.Attribute(Namespaces.W14 + "paraId")?.Value).OfType<string>());
            }
        }
        foreach (var comment in after.Elements().Where(e => original.Elements().All(o => Id(o) != Id(e)))) merged.Add(new XElement(comment));
        Replace("comments", _structure.Comments, merged);
        if (restored.Count == 0) return;

        var durable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in new[] { "commentsExtended", "commentsIds", "commentsExtensible" })
        {
            if (!_commentMetadata.TryGetValue(part, out var old) || !_structure.CommentMetadata.TryGetValue(part, out var current)) continue;
            foreach (var entry in old.Elements())
            {
                string? Value(string name) => entry.Attributes().FirstOrDefault(a => a.Name.LocalName == name)?.Value;
                var belongs = part == "commentsExtensible" ? durable.Contains(Value("durableId") ?? "") : restored.Contains(Value("paraId") ?? "");
                if (!belongs) continue;
                if (part == "commentsIds" && Value("durableId") is { } id) durable.Add(id);
                if (!current.Root!.Elements().Any(e => XNode.DeepEquals(e, entry))) current.Root.Add(new XElement(entry));
            }
            _structure.DirtyParts.Add(part);
        }
    }

    /// <summary>
    /// Moved text is on record twice, deleted where it was and inserted where it went, and so are its comments and
    /// notes. A comment or note can have only one place, so the new copy gets one of its own; accepting or
    /// rejecting the move then leaves exactly one.
    /// </summary>
    private void SeparateMovedAnnotations(RevisionMerger merger, Func<string> newParaId)
    {
        static string Id(XElement e) => e.Attribute(W + "id")?.Value ?? "";
        bool Inserted(XElement e) => e.Ancestors(W + "ins").Any(merger.IsRecorded) ||
            e.AncestorsAndSelf(W + "p").FirstOrDefault()?.Element(W + "pPr")?.Element(W + "rPr")?.Elements(W + "ins").Any(merger.IsRecorded) == true;

        foreach (var (kind, part, root) in new[]
                 {
                     ("comment", "comments", _structure.Comments?.Root), ("footnote", "footnotes", _structure.Footnotes?.Root),
                     ("endnote", "endnotes", _structure.Endnotes?.Root)
                 })
        {
            if (root == null) continue;
            var contents = _structure.ContentParts().Select(p => p.Content).ToList();
            var next = root.Elements(W + kind).Select(e => int.TryParse(Id(e), out var id) ? id : 0).DefaultIfEmpty(0).Max() + 1;
            var renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in contents.SelectMany(c => c.Descendants(W + (kind + "Reference"))).GroupBy(Id).Where(g => g.Count() > 1).ToList())
            {
                if (group.All(Inserted) || group.FirstOrDefault(Inserted) is not { } copy) continue;
                if (root.Elements(W + kind).FirstOrDefault(e => Id(e) == group.Key) is not { } annotation) continue;
                var id = (next++).ToString(CultureInfo.InvariantCulture);
                var duplicate = new XElement(annotation);
                duplicate.SetAttributeValue(W + "id", id);
                foreach (var element in duplicate.Descendants().Where(e => e.Attribute(Namespaces.W14 + "paraId") != null))
                {
                    var fresh = newParaId();
                    renamed[element.Attribute(Namespaces.W14 + "paraId")!.Value] = fresh;
                    element.SetAttributeValue(Namespaces.W14 + "paraId", fresh);
                }
                annotation.AddAfterSelf(duplicate);
                copy.SetAttributeValue(W + "id", id);
                if (kind == "comment")
                    foreach (var mark in copy.Document!.Descendants().Where(e => e.Name.LocalName is "commentRangeStart" or "commentRangeEnd" && Id(e) == group.Key && Inserted(e)).ToList())
                        mark.SetAttributeValue(W + "id", id);
                _structure.DirtyParts.Add(part);
            }
            if (kind != "comment") continue;

            foreach (var content in contents) WidestRanges(content);
            if (renamed.Count == 0 || !_structure.CommentMetadata.TryGetValue("commentsExtended", out var threads) || threads.Root == null) continue;
            var w15 = Namespaces.W15;
            foreach (var entry in threads.Root.Elements(w15 + "commentEx").Where(e => renamed.ContainsKey(e.Attribute(w15 + "paraId")?.Value ?? "")).ToList())
            {
                var duplicate = new XElement(entry);
                foreach (var name in new[] { "paraId", "paraIdParent" })
                    if (duplicate.Attribute(w15 + name) is { } link && renamed.TryGetValue(link.Value, out var fresh)) link.Value = fresh;
                threads.Root.Add(duplicate);
                _structure.DirtyParts.Add("commentsExtended");
            }
        }

        // One start and one end per comment: deleting text moves a boundary to its edge, which leaves the old one too.
        static void WidestRanges(XDocument content)
        {
            foreach (var starts in content.Descendants(W + "commentRangeStart").GroupBy(Id).Where(g => g.Count() > 1).ToList()) starts.Skip(1).ToList().ForEach(e => e.Remove());
            foreach (var ends in content.Descendants(W + "commentRangeEnd").GroupBy(Id).Where(g => g.Count() > 1).ToList()) ends.SkipLast(1).ToList().ForEach(e => e.Remove());
        }
    }

    private void Replace(string part, XDocument content, XElement merged)
    {
        if (XNode.DeepEquals(content.Root, merged)) return;
        var unchanged = _structure.OriginalContent.TryGetValue(part, out var original) && XNode.DeepEquals(original, merged);
        content.Root!.ReplaceWith(merged);
        if (!unchanged) _structure.DirtyParts.Add(part);
    }

    /// <summary>A deleted picture or link still needs its target until the deletion is accepted.</summary>
    private void KeepUsedRelationships()
    {
        foreach (var (part, content) in _structure.ContentParts())
        {
            if (!_structure.DeletedRelationships.TryGetValue(part, out var deleted)) continue;
            var used = content.Descendants().Attributes().Where(a => a.Name.Namespace == Namespaces.R).Select(a => a.Value).ToHashSet(StringComparer.Ordinal);
            var kept = deleted.Where(used.Contains).ToHashSet(StringComparer.Ordinal);
            if (kept.Count == 0) continue;
            deleted.ExceptWith(kept);
            var relationships = part == "document" ? _structure.DocumentRelationships : _structure.PartRelationships.GetValueOrDefault(part);
            foreach (var relationship in relationships?.Root?.Elements().Where(r => kept.Contains(r.Attribute("Id")?.Value ?? "")) ?? [])
                if (relationship.Attribute("Target")?.Value is { } target && relationship.Attribute("TargetMode")?.Value != "External")
                    _structure.DeletedParts.Remove(PackagePaths.Resolve(_structure.GetPartPath(part), target));
        }
    }

    private void RequireOnlyAddedDefinitions()
    {
        foreach (var (part, content) in Definitions(_structure))
        {
            if (!_structure.DirtyParts.Contains(part)) continue;
            if (!_definitions.TryGetValue(part, out var before))
            {
                if (part is "theme" or "core") throw RevisionMerger.Untrackable(AdditiveParts[part]);
                continue;
            }
            var after = content.Root!.Elements().Select(InlineAtoms.Canonical).ToHashSet(StringComparer.Ordinal);
            if (before.Elements().Any(e => !after.Contains(InlineAtoms.Canonical(e))) ||
                part is "theme" or "core" && after.Count != before.Elements().Count())
                throw RevisionMerger.Untrackable(AdditiveParts[part]);
            if (_structure.OriginalContent.TryGetValue(part, out var original) && RevisionResolver.Changes(original).Any())
            {
                // The clean view dropped someone's pending style change; put it back beside the additions.
                var known = before.Elements().Select(InlineAtoms.Canonical).ToHashSet(StringComparer.Ordinal);
                var added = content.Root.Elements().Where(e => !known.Contains(InlineAtoms.Canonical(e))).Select(e => new XElement(e)).ToList();
                var merged = new XElement(original);
                foreach (var element in added)
                    if (part == "numbering") OoxmlOrder.Insert(merged, element, OoxmlOrder.Numbering);
                    else if (part == "settings") OoxmlOrder.Insert(merged, element, OoxmlOrder.Settings);
                    else merged.Add(element);
                content.Root.ReplaceWith(merged);
            }
        }
    }

    private int FirstFreeId()
    {
        var highest = 0;
        foreach (var root in _structure.ContentParts().Select(p => p.Content.Root!).Concat(_before.Values).Concat(_structure.OriginalContent.Values))
            foreach (var element in root.Descendants())
                if (int.TryParse(element.Attribute(W + "id")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id < 1_000_000_000)
                    highest = Math.Max(highest, id);
        return highest + 1;
    }
}
