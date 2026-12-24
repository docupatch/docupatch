using System.Text;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Views;

/// <summary>
/// LinksView: Shows all hyperlinks in the document.
/// Displays link text, URL, target paragraph ID, and link type.
/// Essential for auditing external references and managing document links.
/// </summary>
public class LinksView
{
    private readonly ILogger<LinksView>? _logger;

    public LinksView(ILogger<LinksView>? logger = null)
    {
        _logger = logger;
    }

    /// <summary>
    /// Renders a view of all hyperlinks in the document.
    /// </summary>
    /// <param name="structure">The document structure.</param>
    /// <param name="targetId">Optional: filter to links in a specific paragraph.</param>
    public string Render(DocumentStructure structure, string? targetId = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Hyperlinks");
        sb.AppendLine();

        var allLinks = new List<LinkInfo>();

        // Collect links from main document body
        var body = structure.Document.Root?.Element(Namespaces.W + "body");
        if (body != null)
        {
            CollectLinks(body, structure.DocumentRelationships, "document", allLinks, structure);
        }

        // Collect links from headers and footers
        foreach (var hfPart in structure.HeaderFooterParts.Values)
        {
            var partKey = $"{hfPart.PartType}:{hfPart.RId}";
            var rels = structure.PartRelationships.GetValueOrDefault(partKey);
            var displayName = hfPart.PartType == "header" ? $"Header ({hfPart.RId})" : $"Footer ({hfPart.RId})";
            if (hfPart.Content.Root != null)
                CollectLinks(hfPart.Content.Root, rels, displayName, allLinks, structure);
        }

        foreach (var (part, content) in structure.ContentParts().Where(p => p.Part is "comments" or "footnotes" or "endnotes"))
        {
            if (content.Root != null)
                CollectLinks(content.Root, structure.PartRelationships.GetValueOrDefault(part), part, allLinks, structure);
        }

        // Filter by target if specified
        if (!string.IsNullOrEmpty(targetId))
        {
            allLinks = allLinks.Where(l => l.ParagraphId == targetId).ToList();
            if (allLinks.Count == 0)
            {
                sb.AppendLine($"*No hyperlinks found in element '{targetId}'.*");
                return sb.ToString();
            }
            sb.AppendLine($"## Links in `{targetId}`");
        }

        if (allLinks.Count == 0)
        {
            sb.AppendLine("*No hyperlinks in this document.*");
            return sb.ToString();
        }

        // Group by location
        var byLocation = allLinks.GroupBy(l => l.Location).ToList();

        foreach (var group in byLocation)
        {
            if (byLocation.Count > 1 || !string.IsNullOrEmpty(targetId))
            {
                sb.AppendLine($"## {group.Key}");
                sb.AppendLine();
            }

            // Render summary table with context column
            sb.AppendLine("| Para ID | Link Text | Target | Type | Context |");
            sb.AppendLine("|---------|-----------|--------|------|---------|");

            foreach (var link in group)
            {
                var text = TruncateText(link.Text, 30);
                var target = TruncateText(link.Target, 40);
                var context = TruncateText(link.Context, 35);
                sb.AppendLine($"| `{link.ParagraphId}` | {EscapeMarkdown(text)} | {EscapeMarkdown(target)} | {link.Type} | {EscapeMarkdown(context)} |");
            }

            sb.AppendLine();
        }

        // Stats
        var externalCount = allLinks.Count(l => l.Type == "External");
        var internalCount = allLinks.Count(l => l.Type == "Bookmark");
        var mailtoCount = allLinks.Count(l => l.Type == "Email");
        
        sb.AppendLine("---");
        sb.AppendLine($"**Total:** {allLinks.Count} links");
        if (externalCount > 0) sb.AppendLine($"  - {externalCount} external URLs");
        if (internalCount > 0) sb.AppendLine($"  - {internalCount} internal bookmarks");
        if (mailtoCount > 0) sb.AppendLine($"  - {mailtoCount} email links");

        return sb.ToString();
    }

    /// <summary>
    /// Collects all hyperlinks from an XML element tree: w:hyperlink elements and HYPERLINK fields
    /// (complex or simple), paragraph by paragraph and never from mc:Fallback copies.
    /// </summary>
    private void CollectLinks(XElement root, XDocument? relationships, string location, List<LinkInfo> links,
        DocumentStructure structure)
    {
        foreach (var paragraph in ViewBlocks.AllParagraphs(root))
        {
            var pieces = ViewText.GetPieces(paragraph, structure);
            for (var i = 0; i < pieces.Count; i++)
            {
                if (pieces[i].Kind != PieceKind.Link) continue;
                links.Add(ParseHyperlink(paragraph, pieces, i, relationships, location));
            }
        }
    }

