using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DocuPatch.Commands.List;
using DocuPatch.Commands.Table;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands;

/// <summary>
/// Copies a paragraph, a table, or a block of consecutive content (paragraphs, tables, and block
/// content controls) to another place in the same part, once or several times, the way copy and
/// paste does in Word: formatting, pictures, links, fields, content controls, comments, and
/// footnotes/endnotes come along; bookmarks stay with the original. Each copy gets its own IDs
/// (paragraphs, rows, pictures, content controls, notes, comments, legacy shapes), lists that start
/// in the block start again in each copy, and SEQ captions are renumbered.
/// </summary>
public partial class CopyCommands : ICommandHandler
{
    /// <summary>Most copies one command makes.</summary>
    public const int MaxCopies = 100;

    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace W14 = Namespaces.W14;
    private static readonly XNamespace V = "urn:schemas-microsoft-com:vml";
    private static readonly XNamespace O = "urn:schemas-microsoft-com:office:office";
    private static readonly XNamespace PackageRelationships = "http://schemas.openxmlformats.org/package/2006/relationships";

    /// <summary>Containers that can hold paragraphs and tables (the same places move accepts).</summary>
    private static readonly HashSet<string> BlockContainers =
        ["body", "tc", "hdr", "ftr", "footnote", "endnote", "comment", "sdtContent"];

    private readonly ILogger<CopyCommands> _logger;

    public CopyCommands(ILogger<CopyCommands> logger)
    {
        _logger = logger;
    }

