using System.Text;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Models;

namespace DocuPatch.Views;

/// <summary>Shared discovery of native annotation IDs, references, and editable paragraphs.</summary>
internal static class AnnotationView
{
    /// <param name="markBreak">
    /// Called after each entry with the list title ("Footnotes", ...) so a paginating view can end a page
    /// there and say which list continues on the next page; called with null after a whole list.
    /// </param>
    internal static void Append(StringBuilder output, DocumentStructure structure, Func<XElement, string>? renderText = null,
        Action<string?>? markBreak = null)
    {
        var bookmarks = structure.ContentParts().SelectMany(part => part.Content.Descendants(Namespaces.W + "bookmarkStart")
            .Where(marker => !ViewBlocks.InFallback(marker))
            .Select(marker => (part.Part, Marker: marker))).ToList();
        if (bookmarks.Count > 0)
        {
            output.AppendLine();
            output.AppendLine("## Bookmarks");
            foreach (var (part, marker) in bookmarks)
            {
                output.AppendLine($"- bookmark:{marker.Attribute(Namespaces.W + "name")?.Value} " +
                    $"[{marker.Ancestors(Namespaces.W + "p").FirstOrDefault()?.Attribute(Namespaces.W14 + "paraId")?.Value}] ({part})");
                markBreak?.Invoke("Bookmarks");
            }
            markBreak?.Invoke(null);
        }

        // Index every comment/footnote/endnote reference once instead of rescanning all parts per annotation.
        Dictionary<(string Kind, string Id), List<string>>? references = null;

        foreach (var (name, part, title) in new[]
        {
            ("comment", structure.Comments, "Comments"),
            ("footnote", structure.Footnotes, "Footnotes"),
            ("endnote", structure.Endnotes, "Endnotes")
        })
        {
            var annotations = part?.Root?.Elements(Namespaces.W + name)
                .Where(e => e.Attribute(Namespaces.W + "type")?.Value is null or "normal").ToList();
            if (annotations == null || annotations.Count == 0) continue;
            references ??= IndexReferences(structure);
            output.AppendLine();
            output.AppendLine($"## {title}");
            foreach (var annotation in annotations)
            {
                var id = annotation.Attribute(Namespaces.W + "id")?.Value ?? "?";
                var referencedBy = references.TryGetValue((name, id), out var ids) ? ids : new List<string>();
                output.AppendLine($"- {name}-{id} (annotation_id: {id}; referenced by: {string.Join(", ", referencedBy)})" +
                    (name == "comment" ? $" — {annotation.Attribute(Namespaces.W + "author")?.Value}{ThreadState(structure, annotation)}" : ""));
                foreach (var paragraph in ViewBlocks.AllParagraphs(annotation))
                {
                    var paragraphId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value;
                    output.AppendLine($"  [{paragraphId}]" + (renderText != null ? $" {renderText(paragraph)}" : ""));
                }
                markBreak?.Invoke(title);
            }
            markBreak?.Invoke(null);
        }
    }

    private static string ThreadState(DocumentStructure structure, XElement comment)
    {
        var start = Engine.Revisions.CommentThreads.Start(structure, comment);
        return (start == comment ? "" : $", reply to comment-{start.Attribute(Namespaces.W + "id")?.Value}") +
               (Engine.Revisions.CommentThreads.IsResolved(structure, comment) ? ", resolved" : "");
    }

    /// <summary>Paragraph IDs (distinct, in document order) referencing each annotation, keyed by kind and ID.</summary>
    private static Dictionary<(string Kind, string Id), List<string>> IndexReferences(DocumentStructure structure)
    {
        var index = new Dictionary<(string, string), List<string>>();
        foreach (var (_, content) in structure.ContentParts())
        {
            foreach (var element in content.Descendants())
            {
                var kind = element.Name == Namespaces.W + "commentReference" ? "comment"
                    : element.Name == Namespaces.W + "footnoteReference" ? "footnote"
                    : element.Name == Namespaces.W + "endnoteReference" ? "endnote"
                    : null;
                if (kind == null || ViewBlocks.InFallback(element)) continue;

                var id = element.Attribute(Namespaces.W + "id")?.Value;
                var paragraphId = element.Ancestors(Namespaces.W + "p").FirstOrDefault()?.Attribute(Namespaces.W14 + "paraId")?.Value;
                if (id == null || paragraphId == null) continue;

                if (!index.TryGetValue((kind, id), out var ids))
                {
                    ids = new List<string>();
                    index[(kind, id)] = ids;
                }
                if (!ids.Contains(paragraphId)) ids.Add(paragraphId);
            }
        }
        return index;
    }
}
