using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;

namespace DocuPatch.Commands;

/// <summary>
/// Keeps comments, notes, and bookmarks consistent when content is deleted, the way Word does:
/// comment threads are deleted whole (with their commentsExtended/commentsIds/commentsExtensible entries),
/// annotations whose anchors are deleted entirely go with them, and range boundaries that cross the
/// deletion move to its edge.
/// </summary>
internal static class AnnotationCleanup
{
    private static readonly XName BookmarkStart = Namespaces.W + "bookmarkStart";
    private static readonly XName BookmarkEnd = Namespaces.W + "bookmarkEnd";
    private static readonly XName CommentRangeStart = Namespaces.W + "commentRangeStart";
    private static readonly XName CommentRangeEnd = Namespaces.W + "commentRangeEnd";
    private static readonly XName CommentReference = Namespaces.W + "commentReference";
    private static readonly XName FootnoteReference = Namespaces.W + "footnoteReference";
    private static readonly XName EndnoteReference = Namespaces.W + "endnoteReference";

    #region Comment threads

    /// <summary>
    /// Deletes a comment and every reply in its thread (replies are linked through w15:commentEx
    /// paraIdParent), with their range markers and references and their metadata entries.
    /// Returns the deleted comment IDs, the requested comment first.
    /// </summary>
    public static List<string> DeleteCommentThread(CommandContext context, string commentId)
    {
        var structure = context.Structure;
        var comments = structure.Comments
            ?? throw new DocumentCorruptionException($"Comment {commentId} is referenced but the document has no comments part");
        var thread = CollectThread(structure, comments, commentId);

        var removedParaIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in thread)
        {
            var comment = comments.Root!.Elements(Namespaces.W + "comment")
                .FirstOrDefault(e => e.Attribute(Namespaces.W + "id")?.Value == id);
            if (comment == null) continue; // a reply listed in commentsExtended without a comment of its own
            foreach (var paragraph in comment.Descendants(Namespaces.W + "p"))
                if (paragraph.Attribute(Namespaces.W14 + "paraId")?.Value is string paraId)
                    removedParaIds.Add(paraId);
            context.ReleaseFromSafetyCheck(comment);
            RemoveNote(context, "comments", "comment", id);

            foreach (var (part, content) in structure.ContentParts())
            {
                var markers = content.Descendants().Where(e =>
                    (e.Name == CommentRangeStart || e.Name == CommentRangeEnd || e.Name == CommentReference) &&
                    e.Attribute(Namespaces.W + "id")?.Value == id).ToList();
                if (markers.Count == 0) continue;
                foreach (var marker in markers)
                {
                    context.ReleaseFromSafetyCheck(marker);
                    RemoveMarker(marker);
                }
                context.Writer.MarkDirty(structure, part);
            }
        }