    public void Execute(Command command, CommandContext context, CommandResult result)
    {
        if (command.GetCommandType() != CommandType.Copy)
            throw new InvalidCommandException($"CopyCommands cannot handle: {command.GetCommandType()}");

        var count = command.Replacements?.Count ?? command.Count ?? 1;
        if (command.Replacements is { Count: 0 })
            throw new InvalidCommandException("replacements must have one entry per copy",
                "Example: \"replacements\": [{\"A-1\": \"A-2\"}, {\"A-1\": \"A-3\"}] makes two copies.");
        if (count < 1 || count > MaxCopies)
            throw new InvalidCommandException($"count must be between 1 and {MaxCopies}",
                "Split larger runs into several copy commands; each continues after the last copy.");
        ValidateReplacements(command.Replacements);

        // ---- Source block ----
        var block = ResolveBlock(command, context, out var firstId, out var lastId);
        var part = context.GetPartNameForElement(block[0]);
        ValidateBlock(block, firstId);

        var footnotes = ReferencedAnnotations(block, "footnote", context.Structure.Footnotes);
        var endnotes = ReferencedAnnotations(block, "endnote", context.Structure.Endnotes);
        // Comments can also sit in the text of a copied note.
        var comments = ReferencedAnnotations([.. block, .. footnotes.Values, .. endnotes.Values], "comment", context.Structure.Comments);
        RequireCopyableRelationships(context.Structure, part, block);
        RequireCopyableRelationships(context.Structure, "comments", comments.Values);
        RequireCopyableRelationships(context.Structure, "footnotes", footnotes.Values);
        RequireCopyableRelationships(context.Structure, "endnotes", endnotes.Values);

        RequireNoNestedReferences(comments.Values, "comment", "commentReference", "footnoteReference", "endnoteReference");
        RequireNoNestedReferences(footnotes.Values.Concat(endnotes.Values), "footnote or endnote", "footnoteReference", "endnoteReference");

        // ---- Destination ----
        var requestedDestination = command.Before ?? command.After
            ?? throw new InvalidCommandException("copy requires 'after' or 'before'",
                "Example: {\"copy\": \"FIRST_ID\", \"through\": \"LAST_ID\", \"after\": \"TARGET_ID\"}");
        var position = command.Before != null ? "before" : "after";
        var (destinationId, resolvedPosition, cursorKey) = context.ResolveInsertionTarget(requestedDestination, position, "copy");
        XElement? anchor = null;
        XElement destinationParent;
        if (destinationId is "first" or "last")
        {
            if (part != "document")
                throw new InvalidCommandException("\"first\" and \"last\" are places in the document body; this block is in another part",
                    "Give an element ID in the same header, footer, or note as the destination.");
            destinationParent = context.Reader.GetBody(context.Structure);
        }
        else
        {
            anchor = CommandHelpers.GetInsertionAnchor(context.GetTargetElement(destinationId));
            if (context.GetPartNameForElement(anchor) != part)
                throw new InvalidCommandException(
                    "Copying content between document parts is not supported; source and destination must belong to the same body, header, footer, or note part");
            destinationParent = anchor.Parent
                ?? throw new InvalidCommandException($"Destination {destinationId} is not attached to the document");
        }
        if (!BlockContainers.Contains(destinationParent.Name.LocalName))
            throw new InvalidCommandException("Destination cannot contain paragraph or table content");

        // ---- Build every copy from the untouched source before inserting any, so a destination
        // inside the block (for example a cell of the copied table) never copies an earlier copy. ----
        var state = new CopyState(context);
        var neighbors = InsertionNeighbors(destinationId, resolvedPosition, anchor, destinationParent);
        var listRestarts = command.ContinueLists == true ? [] : ListsToRestart(block, neighbors, context);
        // Restarted copies share their definition's counters with the original; anything of that
        // definition after the copies keeps the numbers it shows now (restored below).
        var sequencesBefore = listRestarts
            .Select(num => ListHelpers.GetNumAbstractNumId(num)!.Value).Distinct()
            .Select(abstractId => ListHelpers.SnapshotSequences(context.Structure, abstractId)).ToList();
        var copies = new List<List<XElement>>();
        for (var copyIndex = 0; copyIndex < count; copyIndex++)
        {
            var holder = new XElement(W + "holder", block.Select(element => new XElement(element)));
            var copy = new CopyContext(state, RestartLists(listRestarts, context));
            ProcessContent(holder, copy, comments, footnotes, endnotes);
            AddMissingCommentStarts(holder);
            CopyCommentMetadata(copy);
            if (command.Replacements is { } replacements)
                ApplyReplacements(holder, copy.Notes, replacements[copyIndex], copyIndex);

            var nodes = holder.Elements().ToList();
            holder.RemoveNodes();
            if (nodes.Count == 0)
                throw new InvalidCommandException("The block has no content to copy (only bookmark or comment markers)");
            copies.Add(nodes);
        }

        // Every cell must end with a paragraph; refuse before changing anything. The copies end the cell
        // when they go after its last block (markers such as a bookmark end may still follow it).
        if (destinationParent.Name == W + "tc" && copies[^1][^1].Name != W + "p" &&
            (destinationId == "last" || (resolvedPosition == "after" && !anchor!.ElementsAfterSelf().Any(IsBlock))))
            throw new InvalidCommandException("Copy would leave a table cell without its required final paragraph",
                "Copy to before the cell's last paragraph instead.");

        // ---- Insert ----
        XElement? cursor = null;
        foreach (var nodes in copies)
        {
            if (cursor != null)
                cursor.AddAfterSelf(nodes);
            else if (destinationId == "first")
                destinationParent.AddFirst(nodes);
            else if (destinationId == "last")
            {
                if (destinationParent.Element(W + "sectPr") is { } sectPr) sectPr.AddBeforeSelf(nodes);
                else destinationParent.Add(nodes);
            }
            else if (resolvedPosition == "before")
                anchor!.AddBeforeSelf(nodes);
            else
                anchor!.AddAfterSelf(nodes);
            cursor = nodes[^1];
        }

        // ---- Register, release, renumber ----
        foreach (var node in copies.SelectMany(nodes => nodes))
        {
            Register(node, part, context);
            context.Unprotect(node);
        }
        foreach (var (notePart, note) in state.AddedNotes)
            Register(note, notePart, context);
        foreach (var dirty in state.DirtyParts.Append(part))
            context.Writer.MarkDirty(context.Structure, dirty);
        // Tables that touch are one table in Word, so a copy that starts or ends with a table is kept apart
        // from a table beside it. Tables that touch inside the block stay as they are in the original.
        var separators = new List<string>();
        foreach (var nodes in copies)
        {
            if (nodes.FirstOrDefault(IsBlock) is { } first && first.Name == W + "tbl")
                separators.AddRange(TableHelpers.SeparateFromAdjacentTables(first, context, after: false));
            if (nodes.LastOrDefault(IsBlock) is { } last && last.Name == W + "tbl")
                separators.AddRange(TableHelpers.SeparateFromAdjacentTables(last, context, before: false));
        }
        RenumberCaptions(copies, context);
        foreach (var before in sequencesBefore)
            state.SequencesKept += ListHelpers.RestoreSequences(context, context.Structure.Numbering!, before);

        // ---- Result ----
        var copyStarts = copies.Select(nodes => nodes.SelectMany(AddressableIds).First()).ToList();
        result.CreatedIds.AddRange(copies.SelectMany(nodes => nodes).SelectMany(AddressableIds));
        result.CreatedId = LastAddressableId(copies[^1]);
        result.InsertionTargetId = cursorKey;
        var source = firstId == lastId ? firstId : $"{firstId} through {lastId}";
        result.Details = $"Copied {source} {count} time{(count == 1 ? "" : "s")} {resolvedPosition} {destinationId}; " +
                         $"{(count == 1 ? "the copy starts" : "copies start")} at {string.Join(", ", copyStarts)}" +
                         state.Summary() +
                         (separators.Count > 0
                             ? $"; added empty paragraph{(separators.Count == 1 ? "" : "s")} {string.Join(", ", separators)} to keep adjacent tables separate (tables that touch are one table in Word)"
                             : "");
        _logger.LogDebug("Copied {Source} {Count} times {Position} {Destination}", source, count, resolvedPosition, destinationId);
    }

    #region Source block

    /// <summary>
    /// The consecutive siblings from the copy target through the through target. A table is addressed
    /// by its first row. When the two are not siblings, block content controls around either end are
    /// included, as long as both ends then share a container (body, cell, header, note).
    /// </summary>
    private static List<XElement> ResolveBlock(Command command, CommandContext context, out string firstId, out string lastId)
    {
        var first = BlockElement(command.Copy!, context, out firstId);
        lastId = firstId;
        var last = command.Through == null ? first : BlockElement(command.Through, context, out lastId);

        var (start, end) = (from a in BlockChain(first).Select((element, depth) => (element, depth))
                            from b in BlockChain(last).Select((element, depth) => (element, depth))
                            where a.element.Parent != null && a.element.Parent == b.element.Parent
                            orderby a.depth + b.depth
                            select (a.element, b.element)).FirstOrDefault();
        if (start == null || end == null)
            throw new InvalidCommandException($"{firstId} and {lastId} are not in the same place",
                "The first and last element of a block must share a container: both in the body, or both in the same table cell, header, or note.");
        if (start != end && !start.IsBefore(end))
            throw new InvalidCommandException($"'through' ({lastId}) comes before 'copy' ({firstId})",
                "Give the first element of the block in 'copy' and the last in 'through'.");

        var block = new List<XElement> { start };
        if (start != end)
            block.AddRange(start.ElementsAfterSelf().TakeWhile(element => element != end).Append(end));
        return block;
    }

