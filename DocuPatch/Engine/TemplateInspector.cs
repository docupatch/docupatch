using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using DocuPatch.Exceptions;

namespace DocuPatch.Engine;

/// <summary>
/// Read-only inspection of a Word template's <c>{{placeholders}}</c>: which fields it needs, a JSON Schema
/// for the data object <see cref="TemplateFiller"/> accepts, and sample data that fills it.
///
/// Uses the filler's own rules (same placeholder grammar, same parts: body, headers, footers, footnotes,
/// endnotes, comments; runs split by Word are joined; malformed/unclosed/stray braces are errors; templates
/// with tracked changes or Track Changes on are refused). No new syntax, no conditional sections.
/// Placeholders whose paths conflict (<c>{{client}}</c> together with <c>{{client.name}}</c>, in either order)
/// are a TEMPLATE_SYNTAX_ERROR: a name cannot be both a value and an object.
///
/// Lists: a name's data type is only decided by the data at fill time. Without data, a dotted name that
/// appears ONLY in table rows (<c>{{items.qty}}</c>) is inferred to be a field of a list (<c>items</c>), the
/// prototype-row convention. A name that appears anywhere outside a table (<c>{{client.name}}</c>) makes its
/// object a plain object. Every inferred list is flagged, and its schema accepts either an array of items
/// or a single object (anyOf), because layout tables look the same as repeating rows; the example uses one
/// item. Passing the real fill data overrides inference: where the data has an array the name is a list,
/// where it has an object or value it is not.
/// </summary>
public static class TemplateInspector
{
    private const char Barrier = '￼';
    private const int MaxReportedProblems = 50;

    private static readonly Regex Placeholder = new(
        @"\{\{ *(?<name>[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*) *\}\}",
        RegexOptions.CultureInvariant);

    private static readonly XNamespace W = Namespaces.W;

    private static readonly HashSet<string> RevisionNames = new(StringComparer.Ordinal)
    {
        "ins", "del", "moveFrom", "moveTo", "conflictIns", "conflictDel", "pPrChange", "rPrChange",
        "sectPrChange", "tblPrChange", "tblGridChange", "trPrChange", "tcPrChange", "numberingChange",
        "cellIns", "cellDel", "cellMerge", "customXmlInsRangeStart", "customXmlInsRangeEnd",
        "customXmlDelRangeStart", "customXmlDelRangeEnd", "customXmlMoveFromRangeStart",
        "customXmlMoveFromRangeEnd", "customXmlMoveToRangeStart", "customXmlMoveToRangeEnd"
    };

    /// <summary>Inspects the template at <paramref name="source"/> (path to .docx/.dotx) and returns JSON {fields, schema, example}.</summary>
    public static string Inspect(string source) => Inspect(source, null);

    /// <summary>
    /// As <see cref="Inspect(string)"/>; when <paramref name="dataJson"/> (the actual fill data, a JSON object)
    /// is given, its arrays/objects decide which names are lists instead of the table-row inference.
    /// </summary>
    public static string Inspect(string source, string? dataJson)
    {
        if (string.IsNullOrWhiteSpace(source))
            throw new DocuPatchException("The template path is required", "INVALID_COMMAND", "Give the path of a .docx/.dotx template.");

        var path = Path.GetFullPath(source);
        if (!File.Exists(path)) throw new DocumentNotFoundException(path);

        JsonElement? data = null;
        JsonDocument? dataDocument = null;
        if (dataJson != null)
        {
            try
            {
                dataDocument = JsonDocument.Parse(dataJson);
            }
            catch (JsonException ex)
            {
                throw new DocuPatchException($"Data is not valid JSON: {ex.Message}", "INVALID_TEMPLATE_DATA",
                    "Fix the JSON (no comments or trailing commas).");
            }

            if (dataDocument.RootElement.ValueKind != JsonValueKind.Object)
            {
                dataDocument.Dispose();
                throw new DocuPatchException("Template data must be a JSON object", "INVALID_TEMPLATE_DATA",
                    "Give an object whose keys are the placeholder names, e.g. {\"client\": {\"name\": \"...\"}}.");
            }

            data = dataDocument.RootElement;
        }

        try
        {
            var occurrences = ReadOccurrences(path);
            return Build(occurrences, data);
        }
        finally
        {
            dataDocument?.Dispose();
        }
    }

