using System.Xml.Linq;
using DocuPatch.Commands.Style;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using DocuPatch.Parsing;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands;

/// <summary>
/// Handles paragraph-level operations:
/// - Add paragraph, heading, comment, footnote, endnote
/// - Edit paragraph content
/// - Delete paragraph
/// - Move paragraph
/// - Wrap a paragraph in a placeholder content control
/// </summary>
public class ParagraphCommands : ICommandHandler
{
    private readonly ILogger<ParagraphCommands> _logger;
    private readonly Table.TableRowCommands _tableRows;

    public ParagraphCommands(ILogger<ParagraphCommands> logger, Table.TableRowCommands tableRows)
    {
        _tableRows = tableRows;
        _logger = logger;
    }

    public void Execute(Command command, CommandContext context, CommandResult result)
    {
        var commandType = command.GetCommandType();

        switch (commandType)
        {
            case CommandType.Add:
            case CommandType.AddParagraph:
                AddParagraph(command, context, result);
                break;
            case CommandType.AddHeading:
                AddHeading(command, context, result);
                break;
            case CommandType.Edit:
                EditParagraph(command, context, result);
                break;
            case CommandType.Delete:
                DeleteParagraph(command, context, result);
                break;
            case CommandType.Move:
                MoveParagraph(command, context, result);
                break;
            case CommandType.AddPlaceholder:
                AddPlaceholder(command, context, result);
                break;
            case CommandType.AddCheckbox:
                AddCheckbox(command, context, result);
                break;
            default:
                throw new InvalidCommandException($"ParagraphCommands cannot handle: {commandType}");
        }
    }

    private void AddParagraph(Command command, CommandContext context, CommandResult result)
    {
        var content = GetContentAsString(command);
        // Determine position: "before" if AddBefore or Before is set, otherwise "after"
        // This allows users to write {"before": "ID", "p": "text"} as an alternative to {"add_before": "ID", "p": "text"}
        var position = (command.AddBefore != null || command.Before != null) ? "before" : "after";
        
        // Resolve a direction-aware cursor so repeated insertions retain command order.
        var (targetId, resolvedPosition, cursorKey) = context.ResolveInsertionTarget(
            command.GetTargetId() ?? "last",
            position);

        // Generate new paragraph ID
        var newParaId = context.IdRegistry.GenerateParaId();
        var newTextId = context.IdRegistry.GenerateTextId();

        // Get insertion point
        var body = context.Reader.GetBody(context.Structure);
        XElement? anchor = null;
        var partUri = "document";

        if (targetId != "first" && targetId != "last")
        {
            anchor = context.GetTargetElement(targetId);
            partUri = context.GetPartNameForElement(anchor);
            
            // Use helper to escape SDT containers and handle table rows
            anchor = CommandHelpers.GetInsertionAnchor(anchor);
        }

        // Build paragraph XML after resolving the owning part so hyperlinks use its .rels file.
        var paragraph = BuildParagraph(newParaId, newTextId, content, command, context, partUri);

        // Insert at position
        if (string.Equals(targetId, "first", StringComparison.Ordinal))
        {
            body.AddFirst(paragraph);
        }
        else if (string.Equals(targetId, "last", StringComparison.Ordinal))
        {
            // Insert before final sectPr if present (works for both add_after and add_before "last")
            var sectPr = body.Element(Namespaces.W + "sectPr");
            if (sectPr != null)
                sectPr.AddBeforeSelf(paragraph);
            else
                body.Add(paragraph);
        }
        else if (string.Equals(resolvedPosition, "before", StringComparison.Ordinal) && anchor != null)
        {
            anchor.AddBeforeSelf(paragraph);
        }
        else if (anchor != null)
        {
            anchor.AddAfterSelf(paragraph);
        }

        // Register new ID with correct part name
        context.Structure.AllElements[newParaId] = (context.GetPartNameForElement(paragraph), paragraph);

        // Remove template placeholder if this is first content added
        RemoveTemplatePlaceholder(context);

        result.CreatedId = newParaId;
        result.InsertionTargetId = cursorKey;
        result.Details = $"Added paragraph {newParaId}";
        _logger.LogDebug("Added paragraph {ParaId}", newParaId);
    }

    private void AddHeading(Command command, CommandContext context, CommandResult result)
    {
        var content = GetContentAsString(command);
        var level = GetHeadingLevel(command);
        // Determine position: "before" if AddBefore or Before is set, otherwise "after"
        // This allows users to write {"before": "ID", "h1": "text"} as an alternative to {"add_before": "ID", "h1": "text"}
        var position = (command.AddBefore != null || command.Before != null) ? "before" : "after";
        
        // Resolve a direction-aware cursor so repeated insertions retain command order.
        var (targetId, resolvedPosition, cursorKey) = context.ResolveInsertionTarget(
            command.GetTargetId() ?? "last",
            position);

        // Generate new paragraph ID
        var newParaId = context.IdRegistry.GenerateParaId();
        var newTextId = context.IdRegistry.GenerateTextId();

        // Get insertion point
        var body = context.Reader.GetBody(context.Structure);
        XElement? anchor = (string.Equals(targetId, "first", StringComparison.Ordinal) || 
                           string.Equals(targetId, "last", StringComparison.Ordinal))
            ? null
            : context.GetTargetElement(targetId);
        var partUri = anchor != null ? context.GetPartNameForElement(anchor) : "document";

        // Use helper to escape SDT containers and handle table rows
        if (anchor != null)
        {
            anchor = CommandHelpers.GetInsertionAnchor(anchor);
        }

        // Build heading XML after resolving the owning part so hyperlinks use its .rels file.
        var paragraph = BuildHeading(newParaId, newTextId, content, level, command, context, partUri);

        // Insert at position
        if (string.Equals(targetId, "first", StringComparison.Ordinal))
        {
            body.AddFirst(paragraph);
        }
        else if (string.Equals(targetId, "last", StringComparison.Ordinal))
        {
            // Insert before final sectPr if present (works for both add_after and add_before "last")
            var sectPr = body.Element(Namespaces.W + "sectPr");
            if (sectPr != null)
                sectPr.AddBeforeSelf(paragraph);
            else
                body.Add(paragraph);
        }
        else if (string.Equals(resolvedPosition, "before", StringComparison.Ordinal) && anchor != null)
        {
            anchor.AddBeforeSelf(paragraph);
        }
        else if (anchor != null)
        {
            anchor.AddAfterSelf(paragraph);
        }

        // Register new ID with correct part name
        context.Structure.AllElements[newParaId] = (context.GetPartNameForElement(paragraph), paragraph);

        // Remove template placeholder if this is first content added
        RemoveTemplatePlaceholder(context);

        result.CreatedId = newParaId;
        result.InsertionTargetId = cursorKey;
        result.Details = $"Added heading {newParaId}";
        _logger.LogDebug("Added heading {ParaId}", newParaId);
    }

