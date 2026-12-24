using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using DocuPatch.Exceptions;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Engine;

/// <summary>
/// Fills <c>{{name}}</c> placeholders in a Word package from JSON data. This is plain, deterministic
/// text substitution: no model, no inference, no guessing.
///
/// Rules:
/// - A placeholder is <c>{{name}}</c> or <c>{{a.b.c}}</c> (dotted path into nested objects); spaces just
///   inside the braces are allowed. Word often splits a placeholder over several runs (spelling marks,
///   revision IDs, partial formatting); those are joined. The value takes the formatting of the run that
///   holds the first character of the name.
/// - The main document, headers, footers, footnotes, endnotes and comments are filled.
/// - A table row whose placeholders reach into a JSON array (<c>{{items.qty}}</c> with <c>items</c> an
///   array) is a prototype row: it is repeated once per array item, keeping its row, cell and run
///   formatting, and the prototype is removed. An empty array removes the row (and the table if no rows
///   are left). <c>{{tags}}</c> with <c>tags</c> an array of plain values repeats the row per value.
/// - Strict: every missing key, null value, malformed placeholder, or value that is not text/number/boolean
///   is reported together and nothing is produced. Unused data keys are only reported.
/// - Values are inserted as literal text (never re-scanned for placeholders). "\n" becomes a line break,
///   "\t" a tab.
/// </summary>
public sealed class TemplateFiller
{
    internal const int MaxReportedProblems = 50;
    private const char Barrier = '￼';

    private static readonly Regex Placeholder = new(
        @"\{\{ *(?<name>[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*) *\}\}",
        RegexOptions.CultureInvariant);

    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace ContentTypesNs = "http://schemas.openxmlformats.org/package/2006/content-types";

    private readonly ILogger<TemplateFiller> _logger;