    /// <summary>The paragraph or table a target ID names (a table by its first row).</summary>
    private static XElement BlockElement(string spec, CommandContext context, out string id)
    {
        id = context.ResolveTargetId(spec);
        var element = context.GetTargetElement(id);
        if (element.Name == W + "tr")
        {
            var table = TableHelpers.FindTable(element)!;
            if (TableHelpers.GetTableRows(table).FirstOrDefault() != element)
                throw new InvalidCommandException($"{id} is a table row; copy takes a whole table, addressed by its first row",
                    "To repeat rows inside a table, use add_row, which copies its neighbor's formatting.");
            return table;
        }
        if (element.Name != W + "p" && element.Name != W + "tbl")
            throw new InvalidCommandException($"{id} is not a paragraph or table");
        return element;
    }

    /// <summary>The element, then each block content control that wraps it at its own level.</summary>
    private static IEnumerable<XElement> BlockChain(XElement element)
    {
        yield return element;
        while (element.Parent is { } parent && parent.Name == W + "sdtContent" &&
               parent.Parent is { } sdt && sdt.Name == W + "sdt")
        {
            element = sdt;
            yield return element;
        }
    }

    private static void ValidateBlock(List<XElement> block, string firstId)
    {
        if (block.Any(element => element.DescendantsAndSelf(W + "sectPr").Any()))
            throw new InvalidCommandException("The block contains a section break; copy cannot duplicate section breaks",
                "Copy the content on each side of the section break separately, then add section breaks with add_section_break.");

        // A field that spans paragraphs (such as a table of contents) must be copied whole.
        var depthBefore = FieldStructure.DepthBefore(block[0]);
        var depth = depthBefore;
        foreach (var fldChar in block.SelectMany(element => element.DescendantsAndSelf(W + "fldChar")))
        {
            var type = fldChar.Attribute(W + "fldCharType")?.Value;
            if (type == "begin") depth++;
            else if (type is "separate" or "end" && depth == 0) depth = -1;
            else if (type == "end") depth--;
            if (depth < 0) break;
        }
        if (depth != 0 || depthBefore != 0)
            throw new InvalidCommandException(
                $"The block starting at {firstId} begins or ends inside a field that spans paragraphs (such as a table of contents)",
                "Include all of the field's paragraphs in the block, or leave the field out.");
    }

    private static void ValidateReplacements(List<Dictionary<string, string>>? replacements)
    {
        if (replacements == null) return;
        for (var i = 0; i < replacements.Count; i++)
        {
            if (replacements[i] == null || replacements[i].Count == 0)
                throw new InvalidCommandException($"replacements[{i}] is empty",
                    "Each entry maps text in the block to its text in that copy, for example {\"A-1\": \"A-2\"}; use {\"A-1\": \"A-1\"} to keep it.");
            foreach (var (find, replacement) in replacements[i])
            {
                if (string.IsNullOrEmpty(find))
                    throw new InvalidCommandException($"replacements[{i}] has an empty search text");
                if (replacement == null)
                    throw new InvalidCommandException($"replacements[{i}] gives no text for '{find}'");
            }
        }
    }

    /// <summary>Comments, footnotes, or endnotes referenced inside the block, by ID.</summary>
    private static Dictionary<string, XElement> ReferencedAnnotations(List<XElement> block, string kind, XDocument? part)
    {
        var ids = block.SelectMany(element => element.Descendants(W + (kind + "Reference")))
            .Select(reference => reference.Attribute(W + "id")?.Value).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var found = new Dictionary<string, XElement>(StringComparer.Ordinal);
        if (ids.Count == 0) return found;
        foreach (var annotation in part?.Root?.Elements(W + kind) ?? [])
            if (annotation.Attribute(W + "id")?.Value is { } id && ids.Contains(id))
                found[id] = annotation;
        var missing = ids.Where(id => !found.ContainsKey(id)).ToList();
        if (missing.Count > 0)
            throw new DocumentCorruptionException($"The block references {kind} {string.Join(", ", missing)}, which the document does not contain");
        return found;
    }

    /// <summary>
    /// Word never puts these references inside a comment or note. A malformed document that does could
    /// make a comment or note refer to itself, which has no finite copy.
    /// </summary>
    private static void RequireNoNestedReferences(IEnumerable<XElement> annotations, string kind, params string[] references)
    {
        foreach (var annotation in annotations)
            if (annotation.Descendants().FirstOrDefault(e => e.Name.Namespace == W && references.Contains(e.Name.LocalName)) is { } nested)
                throw new DocumentCorruptionException(
                    $"The block's {kind} {annotation.Attribute(W + "id")?.Value} contains a {nested.Name.LocalName}, which Word does not allow there; it cannot be copied");
    }