    /// <summary>
    /// Builds LinkInfo for the link piece at <paramref name="index"/> of a paragraph.
    /// </summary>
    private LinkInfo ParseHyperlink(XElement paragraph, List<TextPiece> pieces, int index,
        XDocument? relationships, string location)
    {
        var piece = pieces[index];
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? "unknown";

        // Full visible link text (all runs, nested formatting, field results)
        var text = piece.Text.Length > 0 ? ViewText.SingleLine(piece.Text) : "(no text)";

        // Get paragraph context (surrounding text)
        var context = GetParagraphContext(pieces, index);

        if (piece.Element == null)
        {
            // HYPERLINK field: target parsed from the field instruction
            var fieldTarget = piece.Target ?? "(invalid)";
            return new LinkInfo
            {
                ParagraphId = paraId,
                Text = text,
                Target = fieldTarget,
                Type = piece.Target == null ? "Invalid" : ClassifyLinkType(fieldTarget),
                Location = location,
                Context = context
            };
        }

        var hyperlink = piece.Element;

        // Determine link type and target
        string target;
        string type;

        // Check for external link via r:id
        var rId = hyperlink.Attribute(Namespaces.R + "id")?.Value;
        if (!string.IsNullOrEmpty(rId) && relationships != null)
        {
            target = ResolveRelationship(relationships, rId);
            type = ClassifyLinkType(target);
        }
        // Check for internal bookmark anchor
        else
        {
            var anchor = hyperlink.Attribute(Namespaces.W + "anchor")?.Value;
            if (!string.IsNullOrEmpty(anchor))
            {
                target = $"#{anchor}";
                type = "Bookmark";
            }
            else
            {
                // No valid target
                target = "(invalid)";
                type = "Invalid";
            }
        }

        return new LinkInfo
        {
            ParagraphId = paraId,
            Text = text,
            Target = target,
            Type = type,
            Location = location,
            Context = context
        };
    }

    /// <summary>
    /// Gets the paragraph context showing text before and after the hyperlink.
    /// Returns format like "text before [LINK] text after" to help users understand placement.
    /// </summary>
    private string GetParagraphContext(List<TextPiece> pieces, int linkIndex)
    {
        static string TextOf(IEnumerable<TextPiece> range) => ViewText.SingleLine(string.Concat(range
            .Where(p => p.Kind is PieceKind.Text or PieceKind.Link)
            .Select(p => p.Text)));

        var before = TextOf(pieces.Take(linkIndex)).Trim();
        var after = TextOf(pieces.Skip(linkIndex + 1)).Trim();

        // If there's no surrounding text, indicate it's a standalone link
        if (string.IsNullOrEmpty(before) && string.IsNullOrEmpty(after))
            return "(link only)";

        // Build context string
        var context = new StringBuilder();
        if (!string.IsNullOrEmpty(before))
        {
            // Show last ~15 chars of before text
            if (before.Length > 15)
                context.Append("..." + before.Substring(before.Length - 15));
            else
                context.Append(before);
            context.Append(' ');
        }
        context.Append("[LINK]");
        if (!string.IsNullOrEmpty(after))
        {
            context.Append(' ');
            // Show first ~15 chars of after text
            if (after.Length > 15)
                context.Append(after.Substring(0, 15) + "...");
            else
                context.Append(after);
        }

        return context.ToString();
    }

    /// <summary>
    /// Resolves a relationship ID to its target URL.
    /// </summary>
    private string ResolveRelationship(XDocument relationships, string rId)
    {
        var ns = XNamespace.Get("http://schemas.openxmlformats.org/package/2006/relationships");
        
        var rel = relationships.Root?
            .Elements(ns + "Relationship")
            .FirstOrDefault(r => r.Attribute("Id")?.Value == rId);

        return rel?.Attribute("Target")?.Value ?? $"(unresolved: {rId})";
    }

    /// <summary>
    /// Classifies the type of link based on target URL.
    /// </summary>
    private string ClassifyLinkType(string target)
    {
        if (target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            return "Email";
        if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return "External";
        if (target.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            return "File";
        if (target.StartsWith("#"))
            return "Bookmark";
        if (target.Contains("(unresolved"))
            return "Invalid";
        
        return "Other";
    }

    /// <summary>
    /// Truncates text to a maximum length with ellipsis.
    /// </summary>
    private string TruncateText(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (text.Length <= maxLength) return text;
        return text.Substring(0, maxLength - 3) + "...";
    }

    /// <summary>
    /// Escapes markdown special characters in text.
    /// </summary>
    private string EscapeMarkdown(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        return text
            .Replace("|", "\\|")
            .Replace("[", "\\[")
            .Replace("]", "\\]")
            .Replace("*", "\\*")
            .Replace("_", "\\_");
    }

    /// <summary>
    /// Represents a hyperlink found in the document.
    /// </summary>
    private class LinkInfo
    {
        public string ParagraphId { get; set; } = "";
        public string Text { get; set; } = "";
        public string Target { get; set; } = "";
        public string Type { get; set; } = "";
        public string Location { get; set; } = "";
        /// <summary>
        /// Shows surrounding paragraph text to help users understand the hyperlink's context.
        /// Format: "...text before [LINK] text after..."
        /// </summary>
        public string Context { get; set; } = "";
    }
}