    public TemplateFiller(ILogger<TemplateFiller> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Returns the filled package. Throws <see cref="DocuPatchException"/> listing every problem when the
    /// template and data do not match; the input bytes are never modified.
    /// </summary>
    public TemplateFillOutcome Fill(byte[] packageBytes, JsonElement data, string outputPath, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(packageBytes);
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw new DocuPatchException(
                $"Template data must be a JSON object, not {Describe(data)}",
                "INVALID_TEMPLATE_DATA",
                "Give an object whose keys are the placeholder names, e.g. {\"client\": {\"name\": \"...\"}}. Nothing was written.");
        }

        RequireValidKeys(data);

        try
        {
            using var stream = new MemoryStream();
            stream.Write(packageBytes);
            stream.Position = 0;

            var outcome = new TemplateFillOutcome();
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
            {
                PackageXml.RequireWithinLimits(archive);
                PackageXml.RequireMainPart(archive, "Template package");

                PackageKind.RequireCompatibleOutput(ReadMainContentType(archive), outputPath);

                var parts = DocumentIdRepairer.GetContentPartNames(archive)
                    .Select(name => new FillPart(name, LoadXml(PackageXml.FindEntry(archive, name)!)))
                    .ToList();
                var root = parts[0].Document.Root;
                if (root?.Name != W + "document" || root.Element(W + "body") == null)
                {
                    throw new UnsupportedDocumentException(
                        "The main document part has no w:document/w:body content in the expected WordprocessingML namespace",
                        "UNSUPPORTED_FORMAT",
                        "Open the template in Word and save it as a Word Document (*.docx), then retry.");
                }

                var session = new FillSession(data, outcome, IdPools.Collect(parts.Select(p => p.Document)), parts);
                foreach (var part in parts)
                {
                    session.Fill(part);
                }

                session.ThrowIfProblems();

                if (outcome.PlaceholdersFound == 0)
                {
                    throw new DocuPatchException(
                        "The template has no {{placeholders}}, so there is nothing to fill",
                        "NO_PLACEHOLDERS",
                        "Check that this is the intended template; placeholders look like {{client.name}}. Nothing was written.");
                }

                foreach (var part in parts.Where(p => p.Modified))
                {
                    ReplaceXmlEntry(archive, part.Name, part.Document);
                    outcome.ModifiedParts.Add(part.Name);
                }

                PruneCommentMetadata(archive, session.RemovedCommentParaIds, outcome.ModifiedParts);
                StampCoreProperties(archive, utcNow);
                EnsureMainContentType(archive, outputPath);

                outcome.UnusedDataKeys.AddRange(session.UnusedRootKeys());
            }

            outcome.PackageBytes = stream.ToArray();
            VerifyPackage(outcome.PackageBytes, outcome.ModifiedParts);

            _logger.LogInformation(
                "[STAGE] TemplateFiller.Complete: placeholders={Filled}/{Found}, repeatedRows={Rows}, parts={Parts}",
                outcome.PlaceholdersFilled,
                outcome.PlaceholdersFound,
                outcome.RepeatedRows.Sum(r => r.Rows),
                outcome.ModifiedParts.Count);

            return outcome;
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

    #region Fill session

    private sealed class FillPart
    {
        public FillPart(string name, XDocument document)
        {
            Name = name;
            Document = document;
            Label = (document.Root?.Name.LocalName) switch
            {
                "document" => "body",
                "hdr" => $"header ({name})",
                "ftr" => $"footer ({name})",
                "footnotes" => $"footnotes ({name})",
                "endnotes" => $"endnotes ({name})",
                "comments" => $"comments ({name})",
                _ => name
            };
        }

        public string Name { get; }
        public XDocument Document { get; }
        public string Label { get; }
        public bool Modified { get; set; }
    }

    /// <summary>
    /// The list a table row repeats over and, for one copy, the item it shows. Item is null when the row is
    /// not repeated (an empty list, or a row naming several lists, given in <see cref="OtherLists"/>): the
    /// placeholders into those lists are then left alone and every other placeholder is still checked.
    /// </summary>
    private sealed record RowScope(string Collection, string[] CollectionSegments, JsonElement? Item, int Index,
        IReadOnlyList<string[]>? OtherLists = null)
    {
        public bool Covers(string[] segments) =>
            StartsWith(segments, CollectionSegments) || OtherLists?.Any(list => StartsWith(segments, list)) == true;
    }

    private sealed class FillSession
    {
        private readonly JsonElement _data;
        private readonly TemplateFillOutcome _outcome;
        private readonly IdPools _ids;
        private readonly IReadOnlyList<FillPart> _parts;
        private readonly HashSet<XElement> _processed = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<XElement, XElement> _noteOriginals = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<string> _usedRootKeys = new(StringComparer.Ordinal);
        private readonly List<string> _problems = new();
        private readonly HashSet<string> _problemSet = new(StringComparer.Ordinal);
        private bool _anySyntax, _anyMissing;

        public FillSession(JsonElement data, TemplateFillOutcome outcome, IdPools ids, IReadOnlyList<FillPart> parts)
        {
            _data = data;
            _outcome = outcome;
            _ids = ids;
            _parts = parts;
        }

        /// <summary>Paragraph IDs of comments removed with an empty list's row (their metadata entries go too).</summary>
        public HashSet<string> RemovedCommentParaIds { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void Fill(FillPart part)
        {
            ExpandRepeatingRows(part);

            foreach (var paragraph in part.Document.Descendants(W + "p").ToList())
            {
                FillParagraph(paragraph, part, scope: null);
            }
        }

        public IEnumerable<string> UnusedRootKeys() =>
            _data.EnumerateObject().Select(p => p.Name).Where(name => !_usedRootKeys.Contains(name)).Distinct();

        public void ThrowIfProblems()
        {
            if (_problems.Count == 0) return;

            var code = _anySyntax ? "TEMPLATE_SYNTAX_ERROR" : _anyMissing ? "MISSING_TEMPLATE_DATA" : "INVALID_TEMPLATE_DATA";
            var builder = new StringBuilder();
            builder.Append("Template fill stopped: ")
                .Append(_problems.Count)
                .Append(_problems.Count == 1 ? " problem" : " problems")
                .Append(". Nothing was written.");
            foreach (var problem in _problems.Take(MaxReportedProblems))
            {
                builder.Append('\n').Append("- ").Append(problem);
            }

            if (_problems.Count > MaxReportedProblems)
            {
                builder.Append('\n').Append($"- ... and {_problems.Count - MaxReportedProblems} more");
            }

            var suggestion = code switch
            {
                "TEMPLATE_SYNTAX_ERROR" =>
                    "Fix the placeholder text in the template: names are letters, digits and underscores, joined by dots, e.g. {{client.name}}.",
                "MISSING_TEMPLATE_DATA" =>
                    "Add the missing values to the data (names are case-sensitive; nested fields use dots, e.g. client.name; null counts as missing) and run fill again.",
                _ => "Give plain text, number, or true/false values; lists are only allowed in table rows that repeat."
            };

            throw new DocuPatchException(builder.ToString(), code, suggestion,
                new Dictionary<string, object> { ["problems"] = _problems.ToList() });
        }

        private void AddProblem(string kind, string text)
        {
            if (kind == "syntax") _anySyntax = true;
            if (kind == "missing") _anyMissing = true;
            var line = $"{kind}: {text}";
            if (_problemSet.Add(line)) _problems.Add(line);
        }

        /// <summary>
        /// Repeats every table row whose placeholders reach into a JSON array, once per item, in place of
        /// the prototype row.
        /// </summary>
        private void ExpandRepeatingRows(FillPart part)
        {
            foreach (var row in part.Document.Descendants(W + "tr").ToList())
            {
                // Rows inside a prototype that was already replaced are detached; their copies are filled
                // with the enclosing row.
                if (row.Document == null) continue;

                var paragraphs = OwnParagraphs(row).ToList();
                string? collection = null;
                string[]? collectionSegments = null;
                var conflicting = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var paragraph in paragraphs)
                {
                    foreach (Match match in Placeholder.Matches(ParagraphText.Read(paragraph).Text))
                    {
                        var segments = match.Groups["name"].Value.Split('.');
                        var resolution = Resolve(_data, segments);
                        if (resolution.Kind != ResolutionKind.Collection) continue;

                        var prefix = segments[..resolution.CollectionLength];
                        var path = string.Join(".", prefix);
                        conflicting.Add(path);
                        if (collection == null)
                        {
                            collection = path;
                            collectionSegments = prefix;
                        }
                    }
                }

                if (collection == null) continue;

                if (conflicting.Count > 1)
                {
                    AddProblem("invalid",
                        $"a table row in {part.Label} uses more than one list ({string.Join(", ", conflicting.Select(c => $"'{c}'"))}); " +
                        "a repeating row can use only one list");
                    // The row is not repeated, but its other placeholders are still checked.
                    var rowScope = new RowScope(collection, collectionSegments!, null, -1,
                        conflicting.Select(c => c.Split('.')).ToList());
                    foreach (var paragraph in paragraphs) FillParagraph(paragraph, part, rowScope);
                    continue;
                }

                var items = ResolvePath(_data, collectionSegments!).EnumerateArray().ToList();
                _outcome.RepeatedRows.Add(new TemplateRepeatedRow(part.Name, collection, items.Count));
                part.Modified = true;

                if (items.Count == 0)
                {
                    // Nothing to show, but the row's syntax and its non-list placeholders are still checked.
                    var emptyScope = new RowScope(collection, collectionSegments!, null, -1);
                    foreach (var paragraph in paragraphs) FillParagraph(paragraph, part, emptyScope);
                    RemoveAnnotations(row, part);
                    RemoveRow(row);
                    continue;
                }

                XElement anchor = row;
                for (var index = 0; index < items.Count; index++)
                {
                    var copy = new XElement(row);
                    if (index > 0) _ids.RefreshCopy(copy);
                    anchor.AddAfterSelf(copy);
                    anchor = copy;

                    var scope = new RowScope(collection, collectionSegments!, items[index], index);
                    foreach (var paragraph in copy.Descendants(W + "p").ToList())
                    {
                        FillParagraph(paragraph, part, scope);
                    }

                    FillNotes(copy, scope, ownCopy: index > 0);
                }

                row.Remove();
            }
        }

        private void RemoveRow(XElement row)
        {
            var table = row.Ancestors(W + "tbl").FirstOrDefault();
            row.Remove();
            if (table == null) return;

            var hasRows = table.Descendants(W + "tr").Any(tr => tr.Ancestors(W + "tbl").First() == table);
            if (hasRows) return;

            var parent = table.Parent;
            table.Remove();
            _outcome.TablesRemoved++;

            // A cell must end with a paragraph; a header, footer, note, comment or text box needs at least one.
            var container = parent?.AncestorsAndSelf().FirstOrDefault(e => BlockContainers.Contains(e.Name));
            if (container == null) return;
            var empty = container.Name == W + "tc"
                ? container.Elements().LastOrDefault()?.Name != W + "p"
                : !container.Descendants(W + "p").Any();
            if (empty) container.Add(_ids.NewParagraph());
        }

        /// <summary>
        /// A row removed for an empty list takes its annotations along, as deleting the row does in Word: a
        /// bookmark goes when both of its ends are in the row, a comment when its reference is (with its other
        /// markers, the comment itself and its metadata), and a footnote or endnote referenced from the row
        /// unless it is referenced elsewhere too. A range that only starts or ends in the row keeps the rest of
        /// its text: its boundary moves to the row's edge (the table's, when the row is the table's last).
        /// </summary>
        private void RemoveAnnotations(XElement row, FillPart part)
        {
            var inside = row.DescendantsAndSelf().ToHashSet();
            var table = row.Ancestors(W + "tbl").FirstOrDefault();
            var edge = table != null && Commands.Table.TableHelpers.GetTableRows(table).All(tr => tr == row) ? table : row;

            var referenced = row.Descendants(W + "commentReference")
                .Select(MarkerId).OfType<string>().ToHashSet(StringComparer.Ordinal);
            MoveBoundariesOut(row, edge, W + "bookmarkStart", W + "bookmarkEnd", _ => true);
            MoveBoundariesOut(row, edge, W + "commentRangeStart", W + "commentRangeEnd", id => !referenced.Contains(id));

            foreach (var other in referenced.Count > 0 ? _parts : [])
            {
                var markers = other.Document.Descendants()
                    .Where(e => CommentMarkers.Contains(e.Name) && !inside.Contains(e) && referenced.Contains(MarkerId(e) ?? ""))
                    .ToList();
                markers.ForEach(RemoveMarker);
                if (markers.Count > 0) other.Modified = true;

                if (other.Document.Root?.Name != W + "comments") continue;
                foreach (var comment in other.Document.Root.Elements(W + "comment")
                             .Where(c => referenced.Contains(MarkerId(c) ?? "")).ToList())
                {
                    foreach (var paragraph in comment.Descendants(W + "p"))
                        if (paragraph.Attribute(Namespaces.W14 + "paraId")?.Value is { } paraId)
                            RemovedCommentParaIds.Add(paraId);
                    comment.Remove();
                    other.Modified = true;
                }
            }

            foreach (var reference in row.Descendants().Where(e => NoteKinds.ContainsKey(e.Name)).ToList())
            {
                var id = MarkerId(reference);
                var referencedElsewhere = _parts.Any(p => p.Document.Descendants(reference.Name)
                    .Any(r => !inside.Contains(r) && MarkerId(r) == id));
                if (referencedElsewhere || FindNote(reference) is not { } found) continue;
                found.Note.Remove();
                found.Part.Modified = true;
            }
        }

        /// <summary>
        /// For ranges (bookmarks, or comments <paramref name="movable"/> selects) with one boundary in the row and
        /// the other outside it, moves the boundary in the row to the row's edge so the range keeps its other
        /// text: a start to just after <paramref name="edge"/>, an end to just before it. Ranges wholly in the
        /// row are removed with it.
        /// </summary>
        private static void MoveBoundariesOut(XElement row, XElement edge, XName startName, XName endName, Func<string, bool> movable)
        {
            var markers = row.Descendants().Where(e => e.Name == startName || e.Name == endName).ToList();
            foreach (var group in markers.GroupBy(e => MarkerId(e) ?? ""))
            {
                if (!movable(group.Key) || (group.Any(e => e.Name == startName) && group.Any(e => e.Name == endName)))
                    continue;
                foreach (var marker in group)
                {
                    marker.Remove();
                    if (marker.Name == startName) edge.AddAfterSelf(marker);
                    else edge.AddBeforeSelf(marker);
                }
            }
        }

        /// <summary>
        /// The footnotes and endnotes referenced from one copy of a repeated row belong to that copy: they are
        /// filled with its item, and every copy after the first gets its own copy of each note, as Word does
        /// when a row is copied.
        /// </summary>
        private void FillNotes(XElement copy, RowScope scope, bool ownCopy)
        {
            foreach (var reference in copy.Descendants().Where(e => NoteKinds.ContainsKey(e.Name)).ToList())
            {
                if (FindNote(reference) is not { } found) continue; // a dangling reference stays as it was
                // Copies are made from the note as it was before the first copy filled it.
                if (!_noteOriginals.TryGetValue(found.Note, out var original))
                    _noteOriginals[found.Note] = original = new XElement(found.Note);

                var note = found.Note;
                if (ownCopy)
                {
                    note = new XElement(original);
                    _ids.RefreshCopy(note);
                    var fresh = found.Part.Document.Root!.Elements(found.Note.Name)
                        .Select(n => int.TryParse(MarkerId(n), out var value) ? value : 0)
                        .DefaultIfEmpty(0).Max() + 1;
                    note.SetAttributeValue(W + "id", fresh);
                    found.Part.Document.Root.Add(note);
                    reference.SetAttributeValue(W + "id", fresh);
                    found.Part.Modified = true;
                }

                foreach (var paragraph in note.Descendants(W + "p").ToList())
                    FillParagraph(paragraph, found.Part, scope);
            }
        }

        private (FillPart Part, XElement Note)? FindNote(XElement reference)
        {
            var kind = NoteKinds[reference.Name];
            var id = MarkerId(reference);
            foreach (var part in _parts.Where(p => p.Document.Root?.Name == W + (kind + "s")))
            {
                var note = part.Document.Root!.Elements(W + kind).FirstOrDefault(n => MarkerId(n) == id);
                if (note != null) return (part, note);
            }

            return null;
        }

        private void FillParagraph(XElement paragraph, FillPart part, RowScope? scope)
        {
            if (!_processed.Add(paragraph)) return;

            var text = ParagraphText.Read(paragraph);
            if (!text.Text.Contains("{{", StringComparison.Ordinal) && !text.Text.Contains("}}", StringComparison.Ordinal))
                return;

            var location = DescribeLocation(part, text, scope);
            var matches = FindPlaceholders(text.Text, location);
            var replacements = new List<(Match Match, string Value)>();

            foreach (var match in matches)
            {
                _outcome.PlaceholdersFound++;
                var name = match.Groups["name"].Value;
                var segments = name.Split('.');
                _usedRootKeys.Add(segments[0]);

                string? value;
                if (scope != null && scope.Covers(segments))
                {
                    if (scope.Item is not { } item) continue; // the row is removed or not repeated

                    var remainder = segments[scope.CollectionSegments.Length..];
                    var itemLabel = $"{scope.Collection}[{scope.Index}]";
                    var resolution = Resolve(item, remainder);
                    value = Accept(resolution, name, Join(itemLabel, remainder, remainder.Length), location, isItem: true);
                }
                else
                {
                    var resolution = Resolve(_data, segments);
                    value = Accept(resolution, name, name, location, isItem: false, rowList: scope?.Collection);
                }

                if (value == null) continue;

                try
                {
                    XmlConvert.VerifyXmlChars(value);
                }
                catch (XmlException)
                {
                    AddProblem("invalid", $"the value for {{{{{name}}}}} contains a control character that a Word document cannot store ({location})");
                    continue;
                }

                replacements.Add((match, value.Replace("\r\n", "\n").Replace('\r', '\n')));
            }

            if (replacements.Count == 0) return;

            text.Replace(replacements);
            // Word keeps a copy of a text box for older versions (mc:Fallback): it is filled but counted once.
            if (!paragraph.Ancestors(Namespaces.Mc + "Fallback").Any()) _outcome.PlaceholdersFilled += replacements.Count;
            part.Modified = true;
        }

        private string? Accept(Resolution resolution, string placeholder, string dataPath, string location, bool isItem,
            string? rowList = null)
        {
            var tag = $"{{{{{placeholder}}}}}";
            switch (resolution.Kind)
            {
                case ResolutionKind.Scalar:
                    return resolution.Value;
                case ResolutionKind.Missing:
                    AddProblem("missing", $"{tag} needs '{resolution.Detail ?? dataPath}' ({location})");
                    return null;
                case ResolutionKind.Invalid:
                    AddProblem("invalid", $"{tag}: {resolution.Detail} ({location})");
                    return null;
                default:
                    var list = string.Join(".", placeholder.Split('.')[..resolution.CollectionLength]);
                    AddProblem("invalid",
                        isItem
                            ? $"{tag} reaches a list inside the list item '{dataPath}'; lists inside repeated rows are not supported ({location})"
                            : rowList != null
                                ? $"{tag} refers to the list '{list}' inside a table row that repeats over '{rowList}'; a list inside a repeated row is not supported ({location})"
                                : $"{tag} refers to a list; list placeholders must be in a table row, which is then repeated once per item ({location})");
                    return null;
            }
        }

        /// <summary>Valid placeholders in order; malformed or unclosed braces are reported.</summary>
        private List<Match> FindPlaceholders(string text, string location)
        {
            var matches = Placeholder.Matches(text).ToList();
            var covered = new bool[text.Length];
            foreach (var match in matches)
            {
                for (var i = match.Index; i < match.Index + match.Length; i++) covered[i] = true;
            }

            for (var i = 0; i < text.Length - 1; i++)
            {
                if (covered[i]) continue;

                if (text[i] == '{' && text[i + 1] == '{')
                {
                    var close = text.IndexOf("}}", i + 2, StringComparison.Ordinal);
                    if (close < 0)
                    {
                        AddProblem("syntax", $"unclosed placeholder \"{Snippet(text, i, 40)}\" ({location})");
                        break;
                    }

                    AddProblem("syntax", $"malformed placeholder \"{Snippet(text, i, close + 2 - i)}\" ({location})");
                    for (var j = i; j < close + 2; j++) covered[j] = true;
                    i = close + 1;
                }
                else if (text[i] == '}' && text[i + 1] == '}')
                {
                    AddProblem("syntax", $"stray \"}}}}\" without an opening \"{{{{\" in \"{Snippet(text, Math.Max(0, i - 30), Math.Min(text.Length, i + 2) - Math.Max(0, i - 30))}\" ({location})");
                    i++;
                }
            }

            return matches;
        }

        private static string DescribeLocation(FillPart part, ParagraphText text, RowScope? scope)
        {
            var location = $"{part.Label}, paragraph \"{Snippet(text.Text, 0, 60)}\"";
            if (scope == null) return location;
            if (scope.OtherLists != null) return $"{location}, in a row that uses several lists";
            return scope.Item == null
                ? $"{location}, in the row for the empty list '{scope.Collection}'"
                : $"{location}, in the row for {scope.Collection}[{scope.Index}]";
        }
    }

    /// <summary>Elements whose content must include a paragraph (a cell must end with one).</summary>
    private static readonly HashSet<XName> BlockContainers =
        new[] { "tc", "hdr", "ftr", "footnote", "endnote", "comment", "txbxContent" }.Select(n => W + n).ToHashSet();

    private static readonly HashSet<XName> CommentMarkers =
        new[] { "commentRangeStart", "commentRangeEnd", "commentReference" }.Select(n => W + n).ToHashSet();

    /// <summary>Note reference element to the kind of note it points at.</summary>
    private static readonly Dictionary<XName, string> NoteKinds = new()
    {
        [W + "footnoteReference"] = "footnote",
        [W + "endnoteReference"] = "endnote"
    };

    private static string? MarkerId(XElement element) => element.Attribute(W + "id")?.Value;

    /// <summary>Removes a marker, and its run when nothing else is left in it.</summary>
    private static void RemoveMarker(XElement marker)
    {
        var run = marker.Parent;
        marker.Remove();
        if (run?.Name == W + "r" && !run.Elements().Any(e => e.Name != W + "rPr")) run.Remove();
    }

    private static IEnumerable<XElement> OwnParagraphs(XElement row) =>
        row.Descendants(W + "p").Where(p => p.Ancestors(W + "tr").First() == row);

    private static bool StartsWith(string[] segments, string[] prefix) =>
        segments.Length >= prefix.Length &&
        prefix.Select((segment, i) => string.Equals(segment, segments[i], StringComparison.Ordinal)).All(x => x);

    private static string Snippet(string text, int start, int length)
    {
        start = Math.Clamp(start, 0, text.Length);
        length = Math.Clamp(length, 0, text.Length - start);
        var snippet = text.Substring(start, length).Replace(Barrier, ' ');
        if (snippet.Length > 60) snippet = snippet[..57] + "...";
        return snippet;
    }

    #endregion

    #region Data resolution

    private enum ResolutionKind { Scalar, Missing, Invalid, Collection }

    private readonly record struct Resolution(ResolutionKind Kind, string? Value = null, string? Detail = null, int CollectionLength = 0);

    /// <summary>
    /// Walks <paramref name="segments"/> from <paramref name="scope"/>. Stops at the first array (the
    /// caller decides whether a list is allowed there).
    /// </summary>
    private static Resolution Resolve(JsonElement scope, string[] segments)
    {
        var current = scope;
        for (var i = 0; i < segments.Length; i++)
        {
            if (current.ValueKind == JsonValueKind.Array)
                return new Resolution(ResolutionKind.Collection, CollectionLength: i);

            if (current.ValueKind != JsonValueKind.Object)
            {
                return new Resolution(ResolutionKind.Invalid,
                    Detail: i == 0
                        ? $"the list item is {Describe(current)}, so it has no field '{segments[i]}'"
                        : $"'{string.Join(".", segments[..i])}' is {Describe(current)}, so it has no field '{segments[i]}'");
            }

            if (!current.TryGetProperty(segments[i], out var next))
            {
                return new Resolution(ResolutionKind.Missing, Detail: null);
            }

            current = next;
        }

        return current.ValueKind switch
        {
            JsonValueKind.Array => new Resolution(ResolutionKind.Collection, CollectionLength: segments.Length),
            JsonValueKind.String => ReadString(current),
            JsonValueKind.Number => new Resolution(ResolutionKind.Scalar, current.GetRawText()),
            JsonValueKind.True => new Resolution(ResolutionKind.Scalar, "true"),
            JsonValueKind.False => new Resolution(ResolutionKind.Scalar, "false"),
            JsonValueKind.Null => new Resolution(ResolutionKind.Missing, Detail: null),
            _ => new Resolution(ResolutionKind.Invalid,
                Detail: segments.Length == 0
                    ? "each list item is an object; name one of its fields, e.g. {{list.field}}"
                    : $"'{string.Join(".", segments)}' is an object; name one of its fields, e.g. {{{{{string.Join(".", segments)}.field}}}}")
        };
    }

    /// <summary>A JSON string as text; an unpaired surrogate escape (\ud800) cannot be stored, so it is invalid data.</summary>
    private static Resolution ReadString(JsonElement value)
    {
        try
        {
            return new Resolution(ResolutionKind.Scalar, value.GetString());
        }
        catch (InvalidOperationException)
        {
            return new Resolution(ResolutionKind.Invalid,
                Detail: "the value is not valid text: it contains an unpaired surrogate escape such as \\ud800");
        }
    }

    /// <summary>
    /// Refuses data with a key that is not valid text (an unpaired surrogate escape such as \ud800): such a key
    /// can never name a placeholder, and looking up any key of its object fails.
    /// </summary>
    internal static void RequireValidKeys(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) RequireValidKeys(item);
            return;
        }

        if (element.ValueKind != JsonValueKind.Object) return;
        foreach (var property in element.EnumerateObject())
        {
            try
            {
                _ = property.Name;
            }
            catch (InvalidOperationException)
            {
                throw new DocuPatchException(
                    "Template data has a key that is not valid text: it contains an unpaired surrogate escape such as \\ud800",
                    "INVALID_TEMPLATE_DATA",
                    "Fix or remove that key in the JSON. Nothing was written.");
            }

            RequireValidKeys(property.Value);
        }
    }