    /// <summary>
    /// Pictures and hyperlinks share their relationship with the original, as they do after a paste in
    /// the same document. Charts, diagrams, embedded objects, controls, and other parts would need their
    /// own copy of the part, which copy does not make; such blocks are refused.
    /// </summary>
    private static void RequireCopyableRelationships(DocumentStructure structure, string part, IEnumerable<XElement> roots)
    {
        foreach (var attribute in roots.SelectMany(root => root.DescendantsAndSelf()).SelectMany(element => element.Attributes())
                     .Where(attribute => attribute.Name.Namespace == Namespaces.R))
        {
            var type = RelationshipType(structure, part, attribute.Value);
            if (type != null && (type.EndsWith("/image", StringComparison.Ordinal) || type.EndsWith("/hyperlink", StringComparison.Ordinal)))
                continue;
            var kind = type == null ? "a missing relationship" : $"a linked part of type '{type[(type.LastIndexOf('/') + 1)..]}'";
            throw new InvalidCommandException(
                $"The block contains {kind} ({attribute.Parent!.Name.LocalName}, {attribute.Value}); copy only duplicates text, tables, pictures, and links",
                "Copy the content around it, and insert that object again in each copy (for example with add_image for a picture).");
        }
    }

    private static string? RelationshipType(DocumentStructure structure, string part, string rId)
    {
        var pending = structure.PendingRelationships.GetValueOrDefault(part)?.FirstOrDefault(r => r.RId == rId);
        if (pending is { RId: not null } found) return found.Type;
        var relationships = part == "document" ? structure.DocumentRelationships : structure.PartRelationships.GetValueOrDefault(part);
        return relationships?.Root?.Elements(PackageRelationships + "Relationship")
            .FirstOrDefault(r => r.Attribute("Id")?.Value == rId)?.Attribute("Type")?.Value;
    }

    #endregion

    #region Copy fix-ups

    /// <summary>IDs and counters shared by every copy one command makes.</summary>
    private sealed class CopyState(CommandContext context)
    {
        public CommandContext Context { get; } = context;
        public HashSet<string> DirtyParts { get; } = new(StringComparer.Ordinal);
        public List<(string Part, XElement Note)> AddedNotes { get; } = [];
        public int CommentsCopied { get; set; }
        public int NotesCopied { get; set; }
        public int BookmarksLeft { get; set; }
        public int ListsRestarted { get; set; }
        public int SequencesKept { get; set; }
        private int? _nextShapeNumber;
        private HashSet<string>? _durableIds;

        /// <summary>Next free legacy (VML) shape number, above every _x0000_sN in the package.</summary>
        public int NextShapeNumber()
        {
            _nextShapeNumber ??= Context.Structure.ContentParts()
                .SelectMany(p => p.Content.Descendants()).SelectMany(e => e.Attributes())
                .Select(a => ShapeIdPattern().Match(a.Value)).Where(m => m.Success)
                .Select(m => int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
                .DefaultIfEmpty(1024).Max() + 1;
            var next = _nextShapeNumber.Value;
            _nextShapeNumber = next + 1;
            return next;
        }

        /// <summary>A new comment durable ID (8 hex digits below 7FFFFFFF), unique in the package.</summary>
        public string NewDurableId()
        {
            if (_durableIds == null)
            {
                _durableIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var metadata in Context.Structure.CommentMetadata.Values)
                    foreach (var attribute in metadata.Descendants().Attributes()
                                 .Where(a => a.Name.LocalName == "durableId"))
                        _durableIds.Add(attribute.Value);
            }
            return WordIdGenerator.GenerateUnique(_durableIds);
        }

        public string Summary()
        {
            var notes = new List<string>();
            if (ListsRestarted > 0) notes.Add($"{ListsRestarted} list{(ListsRestarted == 1 ? "" : "s")} restarted in the copies");
            if (SequencesKept > 0) notes.Add($"kept the numbering of {SequencesKept} later list sequence{(SequencesKept == 1 ? "" : "s")}");
            if (CommentsCopied > 0) notes.Add($"{CommentsCopied} comment{(CommentsCopied == 1 ? "" : "s")} copied");
            if (NotesCopied > 0) notes.Add($"{NotesCopied} footnote/endnote{(NotesCopied == 1 ? "" : "s")} copied");
            if (BookmarksLeft > 0) notes.Add("bookmarks stay with the original");
            return notes.Count == 0 ? "" : $" ({string.Join("; ", notes)})";
        }
    }