    private void EditParagraph(Command command, CommandContext context, CommandResult result)
    {
        ValidateEditTextOptions(command);

        var targetId = context.ResolveTargetId(command.GetTargetId());
        var element = context.GetTargetElement(targetId);

        // Extract actual paraId from element if needed
        var paraId = element.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;

        // Capture "before" content for diff display
        var beforeContent = ExtractParagraphText(element);
        result.Before = beforeContent;
        result.ChangeType = Models.ChangeType.Modified;
        result.ElementType = "paragraph";

        // Handle different edit types (ValidateEditTextOptions guarantees at most one applies)
        if (HasContentToReplace(command))
        {
            var content = GetContentAsString(command);
            ReplaceContent(element, content, command, context);
        }
        else if (command.Insert != null)
        {
            InsertAtPosition(element, command.Insert, command.At!, context);
        }
        else if (command.Replace != null)
        {
            ReplaceSubstring(element, command.Replace, command.With!, context);
        }
        else if (command.Find != null)
        {
            ReplaceSubstring(element, command.Find, command.ReplaceWith!, context);
        }

        var filledPlaceholder = (HasContentToReplace(command) || command.Insert != null ||
            command.Replace != null || command.Find != null) && EndPlaceholder(element, context);

        // Style and paragraph/run formatting (alignment, spacing, indent, bold, ...) are applied
        // by FormattingCommands, which the executor runs after this handler for every edit that
        // carries formatting properties.

        // Capture "after" content for diff display
        var afterContent = ExtractParagraphText(element);
        result.After = afterContent;

        result.ModifiedId = paraId;
        result.Details = filledPlaceholder
            ? $"Edited paragraph {paraId} and ended its placeholder"
            : $"Edited paragraph {paraId}";
        _logger.LogDebug("Edited paragraph {ParaId}", paraId);
    }

    /// <summary>
    /// Wraps a paragraph in a rich text content control showing its text as a placeholder: Word
    /// selects the text as a unit, and the first thing typed replaces it and removes the control.
    /// </summary>
    private void AddPlaceholder(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.GetTargetId());
        var paragraph = context.GetTargetElement(targetId);
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;