    private static JsonElement ResolvePath(JsonElement scope, string[] segments)
    {
        var current = scope;
        foreach (var segment in segments) current = current.GetProperty(segment);
        return current;
    }

    private static string Join(string label, string[] segments, int count) =>
        count == 0 ? label : $"{label}.{string.Join(".", segments[..count])}";

    private static string Describe(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => "an object",
        JsonValueKind.Array => "a list",
        JsonValueKind.String => "text",
        JsonValueKind.Number => "a number",
        JsonValueKind.True or JsonValueKind.False => "true/false",
        JsonValueKind.Null => "null",
        _ => "empty"
    };

    #endregion

    #region Paragraph text

    /// <summary>
    /// The visible text of one paragraph's own runs (not those of text boxes nested inside it), with a
    /// map back to the w:t elements. Run content that is not text (tabs, breaks, fields, drawings) is a
    /// barrier character, so a placeholder never spans it.
    /// </summary>
    private sealed class ParagraphText
    {
        private readonly List<(XElement? Text, int Start, int Length)> _segments;

        private ParagraphText(string text, List<(XElement? Text, int Start, int Length)> segments)
        {
            Text = text;
            _segments = segments;
        }

        public string Text { get; }

        public static ParagraphText Read(XElement paragraph)
        {
            var builder = new StringBuilder();
            var segments = new List<(XElement?, int, int)>();
            foreach (var run in paragraph.Descendants(W + "r")
                         .Where(r => r.Ancestors(W + "p").FirstOrDefault() == paragraph))
            {
                foreach (var child in run.Elements())
                {
                    if (child.Name == W + "t")
                    {
                        segments.Add((child, builder.Length, child.Value.Length));
                        builder.Append(child.Value);
                    }
                    else if (child.Name == W + "rPr" || child.Name == W + "lastRenderedPageBreak")
                    {
                        // Formatting and Word's layout cache are not text.
                    }
                    else
                    {
                        segments.Add((null, builder.Length, 1));
                        builder.Append(Barrier);
                    }
                }
            }

            return new ParagraphText(builder.ToString(), segments);
        }