    /// <summary>The mappings for one copy: old to new paragraph IDs, shape IDs, comments, and list instances.</summary>
    private sealed class CopyContext(CopyState state, Dictionary<string, string> numIds)
    {
        public CopyState State { get; } = state;
        public Dictionary<string, string> NumIds { get; } = numIds;
        public Dictionary<string, string> ParaIds { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> TextIds { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> ShapeIds { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> AnchorIds { get; } = new(StringComparer.Ordinal);
        /// <summary>Copied comments: original element and its copy.</summary>
        public List<(XElement Original, XElement Copy)> Comments { get; } = [];
        /// <summary>Copied footnote and endnote elements (for replacements).</summary>
        public List<XElement> Notes { get; } = [];
    }

    /// <summary>A legacy shape ID (_x0000_sN, or _x0000_iN for an inline picture), or a "#" reference to one.</summary>
    [GeneratedRegex(@"^#?_x0000_([si])(\d+)$")]
    private static partial Regex ShapeIdPattern();

    /// <summary>
    /// Gives a cloned subtree its own identity: drops bookmarks (they stay with the original) and
    /// comment markers whose comment is not copied, copies referenced comments and notes, and renews
    /// paragraph/row, picture, content control, legacy shape, and list instance IDs.
    /// </summary>
    private static void ProcessContent(XElement root, CopyContext copy,
        Dictionary<string, XElement> comments, Dictionary<string, XElement> footnotes, Dictionary<string, XElement> endnotes)
    {
        var state = copy.State;
        var ids = state.Context.IdRegistry;

        // Bookmarks and permission ranges stay with the original, as after a paste in Word.
        var bookmarks = root.Descendants().Where(e => e.Name == W + "bookmarkStart" || e.Name == W + "bookmarkEnd" ||
                                                      e.Name == W + "permStart" || e.Name == W + "permEnd").ToList();
        state.BookmarksLeft += bookmarks.Count(e => e.Name == W + "bookmarkStart");
        bookmarks.Remove();

        // Comments: a comment is copied when its reference is in the copy; markers of comments whose
        // reference is outside the block are dropped.
        var commentIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var reference in root.Descendants(W + "commentReference").ToList())
        {
            var oldId = reference.Attribute(W + "id")!.Value;
            if (!commentIds.TryGetValue(oldId, out var newId))
            {
                newId = ids.GenerateCommentId().ToString(CultureInfo.InvariantCulture);
                commentIds[oldId] = newId;
                var original = comments[oldId];
                var clone = new XElement(original);
                clone.SetAttributeValue(W + "id", newId);
                ProcessContent(clone, copy, comments, footnotes, endnotes);
                state.Context.Structure.Comments!.Root!.Add(clone);
                state.AddedNotes.Add(("comments", clone));
                copy.Comments.Add((original, clone));
                state.DirtyParts.Add("comments");
                state.CommentsCopied++;
            }
            reference.SetAttributeValue(W + "id", newId);
        }
        foreach (var marker in root.Descendants().Where(e => e.Name == W + "commentRangeStart" || e.Name == W + "commentRangeEnd").ToList())
        {
            if (commentIds.TryGetValue(marker.Attribute(W + "id")?.Value ?? "", out var newId))
                marker.SetAttributeValue(W + "id", newId);
            else
                marker.Remove();
        }

        // Footnotes and endnotes: each reference gets its own copy of the note.
        foreach (var (kind, source, notePart) in new[] { ("footnote", footnotes, "footnotes"), ("endnote", endnotes, "endnotes") })
        {
            foreach (var reference in root.Descendants(W + (kind + "Reference")).ToList())
            {
                var newId = (kind == "footnote" ? ids.GenerateFootnoteId() : ids.GenerateEndnoteId()).ToString(CultureInfo.InvariantCulture);
                var clone = new XElement(source[reference.Attribute(W + "id")!.Value]);
                clone.SetAttributeValue(W + "id", newId);
                ProcessContent(clone, copy, comments, footnotes, endnotes);
                (kind == "footnote" ? state.Context.Structure.Footnotes : state.Context.Structure.Endnotes)!.Root!.Add(clone);
                state.AddedNotes.Add((notePart, clone));
                copy.Notes.Add(clone);
                state.DirtyParts.Add(notePart);
                state.NotesCopied++;
                reference.SetAttributeValue(W + "id", newId);
            }
        }

        foreach (var element in root.DescendantsAndSelf())
        {
            // Paragraph and row identity. A text box's legacy (mc:Fallback) copy keeps matching its
            // main copy, because the same old ID maps to the same new one within a copy.
            if (element.Name == W + "p" || element.Name == W + "tr")
            {
                element.SetAttributeValue(W14 + "paraId", MapId(copy.ParaIds, element.Attribute(W14 + "paraId")?.Value, ids.GenerateParaId));
                element.SetAttributeValue(W14 + "textId", MapId(copy.TextIds, element.Attribute(W14 + "textId")?.Value, ids.GenerateTextId));
            }
            else if (element.Name == W + "sdtPr" && element.Element(W + "id") is { } sdtId)
                sdtId.SetAttributeValue(W + "val", ids.GenerateSdtId().ToString(CultureInfo.InvariantCulture));
            else if (element.Name == Namespaces.Wp + "docPr")
                element.SetAttributeValue("id", ids.GenerateDocPrId().ToString(CultureInfo.InvariantCulture));
            else if (element.Name == Namespaces.Pic + "cNvPr")
                element.SetAttributeValue("id", ids.GeneratePicId().ToString(CultureInfo.InvariantCulture));
            else if (element.Name == W + "numId" && element.Parent?.Name == W + "numPr" &&
                     copy.NumIds.TryGetValue(element.Attribute(W + "val")?.Value ?? "", out var numId))
                element.SetAttributeValue(W + "val", numId);

            // Drawing anchors (wp14:anchorId/editId) and legacy shapes (_x0000_sN in id and o:spid).
            foreach (var attribute in element.Attributes().ToList())
            {
                if (attribute.Name == Namespaces.Wp14 + "anchorId" || attribute.Name == Namespaces.Wp14 + "editId")
                    attribute.Value = MapId(copy.AnchorIds, attribute.Value, ids.GenerateParaId);
                else if ((element.Name.Namespace == V || element.Name.Namespace == O || attribute.Name == O + "spid") &&
                         attribute.Name.LocalName is "id" or "spid" or "idref" or "start" or "end" &&
                         ShapeIdPattern().Match(attribute.Value) is { Success: true } shapeId)
                {
                    // o:rules connectors (idref, start, end) refer to shapes with or without "#".
                    var reference = attribute.Value.StartsWith('#') ? "#" : "";
                    attribute.Value = reference + MapId(copy.ShapeIds, attribute.Value.TrimStart('#'),
                        () => $"_x0000_{shapeId.Groups[1].Value}{state.NextShapeNumber().ToString(CultureInfo.InvariantCulture)}");
                }
            }
        }
    }

    private static string MapId(Dictionary<string, string> map, string? oldId, Func<string> generate)
    {
        if (oldId == null) return generate();
        if (!map.TryGetValue(oldId, out var newId))
            map[oldId] = newId = generate();
        return newId;
    }

    /// <summary>
    /// Copies the commentsExtended, commentsIds, and commentsExtensible entries of each copied comment.
    /// A copied reply stays a reply to the copied parent; a reply copied without its parent becomes a
    /// comment of its own.
    /// </summary>
    private static void CopyCommentMetadata(CopyContext copy)
    {
        if (copy.Comments.Count == 0) return;
        var structure = copy.State.Context.Structure;
        var paragraphIds = copy.Comments
            .SelectMany(pair => pair.Original.Descendants(W + "p").Zip(pair.Copy.Descendants(W + "p")))
            .Select(pair => (Old: pair.First.Attribute(W14 + "paraId")?.Value, New: pair.Second.Attribute(W14 + "paraId")!.Value))
            .Where(pair => pair.Old != null)
            .DistinctBy(pair => pair.Old)
            .ToDictionary(pair => pair.Old!, pair => pair.New, StringComparer.Ordinal);

        if (structure.CommentMetadata.TryGetValue("commentsExtended", out var extended) && extended.Root is { } extendedRoot)
        {
            foreach (var entry in extendedRoot.Elements(Namespaces.W15 + "commentEx").ToList())
            {
                if (!paragraphIds.TryGetValue(entry.Attribute(Namespaces.W15 + "paraId")?.Value ?? "", out var newParaId)) continue;
                var clone = new XElement(entry);
                clone.SetAttributeValue(Namespaces.W15 + "paraId", newParaId);
                if (clone.Attribute(Namespaces.W15 + "paraIdParent") is { } parent)
                {
                    if (paragraphIds.TryGetValue(parent.Value, out var newParent)) parent.Value = newParent;
                    else parent.Remove();
                }
                extendedRoot.Add(clone);
                copy.State.DirtyParts.Add("commentsExtended");
            }
        }

        var durableIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (structure.CommentMetadata.TryGetValue("commentsIds", out var commentIds) && commentIds.Root is { } idsRoot)
        {
            foreach (var entry in idsRoot.Elements(Namespaces.W16cid + "commentId").ToList())
            {
                if (!paragraphIds.TryGetValue(entry.Attribute(Namespaces.W16cid + "paraId")?.Value ?? "", out var newParaId)) continue;
                var clone = new XElement(entry);
                clone.SetAttributeValue(Namespaces.W16cid + "paraId", newParaId);
                var durableId = copy.State.NewDurableId();
                if (entry.Attribute(Namespaces.W16cid + "durableId")?.Value is { } oldDurableId)
                    durableIds[oldDurableId] = durableId;
                clone.SetAttributeValue(Namespaces.W16cid + "durableId", durableId);
                idsRoot.Add(clone);
                copy.State.DirtyParts.Add("commentsIds");
            }
        }

        if (durableIds.Count > 0 && structure.CommentMetadata.TryGetValue("commentsExtensible", out var extensible) && extensible.Root is { } extensibleRoot)
        {
            foreach (var entry in extensibleRoot.Elements(Namespaces.W16cex + "commentExtensible").ToList())
            {
                if (!durableIds.TryGetValue(entry.Attribute(Namespaces.W16cex + "durableId")?.Value ?? "", out var newDurableId)) continue;
                var clone = new XElement(entry);
                clone.SetAttributeValue(Namespaces.W16cex + "durableId", newDurableId);
                extensibleRoot.Add(clone);
                copy.State.DirtyParts.Add("commentsExtensible");
            }
        }
    }

    /// <summary>
    /// Replaces text in one copy (its paragraphs, including table cells, text boxes, and its copied
    /// notes), in the order given, keeping each run's formatting. Every search text must occur in the copy.
    /// </summary>
    private static void ApplyReplacements(XElement holder, List<XElement> notes, Dictionary<string, string> replacements, int copyIndex)
    {
        var paragraphs = holder.Descendants(W + "p").Concat(notes.SelectMany(note => note.Descendants(W + "p"))).ToList();
        foreach (var (find, replacement) in replacements)
        {
            var found = false;
            foreach (var paragraph in paragraphs)
            {
                if (!string.Concat(ParagraphTextEditor.TextNodes(paragraph).Select(node => node.Value)).Contains(find, StringComparison.Ordinal))
                    continue;
                ParagraphTextEditor.Replace(paragraph, find, replacement);
                // A text box's legacy copy repeats its text; only the main copy counts as a match.
                found |= !paragraph.Ancestors(Namespaces.Mc + "Fallback").Any();
            }
            if (!found)
                throw new DocuPatchException($"replacements[{copyIndex}]: '{find}' was not found in the copied content", "TEXT_NOT_FOUND",
                    "Search text is matched within one paragraph and is case-sensitive; check it against explore's text for the block.");
        }
    }

    #endregion

    #region Lists

    /// <summary>
    /// List instances (numIds) to restart in each copy: lists that start in the block, unless the copy meets
    /// an item of the same list definition with an item of its own (its first paragraph right after one, or
    /// its last paragraph right before one). Such a copy joins the list, as a paste does in Word
    /// (duplicating an item gives 1, 2, 3, 4); a section copied after its list's last item restarts. Numbering that runs
    /// on through the document (numbered headings from a style, a list that began before the block) keeps
    /// counting in the copies.
    /// </summary>
    private static List<XElement> ListsToRestart(List<XElement> block, (XElement? Before, XElement? After) neighbors, CommandContext context)
    {
        var numbering = context.Structure.Numbering;
        if (numbering?.Root == null) return [];

        var directNumIds = block.SelectMany(element => element.DescendantsAndSelf(W + "p"))
            .Select(p => p.Element(W + "pPr")?.Element(W + "numPr")?.Element(W + "numId")?.Attribute(W + "val")?.Value)
            .Where(value => int.TryParse(value, out var numId) && numId != 0)
            .Distinct().ToList();
        // Numbering a paragraph style owns (numbered headings) runs through the document, even when a
        // paragraph repeats the style's numId directly.
        var styleNumIds = context.Structure.Styles?.Root?.Elements(W + "style")
            .Select(style => style.Element(W + "pPr")?.Element(W + "numPr")?.Element(W + "numId")?.Attribute(W + "val")?.Value)
            .OfType<string>().ToHashSet(StringComparer.Ordinal) ?? [];
        directNumIds.RemoveAll(id => id != null && styleNumIds.Contains(id));
        if (directNumIds.Count == 0) return [];

        int? AbstractOf(int numId) => ListHelpers.FindNum(numbering, numId) is { } num ? ListHelpers.GetNumAbstractNumId(num) : null;
        var resolve = ListNumberCalculator.CreateParagraphNumberingResolver(context.Structure.Styles);
        int? AbstractOfParagraph(XElement? paragraph) =>
            paragraph != null && resolve(paragraph) is { } numbering1 ? AbstractOf(numbering1.NumId) : null;

        var earlierNumIds = new HashSet<int>();
        var earlierAbstracts = new HashSet<int>();
        var root = block[0].AncestorsAndSelf().Last();
        foreach (var paragraph in root.Descendants(W + "p"))
        {
            if (!paragraph.IsBefore(block[0])) break;
            if (paragraph.Ancestors(Namespaces.Mc + "Fallback").Any() || resolve(paragraph) is not { } numbering1) continue;
            earlierNumIds.Add(numbering1.NumId);
            if (AbstractOf(numbering1.NumId) is { } abstractId) earlierAbstracts.Add(abstractId);
        }
        // The copy joins a list only where it meets that list: its first paragraph after an item of the
        // list, or its last paragraph before one. A heading copied after the last item does not join.
        var adjacentAbstracts = new HashSet<int>();
        if (AbstractOfParagraph(EdgeParagraph(neighbors.Before, atEnd: true)) is { } beforeList &&
            AbstractOfParagraph(EdgeParagraph(block[0], atEnd: false)) == beforeList)
            adjacentAbstracts.Add(beforeList);
        if (AbstractOfParagraph(EdgeParagraph(neighbors.After, atEnd: false)) is { } afterList &&
            AbstractOfParagraph(EdgeParagraph(block[^1], atEnd: true)) == afterList)
            adjacentAbstracts.Add(afterList);

        var restarts = new List<XElement>();
        foreach (var value in directNumIds)
        {
            var numId = int.Parse(value!, CultureInfo.InvariantCulture);
            if (ListHelpers.FindNum(numbering, numId) is not { } num || ListHelpers.GetNumAbstractNumId(num) is not { } abstractId)
                continue;
            if (adjacentAbstracts.Contains(abstractId))
                continue;
            var restartsItself = num.Elements(W + "lvlOverride").Any(o =>
                o.Element(W + "startOverride") != null || o.Element(W + "lvl")?.Element(W + "start") != null);
            if (!earlierAbstracts.Contains(abstractId) || (restartsItself && !earlierNumIds.Contains(numId)))
                restarts.Add(num);
        }
        return restarts;
    }

    private static bool IsBlock(XElement element) =>
        element.Name == W + "p" || element.Name == W + "tbl" || element.Name == W + "sdt" || element.Name == W + "customXml";

    /// <summary>The blocks just before and just after the place the copies go.</summary>
    private static (XElement? Before, XElement? After) InsertionNeighbors(string destinationId, string position, XElement? anchor, XElement parent)
    {
        if (destinationId == "first") return (null, parent.Elements().FirstOrDefault(IsBlock));
        if (destinationId == "last") return (parent.Elements().LastOrDefault(IsBlock), null);
        return position == "before"
            ? (anchor!.ElementsBeforeSelf().LastOrDefault(IsBlock), anchor)
            : (anchor, anchor!.ElementsAfterSelf().FirstOrDefault(IsBlock));
    }

    /// <summary>The paragraph at the start or end of a block, looking into content controls; null for a table.</summary>
    private static XElement? EdgeParagraph(XElement? element, bool atEnd)
    {
        while (element != null && element.Name != W + "p")
        {
            if (element.Name != W + "sdt" && element.Name != W + "customXml") return null;
            var children = (element.Element(W + "sdtContent") ?? element).Elements().Where(IsBlock);
            element = atEnd ? children.LastOrDefault() : children.FirstOrDefault();
        }
        return element;
    }

    /// <summary>
    /// New list instances for one copy: each keeps the original's level overrides and restarts every
    /// level (at the original's own start override, otherwise at the level's start).
    /// </summary>
    private static Dictionary<string, string> RestartLists(List<XElement> nums, CommandContext context)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (nums.Count == 0) return map;
        var numbering = context.Structure.Numbering!;
        foreach (var num in nums)
        {
            var newNumId = context.IdRegistry.GenerateNumId();
            var clone = new XElement(num);
            clone.SetAttributeValue(W + "numId", newNumId);
            foreach (var durable in clone.Attributes().Where(a => a.Name.LocalName == "durableId").ToList())
                durable.Remove();

            var abstractNum = ListHelpers.FindAbstractNum(numbering, ListHelpers.GetNumAbstractNumId(num)!.Value);
            foreach (var restart in ListHelpers.CreateRestartOverrides(abstractNum))
            {
                var level = restart.Attribute(W + "ilvl")!.Value;
                var existing = clone.Elements(W + "lvlOverride").FirstOrDefault(o => o.Attribute(W + "ilvl")?.Value == level);
                if (existing == null)
                    clone.Add(restart);
                else if (existing.Element(W + "startOverride") == null && existing.Element(W + "lvl")?.Element(W + "start") == null)
                    existing.AddFirst(restart.Element(W + "startOverride"));
            }
            var ordered = clone.Elements(W + "lvlOverride")
                .OrderBy(o => int.TryParse(o.Attribute(W + "ilvl")?.Value, out var l) ? l : 0).ToList();
            ordered.Remove();
            clone.Add(ordered);

            ListHelpers.InsertNum(numbering, clone);
            map[num.Attribute(W + "numId")!.Value] = newNumId.ToString(CultureInfo.InvariantCulture);
        }
        context.Structure.DirtyParts.Add("numbering");
        return map;
    }