        if (paragraph.Parent?.Name == Namespaces.W + "sdtContent")
            throw new InvalidCommandException(
                $"Paragraph {paraId} is already inside a content control",
                "To reword a placeholder, end it with {\"edit\": ID, \"text\": \"...\"}, then add it again in the same batch.");
        if (paragraph.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "sectPr") != null)
            throw new InvalidCommandException(
                $"Paragraph {paraId} ends a section, and replacing placeholder text in Word could remove the section break",
                "Add a paragraph before the section break and use that one.");

        result.Before = ExtractParagraphText(paragraph);
        result.ChangeType = Models.ChangeType.Modified;
        result.ElementType = "paragraph";

        // What the paragraph looks like now is what text typed over the placeholder should look like.
        var typedTextFormatting = ParagraphTextEditor.CommonRunProperties(paragraph);
        if (HasContentToReplace(command))
            ReplaceContent(paragraph, GetContentAsString(command), command, context);
        ValidatePlaceholderContent(paragraph, paraId);

        var styleId = StyleHelpers.EnsurePlaceholderTextStyle(context);
        typedTextFormatting?.Elements(Namespaces.W + "rStyle")
            .Where(rStyle => rStyle.Attribute(Namespaces.W + "val")?.Value == styleId).Remove();
        foreach (var run in paragraph.Elements(Namespaces.W + "r"))
        {
            var properties = run.Element(Namespaces.W + "rPr");
            if (properties == null) run.AddFirst(properties = new XElement(Namespaces.W + "rPr"));
            // Direct color would hide the style's gray; typed text gets it back from the control.
            properties.Element(Namespaces.W + "color")?.Remove();
            OoxmlOrder.Set(properties, new XElement(Namespaces.W + "rStyle",
                new XAttribute(Namespaces.W + "val", styleId)), OoxmlOrder.RunProperties);
        }

        // CT_SdtPr sequence. A placeholder needs no glossary entry here: the control is temporary,
        // so it is gone before Word would ever restore placeholder text from one.
        var sdt = new XElement(Namespaces.W + "sdt",
            new XElement(Namespaces.W + "sdtPr",
                typedTextFormatting?.HasElements == true ? typedTextFormatting : null,
                new XElement(Namespaces.W + "id",
                    new XAttribute(Namespaces.W + "val", context.IdRegistry.GenerateSdtId())),
                new XElement(Namespaces.W + "temporary"),
                new XElement(Namespaces.W + "showingPlcHdr"),
                new XElement(Namespaces.W + "richText")),
            new XElement(Namespaces.W + "sdtContent"));
        paragraph.AddBeforeSelf(sdt);
        paragraph.Remove();
        sdt.Element(Namespaces.W + "sdtContent")!.Add(paragraph);

        result.After = ExtractParagraphText(paragraph);
        result.ModifiedId = paraId;
        result.Details = $"Wrapped paragraph {paraId} in a placeholder content control";
        _logger.LogDebug("Added placeholder control around {ParaId}", paraId);
    }

    /// <summary>
    /// Inserts clickable checkbox content controls (w14:checkbox, as Word's Developer > Check Box Content
    /// Control) into one or more paragraphs or table cells, each optionally followed by a label. All targets
    /// are checked before any paragraph changes.
    /// </summary>
    private void AddCheckbox(Command command, CommandContext context, CommandResult result)
    {
        if (command.Labels is { Length: 0 })
            throw new InvalidCommandException("labels must name at least one label",
                "Example: {\"add_checkbox\": \"PARA_ID\", \"labels\": [\"Yes\", \"No\", \"N/A\"]}");
        if (command.Labels?.FirstOrDefault(string.IsNullOrWhiteSpace) is not null)
            throw new InvalidCommandException("Each label must be non-empty text",
                "Leave out labels (or label) for a checkbox without a label.");
        string?[] labels = command.Labels ?? new string?[] { command.Label };

        var paragraphs = new List<(string Id, XElement Paragraph)>();
        foreach (var target in command.CheckboxTargets ?? [command.AddCheckbox!])
        {
            var paragraph = ResolveCheckboxParagraph(target, context);
            if (paragraph.Ancestors(Namespaces.W + "sdt").Any(IsCheckboxControl))
                throw new InvalidCommandException($"{target} is inside a checkbox content control",
                    "Target the paragraph that holds the checkbox, not content inside it.");
            var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? target;
            if (paragraphs.Any(p => p.Paragraph == paragraph))
                throw new InvalidCommandException($"{target} names paragraph {paraId} twice",
                    "List each paragraph or cell once; use labels for several checkboxes in one paragraph.");
            paragraphs.Add((paraId, paragraph));
        }

        var position = command.At ?? "end";
        foreach (var (_, paragraph) in paragraphs)
        {
            var content = new List<XElement>();
            for (var i = 0; i < labels.Length; i++)
            {
                if (i > 0) content.Add(TextRun("   "));
                content.Add(CreateCheckboxControl(context, command.Checked == true));
                if (labels[i] != null) content.Add(TextRun(" " + labels[i]));
            }

            // Keep the boxes apart from text already in the paragraph.
            var text = string.Concat(ParagraphTextEditor.TextNodes(paragraph).Select(t => t.Value));
            if (position == "end" && text.Length > 0 && !char.IsWhiteSpace(text[^1]))
                content.Insert(0, TextRun(" "));
            else if (position == "start" && text.Length > 0 && !char.IsWhiteSpace(text[0]))
                content.Add(TextRun(" "));

            CommandHelpers.PlaceInline(paragraph, command, content.ToArray());
            context.Structure.DirtyParts.Add(context.GetPartNameForElement(paragraph));
        }

        var boxes = labels.Length == 1 ? "a checkbox" : $"{labels.Length} checkboxes";
        result.ModifiedId = paragraphs[0].Id;
        result.ElementType = "paragraph";
        result.Details = paragraphs.Count == 1
            ? $"Added {boxes} to {paragraphs[0].Id}"
            : $"Added {boxes} to each of {paragraphs.Count} paragraphs: {string.Join(", ", paragraphs.Select(p => p.Id))}";
        _logger.LogDebug("Added checkbox controls to {Count} paragraphs", paragraphs.Count);
    }

    /// <summary>A paragraph ID, or ROW_ID[N] for the first paragraph of that cell.</summary>
    private static XElement ResolveCheckboxParagraph(string target, CommandContext context)
    {
        if (target.Contains('['))
        {
            var (rowId, cellIndex) = Table.TableHelpers.ParseCellReference(target, context);
            var row = context.GetTargetElement(rowId);
            if (row.Name != Namespaces.W + "tr")
                throw new InvalidCommandException($"{rowId} in {target} is not a table row");
            var cells = Table.TableHelpers.GetRowCells(row);
            if (cellIndex < 0 || cellIndex >= cells.Count)
                throw new InvalidCommandException($"Cell index {cellIndex} in {target} is out of range (0-{cells.Count - 1})");
            return cells[cellIndex].Descendants(Namespaces.W + "p")
                       .FirstOrDefault(p => p.Ancestors(Namespaces.W + "tc").First() == cells[cellIndex])
                   ?? throw new InvalidCommandException($"Cell {target} has no paragraph");
        }

        var id = context.ResolveTargetId(target);
        var element = context.GetTargetElement(id);
        if (element.Name != Namespaces.W + "p")
            throw new InvalidCommandException($"{id} is a {element.Name.LocalName}, not a paragraph",
                "Give a paragraph ID, or ROW_ID[N] for the first paragraph of cell N in that row.");
        return element;
    }

    private static bool IsCheckboxControl(XElement sdt) =>
        sdt.Element(Namespaces.W + "sdtPr")?.Element(Namespaces.W14 + "checkbox") != null;

    private static XElement TextRun(string text)
    {
        var run = new XElement(Namespaces.W + "r");
        RunBuilder.AddText(run, text);
        return run;
    }

    private const string CheckboxFont = "MS Gothic";

    /// <summary>The markup Word writes for a Check Box Content Control: ☐ unchecked, ☒ checked, in MS Gothic.</summary>
    private static XElement CreateCheckboxControl(CommandContext context, bool isChecked)
    {
        var w14 = Namespaces.W14;
        return new XElement(Namespaces.W + "sdt",
            new XElement(Namespaces.W + "sdtPr",
                new XElement(Namespaces.W + "id", new XAttribute(Namespaces.W + "val", context.IdRegistry.GenerateSdtId())),
                new XElement(w14 + "checkbox",
                    new XElement(w14 + "checked", new XAttribute(w14 + "val", isChecked ? "1" : "0")),
                    new XElement(w14 + "checkedState", new XAttribute(w14 + "val", "2612"), new XAttribute(w14 + "font", CheckboxFont)),
                    new XElement(w14 + "uncheckedState", new XAttribute(w14 + "val", "2610"), new XAttribute(w14 + "font", CheckboxFont)))),
            new XElement(Namespaces.W + "sdtContent",
                new XElement(Namespaces.W + "r",
                    new XElement(Namespaces.W + "rPr",
                        new XElement(Namespaces.W + "rFonts",
                            new XAttribute(Namespaces.W + "ascii", CheckboxFont),
                            new XAttribute(Namespaces.W + "eastAsia", CheckboxFont),
                            new XAttribute(Namespaces.W + "hAnsi", CheckboxFont),
                            new XAttribute(Namespaces.W + "hint", "eastAsia"))),
                    new XElement(Namespaces.W + "t", isChecked ? "\u2612" : "\u2610"))));
    }

    private static readonly HashSet<string> PlaceholderParagraphContent = new(StringComparer.Ordinal)
    {
        "pPr", "r", "bookmarkStart", "bookmarkEnd", "proofErr"
    };

    private static readonly HashSet<string> PlaceholderRunContent = new(StringComparer.Ordinal)
    {
        "rPr", "t", "tab", "br", "noBreakHyphen", "softHyphen", "sym", "lastRenderedPageBreak"
    };

    /// <summary>
    /// Word discards placeholder content as a unit when the user types, so a placeholder may hold
    /// only text. Pictures, fields, links, and notes in it would be lost without warning.
    /// </summary>
    private static void ValidatePlaceholderContent(XElement paragraph, string paraId)
    {
        var other = paragraph.Elements()
            .Where(e => e.Name.Namespace != Namespaces.W || !PlaceholderParagraphContent.Contains(e.Name.LocalName))
            .Concat(paragraph.Elements(Namespaces.W + "r").Elements().Where(e =>
                e.Name.Namespace != Namespaces.W || !PlaceholderRunContent.Contains(e.Name.LocalName) ||
                (e.Name == Namespaces.W + "br" && e.Attribute(Namespaces.W + "type") != null)))
            .FirstOrDefault();
        if (other != null)
            throw new InvalidCommandException(
                $"Paragraph {paraId} contains {other.Name.LocalName}, which typing over the placeholder would delete",
                "A placeholder holds only text. Use a paragraph without pictures, fields, links, notes, comments, or page breaks.");

        if (string.IsNullOrWhiteSpace(string.Concat(ParagraphTextEditor.TextNodes(paragraph).Select(t => t.Value))))
            throw new InvalidCommandException(
                $"Paragraph {paraId} has no text to show as a placeholder",
                "Provide the prompt: {\"add_placeholder\": ID, \"text\": \"Enter the client name\"}");
    }

    /// <summary>
    /// Text edited into a control showing a placeholder is real content, so the placeholder ends as
    /// it does when typing in Word: the text takes the control's formatting in place of the
    /// placeholder style, and a temporary control is removed. Left as a placeholder, Word would
    /// discard the edited text the moment the user clicked into it and typed.
    /// </summary>
    private static bool EndPlaceholder(XElement paragraph, CommandContext context)
    {
        var content = paragraph.Parent;
        if (content?.Name != Namespaces.W + "sdtContent" || content.Parent is not { } sdt)
            return false;
        var controlProperties = sdt.Element(Namespaces.W + "sdtPr");
        var showingPlaceholder = controlProperties?.Element(Namespaces.W + "showingPlcHdr");
        if (showingPlaceholder == null)
            return false;

        if (context.Structure.Styles is { } styles && StyleHelpers.FindPlaceholderTextStyleId(styles) is { } styleId)
        {
            foreach (var rStyle in paragraph.Descendants(Namespaces.W + "rStyle")
                         .Where(e => e.Attribute(Namespaces.W + "val")?.Value == styleId).ToList())
            {
                var runProperties = rStyle.Parent!;
                rStyle.Remove();
                if (!runProperties.HasElements) runProperties.Remove();
            }
        }
        ParagraphTextEditor.InheritRunProperties(paragraph, controlProperties!.Element(Namespaces.W + "rPr"));

        if (controlProperties.Element(Namespaces.W + "temporary") == null)
        {
            showingPlaceholder.Remove();
            return true;
        }
        var blocks = content.Elements().ToList();
        blocks.Remove();
        sdt.AddBeforeSelf(blocks);
        sdt.Remove();
        return true;
    }

    private void DeleteParagraph(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.GetTargetId());
        var element = context.GetTargetElement(targetId);
        // "first"/"last" can address a table, which is identified by its first row's ID.
        var paraId = element.Attribute(Namespaces.W14 + "paraId")?.Value
            ?? (element.Name == Namespaces.W + "tbl" ? Table.TableHelpers.GetTableRows(element).FirstOrDefault() : null)?
                .Attribute(Namespaces.W14 + "paraId")?.Value
            ?? targetId;

        // A row or table goes the way delete_row and delete_table take it: merged cells hand their content on.
        if (element.Name == Namespaces.W + "tr")
        {
            _tableRows.DeleteRow(element, paraId, context, result);
            return;
        }
        if (element.Name == Namespaces.W + "tbl")
        {
            _tableRows.DeleteTable(element, paraId, context, result);
            return;
        }

        // Capture content before deletion for diff display
        result.Before = ExtractParagraphText(element);
        result.ChangeType = Models.ChangeType.Deleted;
        result.ElementType = "paragraph";

        // Capture previous sibling's ID before deleting, for PREV tracking
        var prevSibling = element.ElementsBeforeSelf()
            .LastOrDefault(e => e.Name == Namespaces.W + "p" || e.Name == Namespaces.W + "tbl" || e.Name == Namespaces.W + "tr");
        var prevSiblingId = prevSibling?.Attribute(Namespaces.W14 + "paraId")?.Value;
        // For tables, use first row's ID
        if (prevSibling?.Name == Namespaces.W + "tbl")
        {
            prevSiblingId = prevSibling.Element(Namespaces.W + "tr")?.Attribute(Namespaces.W14 + "paraId")?.Value;
        }

        // Check for unmatched bookmark boundaries (per plan Section 6.4)
        ValidateBookmarkBoundaries(element, paraId);
        ValidateCellKeepsFinalParagraph(element, paraId);

        var partUri = context.GetPartNameForElement(element);
        var removedRelationshipIds = CollectRelationshipIds(new[] { element });

        // Comment ranges crossing the paragraph move to its edge; comments and notes anchored only in it go with it.
        var annotationChanges = AnnotationCleanup.PrepareRemoval([element], context);

        // Remove from document
        var parent = element.Parent;
        var joinsTables = IsBetweenTables(element);
        element.Remove();
        KeepFinalParagraph(CommandHelpers.RemoveEmptyContentControls(parent), context, partUri);

        foreach (var rId in removedRelationshipIds)
        {
            context.Writer.DeleteRelationshipIfUnused(context.Structure, partUri, rId);
        }

        // Remove from registry, with everything the element contained (the paragraphs of a text box), so a later command in the batch cannot address content that is gone.
        context.Structure.AllElements.Remove(paraId);
        foreach (var removedId in element.DescendantsAndSelf()
                     .Select(e => e.Attribute(Namespaces.W14 + "paraId")?.Value).OfType<string>())
        {
            context.Structure.AllElements.Remove(removedId);
            context.Session.DeletedIds.Add(removedId);
        }

        result.DeletedId = paraId;
        // PREV moves to the previous sibling only when the deleted element held it; deleting an
        // unrelated paragraph leaves PREV where it was.
        if (context.PrevId != null && (paraId == context.PrevId || element.Descendants()
                .Any(e => e.Attribute(Namespaces.W14 + "paraId")?.Value == context.PrevId)))
            result.NewPrevId = prevSiblingId;
        result.Details = $"Deleted paragraph {paraId}" + (annotationChanges != null ? $" - {annotationChanges}" : "") +
            (joinsTables ? " - the tables before and after it now touch, and Word shows touching tables as one" : "");
        _logger.LogDebug("Deleted paragraph {ParaId}", paraId);
    }

    /// <summary>True when the paragraph is all that keeps two tables apart.</summary>
    private static bool IsBetweenTables(XElement paragraph)
    {
        static bool IsBlock(XElement e) => e.Name.LocalName is "p" or "tbl" or "sdt" or "customXml";
        return paragraph.ElementsBeforeSelf().LastOrDefault(IsBlock)?.Name == Namespaces.W + "tbl" &&
               paragraph.ElementsAfterSelf().FirstOrDefault(IsBlock)?.Name == Namespaces.W + "tbl";
    }

    /// <summary>A header, footer, note, or comment must keep a final paragraph, so an empty one is added when it lost its own.</summary>
    private static void KeepFinalParagraph(XElement? container, CommandContext context, string partName)
    {
        while (container != null && container.Name.LocalName is "sdtContent" or "sdt" or "customXml")
            container = container.Parent;
        if (container?.Name.LocalName is "hdr" or "ftr" or "footnote" or "endnote" or "comment")
            Table.TableHelpers.EnsureEndsWithParagraph(container, context, partName);
    }

    /// <summary>
    /// Cleans up relationships for hyperlinks and images within an element.
    /// Per plan Section 6.1.5: Clean up orphaned relationships to match Word's behavior.
    /// </summary>
    private static HashSet<string> CollectRelationshipIds(IEnumerable<XElement> elements)
    {
        return elements.SelectMany(element => element.DescendantsAndSelf())
            .SelectMany(descendant => descendant.Attributes())
            .Where(attribute => attribute.Name.Namespace == Namespaces.R)
            .Select(attribute => attribute.Value)
            .ToHashSet(StringComparer.Ordinal);
    }

    private void MoveParagraph(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.GetTargetId());
        var element = context.GetTargetElement(targetId);
        var paraId = element.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;

        var requestedDestinationId = command.To ?? command.Before ?? command.After;
        if (requestedDestinationId == null)
            throw new InvalidCommandException("Move requires 'to', 'before', or 'after' destination");

        var position = command.Before != null ? "before" : "after";
        var (destinationId, resolvedPosition, cursorKey) = context.ResolveInsertionTarget(
            requestedDestinationId,
            position,
            "move");
        XElement? destElement = destinationId is "first" or "last"
            ? null
            : context.GetTargetElement(destinationId);

        // Check if element is a table row - if so, we need to move the entire table
        // Per spec: Tables are addressed via first row's ID
        XElement elementToMove = element;
        if (element.Name == Namespaces.W + "tr")
        {
            if (Table.TableHelpers.FindTable(element) is { } parentTable)
            {
                // Check if this is the first row of the table
                var firstRow = Table.TableHelpers.GetTableRows(parentTable).FirstOrDefault();
                var firstRowId = firstRow?.Attribute(Namespaces.W14 + "paraId")?.Value;
                
                if (firstRowId == paraId)
                {
                    // This is the first row - move the entire table
                    elementToMove = parentTable;
                    _logger.LogDebug("Moving entire table (addressed by first row {ParaId})", paraId);
                }
                // If not first row, just move the row itself (within the table)
            }
        }

        // A row ID addresses its table when moving body-level content. Keep raw row
        // destinations only for the legacy row-within-table path.
        if (destElement != null && elementToMove.Name != Namespaces.W + "tr")
            destElement = CommandHelpers.GetInsertionAnchor(destElement);

        if (destElement == elementToMove)
            throw new InvalidCommandException("Cannot move an element relative to itself");

        var sourcePart = context.GetPartNameForElement(element);
        var destinationPart = destElement == null ? "document" : context.GetPartNameForElement(destElement);
        if (sourcePart != destinationPart)
            throw new InvalidCommandException("Moving content between document parts is not supported; source and destination must belong to the same body, header, footer, or note part");
        var destinationParent = destElement?.Parent ?? context.Reader.GetBody(context.Structure);
        if (destinationParent == elementToMove || destinationParent.Ancestors().Contains(elementToMove))
            throw new InvalidCommandException("Cannot move an element inside itself");
        if (elementToMove.Name == Namespaces.W + "tr")
        {
            if (destinationParent != elementToMove.Parent || destElement?.Name != Namespaces.W + "tr")
                throw new InvalidCommandException("Rows can only move relative to another row in the same table");
        }
        else if (!new[] { "body", "tc", "hdr", "ftr", "footnote", "endnote", "comment", "sdtContent" }
                     .Contains(destinationParent.Name.LocalName))
            throw new InvalidCommandException("Destination cannot contain paragraph or table content");
        if (elementToMove.Parent?.Name == Namespaces.W + "tc" &&
            elementToMove.Parent.Elements(Namespaces.W + "p").LastOrDefault() == elementToMove &&
            destinationParent != elementToMove.Parent)
            throw new InvalidCommandException("Cannot move the required final paragraph out of a table cell");

        var sourceParent = elementToMove.Parent;
        var joinsTables = elementToMove.Name == Namespaces.W + "p" && IsBetweenTables(elementToMove);
        // Remove from current position
        elementToMove.Remove();

        // Insert at new position
        if (destinationId == "first")
        {
            context.Reader.GetBody(context.Structure).AddFirst(elementToMove);
        }
        else if (destinationId == "last")
        {
            var body = context.Reader.GetBody(context.Structure);
            var sectPr = body.Element(Namespaces.W + "sectPr");
            if (sectPr != null)
                sectPr.AddBeforeSelf(elementToMove);
            else
                body.Add(elementToMove);
        }
        else if (resolvedPosition == "before")
            destElement!.AddBeforeSelf(elementToMove);
        else
            destElement!.AddAfterSelf(elementToMove);

        foreach (var cell in new[] { sourceParent, destinationParent }.OfType<XElement>().Distinct())
            if (cell.Name == Namespaces.W + "tc" && cell.Elements().LastOrDefault()?.Name != Namespaces.W + "p")
                throw new InvalidCommandException("Move would leave a table cell without its required final paragraph");
        KeepFinalParagraph(CommandHelpers.RemoveEmptyContentControls(sourceParent), context, sourcePart);
        KeepFinalParagraph(destinationParent, context, destinationPart);
        var separators = elementToMove.Name == Namespaces.W + "tbl"
            ? Table.TableHelpers.SeparateFromAdjacentTables(elementToMove, context).Count : 0;

        result.ModifiedId = paraId;
        result.InsertionTargetId = cursorKey;
        result.Details = $"Moved {(elementToMove.Name == Namespaces.W + "tbl" ? "table" : "paragraph")} {paraId} {resolvedPosition} {destinationId}" +
            (separators > 0 ? $" - added {separators} empty paragraph(s) to keep adjacent tables separate" : "") +
            (joinsTables ? " - the tables it stood between now touch, and Word shows touching tables as one" : "");
        _logger.LogDebug("Moved {Type} {ParaId} {Position} {DestId}", elementToMove.Name.LocalName, paraId, resolvedPosition, destinationId);
    }

    #region Helper Methods

    /// <summary>
    /// Extracts all text content from a paragraph, including hyperlink text.
    /// Used for before/after diff display in edit results.
    /// </summary>
    private static string ExtractParagraphText(XElement paragraph)
    {
        var sb = new System.Text.StringBuilder();

        // Get all text nodes from runs, including those inside hyperlinks
        foreach (var descendant in paragraph.Descendants())
        {
            if (descendant.Name == Namespaces.W + "t")
            {
                sb.Append(descendant.Value);
            }
            // Mark hyperlinks with markdown-style formatting
            else if (descendant.Name == Namespaces.W + "hyperlink")
            {
                var linkText = new System.Text.StringBuilder();
                foreach (var t in descendant.Descendants(Namespaces.W + "t"))
                {
                    linkText.Append(t.Value);
                }
                if (linkText.Length > 0)
                {
                    // Avoid double-adding: we'll handle hyperlinks specially
                    // Clear any text we may have added from this hyperlink's descendants
                }
            }
        }

        // Re-do extraction properly: iterate over direct children in order
        sb.Clear();
        ExtractTextFromElement(paragraph, sb);

        return sb.Length > 0 ? sb.ToString() : "(empty)";
    }

    /// <summary>
    /// Recursively extracts text from an element, marking hyperlinks.
    /// </summary>
    private static void ExtractTextFromElement(XElement element, System.Text.StringBuilder sb)
    {
        foreach (var child in element.Elements())
        {
            if (child.Name == Namespaces.W + "hyperlink")
            {
                // Mark hyperlinks with markdown-style notation
                var linkText = new System.Text.StringBuilder();
                foreach (var t in child.Descendants(Namespaces.W + "t"))
                {
                    linkText.Append(t.Value);
                }
                sb.Append('[');
                sb.Append(linkText);
                sb.Append("](link)");
            }
            else if (child.Name == Namespaces.W + "t")
            {
                sb.Append(child.Value);
            }
            else if (child.Name == Namespaces.W + "tab" || child.Name == Namespaces.W + "ptab")
            {
                sb.Append('\t');
            }
            else if (child.Name == Namespaces.W + "r")
            {
                // Extract text from run, including tabs and positional tabs
                foreach (var rc in child.Elements())
                {
                    if (rc.Name == Namespaces.W + "t")
                        sb.Append(rc.Value);
                    else if (rc.Name == Namespaces.W + "tab" || rc.Name == Namespaces.W + "ptab")
                        sb.Append('\t');
                }
            }
            else if (child.Name == Namespaces.W + "fldSimple")
            {
                // Simple field - extract display text from inner runs
                foreach (var t in child.Descendants(Namespaces.W + "t"))
                {
                    sb.Append(t.Value);
                }
            }
            else if (child.Name != Namespaces.W + "pPr" && 
                     child.Name != Namespaces.W + "bookmarkStart" && 
                     child.Name != Namespaces.W + "bookmarkEnd")
            {
                // Recurse into other elements (sdt, smartTag, etc.)
                ExtractTextFromElement(child, sb);
            }
        }
    }

    /// <summary>
    /// Validates that deleting this element won't leave orphaned bookmark boundaries.
    /// Per plan Section 6.4: Bookmarks can span multiple paragraphs. Deleting a paragraph
    /// that contains bookmarkStart but not matching bookmarkEnd (or vice versa) corrupts the document.
    /// </summary>
    private void ValidateBookmarkBoundaries(XElement element, string paraId)
    {
        // Find all bookmarkStart elements in this paragraph
        var bookmarkStarts = element.Descendants(Namespaces.W + "bookmarkStart").ToList();
        
        // Find all bookmarkEnd elements in this paragraph
        var bookmarkEnds = element.Descendants(Namespaces.W + "bookmarkEnd").ToList();

        // Get IDs of starts and ends in this paragraph
        var startIds = bookmarkStarts
            .Select(b => b.Attribute(Namespaces.W + "id")?.Value)
            .Where(id => id != null)
            .ToHashSet();

        var endIds = bookmarkEnds
            .Select(b => b.Attribute(Namespaces.W + "id")?.Value)
            .Where(id => id != null)
            .ToHashSet();

        // Check for unmatched starts (start in this para, end elsewhere)
        var unmatchedStarts = startIds.Except(endIds).ToList();
        if (unmatchedStarts.Count > 0)
        {
            var bookmarkNames = bookmarkStarts
                .Where(b => unmatchedStarts.Contains(b.Attribute(Namespaces.W + "id")?.Value))
                .Select(b => b.Attribute(Namespaces.W + "name")?.Value ?? "unnamed")
                .ToList();

            var isTocBookmark = bookmarkNames.Any(n => n.StartsWith("_Toc", StringComparison.OrdinalIgnoreCase));
            var suggestion = isTocBookmark
                ? $"This is a TOC bookmark. Use {{\"delete_bookmark\": \"{bookmarkNames[0]}\"}} to remove it first, then retry the delete. " +
                  "Alternatively, update the Table of Contents in Word to fix orphaned TOC bookmarks."
                : $"Use {{\"delete_bookmark\": \"{bookmarkNames[0]}\"}} to remove the bookmark first, then retry the delete.";

            throw new InvalidCommandException(
                $"Cannot delete paragraph {paraId}: contains bookmark start(s) without matching end. " +
                $"Bookmarks: {string.Join(", ", bookmarkNames)}",
                suggestion);
        }

        // Check for unmatched ends (end in this para, start elsewhere)
        var unmatchedEnds = endIds.Except(startIds).ToList();
        if (unmatchedEnds.Count > 0)
        {
            // Try to find the bookmark name from the start element elsewhere in the document
            var bookmarkName = element.Document?
                .Descendants(Namespaces.W + "bookmarkStart")
                .FirstOrDefault(b => unmatchedEnds.Contains(b.Attribute(Namespaces.W + "id")?.Value))
                ?.Attribute(Namespaces.W + "name")?.Value;

            var suggestion = bookmarkName != null
                ? $"Use {{\"delete_bookmark\": \"{bookmarkName}\"}} to remove the bookmark first, then retry the delete."
                : "The bookmark start is in another paragraph. Find and delete that paragraph first, or use delete_bookmark with the bookmark name.";

            throw new InvalidCommandException(
                $"Cannot delete paragraph {paraId}: contains bookmark end(s) without matching start. " +
                $"Bookmark IDs: {string.Join(", ", unmatchedEnds)}",
                suggestion);
        }
    }

    private static readonly HashSet<string> CellBlockElements = new(StringComparer.Ordinal)
    {
        "p", "tbl", "sdt", "customXml", "altChunk"
    };

    /// <summary>
    /// A table cell must end with a paragraph (as move already enforces). Deleting the cell's final
    /// paragraph would leave an empty cell, or one ending in a table, which Word reports as corrupt.
    /// </summary>
    private static void ValidateCellKeepsFinalParagraph(XElement element, string paraId)
    {
        if (element.Name != Namespaces.W + "p")
            return;
        // Content controls and custom XML are transparent to cell structure (as in the save-time check).
        var cell = element.Ancestors().FirstOrDefault(e => e.Name != Namespaces.W + "sdtContent" &&
            e.Name != Namespaces.W + "sdt" && e.Name != Namespaces.W + "customXml");
        if (cell?.Name != Namespaces.W + "tc")
            return;

        var previous = StructuralInvariants.EffectiveChildren(cell)
            .LastOrDefault(e => e != element && (e.Name == Namespaces.W + "p" || e.Name == Namespaces.W + "tbl"));
        if (previous?.Name == Namespaces.W + "p")
            return;
        var blocks = StructuralInvariants.EffectiveChildren(cell)
            .Where(e => e.Name == Namespaces.W + "p" || e.Name == Namespaces.W + "tbl").ToList();
        if (blocks.LastOrDefault() != element)
            return;

        throw new InvalidCommandException(
            previous == null
                ? $"Cannot delete paragraph {paraId}: it is the only paragraph in its table cell, and every cell must contain a paragraph"
                : $"Cannot delete paragraph {paraId}: a table cell must end with a paragraph, and deleting it would leave the cell ending with a {previous.Name.LocalName}",
            $"To empty the cell, clear the text instead: {{\"edit\": \"{paraId}\", \"text\": \"\"}}. " +
            "To remove the cell's row or table, use delete_row or delete_table.");
    }

    /// <summary>
    /// Checks if the command has content that should replace existing paragraph content.
    /// This includes Content, Text, and shortcut properties (P, H1-H6).
    /// </summary>
    private static bool HasContentToReplace(Command command)
    {
        return command.Content != null 
            || command.Text != null 
            || command.P != null
            || command.H1 != null
            || command.H2 != null
            || command.H3 != null
            || command.H4 != null
            || command.H5 != null
            || command.H6 != null;
    }

    /// <summary>
    /// Gets content as string from either Text or Content property.
    /// Rejects arrays - text must be a plain string.
    /// </summary>
    private static string GetContentAsString(Command command)
    {
        if (command.Content != null)
        {
            // Reject arrays - content must be a string
            if (command.Content is System.Text.Json.JsonElement jsonElement)
            {
                if (jsonElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    throw new InvalidCommandException(
                        "The 'content' property must be a string, not an array. " +
                        "Use markdown formatting within the string (e.g., **bold**, *italic*, [link](url)).",
                        "Change {\"edit\": \"ID\", \"content\": [...]} to {\"edit\": \"ID\", \"text\": \"your text with **markdown**\"}");
                }
                return jsonElement.GetString() ?? "";
            }
            return command.Content.ToString() ?? "";
        }
        if (command.Text != null)
        {
            // Reject arrays - text must be a string
            if (command.Text is System.Text.Json.JsonElement jsonElement)
            {
                if (jsonElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    throw new InvalidCommandException(
                        "The 'text' property must be a string, not an array. " +
                        "Use markdown formatting within the string (e.g., **bold**, *italic*, [link](url)).",
                        "Change {\"edit\": \"ID\", \"text\": [...]} to {\"edit\": \"ID\", \"text\": \"your text with **markdown**\"}");
                }
                return jsonElement.GetString() ?? "";
            }
            return command.Text.ToString() ?? "";
        }
        // Check for shortcut commands
        if (command.P != null) return command.P;
        if (command.H1 != null) return command.H1;
        if (command.H2 != null) return command.H2;
        if (command.H3 != null) return command.H3;
        if (command.H4 != null) return command.H4;
        if (command.H5 != null) return command.H5;
        if (command.H6 != null) return command.H6;
        return "";
    }

    /// <summary>
    /// Gets heading level from command. Checks shortcut properties (H1-H6) first, 
    /// then falls back to explicit Level property.
    /// </summary>
    private static int GetHeadingLevel(Command command)
    {
        // Check shortcut properties first
        if (command.H1 != null) return 1;
        if (command.H2 != null) return 2;
        if (command.H3 != null) return 3;
        if (command.H4 != null) return 4;
        if (command.H5 != null) return 5;
        if (command.H6 != null) return 6;
        
        // Fall back to explicit Level property
        return command.Level ?? 1;
    }

    private static XElement BuildParagraph(
        string paraId,
        string textId,
        string content,
        Command command,
        CommandContext? context = null,
        string partUri = "document")
    {
        var paragraph = new XElement(Namespaces.W + "p",
            new XAttribute(Namespaces.W14 + "paraId", paraId),
            new XAttribute(Namespaces.W14 + "textId", textId));

        // Add paragraph properties if specified
        var pPr = CommandHelpers.BuildParagraphProperties(command, context?.Structure.Styles);
        if (pPr != null)
            paragraph.Add(pPr);

        // Add runs for content, expanding field markers
        var runs = command.InternalLiteralText
            ? new List<Run> { new() { Text = content } }
            : MarkdownParser.Parse(content);
        foreach (var run in runs)
        {
            AddRunsToElement(paragraph, run, command, context, partUri, command.InternalLiteralText);
        }

        return paragraph;
    }

    private static XElement BuildHeading(
        string paraId,
        string textId,
        string content,
        int level,
        Command command,
        CommandContext? context = null,
        string partUri = "document")
    {
        var paragraph = new XElement(Namespaces.W + "p",
            new XAttribute(Namespaces.W14 + "paraId", paraId),
            new XAttribute(Namespaces.W14 + "textId", textId));

        // Heading style
        var styleId = level == 1 ? "Heading1" : level == 2 ? "Heading2" : level == 3 ? "Heading3" :
                      level == 4 ? "Heading4" : level == 5 ? "Heading5" : level == 6 ? "Heading6" :
                      level == 7 ? "Heading7" : level == 8 ? "Heading8" : "Heading9";

        var pPr = CommandHelpers.BuildParagraphProperties(command, context?.Structure.Styles, styleId);

        paragraph.Add(pPr);

        // Add runs for content, expanding field markers
        var runs = command.InternalLiteralText
            ? new List<Run> { new() { Text = content } }
            : MarkdownParser.Parse(content);
        foreach (var run in runs)
        {
            AddRunsToElement(paragraph, run, command, context, partUri, command.InternalLiteralText);
        }

        return paragraph;
    }

    /// <summary>
    /// Adds runs to an element, expanding field markers like {PAGE}, {DATE} into actual field codes.
    /// </summary>
    private static void AddRunsToElement(
        XElement element,
        Run run,
        Command command,
        CommandContext? context,
        string partUri,
        bool literalText = false)
    {
        if (literalText)
            element.Add(CommandHelpers.BuildRun(run, command, context, partUri));
        else
            element.Add(CommandHelpers.BuildInlineContent(run, command, context, partUri));
    }

    private void ReplaceContent(XElement element, string newContent, Command command, CommandContext? context = null)
    {
        if (element.Descendants().Any(e => e.Name == Namespaces.W + "drawing" ||
            e.Name == Namespaces.W + "pict" || e.Name == Namespaces.W + "object" ||
            e.Name.LocalName is "oMath" or "oMathPara"))
            throw new InvalidCommandException(
                "Paragraph contains an image, object, or equation, which full text replacement would remove",
                "Use find/replace_with or insert/at to change its text; both accept markdown, [TAB] markers, and fields. " +
                "insert at \"start\" or \"end\" also works when the paragraph has no text.");

        var preservedFormatting = ParagraphTextEditor.CommonRunProperties(element);
        var annotations = ParagraphTextEditor.PreserveAnnotations(element);
        var partUri = context?.GetPartNameForElement(element) ?? "document";
        var oldContent = element.Elements().Where(e => e.Name != Namespaces.W + "pPr").ToList();
        var removedRelationshipIds = CollectRelationshipIds(oldContent);
        var replacement = MarkdownParser.Parse(newContent)
            .SelectMany(run => CommandHelpers.BuildInlineContent(run, command, context, partUri)).ToList();
        foreach (var content in replacement)
            ParagraphTextEditor.InheritRunProperties(content, preservedFormatting);

        if (context != null)
        {
            foreach (var descendant in oldContent.SelectMany(e => e.DescendantsAndSelf()))
            {
                var id = descendant.Attribute(Namespaces.W14 + "paraId")?.Value;
                if (id != null) context.Structure.AllElements.Remove(id);
            }
        }
        oldContent.Remove();
        element.Add(annotations.Before, replacement, annotations.After);
        if (context != null)
            foreach (var id in removedRelationshipIds)
                context.Writer.DeleteRelationshipIfUnused(context.Structure, partUri, id);
    }

    private static void InsertAtPosition(XElement element, string text, string position, CommandContext context)
    {
        var runs = MarkdownParser.Parse(text);
        if (CommandHelpers.IsPlainText(runs))
            ParagraphTextEditor.Insert(element, string.Concat(runs.Select(run => run.Text)), position);
        else
            ParagraphTextEditor.InsertContent(element, BuildEditContent(runs, element, context), position, inheritFormatting: true);
    }

    private static void ReplaceSubstring(XElement element, string find, string replace, CommandContext context)
    {
        var runs = MarkdownParser.Parse(replace);
        if (CommandHelpers.IsPlainText(runs))
            ParagraphTextEditor.Replace(element, find, string.Concat(runs.Select(run => run.Text)));
        else
            ParagraphTextEditor.Replace(element, find, replace, () => BuildEditContent(runs, element, context));
    }

    // Command-level formatting is applied to the whole paragraph after the edit, so it is not built in here.
    private static List<XElement> BuildEditContent(List<Run> runs, XElement element, CommandContext context)
    {
        var partUri = context.GetPartNameForElement(element);
        return runs.SelectMany(run => CommandHelpers.BuildInlineContent(run, null, context, partUri)).ToList();
    }

    /// <summary>
    /// Rejects text-edit options that are incomplete, mismatched, or combined. Without this an edit
    /// such as {"find": "a", "with": "b"} matched no branch and reported success without changing
    /// anything.
    /// </summary>
    private static void ValidateEditTextOptions(Command command)
    {
        const string forms =
            "Valid text edits: {\"edit\": ID, \"text\": \"...\"}, {\"edit\": ID, \"find\": \"old\", \"replace_with\": \"new\"}, " +
            "{\"edit\": ID, \"replace\": \"old\", \"with\": \"new\"}, or {\"edit\": ID, \"insert\": \"...\", \"at\": \"start\"|\"end\"|INDEX}.";

        if (command.Insert != null && command.At == null)
            throw new InvalidCommandException("'insert' requires 'at' (\"start\", \"end\", or a character index)", forms);
        if (command.At != null && command.Insert == null)
            throw new InvalidCommandException("'at' is only valid together with 'insert'", forms);
        if (command.Find != null && command.ReplaceWith == null)
            throw new InvalidCommandException(command.With != null
                ? "'find' pairs with 'replace_with', not 'with'"
                : "'find' requires 'replace_with'", forms);
        if (command.Replace != null && command.With == null)
            throw new InvalidCommandException(command.ReplaceWith != null
                ? "'replace' pairs with 'with', not 'replace_with'"
                : "'replace' requires 'with'", forms);
        if (command.ReplaceWith != null && command.Find == null)
            throw new InvalidCommandException("'replace_with' requires 'find'", forms);
        if (command.With != null && command.Replace == null)
            throw new InvalidCommandException("'with' requires 'replace'", forms);

        var operations = new[]
        {
            HasContentToReplace(command), command.Insert != null, command.Replace != null, command.Find != null
        }.Count(present => present);
        if (operations > 1)
            throw new InvalidCommandException(
                "An edit can use only one of text/content, insert, replace, or find; split the changes into separate commands",
                forms);
    }

    /// <summary>
    /// Removes the empty template placeholder paragraph if present.
    /// Called after adding the first content element to a new document created from template.
    /// </summary>
    private void RemoveTemplatePlaceholder(CommandContext context)
    {
        var placeholderId = context.Structure.TemplatePlaceholderId;
        if (context.RemoveTemplatePlaceholder())
            _logger.LogDebug("Removed template placeholder {Id}", placeholderId);
    }

    #endregion
}