    #region Reading the template

    /// <summary>One placeholder in the template; <paramref name="Fallback"/> marks the copy Word keeps for older versions (mc:Fallback), which is filled but not counted.</summary>
    private sealed record Occurrence(string Name, string[] Segments, string Part, XElement? Row, bool Fallback);

    private static List<Occurrence> ReadOccurrences(string path)
    {
        byte[] bytes;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var buffer = new MemoryStream())
        {
            stream.CopyTo(buffer);
            bytes = buffer.ToArray();
        }

        try
        {
            using var memory = new MemoryStream(bytes);
            using var archive = new ZipArchive(memory, ZipArchiveMode.Read);
            PackageXml.RequireWithinLimits(archive);
            PackageXml.RequireMainPart(archive, "Template package");

            RequireEditable(path, archive);

            var parts = DocumentIdRepairer.GetContentPartNames(archive)
                .Select(name => (Name: name, Document: LoadXml(PackageXml.FindEntry(archive, name)!)))
                .ToList();
            var root = parts[0].Document.Root;
            if (root?.Name != W + "document" || root.Element(W + "body") == null)
            {
                throw new UnsupportedDocumentException(
                    "The main document part has no w:document/w:body content in the expected WordprocessingML namespace",
                    "UNSUPPORTED_FORMAT",
                    "Open the template in Word and save it as a Word Document (*.docx), then retry.");
            }

            var found = new List<Occurrence>();
            var problems = new List<string>();
            var problemSet = new HashSet<string>(StringComparer.Ordinal);

            foreach (var (name, document) in parts)
            {
                var label = Label(name, document);
                foreach (var paragraph in document.Descendants(W + "p"))
                {
                    var text = ReadText(paragraph);
                    if (!text.Contains("{{", StringComparison.Ordinal) && !text.Contains("}}", StringComparison.Ordinal))
                        continue;

                    var location = $"{label}, paragraph \"{Snippet(text, 0, 60)}\"";
                    var matches = FindPlaceholders(text, location, problems, problemSet);
                    var row = paragraph.Ancestors(W + "tr").FirstOrDefault();
                    var fallback = paragraph.Ancestors(Namespaces.Mc + "Fallback").Any();
                    foreach (var match in matches)
                    {
                        var placeholder = match.Groups["name"].Value;
                        found.Add(new Occurrence(placeholder, placeholder.Split('.'), label, row, fallback));
                    }
                }
            }

            FindPathConflicts(found, problems, problemSet);

            if (problems.Count > 0)
            {
                var builder = new StringBuilder();
                builder.Append("Template inspection stopped: ")
                    .Append(problems.Count)
                    .Append(problems.Count == 1 ? " problem" : " problems")
                    .Append('.');
                foreach (var problem in problems.Take(MaxReportedProblems)) builder.Append("\n- ").Append(problem);
                if (problems.Count > MaxReportedProblems)
                    builder.Append($"\n- ... and {problems.Count - MaxReportedProblems} more");

                throw new DocuPatchException(builder.ToString(), "TEMPLATE_SYNTAX_ERROR",
                    "Fix the placeholder text in the template: names are letters, digits and underscores, joined by dots, e.g. {{client.name}}. A name cannot be both a value and an object (use {{client.name}} everywhere, not {{client}} as well).",
                    new Dictionary<string, object> { ["problems"] = problems.ToList() });
            }

            if (found.Count == 0)
            {
                throw new DocuPatchException(
                    "The template has no {{placeholders}}, so there is nothing to fill",
                    "NO_PLACEHOLDERS",
                    "Check that this is the intended template; placeholders look like {{client.name}}.");
            }

            return found;
        }
        catch (DocuPatchException)
        {
            throw;
        }
        catch (InvalidDataException ex)
        {
            throw new DocumentCorruptionException("Template is not a valid DOCX ZIP package", ex);
        }
        catch (XmlException ex)
        {
            throw new DocumentCorruptionException("Template contains invalid XML", ex);
        }
    }

    /// <summary>
    /// A name that is a whole-path prefix of another (<c>client</c> and <c>client.name</c>) is used as a value
    /// and as an object at once; the order in the document does not matter. Reported once per pair.
    /// </summary>
    private static void FindPathConflicts(List<Occurrence> found, List<string> problems, HashSet<string> seen)
    {
        var names = found.Select(o => o.Name).Distinct(StringComparer.Ordinal).ToList();
        var nameSet = new HashSet<string>(names, StringComparer.Ordinal);
        foreach (var name in names)
        {
            var segments = name.Split('.');
            for (var length = 1; length < segments.Length; length++)
            {
                var prefix = string.Join(".", segments[..length]);
                if (!nameSet.Contains(prefix)) continue;

                var line = $"syntax: conflicting placeholders \"{{{{{prefix}}}}}\" and \"{{{{{name}}}}}\": \"{prefix}\" is used both as a single value and as an object with fields";
                if (seen.Add(line)) problems.Add(line);
            }
        }
    }

    /// <summary>Same refusal as the fill preflight: tracked revisions or Track Changes on.</summary>
    private static void RequireEditable(string path, ZipArchive archive)
    {
        var trackChanges = false;
        var revisions = false;
        foreach (var entry in archive.Entries.Where(e =>
                     e.FullName.StartsWith("word/", StringComparison.OrdinalIgnoreCase) &&
                     e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)))
        {
            var document = LoadXml(entry);
            if (entry.FullName.Equals("word/settings.xml", StringComparison.OrdinalIgnoreCase))
            {
                var element = document.Descendants(W + "trackRevisions").FirstOrDefault();
                if (element != null)
                {
                    var value = element.Attribute(W + "val")?.Value;
                    trackChanges = value == null ||
                                   (!value.Equals("false", StringComparison.OrdinalIgnoreCase) && value != "0" &&
                                    !value.Equals("off", StringComparison.OrdinalIgnoreCase) &&
                                    !value.Equals("no", StringComparison.OrdinalIgnoreCase));
                }
            }

            if (document.Descendants().Any(e => e.Name.Namespace == W && RevisionNames.Contains(e.Name.LocalName)))
                revisions = true;
        }

        if (revisions)
        {
            throw new UnsupportedDocumentException(
                $"Document '{path}' contains tracked revisions and is available only in read-only mode.",
                "TRACKED_CHANGES_PRESENT",
                "Use explore to inspect the current/final view, or accept/reject all changes in Word before editing.");
        }

        if (trackChanges)
        {
            throw new UnsupportedDocumentException(
                $"Document '{path}' has Track Changes enabled and is available only in read-only mode.",
                "TRACK_CHANGES_ENABLED",
                "Use explore to inspect it, or disable Track Changes in Word before editing.");
        }
    }

    private static string Label(string name, XDocument document) => (document.Root?.Name.LocalName) switch
    {
        "document" => "body",
        "hdr" => $"header ({name})",
        "ftr" => $"footer ({name})",
        "footnotes" => $"footnotes ({name})",
        "endnotes" => $"endnotes ({name})",
        "comments" => $"comments ({name})",
        _ => name
    };

    /// <summary>The paragraph's own runs joined; non-text run content is a barrier so a placeholder never spans it.</summary>
    private static string ReadText(XElement paragraph)
    {
        var builder = new StringBuilder();
        foreach (var run in paragraph.Descendants(W + "r")
                     .Where(r => r.Ancestors(W + "p").FirstOrDefault() == paragraph))
        {
            foreach (var child in run.Elements())
            {
                if (child.Name == W + "t") builder.Append(child.Value);
                else if (child.Name == W + "rPr" || child.Name == W + "lastRenderedPageBreak") { }
                else builder.Append(Barrier);
            }
        }

        return builder.ToString();
    }

    private static List<Match> FindPlaceholders(string text, string location, List<string> problems, HashSet<string> seen)
    {
        void Add(string problem)
        {
            var line = $"syntax: {problem}";
            if (seen.Add(line)) problems.Add(line);
        }

        var matches = Placeholder.Matches(text).ToList();
        var covered = new bool[text.Length];
        foreach (var match in matches)
            for (var i = match.Index; i < match.Index + match.Length; i++) covered[i] = true;

        for (var i = 0; i < text.Length - 1; i++)
        {
            if (covered[i]) continue;

            if (text[i] == '{' && text[i + 1] == '{')
            {
                var close = text.IndexOf("}}", i + 2, StringComparison.Ordinal);
                if (close < 0)
                {
                    Add($"unclosed placeholder \"{Snippet(text, i, 40)}\" ({location})");
                    break;
                }

                Add($"malformed placeholder \"{Snippet(text, i, close + 2 - i)}\" ({location})");
                for (var j = i; j < close + 2; j++) covered[j] = true;
                i = close + 1;
            }
            else if (text[i] == '}' && text[i + 1] == '}')
            {
                var from = Math.Max(0, i - 30);
                Add($"stray \"}}}}\" without an opening \"{{{{\" in \"{Snippet(text, from, Math.Min(text.Length, i + 2) - from)}\" ({location})");
                i++;
            }
        }

        return matches;
    }

    private static string Snippet(string text, int start, int length)
    {
        start = Math.Clamp(start, 0, text.Length);
        length = Math.Clamp(length, 0, text.Length - start);
        var snippet = text.Substring(start, length).Replace(Barrier, ' ');
        if (snippet.Length > 60) snippet = snippet[..57] + "...";
        return snippet;
    }

    private static XDocument LoadXml(ZipArchiveEntry entry)
    {
        return PackageXml.Load(entry, LoadOptions.PreserveWhitespace);
    }

    #endregion

    #region Shape inference

    private enum Kind { Leaf, Object, Array }

    private sealed class Node
    {
        public Kind Kind;
        public readonly List<KeyValuePair<string, Node>> Kids = new();
        public Node? Item; // for arrays: Leaf or Object
        public string? Description;
        public bool Inferred; // arrays only: decided from table-row use, not from data

        public Node(Kind kind) { Kind = kind; }

        public Node? Get(string key) => Kids.FirstOrDefault(k => k.Key == key).Value;
        public void Set(string key, Node node)
        {
            var index = Kids.FindIndex(k => k.Key == key);
            if (index >= 0) Kids[index] = new KeyValuePair<string, Node>(key, node);
            else Kids.Add(new KeyValuePair<string, Node>(key, node));
        }
    }

    private sealed class Assignment
    {
        public int CollectionLength; // 0 = not in a list; == segments.Length means list of plain values
        public bool Inferred;        // true when decided from table-row use alone (not from data)
    }

    private enum DataShape { Unknown, NotList, List }

    private static (DataShape Shape, int Length) ShapeInData(JsonElement data, string[] segments)
    {
        var current = data;
        for (var i = 0; i < segments.Length; i++)
        {
            if (current.ValueKind == JsonValueKind.Array) return (DataShape.List, i);
            if (current.ValueKind != JsonValueKind.Object) return (DataShape.NotList, 0);
            if (!current.TryGetProperty(segments[i], out var next)) return (DataShape.Unknown, 0);
            current = next;
        }

        return current.ValueKind switch
        {
            JsonValueKind.Array => (DataShape.List, segments.Length),
            JsonValueKind.Null => (DataShape.Unknown, 0),
            _ => (DataShape.NotList, 0)
        };
    }

    private static bool StartsWith(string[] segments, string[] prefix, int count) =>
        segments.Length >= count && Enumerable.Range(0, count).All(i => segments[i] == prefix[i]);

    private static string Build(List<Occurrence> occurrences, JsonElement? data)
    {
        var order = new List<string>();
        var byName = new Dictionary<string, List<Occurrence>>(StringComparer.Ordinal);
        foreach (var occurrence in occurrences)
        {
            if (!byName.TryGetValue(occurrence.Name, out var list))
            {
                byName[occurrence.Name] = list = new List<Occurrence>();
                order.Add(occurrence.Name);
            }

            list.Add(occurrence);
        }

        var notes = new List<string>();
        var bodyNames = order.Where(n => byName[n].Any(o => o.Row == null)).ToList();
        var rowOnly = order.Where(n => byName[n].All(o => o.Row != null)).ToHashSet(StringComparer.Ordinal);

        // A prefix used by a name outside any table is an object, never a list.
        bool BodyObjectPrefix(string[] prefix) =>
            bodyNames.Any(b => { var s = byName[b][0].Segments; return s.Length > prefix.Length && StartsWith(s, prefix, prefix.Length); });

        var assignments = new Dictionary<string, Assignment>(StringComparer.Ordinal);
        var conflictNotes = new HashSet<string>(StringComparer.Ordinal);

        // The rows that hold row-only names. Nested rows come first (innermost first, otherwise in document
        // order), so a row knows the lists of the tables inside it before it decides on its own list.
        var rows = new List<(XElement Row, List<string> Names)>();
        foreach (var occurrence in occurrences.Where(o => o.Row != null && rowOnly.Contains(o.Name)))
        {
            var entry = rows.FirstOrDefault(r => ReferenceEquals(r.Row, occurrence.Row));
            if (entry.Row == null)
            {
                entry = (occurrence.Row!, new List<string>());
                rows.Add(entry);
            }

            if (!entry.Names.Contains(occurrence.Name)) entry.Names.Add(occurrence.Name);
        }

        rows = rows.OrderByDescending(r => r.Row.Ancestors(W + "tr").Count()).ToList();

        // Prefixes already known to be plain objects, so no later row turns them into lists.
        var objects = new HashSet<string>(StringComparer.Ordinal);

        string? ListOf(string name) => assignments.TryGetValue(name, out var a) && a.CollectionLength > 0
            ? string.Join(".", byName[name][0].Segments[..a.CollectionLength])
            : null;

        void Assign(string name, int collectionLength, bool inferred)
        {
            assignments[name] = new Assignment { CollectionLength = collectionLength, Inferred = inferred };
            var segments = byName[name][0].Segments;
            if (collectionLength == 0)
                for (var i = 1; i < segments.Length; i++) objects.Add(string.Join(".", segments[..i]));
        }

        // An inferred list becomes a plain object everywhere; a list the data decided cannot be changed.
        bool Demote(string list)
        {
            var members = assignments.Keys.Where(n => ListOf(n) == list).ToList();
            if (members.Any(n => !assignments[n].Inferred)) return false;
            foreach (var member in members) Assign(member, 0, inferred: false);
            return true;
        }

        // One list per row (the filler allows only one), and none in a row whose nested tables repeat over
        // another list (the filler does not support lists inside a repeated row). Every row's choice keeps
        // earlier rows' choices fillable, so the example always fills the template.
        foreach (var (row, names) in rows)
        {
            var lists = assignments.Keys.Select(ListOf).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var nested = rows.Where(r => r.Row != row && r.Row.Ancestors(W + "tr").Contains(row))
                .SelectMany(r => r.Names).Select(ListOf).OfType<string>().Distinct().ToList();

            // What each new name would be on its own: a list from the data, a member of a list an earlier
            // row uses, a field of a new list (the prototype-row convention), or a plain value.
            var fromData = new Dictionary<string, string>(StringComparer.Ordinal);
            var candidates = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var name in names.Where(n => !assignments.ContainsKey(n)))
            {
                var segments = byName[name][0].Segments;
                var (shape, length) = data is { } d ? ShapeInData(d, segments) : (DataShape.Unknown, 0);
                if (shape == DataShape.List) fromData[name] = string.Join(".", segments[..length]);
                else if (shape == DataShape.NotList) Assign(name, 0, inferred: false);
                else if (lists.FirstOrDefault(l => segments.Length > l.Split('.').Length &&
                                                   StartsWith(segments, l.Split('.'), l.Split('.').Length)) is { } existing)
                    candidates[name] = existing;
                else if (segments.Length >= 2 && !BodyObjectPrefix(segments[..^1]) &&
                         !objects.Contains(string.Join(".", segments[..^1])))
                    candidates[name] = string.Join(".", segments[..^1]);
                else Assign(name, 0, inferred: false);
            }

            // items.name beside items.price.amount is one list of items whose price is an object, not two
            // lists: the shorter list wins, whatever order the fields come in.
            var rowCandidates = candidates.Values.Concat(fromData.Values).Concat(names.Select(ListOf).OfType<string>()).ToList();
            foreach (var (name, candidate) in candidates.ToList())
                candidates[name] = rowCandidates.Where(l => candidate.StartsWith(l + ".", StringComparison.Ordinal)).MinBy(l => l.Length) ?? candidate;

            // The row's list: what the data says, else a list this row already shares with an earlier row,
            // else a new one.
            var rowList = fromData.Values.FirstOrDefault()
                          ?? names.Select(n => ListOf(n) ?? (candidates.TryGetValue(n, out var c) ? c : null))
                              .FirstOrDefault(l => l != null && lists.Contains(l))
                          ?? candidates.Values.FirstOrDefault();

            string? blocked = null; // the row's list, refused because a nested table repeats over another list
            if (rowList != null && nested.FirstOrDefault(l => l != rowList) is { } inner)
            {
                if (fromData.ContainsValue(rowList))
                {
                    conflictNotes.Add($"'{rowList}' is a list in the data, but its table row contains a table that repeats over '{inner}'; a list inside a repeated row is not supported, so the fill will fail.");
                }
                else
                {
                    conflictNotes.Add($"A table row uses '{rowList}' and contains a table that repeats over '{inner}'; a list inside a repeated row is not supported, so '{rowList}' is treated as a plain object.");
                    blocked = rowList;
                    rowList = null;
                }
            }

            foreach (var name in names)
            {
                if (ListOf(name) is { } list)
                {
                    if (list == rowList) continue;
                    if (!Demote(list))
                        conflictNotes.Add($"'{list}' is a list in the data, but a table row uses it next to another list; a repeating row can use only one list, so the fill will fail.");
                    else if (list != blocked)
                        conflictNotes.Add($"'{list}' is treated as a plain object: a table row uses it next to {(rowList == null ? "a table that repeats over another list" : $"the list '{rowList}'")}, and a repeating row can use only one list.");
                    continue;
                }

                if (fromData.TryGetValue(name, out var dataList))
                {
                    if (dataList == rowList) Assign(name, dataList.Split('.').Length, inferred: false);
                    else
                    {
                        conflictNotes.Add($"'{name}' is a list in the data but the same table row already repeats over '{rowList}'; a repeating row can use only one list.");
                        Assign(name, 0, inferred: false);
                    }
                }
                else if (candidates.TryGetValue(name, out var candidate))
                {
                    if (candidate == rowList)
                    {
                        Assign(name, candidate.Split('.').Length, inferred: true);
                        continue;
                    }

                    if (lists.Contains(candidate) && !Demote(candidate))
                    {
                        // The data made it a list elsewhere: keep the schema consistent; the fill will report the row.
                        conflictNotes.Add($"'{candidate}' is a list in the data, but a table row uses '{name}' next to another list; a repeating row can use only one list, so the fill will fail.");
                        Assign(name, candidate.Split('.').Length, inferred: false);
                        continue;
                    }

                    if (candidate != blocked)
                        conflictNotes.Add(rowList == null
                            ? $"A table row uses '{name}' and contains a table that repeats over another list; a list inside a repeated row is not supported, so '{name}' is treated as a plain object field."
                            : $"A table row uses '{name}' next to the list '{rowList}'; a repeating row can use only one list, so '{name}' is treated as a plain object field. If '{name}' is really a second list, the fill will fail.");
                    Assign(name, 0, inferred: false);
                }
            }
        }

        // If one list is a path-prefix of another, the longer one is a field inside the shorter list's items
        // (the filler stops at the first array, and lists inside repeated rows are not supported).
        var collections = assignments
            .Where(a => a.Value.CollectionLength > 0)
            .Select(a => byName[a.Key][0].Segments[..a.Value.CollectionLength])
            .Select(s => string.Join(".", s)).Distinct().ToList();
        foreach (var (name, assignment) in assignments.Where(a => a.Value.CollectionLength > 0).ToList())
        {
            var segments = byName[name][0].Segments;
            for (var length = 1; length < assignment.CollectionLength; length++)
            {
                if (collections.Contains(string.Join(".", segments[..length])))
                {
                    assignment.CollectionLength = length;
                    break;
                }
            }
        }

        // Build the shape tree.
        var root = new Node(Kind.Object);
        var warnings = new List<string>();
        foreach (var name in order)
        {
            var segments = byName[name][0].Segments;
            var length = 0;
            var inferred = false;
            if (assignments.TryGetValue(name, out var assigned))
            {
                length = assigned.CollectionLength;
                inferred = assigned.Inferred;
            }

            Insert(root, segments, length, inferred, name, warnings);
        }

        // Describe inferred lists.
        var inferredLists = assignments
            .Where(a => a.Value is { Inferred: true, CollectionLength: > 0 })
            .Select(a => string.Join(".", byName[a.Key][0].Segments[..a.Value.CollectionLength]))
            .Distinct().ToList();
        foreach (var list in inferredLists)
        {
            var node = Find(root, list.Split('.'));
            var members = assignments.Where(a => a.Value.Inferred && a.Value.CollectionLength > 0 &&
                                                 string.Join(".", byName[a.Key][0].Segments[..a.Value.CollectionLength]) == list)
                .Select(a => "{{" + a.Key + "}}");
            var text = $"AMBIGUOUS: '{list}' is inferred to be a list (one table row per item) because {string.Join(", ", members)} appear only in table rows. " +
                       $"The schema accepts either an array of items or a single object; the data decides at fill time.";
            if (node != null) node.Description = text;
            notes.Add(text);
        }

        notes.AddRange(conflictNotes);
        notes.AddRange(warnings);

        var fields = new JsonArray();
        foreach (var name in order)
        {
            var segments = byName[name][0].Segments;
            var assignment = assignments.TryGetValue(name, out var a) ? a : null;
            var length = assignment?.CollectionLength ?? 0;
            var field = new JsonObject
            {
                ["name"] = name,
                ["kind"] = length == 0 ? "value" : length == segments.Length ? "list-value" : "list-item-field",
                ["list"] = length == 0 ? null : string.Join(".", segments[..length]),
                ["field"] = length == 0 || length == segments.Length ? null : string.Join(".", segments[length..]),
                ["occurrences"] = byName[name].Count(o => !o.Fallback),
                ["inTableRow"] = byName[name].Any(o => o.Row != null),
                ["locations"] = new JsonArray(byName[name].Select(o => o.Part).Distinct().Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()),
                ["listSource"] = length == 0 ? null : assignment!.Inferred ? "inferred from table rows" : "fill data"
            };
            if (assignment is { Inferred: true, CollectionLength: > 0 })
                field["note"] = $"Ambiguous: treated as part of list '{field["list"]}' only because every use is in a table row; an object is accepted too.";
            else if (length == 0 && rowOnly.Contains(name) && segments.Length > 1 && !(data.HasValue))
                field["note"] = "Used only in table rows but kept as an object field (a name outside a table, another list in the row, or a table nested in the row that repeats over a list, shows its parent is not a list).";
            fields.Add(field);
        }

        notes.Add("Values can be text, number or true/false; null counts as missing. Empty lists remove their table row.");

        var schema = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["title"] = "DocuPatch template data",
            ["description"] = string.Join(" ", notes)
        };
        foreach (var kv in SchemaOf(root)) schema[kv.Key] = kv.Value?.DeepClone();

        var example = ExampleOf(root, 0, "");

        var result = new JsonObject { ["fields"] = fields, ["schema"] = schema, ["example"] = example };
        return result.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static Node? Find(Node root, string[] path)
    {
        var current = root;
        foreach (var key in path)
        {
            var next = current.Get(key);
            if (next == null) return null;
            current = next;
        }

        return current;
    }

    private static void Insert(Node root, string[] segments, int collectionLength, bool inferred, string name, List<string> warnings)
    {
        void Conflict() => warnings.Add(
            $"CONFLICT: '{name}' is used as a different kind of value than another placeholder with the same path prefix (for example both {{{{a}}}} and {{{{a.b}}}}); it is left out of the schema. The fill would report an error.");

        var current = root;
        for (var i = 0; i < segments.Length; i++)
        {
            var key = segments[i];
            var last = i == segments.Length - 1;
            var existing = current.Get(key);

            if (collectionLength > 0 && i == collectionLength - 1)
            {
                if (existing != null && existing.Kind != Kind.Array) { Conflict(); return; }
                var array = existing ?? new Node(Kind.Array) { Inferred = inferred };
                if (existing == null) current.Set(key, array);
                else if (!inferred) array.Inferred = false; // the data decided it: no anyOf

                if (last)
                {
                    if (array.Item == null) array.Item = new Node(Kind.Leaf);
                    else if (array.Item.Kind != Kind.Leaf) Conflict();
                    return;
                }

                if (array.Item == null) array.Item = new Node(Kind.Object);
                else if (array.Item.Kind != Kind.Object) { Conflict(); return; }
                current = array.Item;
                continue;
            }

            if (last)
            {
                if (existing != null) { if (existing.Kind != Kind.Leaf) Conflict(); return; }
                current.Set(key, new Node(Kind.Leaf));
                return;
            }

            if (existing == null)
            {
                existing = new Node(Kind.Object);
                current.Set(key, existing);
            }
            else if (existing.Kind == Kind.Leaf)
            {
                existing = new Node(Kind.Object); // the longer path wins; the shorter name is reported
                current.Set(key, existing);
                warnings.Add($"CONFLICT: '{string.Join(".", segments[..(i + 1)])}' is used both as a value and as an object ('{name}'); the object is kept.");
            }
            else if (existing.Kind == Kind.Array) { Conflict(); return; }

            current = existing;
        }
    }

    #endregion

    #region Schema and example

    private static JsonObject SchemaOf(Node node)
    {
        switch (node.Kind)
        {
            case Kind.Leaf:
                return new JsonObject { ["type"] = new JsonArray("string", "number", "boolean") };
            case Kind.Array:
            {
                var item = node.Item ?? new Node(Kind.Leaf);
                var array = new JsonObject { ["type"] = "array", ["items"] = SchemaOf(item) };
                if (!node.Inferred || item.Kind != Kind.Object)
                {
                    if (node.Description != null) array["description"] = node.Description;
                    return array;
                }

                // Inferred from table rows only: a layout table looks the same, so an object is valid too.
                var schema = new JsonObject();
                if (node.Description != null) schema["description"] = node.Description;
                schema["anyOf"] = new JsonArray(array, SchemaOf(item));
                return schema;
            }
            default:
            {
                var schema = new JsonObject { ["type"] = "object" };
                var properties = new JsonObject();
                var required = new JsonArray();
                foreach (var kid in node.Kids)
                {
                    properties[kid.Key] = SchemaOf(kid.Value);
                    required.Add(kid.Key);
                }

                schema["properties"] = properties;
                schema["required"] = required;
                return schema;
            }
        }
    }

    private static JsonNode? ExampleOf(Node node, int index, string path)
    {
        switch (node.Kind)
        {
            case Kind.Leaf:
                return SampleValue(path, index);
            case Kind.Array:
            {
                // An inferred list may really be a layout table: one item fills one set of rows either way.
                var array = new JsonArray();
                var count = node.Inferred ? 1 : 2;
                for (var i = 0; i < count; i++) array.Add(ExampleOf(node.Item ?? new Node(Kind.Leaf), i, path));
                return array;
            }
            default:
            {
                var obj = new JsonObject();
                foreach (var kid in node.Kids)
                    obj[kid.Key] = ExampleOf(kid.Value, index, path.Length == 0 ? kid.Key : $"{path}.{kid.Key}");
                return obj;
            }
        }
    }

    private static readonly HashSet<string> DateWords = new(StringComparer.Ordinal) { "date", "dates", "day", "dob" };
    private static readonly HashSet<string> EmailWords = new(StringComparer.Ordinal) { "email", "emails", "mail" };
    private static readonly HashSet<string> PhoneWords = new(StringComparer.Ordinal) { "phone", "phones", "tel", "telephone", "mobile", "fax" };
    private static readonly HashSet<string> CountWords = new(StringComparer.Ordinal)
        { "qty", "quantity", "count", "units", "hours", "pieces" };
    private static readonly HashSet<string> MoneyWords = new(StringComparer.Ordinal)
        { "price", "amount", "total", "subtotal", "rate", "cost", "fee", "fees", "tax", "balance", "payment" };

    /// <summary>Splits a placeholder segment into lowercase words: snake_case and camelCase boundaries.</summary>
    private static List<string> Words(string segment)
    {
        var spaced = Regex.Replace(segment.Replace('_', ' '), "(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", " ");
        return spaced.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => w.ToLowerInvariant()).ToList();
    }

    private static JsonNode SampleValue(string path, int index)
    {
        var lastSegment = path.Split('.').Last();
        var words = Words(lastSegment);
        bool Has(HashSet<string> set) => words.Any(set.Contains);

        // Whole-word matching only: "account_number" is not a count, "candidate" is not a date.
        if (Has(DateWords)) return JsonValue.Create($"2026-01-{15 + index:00}")!;
        if (Has(EmailWords)) return JsonValue.Create($"name{index + 1}@example.com")!;
        if (Has(PhoneWords)) return JsonValue.Create($"555-010{index}")!;
        if (Has(CountWords)) return JsonValue.Create(index + 1)!;
        if (Has(MoneyWords)) return JsonValue.Create(100m * (index + 1) + 0.5m)!;

        var text = words.Count == 0 ? "value" : string.Join(' ', words);
        return JsonValue.Create(index == 0 && !path.Contains('.') ? $"Sample {text}" : $"Sample {text} {index + 1}")!;
    }

    #endregion
}