    #endregion

    #region Results

    private static void Register(XElement element, string part, CommandContext context)
    {
        foreach (var node in element.DescendantsAndSelf())
            if (node.Attribute(W14 + "paraId")?.Value is { } id && !node.Ancestors(Namespaces.Mc + "Fallback").Any())
                context.Structure.AllElements[id] = (part, node);
    }

    /// <summary>Renumbers SEQ captions (Table 1, Figure 2, ...) after copies of them were inserted.</summary>
    private static void RenumberCaptions(List<List<XElement>> copies, CommandContext context)
    {
        var identifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in copies.SelectMany(nodes => nodes))
            foreach (var field in FieldResults.Scan(node))
            {
                var instruction = field.Instruction.ToString();
                if (field.Name == "SEQ" && SeqFieldNumbering.IsReproducible(instruction) && FieldResults.CanSetResult(field))
                    identifiers.Add(SeqFieldNumbering.Identifier(instruction)!);
            }
        foreach (var identifier in identifiers)
            FieldCommands.ReleaseRenumbered(SeqFieldNumbering.Renumber(copies[0][0], identifier), context);
    }

    /// <summary>The IDs a copied block element adds to the result: its paragraphs and table rows, not cell paragraphs.</summary>
    private static IEnumerable<string> AddressableIds(XElement element)
    {
        if (element.Name == W + "p")
            return [element.Attribute(W14 + "paraId")!.Value];
        if (element.Name == W + "tbl")
            return TableHelpers.GetTableRows(element).Select(row => row.Attribute(W14 + "paraId")!.Value);
        return element.Elements().SelectMany(child => child.Name == W + "sdtContent" || child.Name == W + "customXml"
            ? child.Elements().SelectMany(AddressableIds)
            : child.Name == W + "p" || child.Name == W + "tbl" || child.Name == W + "sdt" ? AddressableIds(child) : []);
    }