        PruneCommentMetadata(context, removedParaIds);
        context.Writer.MarkDirty(structure, "comments");
        return thread;
    }

    /// <summary>The comment and its replies (recursively), parent first.</summary>
    private static List<string> CollectThread(Models.DocumentStructure structure, XDocument comments, string commentId)
    {
        var thread = new List<string> { commentId };
        if (!structure.CommentMetadata.TryGetValue("commentsExtended", out var extended)) return thread;

        // A comment is identified in commentsExtended by the paraId of its last paragraph.
        var commentByParaId = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var comment in comments.Root!.Elements(Namespaces.W + "comment"))
        {
            var lastParaId = comment.Elements(Namespaces.W + "p").LastOrDefault()?.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (lastParaId != null && comment.Attribute(Namespaces.W + "id")?.Value is string id)
                commentByParaId[lastParaId] = id;
        }
        var parentOf = extended.Root?.Elements(Namespaces.W15 + "commentEx")
            .Where(e => e.Attribute(Namespaces.W15 + "paraIdParent") != null)
            .Select(e => (Child: e.Attribute(Namespaces.W15 + "paraId")?.Value, Parent: e.Attribute(Namespaces.W15 + "paraIdParent")!.Value))
            .Where(link => link.Child != null).ToList() ?? [];

        for (var i = 0; i < thread.Count; i++)
        {
            var paraId = commentByParaId.FirstOrDefault(entry => entry.Value == thread[i]).Key;
            if (paraId == null) continue;
            foreach (var (child, _) in parentOf.Where(link => link.Parent == paraId))
                if (commentByParaId.TryGetValue(child!, out var replyId) && !thread.Contains(replyId))
                    thread.Add(replyId);
        }
        return thread;
    }

    /// <summary>Removes the commentEx, commentId (w16cid), and commentExtensible (w16cex) entries of deleted comments.</summary>
    private static void PruneCommentMetadata(CommandContext context, HashSet<string> removedParaIds)
    {
        var structure = context.Structure;
        if (removedParaIds.Count == 0) return;

        if (structure.CommentMetadata.TryGetValue("commentsExtended", out var extended))
        {
            var stale = extended.Root?.Elements(Namespaces.W15 + "commentEx")
                .Where(e => removedParaIds.Contains(e.Attribute(Namespaces.W15 + "paraId")?.Value ?? "")).ToList() ?? [];
            if (stale.Count > 0) { stale.Remove(); context.Writer.MarkDirty(structure, "commentsExtended"); }
        }

        var durableIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (structure.CommentMetadata.TryGetValue("commentsIds", out var ids))
        {
            var stale = ids.Root?.Elements(Namespaces.W16cid + "commentId")
                .Where(e => removedParaIds.Contains(e.Attribute(Namespaces.W16cid + "paraId")?.Value ?? "")).ToList() ?? [];
            foreach (var entry in stale)
                if (entry.Attribute(Namespaces.W16cid + "durableId")?.Value is string durableId)
                    durableIds.Add(durableId);
            if (stale.Count > 0) { stale.Remove(); context.Writer.MarkDirty(structure, "commentsIds"); }
        }

        if (durableIds.Count > 0 && structure.CommentMetadata.TryGetValue("commentsExtensible", out var extensible))
        {
            var stale = extensible.Root?.Elements(Namespaces.W16cex + "commentExtensible")
                .Where(e => durableIds.Contains(e.Attribute(Namespaces.W16cex + "durableId")?.Value ?? "")).ToList() ?? [];
            if (stale.Count > 0) { stale.Remove(); context.Writer.MarkDirty(structure, "commentsExtensible"); }
        }
    }

    #endregion

    #region Notes

    /// <summary>
    /// Removes one comment, footnote, or endnote element from its part, unregistering its paragraphs and
    /// dropping relationships only it used.
    /// </summary>
    public static void RemoveNote(CommandContext context, string part, string kind, string id)
    {
        var content = context.Structure.ContentParts().FirstOrDefault(p => p.Part == part).Content;
        var annotations = content?.Root?.Elements(Namespaces.W + kind)
            .Where(e => e.Attribute(Namespaces.W + "id")?.Value == id).ToList();
        if (annotations?.Count != 1)
            throw new DocumentCorruptionException($"Reference {kind}-{id} must resolve to exactly one annotation");
        var annotation = annotations[0];
        var links = annotation.Descendants().Attributes().Where(a => a.Name.Namespace == Namespaces.R)
            .Select(a => a.Value).Distinct().ToList();
        foreach (var element in annotation.Descendants())
        {
            var elementId = element.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (elementId == null) continue;
            context.Structure.AllElements.Remove(elementId);
            context.Session.DeletedIds.Add(elementId);
        }
        annotation.Remove();
        foreach (var link in links) context.Writer.DeleteRelationshipIfUnused(context.Structure, part, link);
        context.Writer.MarkDirty(context.Structure, part);
    }

    #endregion

    #region Deleting content

    /// <summary>
    /// Call before removing whole elements (rows, cells, a table) from a part. As Word does when deleting them:
    /// a bookmark or comment range that starts inside and ends outside now starts at the first paragraph after
    /// the deleted content (and one ending inside now ends at the last paragraph before it); comments and
    /// notes anchored entirely inside are deleted (a comment with its replies). Returns a short summary for
    /// the command details, or null when nothing was affected.
    /// </summary>
    public static string? PrepareRemoval(IReadOnlyCollection<XElement> region, CommandContext context)
    {
        if (region.Count == 0) return null;
        var regionSet = region.ToHashSet();
        bool Inside(XElement e) => e.AncestorsAndSelf().Any(regionSet.Contains);
        var root = region.First().Document?.Root
            ?? throw new InvalidOperationException("Content to remove is not attached to a document");
        var partName = context.GetPartNameForElement(region.First());

        var markers = region.SelectMany(e => e.DescendantsAndSelf()).Where(e =>
            e.Name == BookmarkStart || e.Name == BookmarkEnd || e.Name == CommentRangeStart || e.Name == CommentRangeEnd ||
            e.Name == CommentReference || e.Name == FootnoteReference || e.Name == EndnoteReference).ToList();
        if (markers.Count == 0) return null;

        var moved = 0;
        var deletedComments = 0;
        var deletedNotes = 0;
        var startAnchors = new Dictionary<XElement, XElement>();

        // Bookmarks and comment ranges: a boundary whose partner survives moves to the deletion edge.
        foreach (var group in markers.Where(m => m.Name != FootnoteReference && m.Name != EndnoteReference)
                     .GroupBy(m => (Kind: m.Name == BookmarkStart || m.Name == BookmarkEnd ? "bookmark" : "comment",
                         Id: m.Attribute(Namespaces.W + "id")?.Value ?? "")).ToList())
        {
            var names = group.Key.Kind == "bookmark"
                ? new[] { BookmarkStart, BookmarkEnd }
                : new[] { CommentRangeStart, CommentRangeEnd, CommentReference };
            var survives = root.Descendants().Any(e => names.Contains(e.Name) &&
                e.Attribute(Namespaces.W + "id")?.Value == group.Key.Id && !Inside(e));

            if (!survives)
            {
                if (group.Key.Kind == "comment" && context.Structure.Comments?.Root?.Elements(Namespaces.W + "comment")
                        .Any(c => c.Attribute(Namespaces.W + "id")?.Value == group.Key.Id) == true)
                    deletedComments += DeleteCommentThread(context, group.Key.Id).Count;
                continue; // a bookmark entirely inside goes with the content
            }

            foreach (var marker in group)
            {
                var isStart = marker.Name == BookmarkStart || marker.Name == CommentRangeStart;
                var container = marker.AncestorsAndSelf().First(regionSet.Contains);
                var destination = FindEdgeParagraph(root, container, Inside, after: isStart)
                    ?? throw new InvalidCommandException(
                        $"The deleted content contains the {(isStart ? "start" : "end")} of {DescribeRange(marker)}, " +
                        $"and there is no paragraph {(isStart ? "after" : "before")} it to move that boundary to",
                        group.Key.Kind == "bookmark"
                            ? $"Remove the bookmark first ({{\"delete_bookmark\": \"{marker.Attribute(Namespaces.W + "name")?.Value}\"}}), then retry."
                            : "Delete the comment first (delete_comment), then retry.");
                context.ReleaseFromSafetyCheck(destination);

                // A comment reference travels in its own run; move the run when it holds nothing else.
                var toMove = marker.Name == CommentReference && marker.Parent is { } run && run.Name == Namespaces.W + "r" &&
                             run.Elements().All(e => e == marker || e.Name == Namespaces.W + "rPr")
                    ? run
                    : marker.Name == CommentReference ? new XElement(Namespaces.W + "r", new XElement(marker)) : marker;
                if (toMove == marker || toMove == marker.Parent) toMove.Remove();
                else marker.Remove();

                if (isStart)
                {
                    // Keep the original order of several boundaries moved to the same paragraph start.
                    if (startAnchors.TryGetValue(destination, out var previous)) previous.AddAfterSelf(toMove);
                    else if (destination.Element(Namespaces.W + "pPr") is { } pPr) pPr.AddAfterSelf(toMove);
                    else destination.AddFirst(toMove);
                    startAnchors[destination] = toMove;
                }
                else
                {
                    destination.Add(toMove);
                }

                // The surviving partner can sit between the deleted content and that paragraph (Word
                // writes a bookmark end at body level right after a table). The moved boundary would
                // then be on the wrong side of it, so it goes next to the partner instead: the range
                // collapses at the deletion point.
                var partner = marker.Name == CommentReference ? null : root.Descendants().FirstOrDefault(e =>
                    !Inside(e) && e.Attribute(Namespaces.W + "id")?.Value == group.Key.Id &&
                    e.Name == (group.Key.Kind == "bookmark"
                        ? (isStart ? BookmarkEnd : BookmarkStart)
                        : (isStart ? CommentRangeEnd : CommentRangeStart)));
                if (partner != null && (isStart ? partner.IsBefore(toMove) : partner.IsAfter(toMove)))
                {
                    toMove.Remove();
                    if (isStart) partner.AddBeforeSelf(toMove);
                    else partner.AddAfterSelf(toMove);
                    if (partner.Parent != null) context.ReleaseFromSafetyCheck(partner.Parent);
                    if (startAnchors.GetValueOrDefault(destination) == toMove) startAnchors.Remove(destination);
                }
                moved++;
            }
        }

        // Notes whose every reference is deleted go with them.
        foreach (var (name, part, kind) in new[] { (FootnoteReference, "footnotes", "footnote"), (EndnoteReference, "endnotes", "endnote") })
        {
            foreach (var id in markers.Where(m => m.Name == name).Select(m => m.Attribute(Namespaces.W + "id")?.Value)
                         .OfType<string>().Distinct().ToList())
            {
                if (root.Descendants(name).Any(e => e.Attribute(Namespaces.W + "id")?.Value == id && !Inside(e))) continue;
                var notes = context.Structure.ContentParts().FirstOrDefault(p => p.Part == part).Content;
                var note = notes?.Root?.Elements(Namespaces.W + kind).FirstOrDefault(e => e.Attribute(Namespaces.W + "id")?.Value == id);
                if (note == null) continue;
                context.ReleaseFromSafetyCheck(note);
                RemoveNote(context, part, kind, id);
                deletedNotes++;
            }
        }

        if (moved > 0) context.Writer.MarkDirty(context.Structure, partName);
        var summary = new List<string>();
        if (moved > 0) summary.Add($"moved {moved} bookmark/comment boundar{(moved == 1 ? "y" : "ies")} to the deletion edge");
        if (deletedComments > 0) summary.Add($"deleted {deletedComments} comment(s) anchored in it");
        if (deletedNotes > 0) summary.Add($"deleted {deletedNotes} footnote/endnote(s) referenced in it");
        return summary.Count > 0 ? string.Join(", ", summary) : null;
    }

    private static string DescribeRange(XElement marker) =>
        marker.Name == BookmarkStart || marker.Name == BookmarkEnd
            ? $"bookmark '{marker.Attribute(Namespaces.W + "name")?.Value ?? marker.Attribute(Namespaces.W + "id")?.Value}'"
            : $"comment {marker.Attribute(Namespaces.W + "id")?.Value}";

    /// <summary>
    /// The first paragraph after (or the last before) <paramref name="container"/> in the same story that is
    /// not itself being deleted.
    /// </summary>
    private static XElement? FindEdgeParagraph(XElement root, XElement container, Func<XElement, bool> inside, bool after)
    {
        var story = container.Ancestors(Namespaces.W + "txbxContent").FirstOrDefault();
        var candidates = root.Descendants(Namespaces.W + "p").Where(p =>
            p.Ancestors(Namespaces.W + "txbxContent").FirstOrDefault() == story && !inside(p) &&
            (after ? p.IsAfter(container) : p.IsBefore(container) && !container.Ancestors().Contains(p)));
        return after ? candidates.FirstOrDefault() : candidates.LastOrDefault();
    }

    /// <summary>Removes a comment marker; a reference's run goes too when it holds nothing else.</summary>
    private static void RemoveMarker(XElement marker)
    {
        if (marker.Name == CommentReference && marker.Parent is { } run && run.Name == Namespaces.W + "r" &&
            run.Elements().All(e => e == marker || e.Name == Namespaces.W + "rPr"))
            run.Remove();
        else
            marker.Remove();
    }

    #endregion
}
