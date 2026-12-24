using System.Text.RegularExpressions;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Engine.Revisions;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using DocuPatch.Parsing;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands;

/// <summary>
/// Handles comments, footnotes, and endnotes:
/// - Add/delete comments with ranges
/// - Add/delete footnotes
/// - Add/delete endnotes
/// 
/// Per REWRITE_PLAN.md sections 5.7 and 1.7:
/// - Comments go in comments.xml with range markers in body
/// - Footnotes go in footnotes.xml with reference in body
/// - Endnotes go in endnotes.xml with reference in body
/// - All use Word's native w:id system, not w14:paraId
/// </summary>
public class AnnotationCommands : ICommandHandler
{
    private readonly ILogger<AnnotationCommands> _logger;

    public AnnotationCommands(ILogger<AnnotationCommands> logger)
    {
        _logger = logger;
    }

    public void Execute(Command command, CommandContext context, CommandResult result)
    {
        var commandType = command.GetCommandType();

        switch (commandType)
        {
            case CommandType.AddComment:
                AddComment(command, context, result);
                break;
            case CommandType.DeleteComment:
                DeleteComment(command, context, result);
                break;
            case CommandType.ReplyComment:
                ReplyComment(command, context, result);
                break;
            case CommandType.ResolveComment:
                ResolveComment(command, context, result);
                break;
            case CommandType.AddFootnote:
                AddFootnote(command, context, result);
                break;
            case CommandType.DeleteFootnote:
                DeleteFootnote(command, context, result);
                break;
            case CommandType.AddEndnote:
                AddEndnote(command, context, result);
                break;
            case CommandType.DeleteEndnote:
                DeleteEndnote(command, context, result);
                break;
            default:
                throw new InvalidCommandException($"AnnotationCommands cannot handle: {commandType}");
        }
    }

    #region Comments

    /// <summary>
    /// Adds a comment to a paragraph.
    /// Creates entry in comments.xml and adds range markers + reference in body.
    /// </summary>
    private void AddComment(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.AddComment!);
        var paragraph = context.GetTargetElement(targetId);
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;

        var text = CommandHelpers.GetTextAsString(command.Text);
        var author = command.Author ?? "DocuPatch";
        RunBuilder.ValidateText(author, "Comment author");
        var date = DateTime.UtcNow;
        var partName = context.GetPartNameForElement(paragraph);
        if (partName == "comments")
            throw new InvalidCommandException("Comments cannot be added to paragraphs inside another comment",
                "Target a paragraph in the document body or a footnote/endnote.");
        if (partName.StartsWith("header", StringComparison.Ordinal) || partName.StartsWith("footer", StringComparison.Ordinal))
            throw new InvalidCommandException("Word does not support comments in headers or footers",
                "Target a paragraph in the document body or a footnote/endnote.");

        // Generate comment ID
        var commentId = context.IdRegistry.GenerateCommentId();

        // Ensure comments part exists
        var commentsPart = EnsureCommentsPart(context);

        // Create comment element with paragraph(s) inside
        var commentElement = CreateCommentElement(commentId, author, date, text, context);
        commentsPart.Root!.Add(commentElement);
        RegisterAnnotation(commentElement, "comments", context);

        // Add range markers and reference to the target paragraph
        AddCommentRangeMarkers(paragraph, commentId);

        // Mark parts as dirty
        context.Writer.MarkDirty(context.Structure, "comments");
        context.Writer.MarkDirty(context.Structure, partName);