    /// <summary>
    /// The ID PREV and the insertion cursor continue from: the last paragraph or table (by its first row) at
    /// block level, looking into content controls but never into text boxes or table cells.
    /// </summary>
    private static string LastAddressableId(List<XElement> nodes)
    {
        for (var i = nodes.Count - 1; i >= 0; i--)
            if (LastBlockId(nodes[i]) is { } id)
                return id;
        throw new InvalidOperationException("A copy has no paragraph or table");
    }

    private static string? LastBlockId(XElement element)
    {
        if (element.Name == W + "p")
            return element.Attribute(W14 + "paraId")!.Value;
        if (element.Name == W + "tbl")
            return TableHelpers.GetTableRows(element).FirstOrDefault()?.Attribute(W14 + "paraId")?.Value;
        if (element.Name != W + "sdt" && element.Name != W + "customXml")
            return null;
        return (element.Element(W + "sdtContent") ?? element).Elements().Reverse().Select(LastBlockId).FirstOrDefault(id => id != null);
    }

    /// <summary>
    /// A comment whose range starts before the block but whose reference is in it gets a range start at the
    /// beginning of the copy, so the copied comment covers the copied text.
    /// </summary>
    private static void AddMissingCommentStarts(XElement holder)
    {
        var started = holder.Descendants(W + "commentRangeStart").Select(e => e.Attribute(W + "id")?.Value).ToHashSet();
        foreach (var end in holder.Descendants(W + "commentRangeEnd").ToList())
            if (end.Attribute(W + "id")?.Value is { } id && !started.Contains(id))
                holder.AddFirst(new XElement(W + "commentRangeStart", new XAttribute(W + "id", id)));
    }

    #endregion
}