        /// <summary>
        /// Replaces each match. The value goes into the w:t holding the first character of the name (so it
        /// keeps that run's formatting); the rest of the placeholder text is removed from the other runs.
        /// </summary>
        public void Replace(IEnumerable<(Match Match, string Value)> replacements)
        {
            var touched = new List<XElement>();
            // Right to left, so earlier offsets inside a shared w:t stay valid.
            foreach (var (match, value) in replacements.OrderByDescending(r => r.Match.Index))
            {
                var start = match.Index;
                var end = match.Index + match.Length;
                var nameStart = match.Groups["name"].Index;
                foreach (var (element, segmentStart, length) in _segments)
                {
                    if (element == null) continue;
                    var from = Math.Max(start, segmentStart) - segmentStart;
                    var to = Math.Min(end, segmentStart + length) - segmentStart;
                    if (from >= to) continue;

                    var current = element.Value;
                    var isTarget = nameStart >= segmentStart && nameStart < segmentStart + length;
                    element.Value = current[..from] + (isTarget ? value : string.Empty) + current[to..];
                    if (!touched.Contains(element)) touched.Add(element);
                }
            }

            foreach (var element in touched) Normalize(element);
        }

        private static void Normalize(XElement text)
        {
            var value = text.Value;
            var run = text.Parent;
            if (value.Length == 0)
            {
                text.Remove();
                if (run != null && run.Name == W + "r" && run.Parent != null && !run.Elements().Any(e => e.Name != W + "rPr"))
                    run.Remove();
                return;
            }

            if (value.IndexOf('\n') < 0 && value.IndexOf('\t') < 0)
            {
                text.SetAttributeValue(XNamespace.Xml + "space", "preserve");
                return;
            }

            var nodes = new List<XElement>();
            var pending = new StringBuilder();
            void Flush()
            {
                if (pending.Length == 0) return;
                nodes.Add(new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), pending.ToString()));
                pending.Clear();
            }

