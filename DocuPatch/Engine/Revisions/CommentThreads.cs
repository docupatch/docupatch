using System.Xml.Linq;
using DocuPatch.Models;

namespace DocuPatch.Engine.Revisions;

/// <summary>
/// Reads and writes Word comment threads. A comment is named in commentsExtended by the ID of its last
/// paragraph; replies point at the first comment of the thread, and "done" on that one resolves it.
/// </summary>
public static class CommentThreads
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace W15 = Namespaces.W15;

    public static XElement? Find(DocumentStructure structure, string id) =>
        structure.Comments?.Root?.Elements(W + "comment").FirstOrDefault(c => c.Attribute(W + "id")?.Value == id);

    public static string? Key(XElement comment) =>
        comment.Elements(W + "p").LastOrDefault()?.Attribute(Namespaces.W14 + "paraId")?.Value;

    public static XElement? Entry(DocumentStructure structure, XElement comment) =>
        Key(comment) is { } key && structure.CommentMetadata.TryGetValue("commentsExtended", out var extended)
            ? extended.Root?.Elements(W15 + "commentEx").FirstOrDefault(e => Same(e.Attribute(W15 + "paraId")?.Value, key)) : null;

    /// <summary>The first comment of the thread <paramref name="comment"/> is in (itself when it starts one).</summary>
    public static XElement Start(DocumentStructure structure, XElement comment)
    {
        for (var depth = 0; depth < 100 && Entry(structure, comment)?.Attribute(W15 + "paraIdParent")?.Value is { } parent; depth++)
        {
            var next = structure.Comments!.Root!.Elements(W + "comment").FirstOrDefault(c => Same(Key(c), parent));
            if (next == null || next == comment) break;
            comment = next;
        }
        return comment;
    }

    public static List<XElement> Thread(DocumentStructure structure, XElement start) =>
        structure.Comments!.Root!.Elements(W + "comment").Where(c => Start(structure, c) == start).ToList();

    public static bool IsResolved(DocumentStructure structure, XElement comment) =>
        Entry(structure, Start(structure, comment))?.Attribute(W15 + "done")?.Value is "1" or "true" or "on";

    /// <summary>The comment's entry, creating the entry and its part when missing.</summary>
    public static XElement EnsureEntry(DocumentStructure structure, DocumentWriter writer, XElement comment)
    {
        if (Entry(structure, comment) is { } existing) return existing;
        var entry = new XElement(W15 + "commentEx", new XAttribute(W15 + "paraId", Key(comment)!), new XAttribute(W15 + "done", "0"));
        writer.EnsureCommentsExtendedPart(structure).Root!.Add(entry);
        writer.MarkDirty(structure, "commentsExtended");
        return entry;
    }

    /// <summary>Removes comments and their metadata from the package parts (their markers are already gone).</summary>
    public static void Remove(DocumentStructure structure, IReadOnlySet<string> ids)
    {
        var comments = structure.Comments?.Root?.Elements(W + "comment").Where(c => ids.Contains(c.Attribute(W + "id")?.Value ?? "")).ToList() ?? [];
        if (comments.Count == 0) return;
        var keys = comments.SelectMany(c => c.Descendants(W + "p")).Select(p => p.Attribute(Namespaces.W14 + "paraId")?.Value)
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        comments.Remove();
        structure.DirtyParts.Add("comments");

        var durable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in new[] { "commentsExtended", "commentsIds", "commentsExtensible" })
        {
            if (!structure.CommentMetadata.TryGetValue(part, out var metadata) || metadata.Root == null) continue;
            string Value(XElement e, string name) => e.Attributes().FirstOrDefault(a => a.Name.LocalName == name)?.Value ?? "";
            var stale = metadata.Root.Elements().Where(e => part == "commentsExtensible" ? durable.Contains(Value(e, "durableId")) : keys.Contains(Value(e, "paraId"))).ToList();
            if (part == "commentsIds") durable.UnionWith(stale.Select(e => Value(e, "durableId")));
            if (stale.Count == 0) continue;
            stale.Remove();
            structure.DirtyParts.Add(part);
        }
    }

    private static bool Same(string? a, string? b) => a != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