        result.CreatedId = $"comment-{commentId}";
        result.Details = $"Added comment by {author} to {paraId}";
        _logger.LogInformation("Added comment {CommentId} by {Author} to {ParaId}", commentId, author, paraId);
    }

    /// <summary>
    /// Deletes a comment from the document.
    /// Target is the paragraph containing the comment reference.
    /// </summary>
    private void DeleteComment(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.DeleteComment!);
        var paragraph = context.GetTargetElement(targetId);
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;

        // Find comment reference in the paragraph
        var commentRef = SelectReference(paragraph, "commentReference", command.AnnotationId);
        if (commentRef == null)
        {
            throw new InvalidCommandException(
                $"No comment found in paragraph {paraId}",
                "Target a paragraph that contains a comment");
        }

        var commentId = commentRef.Attribute(Namespaces.W + "id")?.Value
            ?? throw new DocumentCorruptionException("Comment reference missing id");

        // Like Word, deleting a comment deletes its whole thread: replies would otherwise turn into
        // top-level comments. Markers, references, and commentsExtended/Ids/Extensible entries go too.
        var deleted = AnnotationCleanup.DeleteCommentThread(context, commentId);
        context.Session.RemovedCommentIds.UnionWith(deleted);
        var replies = deleted.Count - 1;

        result.DeletedId = $"comment-{commentId}";
        result.Details = replies > 0
            ? $"Deleted comment {commentId} from {paraId} with its {replies} repl{(replies == 1 ? "y" : "ies")}"
            : $"Deleted comment {commentId} from {paraId}";
        _logger.LogInformation("Deleted comment {CommentId} ({Replies} replies) from {ParaId}", commentId, replies, paraId);
    }

    /// <summary>Adds a reply to a comment's thread, anchored to the same text as the thread, as Word does.</summary>
    private void ReplyComment(Command command, CommandContext context, CommandResult result)
    {
        var target = FindComment(command.ReplyComment, "reply_comment", context);
        var start = CommentThreads.Start(context.Structure, target);
        var text = CommandHelpers.GetTextAsString(command.Text);
        var author = command.Author ?? "DocuPatch";
        RunBuilder.ValidateText(author, "Comment author");
        var startId = start.Attribute(Namespaces.W + "id")!.Value;
        if (CommentThreads.Key(start) == null)
            throw new InvalidCommandException($"Comment {startId} has no text paragraph, so a reply cannot be linked to it");

        var last = CommentThreads.Thread(context.Structure, start)[^1];
        var id = context.IdRegistry.GenerateCommentId();
        var reply = CreateCommentElement(id, author, DateTime.UtcNow, text, context);
        last.AddAfterSelf(reply);
        RegisterAnnotation(reply, "comments", context);

        var startKey = CommentThreads.EnsureEntry(context.Structure, context.Writer, start).Attribute(Namespaces.W15 + "paraId")!.Value;
        CommentThreads.EnsureEntry(context.Structure, context.Writer, reply).SetAttributeValue(Namespaces.W15 + "paraIdParent", startKey);

        foreach (var (part, content) in context.Structure.ContentParts())
        {
            var lastId = last.Attribute(Namespaces.W + "id")!.Value;
            foreach (var name in new[] { "commentRangeStart", "commentRangeEnd", "commentReference" })
            {
                List<XElement> Markers(string of) => content.Descendants(Namespaces.W + name).Where(e => e.Attribute(Namespaces.W + "id")?.Value == of).ToList();
                var markers = Markers(lastId);
                if (markers.Count == 0) markers = Markers(startId);
                foreach (var marker in markers)
                {
                    context.ReleaseFromSafetyCheck(marker);
                    var own = new XElement(marker.Name, new XAttribute(Namespaces.W + "id", id));
                    if (name != "commentReference") marker.AddAfterSelf(own);
                    else
                        marker.Parent!.AddAfterSelf(new XElement(Namespaces.W + "r",
                            marker.Parent.Element(Namespaces.W + "rPr") is { } format ? new XElement(format) : null, own));
                    context.Writer.MarkDirty(context.Structure, part);
                }
            }
        }

        context.Writer.MarkDirty(context.Structure, "comments");
        result.CreatedId = $"comment-{id}";
        result.DoesNotAffectPrev = true;
        result.Details = $"Replied to comment {startId} as {author}";
    }

    /// <summary>Marks a comment thread resolved, or open again with resolved: false.</summary>
    private void ResolveComment(Command command, CommandContext context, CommandResult result)
    {
        var start = CommentThreads.Start(context.Structure, FindComment(command.ResolveComment, "resolve_comment", context));
        var id = start.Attribute(Namespaces.W + "id")!.Value;
        var resolved = command.Resolved ?? true;
        if (CommentThreads.Key(start) == null)
            throw new InvalidCommandException($"Comment {id} has no text paragraph, so Word cannot store whether it is resolved");
        CommentThreads.EnsureEntry(context.Structure, context.Writer, start);
        // Word stores the state on every comment of the thread.
        foreach (var comment in CommentThreads.Thread(context.Structure, start))
            CommentThreads.Entry(context.Structure, comment)?.SetAttributeValue(Namespaces.W15 + "done", resolved ? "1" : "0");
        context.Writer.MarkDirty(context.Structure, "commentsExtended");
        result.ModifiedId = $"comment-{id}";
        result.Details = resolved ? $"Resolved comment {id}" : $"Reopened comment {id}";
    }

    private static XElement FindComment(object? value, string operation, CommandContext context)
    {
        var text = value?.ToString() ?? "";
        var id = text.StartsWith("comment-", StringComparison.OrdinalIgnoreCase) ? text["comment-".Length..] : text;
        return CommentThreads.Find(context.Structure, id) ?? throw new InvalidCommandException(
            $"No comment has ID '{text}'",
            $"Give {operation} the annotation ID shown by explore (view=\"targets\" or \"full\"), e.g. {{\"{operation}\": 3}}.");
    }

    /// <summary>
    /// Ensures the comments.xml part exists, creating it if necessary.
    /// </summary>
    private XDocument EnsureCommentsPart(CommandContext context)
    {
        if (context.Structure.Comments != null)
            return context.Structure.Comments;

        // Use DocumentWriter.CreateCommentsPart to create the part with proper relationship
        return context.Writer.CreateCommentsPart(context.Structure);
    }

    /// <summary>
    /// Creates a comment element for comments.xml.
    /// </summary>
    private XElement CreateCommentElement(int commentId, string author, DateTime date, string text, CommandContext context)
    {
        var (paraId, textId) = context.IdRegistry.GenerateParaIds();

        var comment = new XElement(Namespaces.W + "comment",
            new XAttribute(Namespaces.W + "id", commentId),
            new XAttribute(Namespaces.W + "author", author),
            new XAttribute(Namespaces.W + "date", date.ToString("yyyy-MM-ddTHH:mm:ssZ")),
            new XAttribute(Namespaces.W + "initials", GetInitials(author)));

        // Add paragraph with content
        var para = new XElement(Namespaces.W + "p",
            new XAttribute(Namespaces.W14 + "paraId", paraId),
            new XAttribute(Namespaces.W14 + "textId", textId));

        // Parse text for formatting
        var runs = MarkdownParser.Parse(text);
        foreach (var run in runs)
        {
            para.Add(CommandHelpers.BuildInlineContent(run, null, context, "comments"));
        }

        comment.Add(para);
        return comment;
    }

    /// <summary>
    /// Adds comment range markers and reference to a paragraph.
    /// </summary>
    private static void AddCommentRangeMarkers(XElement paragraph, int commentId)
    {
        // Runs of this paragraph's own story, including those nested in inline wrappers (hyperlink,
        // smartTag, sdt, ins, ...), but never runs inside a text box or other drawing content, which
        // belong to a different story; markers placed there would split the comment across stories.
        var runs = GetOwnStoryRuns(paragraph);

        // Add commentRangeStart before first run
        var rangeStart = new XElement(Namespaces.W + "commentRangeStart",
            new XAttribute(Namespaces.W + "id", commentId));

        var firstRun = runs.FirstOrDefault();
        if (firstRun != null)
        {
            firstRun.AddBeforeSelf(rangeStart);
        }
        else
        {
            paragraph.Add(rangeStart);
        }

        // Add commentRangeEnd and commentReference after last run
        var rangeEnd = new XElement(Namespaces.W + "commentRangeEnd",
            new XAttribute(Namespaces.W + "id", commentId));

        var referenceRun = new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "commentReference",
                new XAttribute(Namespaces.W + "id", commentId)));

        var lastRun = runs.LastOrDefault();
        if (lastRun != null)
        {
            lastRun.AddAfterSelf(rangeEnd);
            rangeEnd.AddAfterSelf(referenceRun);
        }
        else
        {
            paragraph.Add(rangeEnd);
            paragraph.Add(referenceRun);
        }
    }

    private static readonly HashSet<XName> ForeignStoryContainers =
    [
        Namespaces.W + "txbxContent", Namespaces.W + "drawing", Namespaces.W + "pict", Namespaces.W + "object",
        Namespaces.Mc + "AlternateContent", Namespaces.Mc + "Fallback", Namespaces.Mc + "Choice"
    ];

    /// <summary>
    /// Runs whose nearest paragraph is <paramref name="paragraph"/> and that are not nested inside text
    /// boxes, drawings, VML, or markup-compatibility alternatives.
    /// </summary>
    internal static List<XElement> GetOwnStoryRuns(XElement paragraph) =>
        paragraph.Descendants(Namespaces.W + "r")
            .Where(run => run.Ancestors().TakeWhile(a => a != paragraph).All(a =>
                a.Name != Namespaces.W + "p" && !ForeignStoryContainers.Contains(a.Name)))
            .ToList();

    #endregion

    #region Footnotes

    /// <summary>Word has no footnotes or endnotes in text boxes.</summary>
    private static void RequireNoteTarget(XElement paragraph, string kind)
    {
        if (paragraph.Ancestors(Namespaces.W + "txbxContent").Any())
            throw new InvalidCommandException(
                $"A {kind} cannot be added inside a text box",
                "Target the body paragraph that holds the text box, or another body paragraph.");
    }

    /// <summary>
    /// Adds a footnote to a paragraph.
    /// Creates entry in footnotes.xml and adds reference in body.
    /// </summary>
    private void AddFootnote(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.AddFootnote!);
        var paragraph = context.GetTargetElement(targetId);
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;

        var text = CommandHelpers.GetTextAsString(command.Text);
        var position = GetNotePosition(command);
        if (context.GetPartNameForElement(paragraph) != "document")
            throw new InvalidCommandException("Note references must be added to paragraphs in the document body");

        RequireNoteTarget(paragraph, "footnote");

        // Generate footnote ID
        var footnoteId = context.IdRegistry.GenerateFootnoteId();

        // Ensure footnotes part exists
        var footnotesPart = EnsureFootnotesPart(context);

        // Create footnote element
        var footnoteElement = CreateFootnoteElement(footnoteId, text, context);
        footnotesPart.Root!.Add(footnoteElement);
        RegisterAnnotation(footnoteElement, "footnotes", context);

        // Add footnote reference to paragraph
        AddFootnoteReference(paragraph, footnoteId, position);

        // Mark parts as dirty
        context.Writer.MarkDirty(context.Structure, "footnotes");
        context.Writer.MarkDirty(context.Structure, "document");

        result.CreatedId = $"footnote-{footnoteId}";
        result.Details = $"Added footnote {footnoteId} to {paraId}";
        _logger.LogInformation("Added footnote {FootnoteId} to {ParaId}", footnoteId, paraId);
    }

    /// <summary>
    /// Deletes a footnote from the document.
    /// </summary>
    private void DeleteFootnote(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.DeleteFootnote!);
        var paragraph = context.GetTargetElement(targetId);
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;

        // Find footnote reference in the paragraph
        var footnoteRef = SelectReference(paragraph, "footnoteReference", command.AnnotationId);
        if (footnoteRef == null)
        {
            throw new InvalidCommandException(
                $"No footnote found in paragraph {paraId}",
                "Target a paragraph that contains a footnote");
        }

        var footnoteId = footnoteRef.Attribute(Namespaces.W + "id")?.Value
            ?? throw new DocumentCorruptionException("Footnote reference missing id");

        AnnotationCleanup.RemoveNote(context, "footnotes", "footnote", footnoteId);

        // Remove reference from body (and containing run)
        RemoveFootnoteReference(paragraph, footnoteId);

        // Mark parts as dirty
        context.Writer.MarkDirty(context.Structure, "footnotes");
        context.Writer.MarkDirty(context.Structure, "document");

        result.DeletedId = $"footnote-{footnoteId}";
        result.Details = $"Deleted footnote {footnoteId} from {paraId}";
        _logger.LogInformation("Deleted footnote {FootnoteId} from {ParaId}", footnoteId, paraId);
    }

    /// <summary>
    /// Ensures the footnotes.xml part exists.
    /// </summary>
    private XDocument EnsureFootnotesPart(CommandContext context)
    {
        if (context.Structure.Footnotes != null)
            return context.Structure.Footnotes;

        // Use DocumentWriter.CreateFootnotesPart to create the part with proper relationship
        return context.Writer.CreateFootnotesPart(context.Structure);
    }

    /// <summary>
    /// Creates a footnote element for footnotes.xml.
    /// </summary>
    private XElement CreateFootnoteElement(int footnoteId, string text, CommandContext context)
    {
        var (paraId, textId) = context.IdRegistry.GenerateParaIds();

        var footnote = new XElement(Namespaces.W + "footnote",
            new XAttribute(Namespaces.W + "id", footnoteId));

        var para = new XElement(Namespaces.W + "p",
            new XAttribute(Namespaces.W14 + "paraId", paraId),
            new XAttribute(Namespaces.W14 + "textId", textId),
            new XElement(Namespaces.W + "pPr",
                new XElement(Namespaces.W + "pStyle",
                    new XAttribute(Namespaces.W + "val", "FootnoteText"))));

        // Add footnote reference character
        para.Add(new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "rPr",
                new XElement(Namespaces.W + "rStyle",
                    new XAttribute(Namespaces.W + "val", "FootnoteReference"))),
            new XElement(Namespaces.W + "footnoteRef")));

        // Add space and content
        var runs = MarkdownParser.Parse(" " + text);
        foreach (var run in runs)
        {
            para.Add(CommandHelpers.BuildInlineContent(run, null, context, "footnotes"));
        }

        footnote.Add(para);
        return footnote;
    }

    /// <summary>
    /// Adds a footnote reference to a paragraph.
    /// </summary>
    private static void AddFootnoteReference(XElement paragraph, int footnoteId, string position)
    {
        var referenceRun = new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "rPr",
                new XElement(Namespaces.W + "rStyle",
                    new XAttribute(Namespaces.W + "val", "FootnoteReference"))),
            new XElement(Namespaces.W + "footnoteReference",
                new XAttribute(Namespaces.W + "id", footnoteId)));

        PlaceNoteReference(paragraph, referenceRun, position);
    }

    /// <summary>
    /// A note reference goes at "start" or "end" through <c>position</c>, or at any text index through <c>at</c>.
    /// </summary>
    private static string GetNotePosition(Command command)
    {
        if (command.At != null && command.Position != null)
            throw new InvalidCommandException("Use either 'at' or 'position' for a note reference, not both");
        if (command.At != null) return command.At;
        var position = command.Position?.ToString()?.ToLowerInvariant() ?? "end";
        if (position is not ("start" or "end"))
            throw new InvalidCommandException("Note position must be start or end");
        return position;
    }

    private static void PlaceNoteReference(XElement paragraph, XElement referenceRun, string position)
    {
        if (position == "start")
        {
            // Use Descendants to find runs even inside wrappers
            var firstRun = GetOwnStoryRuns(paragraph).FirstOrDefault();
            if (firstRun != null)
                firstRun.AddBeforeSelf(referenceRun);
            else
                paragraph.Add(referenceRun);
        }
        else if (position == "end")
        {
            paragraph.Add(referenceRun);
        }
        else
        {
            ParagraphTextEditor.InsertContent(paragraph, [referenceRun], position);
        }
    }

    /// <summary>
    /// Removes a footnote reference from a paragraph.
    /// </summary>
    private static void RemoveFootnoteReference(XElement paragraph, string footnoteId)
    {
        var refs = paragraph.Descendants(Namespaces.W + "footnoteReference")
            .Where(e => e.Attribute(Namespaces.W + "id")?.Value == footnoteId)
            .ToList();

        foreach (var refElement in refs)
        {
            var parentRun = refElement.Parent;
            if (parentRun?.Name == Namespaces.W + "r")
            {
                RemoveReferenceRunContent(refElement, parentRun);
            }
            else
            {
                refElement.Remove();
            }
        }
    }

    #endregion

    #region Endnotes

    /// <summary>
    /// Adds an endnote to a paragraph.
    /// </summary>
    private void AddEndnote(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.AddEndnote!);
        var paragraph = context.GetTargetElement(targetId);
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;

        var text = CommandHelpers.GetTextAsString(command.Text);
        var position = GetNotePosition(command);
        if (context.GetPartNameForElement(paragraph) != "document")
            throw new InvalidCommandException("Note references must be added to paragraphs in the document body");

        RequireNoteTarget(paragraph, "endnote");

        // Generate endnote ID
        var endnoteId = context.IdRegistry.GenerateEndnoteId();

        // Ensure endnotes part exists
        var endnotesPart = EnsureEndnotesPart(context);

        // Create endnote element
        var endnoteElement = CreateEndnoteElement(endnoteId, text, context);
        endnotesPart.Root!.Add(endnoteElement);
        RegisterAnnotation(endnoteElement, "endnotes", context);

        // Add endnote reference to paragraph
        AddEndnoteReference(paragraph, endnoteId, position);

        // Mark parts as dirty
        context.Writer.MarkDirty(context.Structure, "endnotes");
        context.Writer.MarkDirty(context.Structure, "document");

        result.CreatedId = $"endnote-{endnoteId}";
        result.Details = $"Added endnote {endnoteId} to {paraId}";
        _logger.LogInformation("Added endnote {EndnoteId} to {ParaId}", endnoteId, paraId);
    }

    /// <summary>
    /// Deletes an endnote from the document.
    /// </summary>
    private void DeleteEndnote(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.DeleteEndnote!);
        var paragraph = context.GetTargetElement(targetId);
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;

        // Find endnote reference
        var endnoteRef = SelectReference(paragraph, "endnoteReference", command.AnnotationId);
        if (endnoteRef == null)
        {
            throw new InvalidCommandException(
                $"No endnote found in paragraph {paraId}",
                "Target a paragraph that contains an endnote");
        }

        var endnoteId = endnoteRef.Attribute(Namespaces.W + "id")?.Value
            ?? throw new DocumentCorruptionException("Endnote reference missing id");

        AnnotationCleanup.RemoveNote(context, "endnotes", "endnote", endnoteId);

        // Remove reference from body
        RemoveEndnoteReference(paragraph, endnoteId);

        // Mark parts as dirty
        context.Writer.MarkDirty(context.Structure, "endnotes");
        context.Writer.MarkDirty(context.Structure, "document");

        result.DeletedId = $"endnote-{endnoteId}";
        result.Details = $"Deleted endnote {endnoteId} from {paraId}";
        _logger.LogInformation("Deleted endnote {EndnoteId} from {ParaId}", endnoteId, paraId);
    }

    /// <summary>
    /// Ensures the endnotes.xml part exists.
    /// </summary>
    private XDocument EnsureEndnotesPart(CommandContext context)
    {
        if (context.Structure.Endnotes != null)
            return context.Structure.Endnotes;

        // Use DocumentWriter.CreateEndnotesPart to create the part with proper relationship
        return context.Writer.CreateEndnotesPart(context.Structure);
    }

    /// <summary>
    /// Creates an endnote element for endnotes.xml.
    /// </summary>
    private XElement CreateEndnoteElement(int endnoteId, string text, CommandContext context)
    {
        var (paraId, textId) = context.IdRegistry.GenerateParaIds();

        var endnote = new XElement(Namespaces.W + "endnote",
            new XAttribute(Namespaces.W + "id", endnoteId));

        var para = new XElement(Namespaces.W + "p",
            new XAttribute(Namespaces.W14 + "paraId", paraId),
            new XAttribute(Namespaces.W14 + "textId", textId),
            new XElement(Namespaces.W + "pPr",
                new XElement(Namespaces.W + "pStyle",
                    new XAttribute(Namespaces.W + "val", "EndnoteText"))));

        // Add endnote reference character
        para.Add(new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "rPr",
                new XElement(Namespaces.W + "rStyle",
                    new XAttribute(Namespaces.W + "val", "EndnoteReference"))),
            new XElement(Namespaces.W + "endnoteRef")));

        // Add space and content
        var runs = MarkdownParser.Parse(" " + text);
        foreach (var run in runs)
        {
            para.Add(CommandHelpers.BuildInlineContent(run, null, context, "endnotes"));
        }

        endnote.Add(para);
        return endnote;
    }

    /// <summary>
    /// Adds an endnote reference to a paragraph.
    /// </summary>
    private static void AddEndnoteReference(XElement paragraph, int endnoteId, string position)
    {
        var referenceRun = new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "rPr",
                new XElement(Namespaces.W + "rStyle",
                    new XAttribute(Namespaces.W + "val", "EndnoteReference"))),
            new XElement(Namespaces.W + "endnoteReference",
                new XAttribute(Namespaces.W + "id", endnoteId)));

        PlaceNoteReference(paragraph, referenceRun, position);
    }

    /// <summary>
    /// Removes an endnote reference from a paragraph.
    /// </summary>
    private static void RemoveEndnoteReference(XElement paragraph, string endnoteId)
    {
        var refs = paragraph.Descendants(Namespaces.W + "endnoteReference")
            .Where(e => e.Attribute(Namespaces.W + "id")?.Value == endnoteId)
            .ToList();

        foreach (var refElement in refs)
        {
            var parentRun = refElement.Parent;
            if (parentRun?.Name == Namespaces.W + "r")
            {
                RemoveReferenceRunContent(refElement, parentRun);
            }
            else
            {
                refElement.Remove();
            }
        }
    }

    #endregion

    #region Helpers

    /// <summary>
    /// Gets initials from an author name.
    /// </summary>
    private static string GetInitials(string author)
    {
        if (string.IsNullOrWhiteSpace(author))
            return "DP";

        var words = author.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return string.Concat(words.Select(w => char.ToUpperInvariant(w[0])));
    }

    internal static XElement? SelectReference(XElement paragraph, string name, int? annotationId)
    {
        if (annotationId < 0)
            throw new InvalidCommandException("annotation_id must be a non-negative native annotation ID");
        var references = paragraph.Descendants(Namespaces.W + name)
            .Where(e => e.Ancestors(Namespaces.W + "p").FirstOrDefault() == paragraph).ToList();
        if (annotationId.HasValue)
            return references.FirstOrDefault(e => e.Attribute(Namespaces.W + "id")?.Value == annotationId.Value.ToString())
                ?? throw new InvalidCommandException($"Annotation {annotationId} is not referenced by the target paragraph");
        if (references.Select(e => e.Attribute(Namespaces.W + "id")?.Value).Distinct().Count() > 1)
            throw new InvalidCommandException("The paragraph contains multiple annotations; specify annotation_id",
                "Use explore(view=\"full\") or explore(view=\"targets\") to find native annotation IDs.");
        return references.FirstOrDefault();
    }

    private static void RegisterAnnotation(XElement annotation, string part, CommandContext context)
    {
        foreach (var paragraph in annotation.Descendants(Namespaces.W + "p"))
            context.Structure.AllElements[paragraph.Attribute(Namespaces.W14 + "paraId")!.Value] = (part, paragraph);
    }

    private static void RemoveReferenceRunContent(XElement reference, XElement run)
    {
        reference.Remove();
        if (!run.Elements().Any(e => e.Name != Namespaces.W + "rPr")) run.Remove();
    }

    #endregion
}