            foreach (var c in value)
            {
                if (c == '\n') { Flush(); nodes.Add(new XElement(W + "br")); }
                else if (c == '\t') { Flush(); nodes.Add(new XElement(W + "tab")); }
                else pending.Append(c);
            }

            Flush();
            text.ReplaceWith(nodes);
        }
    }

    #endregion

    #region Identity of repeated rows

    /// <summary>
    /// IDs already used in the package, so each repeated copy of a row gets fresh paragraph/row IDs,
    /// drawing IDs and content-control IDs. Bookmarks and comment anchors stay on the first copy only.
    /// </summary>
    private sealed class IdPools
    {
        private readonly HashSet<string> _paraIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _textIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<int> _sdtIds = new();
        private long _maxDrawingId;

        public static IdPools Collect(IEnumerable<XDocument> documents)
        {
            var pools = new IdPools();
            foreach (var element in documents.SelectMany(d => d.Descendants()))
            {
                if (element.Attribute(Namespaces.W14 + "paraId")?.Value is { } paraId) pools._paraIds.Add(paraId);
                if (element.Attribute(Namespaces.W14 + "textId")?.Value is { } textId) pools._textIds.Add(textId);
                if (element.Name == Namespaces.Wp + "docPr" &&
                    long.TryParse(element.Attribute("id")?.Value, out var drawingId))
                    pools._maxDrawingId = Math.Max(pools._maxDrawingId, drawingId);
                if (element.Name == W + "id" && element.Parent?.Name == W + "sdtPr" &&
                    int.TryParse(element.Attribute(W + "val")?.Value, out var sdtId))
                    pools._sdtIds.Add(sdtId);
            }

            return pools;
        }

        /// <summary>An empty paragraph, with Word IDs when the package uses them (so it stays explorable).</summary>
        public XElement NewParagraph()
        {
            var paragraph = new XElement(W + "p");
            if (_paraIds.Count > 0)
            {
                paragraph.SetAttributeValue(Namespaces.W14 + "paraId", WordIdGenerator.GenerateUnique(_paraIds));
                paragraph.SetAttributeValue(Namespaces.W14 + "textId", WordIdGenerator.GenerateUnique(_textIds));
            }

            return paragraph;
        }

        public void RefreshCopy(XElement copy)
        {
            foreach (var element in copy.DescendantsAndSelf())
            {
                if (element.Attribute(Namespaces.W14 + "paraId") is { } paraId)
                    paraId.Value = WordIdGenerator.GenerateUnique(_paraIds);
                if (element.Attribute(Namespaces.W14 + "textId") is { } textId)
                    textId.Value = WordIdGenerator.GenerateUnique(_textIds);
            }

            foreach (var drawing in copy.Descendants(Namespaces.Wp + "docPr"))
                drawing.SetAttributeValue("id", ++_maxDrawingId);

            foreach (var sdtId in copy.Descendants(W + "id").Where(e => e.Parent?.Name == W + "sdtPr"))
            {
                int fresh;
                do fresh = RandomNumberGenerator.GetInt32(1, int.MaxValue);
                while (!_sdtIds.Add(fresh));
                sdtId.SetAttributeValue(W + "val", fresh);
            }

            copy.Descendants()
                .Where(e => e.Name == W + "bookmarkStart" || e.Name == W + "bookmarkEnd" ||
                            e.Name == W + "commentRangeStart" || e.Name == W + "commentRangeEnd")
                .ToList()
                .ForEach(e => e.Remove());

            copy.Descendants(W + "commentReference").ToList().ForEach(RemoveMarker);
        }
    }

    #endregion

    #region Package helpers

    internal static string? ReadMainContentType(ZipArchive archive)
    {
        var entry = archive.GetEntry("[Content_Types].xml");
        if (entry == null) return null;
        return LoadXml(entry).Root?.Elements(ContentTypesNs + "Override")
            .FirstOrDefault(o => PackagePaths.SamePartName(o.Attribute("PartName")?.Value ?? "", PackageXml.FindMainPart(archive) ?? ""))?
            .Attribute("ContentType")?.Value;
    }

    /// <summary>The main part's content type must match the output extension (a .dotx template filled to .docx).</summary>
    internal static void EnsureMainContentType(ZipArchive archive, string outputPath)
    {
        var expected = PackageKind.MainContentTypeFor(outputPath);
        var entry = archive.GetEntry("[Content_Types].xml");
        if (expected == null || entry == null) return;

        var contentTypes = LoadXml(entry);
        var root = contentTypes.Root!;
        var mainOverride = root.Elements(ContentTypesNs + "Override")
            .FirstOrDefault(o => PackagePaths.SamePartName(o.Attribute("PartName")?.Value ?? "", PackageXml.FindMainPart(archive) ?? ""));
        if (mainOverride?.Attribute("ContentType")?.Value == expected) return;

        if (mainOverride == null)
            root.Add(new XElement(ContentTypesNs + "Override",
                new XAttribute("PartName", "/" + PackageXml.FindMainPart(archive)),
                new XAttribute("ContentType", expected)));
        else
            mainOverride.SetAttributeValue("ContentType", expected);

        ReplaceXmlEntry(archive, "[Content_Types].xml", contentTypes);
    }

    /// <summary>
    /// Removes the commentsExtended, commentsIds and commentsExtensible entries of comments that were removed
    /// with an empty list's row, as Word does when it deletes a comment.
    /// </summary>
    private static void PruneCommentMetadata(ZipArchive archive, IReadOnlySet<string> paraIds, List<string> modifiedParts)
    {
        if (paraIds.Count == 0) return;

        var durableIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Prune(string relationshipType, XName entryName, XName keyName, IReadOnlySet<string> keys, XName? collect = null)
        {
            if (RelatedPartName(archive, relationshipType) is not { } partName) return;
            var document = LoadXml(PackageXml.FindEntry(archive, partName)!);
            var stale = document.Root?.Elements(entryName)
                .Where(e => keys.Contains(e.Attribute(keyName)?.Value ?? "")).ToList() ?? [];
            if (stale.Count == 0) return;
            if (collect != null)
                foreach (var entry in stale)
                    if (entry.Attribute(collect)?.Value is { } value) durableIds.Add(value);
            stale.Remove();
            ReplaceXmlEntry(archive, partName, document);
            modifiedParts.Add(partName);
        }

        Prune(Namespaces.RelationshipTypes.CommentsExtended, Namespaces.W15 + "commentEx", Namespaces.W15 + "paraId", paraIds);
        Prune(Namespaces.RelationshipTypes.CommentsIds, Namespaces.W16cid + "commentId", Namespaces.W16cid + "paraId", paraIds,
            collect: Namespaces.W16cid + "durableId");
        Prune(Namespaces.RelationshipTypes.CommentsExtensible, Namespaces.W16cex + "commentExtensible",
            Namespaces.W16cex + "durableId", durableIds);
    }

    /// <summary>The package part the main document relates to with <paramref name="relationshipType"/>, if any.</summary>
    private static string? RelatedPartName(ZipArchive archive, string relationshipType)
    {
        var mainPart = PackageXml.RequireMainPart(archive, "Template package");
        var relationships = PackageXml.FindEntry(archive, PackagePaths.Relationships(mainPart));
        if (relationships == null) return null;
        var target = LoadXml(relationships).Root?
            .Elements(XNamespace.Get("http://schemas.openxmlformats.org/package/2006/relationships") + "Relationship")
            .FirstOrDefault(r => r.Attribute("Type")?.Value == relationshipType && r.Attribute("TargetMode")?.Value != "External")?
            .Attribute("Target")?.Value;
        if (target == null) return null;
        var path = PackagePaths.Resolve(mainPart, target);
        return archive.Entries.FirstOrDefault(e => PackagePaths.SamePartName(e.FullName, path))?.FullName;
    }

    private static void StampCoreProperties(ZipArchive archive, DateTime utcNow)
    {
        var corePart = PackageXml.CorePropertiesPart(archive);
        var entry = PackageXml.FindEntry(archive, corePart);
        if (entry == null) return;
        var core = LoadXml(entry);
        if (core.Root == null) return;
        CorePropertyStamp.StampSave(core.Root, utcNow);
        ReplaceXmlEntry(archive, corePart, core);
    }

    /// <summary>Reopens the produced package and parses every written part before anything is saved.</summary>
    private static void VerifyPackage(byte[] packageBytes, IEnumerable<string> writtenParts)
    {
        using var stream = new MemoryStream(packageBytes);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var mainPart = PackageXml.RequireMainPart(archive, "Filled package");
        foreach (var name in writtenParts.Append(mainPart).Append("[Content_Types].xml").Distinct())
        {
            var entry = PackageXml.FindEntry(archive, name)
                ?? throw new DocumentCorruptionException($"Fill validation failed: part {name} is missing from the result");
            var document = LoadXml(entry);
            if (document.Root == null)
                throw new DocumentCorruptionException($"Fill validation failed: part {name} has no root element");
        }

        var main = LoadXml(PackageXml.FindEntry(archive, mainPart)!).Root;
        if (main?.Element(W + "body") == null)
            throw new DocumentCorruptionException("Fill validation failed: the main document part lost its body");
    }

    private static XDocument LoadXml(ZipArchiveEntry entry)
    {
        return PackageXml.Load(entry, LoadOptions.PreserveWhitespace);
    }

    private static void ReplaceXmlEntry(ZipArchive archive, string partName, XDocument document)
    {
        if (PackageXml.FindEntry(archive, partName) is { } existing)
        {
            partName = existing.FullName;
            existing.Delete();
        }
        var entry = archive.CreateEntry(partName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            OmitXmlDeclaration = false,
            Indent = false
        };
        using var writer = XmlWriter.Create(stream, settings);
        document.Save(writer);
    }

    #endregion
}

/// <summary>What a fill produced; <see cref="PackageBytes"/> is the complete output package.</summary>
public sealed class TemplateFillOutcome
{
    public byte[] PackageBytes { get; set; } = Array.Empty<byte>();
    public int PlaceholdersFound { get; set; }
    public int PlaceholdersFilled { get; set; }
    public List<TemplateRepeatedRow> RepeatedRows { get; } = new();
    public int TablesRemoved { get; set; }
    public List<string> ModifiedParts { get; } = new();
    public List<string> UnusedDataKeys { get; } = new();
}

/// <summary>A prototype row in <paramref name="Part"/> repeated <paramref name="Rows"/> times for <paramref name="List"/>.</summary>
public sealed record TemplateRepeatedRow(string Part, string List, int Rows);
