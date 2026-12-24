using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using DocuPatch.Parsing;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands.Table;

/// <summary>
/// Handles table caption operations.
/// </summary>
public class TableCaptionCommands
{
    private readonly ILogger<TableCaptionCommands> _logger;

    public TableCaptionCommands(ILogger<TableCaptionCommands> logger)
    {
        _logger = logger;
    }

    public void AddCaption(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.AddCaption);
        var element = context.GetTargetElement(targetId);

        // Find the table
        XElement table;
        if (element.Name.LocalName == "tbl")
        {
            table = element;
        }
        else if (element.Name.LocalName == "tr")
        {
            table = element.Parent!;
        }
        else
        {
            table = element.Ancestors(Namespaces.W + "tbl").FirstOrDefault()
                ?? throw new InvalidCommandException($"Element {targetId} is not in a table");
        }
        var partUri = context.GetPartNameForElement(element);

        // Create caption paragraph
        var (paraId, textId) = context.IdRegistry.GenerateParaIds();
        var caption = new XElement(Namespaces.W + "p",
            new XAttribute(Namespaces.W14 + "paraId", paraId),
            new XAttribute(Namespaces.W14 + "textId", textId));

        // Add paragraph properties
        var pPr = new XElement(Namespaces.W + "pPr");

        // Apply caption style
        var styleName = command.CaptionStyle != null
            ? Style.StyleHelpers.ResolveParagraphStyleId(context.Structure.Styles, command.CaptionStyle, "caption_style")
            : BuiltInStyles.ResolveId(context.Structure.Styles, "Caption");
        pPr.Add(new XElement(Namespaces.W + "pStyle",
            new XAttribute(Namespaces.W + "val", styleName)));

        caption.Add(pPr);

        // Build caption content
        XElement? numberText = null;
        string? seqIdentifier = null;
        if (command.Label != null)
        {
            // Auto-numbered label (e.g., "Table 1: ")
            // Add SEQ field for auto-numbering
            RunBuilder.ValidateText(command.Label, "Caption label");
            seqIdentifier = GetSeqIdentifier(command.Label);
            numberText = AddLabelField(caption, command.Label, seqIdentifier);

            // Add colon and space after number
            caption.Add(new XElement(Namespaces.W + "r",
                new XElement(Namespaces.W + "t",
                    new XAttribute(XNamespace.Xml + "space", "preserve"),
                    ": ")));
        }
        if (command.Text != null)
        {
            // Direct text - validate it's a string, not an array
            var textContent = CommandHelpers.GetTextAsString(command.Text);
            var runs = MarkdownParser.Parse(textContent);
            foreach (var run in runs)
            {
                caption.Add(CommandHelpers.BuildInlineContent(run, command, context, partUri));
            }
        }

        // Insert caption
        var position = command.CaptionPosition ?? "below";
        if (position != "above" && position != "below")
        {
            throw new InvalidCommandException(
                $"Invalid caption position '{position}'",
                "Use 'above' or 'below'");
        }
        if (position == "above")
        {
            table.AddBeforeSelf(caption);
        }
        else
        {
            table.AddAfterSelf(caption);
        }

        // Like Word's Insert Caption, the new number counts the earlier captions of the same label,
        // and later captions of that label move up by one.
        var renumbered = 0;
        if (seqIdentifier != null)
        {
            var others = SeqFieldNumbering.Renumber(caption, seqIdentifier).Where(p => p != caption).ToList();
            FieldCommands.ReleaseRenumbered(others, context);
            renumbered = others.Count;
        }

        // Register the new paragraph with correct part name
        context.Structure.AllElements[paraId] = (context.GetPartNameForElement(caption), caption);

        result.CreatedId = paraId;
        result.Details = renumbered > 0
            ? $"Added caption {position} table - renumbered {renumbered} later '{command.Label}' caption(s)"
            : $"Added caption {position} table";
        _logger.LogDebug("Added caption {Position} table", position);
    }

    /// <summary>
    /// The SEQ identifier for a caption label. Word's Insert Caption turns spaces into underscores
    /// ("My Table" becomes SEQ My_Table); quotes and backslashes would break the field instruction.
    /// </summary>
    internal static string GetSeqIdentifier(string label)
    {
        var trimmed = label.Trim();
        if (trimmed.Length == 0)
            throw new InvalidCommandException("Caption label cannot be empty", "Use a label such as \"Table\" or \"Figure\".");
        if (trimmed.IndexOfAny(['"', '\\']) >= 0)
            throw new InvalidCommandException($"Caption label '{label}' cannot contain quotes or backslashes",
                "Use letters, digits, spaces, and simple punctuation, such as \"Table\" or \"Exhibit A\".");
        return string.Join("_", trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>Adds the label text and SEQ field; returns the w:t holding the field's cached number.</summary>
    private static XElement AddLabelField(XElement paragraph, string label, string identifier)
    {
        // Add label text (e.g., "Table ")
        paragraph.Add(new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "t",
                new XAttribute(XNamespace.Xml + "space", "preserve"),
                $"{label.Trim()} ")));

        // Add SEQ field for auto-numbering
        // Field structure: fldChar begin, instrText, fldChar separate, result, fldChar end
        paragraph.Add(new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "fldChar",
                new XAttribute(Namespaces.W + "fldCharType", "begin"))));

        paragraph.Add(new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "instrText",
                new XAttribute(XNamespace.Xml + "space", "preserve"),
                $" SEQ {identifier} \\* ARABIC ")));

        paragraph.Add(new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "fldChar",
                new XAttribute(Namespaces.W + "fldCharType", "separate"))));

        // Cached result; AddCaption sets the number from the caption's position in the sequence.
        var number = new XElement(Namespaces.W + "t", "1");
        paragraph.Add(new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "rPr", new XElement(Namespaces.W + "noProof")),
            number));

        paragraph.Add(new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "fldChar",
                new XAttribute(Namespaces.W + "fldCharType", "end"))));
        return number;
    }
}
