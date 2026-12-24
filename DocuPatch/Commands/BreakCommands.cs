using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands;

/// <summary>
/// Handles page break operations:
/// - Add page break at end of paragraph
/// - Add page break before paragraph
/// 
/// Page breaks are simple w:br elements inside a run.
/// For section breaks, see SectionCommands.
/// </summary>
public class BreakCommands : ICommandHandler
{
    private readonly ILogger<BreakCommands> _logger;

    public BreakCommands(ILogger<BreakCommands> logger)
    {
        _logger = logger;
    }

    public void Execute(Command command, CommandContext context, CommandResult result)
    {
        var commandType = command.GetCommandType();

        switch (commandType)
        {
            case CommandType.AddPageBreak:
                AddPageBreak(command, context, result);
                break;
            default:
                throw new InvalidCommandException($"BreakCommands cannot handle: {commandType}");
        }
    }

    /// <summary>
    /// Adds a page break at the end of a paragraph or before it.
    /// </summary>
    private void AddPageBreak(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.AddPageBreak!);
        var paragraph = context.GetTargetElement(targetId);
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;

        var position = command.Position?.ToString()?.ToLowerInvariant() ?? "end";
        if (position is not ("before" or "end"))
            throw new InvalidCommandException($"Invalid page break position '{position}'", "Use 'end' or 'before'");

        if (position == "before")
        {
            // Insert new paragraph with page break before target
            var breakPara = CreatePageBreakParagraph(context);
            paragraph.AddBeforeSelf(breakPara);

            var newParaId = breakPara.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (newParaId != null)
                context.Structure.AllElements[newParaId] = (context.GetPartNameForElement(breakPara), breakPara);

            result.CreatedId = newParaId;
            result.Details = $"Added page break before {paraId}" + TableBreakWarning(breakPara, paraId);
        }
        else
        {
            // Add page break run at end of paragraph
            var breakRun = CreatePageBreakRun();
            paragraph.Add(breakRun);

            result.ModifiedId = paraId;
            result.Details = $"Added page break at end of {paraId}" +
                (string.IsNullOrWhiteSpace(string.Concat(paragraph.Descendants(Namespaces.W + "t").Select(t => t.Value)))
                    ? TableBreakWarning(paragraph, NextParagraphId(paragraph)) : "");
        }

        context.Writer.MarkDirty(context.Structure, "document");
        _logger.LogDebug("Added page break at {Position} of {ParaId}", position, paraId);
    }

    /// <summary>
    /// A paragraph that holds only a page break and directly follows a table makes a blank page when the table
    /// ends at the bottom of a page: the paragraph moves to the next page, and its break then starts another.
    /// Returns a warning for the result details, or "" when the break paragraph does not follow a table.
    /// </summary>
    private static string TableBreakWarning(XElement breakParagraph, string? nextParagraphId)
    {
        var previous = breakParagraph.ElementsBeforeSelf()
            .LastOrDefault(e => e.Name == Namespaces.W + "p" || e.Name == Namespaces.W + "tbl" || e.Name == Namespaces.W + "sdt");
        if (previous?.Name != Namespaces.W + "tbl") return "";
        var target = nextParagraphId ?? "NEXT_PARA_ID";
        return " - warning: the break is in an otherwise empty paragraph directly after a table. If the table ends " +
               "near the bottom of a page, that paragraph moves to the next page and the break leaves a blank page. " +
               $"Safer: {{\"edit\": \"{target}\", \"page_break_before\": true}} on the paragraph that should start the new page.";
    }

    private static string? NextParagraphId(XElement paragraph) =>
        paragraph.ElementsAfterSelf(Namespaces.W + "p").FirstOrDefault()?.Attribute(Namespaces.W14 + "paraId")?.Value;

    /// <summary>
    /// Creates a paragraph containing only a page break.
    /// </summary>
    private XElement CreatePageBreakParagraph(CommandContext context)
    {
        var (paraId, textId) = context.IdRegistry.GenerateParaIds();

        return new XElement(Namespaces.W + "p",
            new XAttribute(Namespaces.W14 + "paraId", paraId),
            new XAttribute(Namespaces.W14 + "textId", textId),
            CreatePageBreakRun());
    }

    /// <summary>
    /// Creates a run containing a page break.
    /// </summary>
    private static XElement CreatePageBreakRun()
    {
        return new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "br",
                new XAttribute(Namespaces.W + "type", "page")));
    }
}
