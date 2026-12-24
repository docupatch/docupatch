using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Exceptions;
using DocuPatch.Models;

namespace DocuPatch.Engine.Revisions;

/// <summary>Runs accept_changes and reject_changes on a loaded document's pending changes.</summary>
public sealed class RevisionResolution
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XName ParaId = Namespaces.W14 + "paraId";
    private readonly DocumentStructure _structure;
    private readonly Dictionary<string, HashSet<string>> _usedBefore;

    /// <summary>Puts the parts as they are on disk, pending changes included, back into the structure.</summary>
    public RevisionResolution(DocumentStructure structure)
    {
        _structure = structure;
        foreach (var (part, content) in Parts())
            if (structure.OriginalContent.TryGetValue(part, out var original)) content.Root!.ReplaceWith(new XElement(original));
        _usedBefore = structure.ContentParts().ToDictionary(p => p.Part, p => UsedRelationships(p.Content));
        _commentsBefore = References("commentReference");
        _notesBefore = new() { ["footnote"] = References("footnoteReference"), ["endnote"] = References("endnoteReference") };
    }

    private readonly HashSet<string> _commentsBefore;
    private readonly Dictionary<string, HashSet<string>> _notesBefore;

    private IEnumerable<(string Part, XDocument Content)> Parts()
    {
        foreach (var part in _structure.ContentParts()) yield return part;
        if (_structure.Styles?.Root != null) yield return ("styles", _structure.Styles);
        if (_structure.Numbering?.Root != null) yield return ("numbering", _structure.Numbering);
    }

    /// <summary>Resolves the changes one command selects. Returns how many.</summary>
    public int Resolve(bool accept, object? selection, string? author)
    {
        var (all, ids, places) = Selection(selection);
        var changes = Parts().SelectMany(p => RevisionResolver.Changes(p.Content.Root!)).ToList();

        foreach (var id in ids)
        {
            var count = changes.Count(c => c.Attribute(W + "id")?.Value == id);
            if (count == 0) throw new InvalidCommandException($"No pending change has ID {id}", "Use explore with view=\"changes\" to list them.");
            if (count > 1) throw new InvalidCommandException($"{count} pending changes share ID {id}, so it does not say which one is meant",
                "Give the paragraph ID instead, or \"all\" with an author.");
        }
        foreach (var place in places)
            if (!Parts().Any(p => p.Content.Descendants().Any(e => e.Attribute(ParaId)?.Value == place)))
                throw new InvalidCommandException($"No paragraph or table row has ID {place}", "Use explore with view=\"changes\" to list pending changes and where they are.");

        bool ByAuthor(XElement change) => author == null || string.Equals(change.Attribute(W + "author")?.Value, author, StringComparison.OrdinalIgnoreCase);
        var chosen = changes.Where(c => ByAuthor(c) && (all || ids.Contains(c.Attribute(W + "id")?.Value ?? "") ||
            places.Count > 0 && c.Ancestors().Any(a => places.Contains(a.Attribute(ParaId)?.Value ?? "")))).ToHashSet();
        AddOtherHalfOfMoves(chosen);
        AddContentOfWholeBlocks(chosen);
        if (chosen.Count == 0)
            throw new InvalidCommandException(author == null ? "There are no pending changes to resolve there" : $"There are no pending changes by '{author}' to resolve there",
                "Use explore with view=\"changes\" to list pending changes and their authors.");

        var everything = chosen.Count == changes.Count;
        foreach (var (part, content) in Parts().ToList())
        {
            var resolved = RevisionResolver.Resolve(content.Root!, accept, everything ? null : chosen.Contains);
            if (resolved > 0) _structure.DirtyParts.Add(part);
        }
        return chosen.Count;
    }

    /// <summary>
    /// Removes what the resolved text took with it: half-ranges, comments and notes that lost their last
    /// reference, and links and pictures no longer used.
    /// </summary>
    public void CleanUp(Func<(string ParaId, string TextId)> newIds)
    {
        foreach (var (part, content) in _structure.ContentParts())
        {
            foreach (var kind in new[] { "bookmark", "commentRange" })
            {
                string? Id(XElement e) => e.Attribute(W + "id")?.Value;
                var starts = content.Descendants(W + (kind + "Start")).ToList();
                var ends = content.Descendants(W + (kind + "End")).ToList();
                var paired = starts.Select(Id).Intersect(ends.Select(Id)).ToHashSet();
                foreach (var half in starts.Concat(ends).Where(e => !paired.Contains(Id(e))))
                    if (_structure.DirtyParts.Contains(part)) half.Remove();
            }
            foreach (var element in content.Descendants().Where(e => (e.Name == W + "p" || e.Name == W + "tr") && e.Attribute(ParaId) == null).ToList())
            {
                var (paraId, textId) = newIds();
                element.SetAttributeValue(ParaId, paraId);
                element.SetAttributeValue(Namespaces.W14 + "textId", textId);
            }
        }

        foreach (var (kind, root) in new[] { ("footnote", _structure.Footnotes?.Root), ("endnote", _structure.Endnotes?.Root) })
        {
            var gone = _notesBefore[kind].Except(References(kind + "Reference")).ToHashSet();
            var notes = root?.Elements(W + kind).Where(e => gone.Contains(e.Attribute(W + "id")?.Value ?? "")).ToList() ?? [];
            if (notes.Count == 0) continue;
            notes.Remove();
            _structure.DirtyParts.Add(kind + "s");
        }

        var lostComments = _commentsBefore.Except(References("commentReference")).ToHashSet(StringComparer.Ordinal);
        CommentThreads.Remove(_structure, lostComments);
        foreach (var (_, content) in _structure.ContentParts())
            content.Descendants().Where(e => (e.Name == W + "commentRangeStart" || e.Name == W + "commentRangeEnd") &&
                lostComments.Contains(e.Attribute(W + "id")?.Value ?? "")).ToList().ForEach(e => e.Remove());

        foreach (var (part, content) in _structure.ContentParts())
        {
            var unused = _usedBefore.GetValueOrDefault(part)?.Except(UsedRelationships(content)).ToList();
            if (unused is not { Count: > 0 }) continue;
            if (!_structure.DeletedRelationships.TryGetValue(part, out var deleted)) _structure.DeletedRelationships[part] = deleted = [];
            deleted.UnionWith(unused);
        }
    }

    private HashSet<string> References(string name) => _structure.ContentParts()
        .SelectMany(p => p.Content.Descendants(W + name)).Select(e => e.Attribute(W + "id")?.Value).OfType<string>().ToHashSet(StringComparer.Ordinal);

    private static HashSet<string> UsedRelationships(XDocument content) =>
        content.Descendants().Attributes().Where(a => a.Name.Namespace == Namespaces.R).Select(a => a.Value).ToHashSet(StringComparer.Ordinal);

    /// <summary>Accepting only where text moved to, or only where it moved from, would duplicate or lose it.</summary>
    private void AddOtherHalfOfMoves(HashSet<XElement> chosen)
    {
        var moves = new List<(string Name, XElement Change)>();
        foreach (var (_, content) in _structure.ContentParts())
        {
            foreach (var kind in new[] { "moveFrom", "moveTo" })
            {
                var open = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var element in content.Descendants())
                {
                    var id = element.Attribute(W + "id")?.Value ?? "";
                    if (element.Name == W + (kind + "RangeStart")) open[id] = element.Attribute(W + "name")?.Value ?? id;
                    else if (element.Name == W + (kind + "RangeEnd")) open.Remove(id);
                    else if (element.Name == W + kind) moves.AddRange(open.Values.Select(name => (name, element)));
                }
            }
        }
        var names = moves.Where(m => chosen.Contains(m.Change)).Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        chosen.UnionWith(moves.Where(m => names.Contains(m.Name)).Select(m => m.Change));
    }

    /// <summary>
    /// An added or deleted paragraph or row is one change to a reader but several records. Choosing the paragraph or
    /// row takes its text along, when all of that text was added or deleted by the same person.
    /// </summary>
    private static void AddContentOfWholeBlocks(HashSet<XElement> chosen)
    {
        foreach (var mark in chosen.Where(c => c.Name.LocalName is "ins" or "del" && c.Parent?.Name.LocalName is "rPr" or "trPr").ToList())
        {
            if (mark.Ancestors().FirstOrDefault(a => a.Name == W + "p" || a.Name == W + "tr") is not { } block) continue;
            var author = mark.Attribute(W + "author")?.Value;
            var inside = RevisionResolver.Changes(block).ToList();
            var own = inside.Where(c => c.Name == mark.Name && c.Attribute(W + "author")?.Value == author).ToHashSet();
            var formatting = inside.Where(c => c.Name == W + "pPrChange" && c.Attribute(W + "author")?.Value == author && mark.Name == W + "ins").ToList();
            if (inside.Count == own.Count + formatting.Count && block.Descendants(W + "r").All(r => r.Ancestors(mark.Name).Any(own.Contains))) chosen.UnionWith(own.Concat(formatting));
        }
    }

    private static (bool All, HashSet<string> Ids, HashSet<string> Places) Selection(object? selection)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var places = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var all = false;
        void Read(JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Number when value.TryGetInt32(out var id): ids.Add(id.ToString(CultureInfo.InvariantCulture)); return;
                case JsonValueKind.String when string.Equals(value.GetString(), "all", StringComparison.OrdinalIgnoreCase): all = true; return;
                case JsonValueKind.String when value.GetString() is { Length: 8 } id: places.Add(id); return;
                case JsonValueKind.Array when value.GetArrayLength() > 0: foreach (var item in value.EnumerateArray()) Read(item); return;
            }
            throw new InvalidCommandException("Say which changes: \"all\", a change ID (a number), a paragraph or row ID, or a list of IDs",
                "Use explore with view=\"changes\" to list pending changes.");
        }
        Read(selection is JsonElement element ? element : JsonSerializer.SerializeToElement(selection));
        return (all, ids, places);
    }
}
