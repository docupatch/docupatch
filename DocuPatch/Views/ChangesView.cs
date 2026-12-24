using System.Text;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Engine.Revisions;
using DocuPatch.Models;

namespace DocuPatch.Views;

/// <summary>Lists pending tracked changes, where they are, and the IDs accept_changes and reject_changes take.</summary>
public static class ChangesView
{
    private static readonly XNamespace W = Namespaces.W;
    private const int LongestText = 160;

    public static string Render(DocumentStructure structure)
    {
        var parts = structure.ContentParts().Select(p => (p.Part, Root: structure.OriginalContent.GetValueOrDefault(p.Part) ?? p.Content.Root!))
            .Concat(structure.OriginalContent.Where(p => p.Key is "styles" or "numbering").Select(p => (Part: p.Key, Root: p.Value))).ToList();
        var changes = parts.SelectMany(p => RevisionResolver.Changes(p.Root).Select(c => (p.Part, Change: c))).ToList();
        var output = new StringBuilder("# Tracked changes\n\n");
        if (changes.Count == 0) return output.AppendLine("No pending changes.").ToString();

        output.AppendLine($"{changes.Count} pending: " + string.Join(", ", changes.GroupBy(c => c.Change.Attribute(W + "author")?.Value ?? "unknown")
            .OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}")));
        output.AppendLine();
        string? place = null;
        foreach (var (part, change) in changes)
        {
            var owner = change.Ancestors().FirstOrDefault(a => a.Attribute(Namespaces.W14 + "paraId") != null);
            var here = $"[{owner?.Attribute(Namespaces.W14 + "paraId")?.Value ?? "-"}]" + (part == "document" ? "" : $" ({part})");
            if (here != place) output.AppendLine(place = here);
            var date = change.Attribute(W + "date")?.Value;
            output.Append($"  - {change.Attribute(W + "id")?.Value}: {Describe(change)}");
            output.AppendLine($" — {change.Attribute(W + "author")?.Value ?? "unknown"}{(date == null ? "" : ", " + date)}");
        }
        output.AppendLine().AppendLine("Accept or reject with {\"accept_changes\": ID}, a list of IDs, a paragraph ID, or \"all\" (optionally with \"author\").");
        return output.ToString();
    }

    private static string Describe(XElement change)
    {
        var kind = change.Name.LocalName switch
        {
            "ins" or "conflictIns" => "inserted", "del" or "conflictDel" => "deleted",
            "moveFrom" => "moved from here", "moveTo" => "moved here", var other => other
        };
        if (change.Parent?.Name == W + "trPr") return kind + " table row";
        if (change.Parent?.Name == W + "rPr" && kind != change.Name.LocalName) return kind + " paragraph";
        return change.Name.LocalName switch
        {
            "rPrChange" => $"formatting{Quote(change.Parent?.Parent?.Name == W + "r" ? change.Parent.Parent : null)}",
            "pPrChange" => "paragraph formatting", "sectPrChange" => "page setup", "numberingChange" => "numbering",
            "tblPrChange" or "tblPrExChange" or "tblGridChange" => "table formatting", "trPrChange" => "row formatting", "tcPrChange" => "cell formatting",
            "cellIns" => "inserted cell", "cellDel" => "deleted cell", "cellMerge" => "merged cell",
            _ => kind + Quote(change)
        };
    }

    private static string Quote(XElement? content)
    {
        if (content == null) return "";
        var text = string.Concat(content.Descendants().Where(e => e.Name == W + "t" || e.Name == W + "delText" || e.Name == W + "tab" || e.Name == W + "br")
            .Select(e => e.Name.LocalName is "tab" or "br" ? " " : e.Value));
        if (text.Length == 0)
            return content.Descendants(W + "drawing").Any() ? " picture" : content.Descendants().Any(e => e.Name.LocalName.EndsWith("noteReference", StringComparison.Ordinal)) ? " note" : "";
        if (text.Length > LongestText) text = text[..(char.IsHighSurrogate(text[LongestText - 1]) ? LongestText - 1 : LongestText)] + "...";
        return $" \"{text}\"";
    }
}
