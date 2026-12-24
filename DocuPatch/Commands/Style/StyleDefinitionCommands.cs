using System.Xml.Linq;
using DocuPatch.Commands.List;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands.Style;

/// <summary>
/// Handles paragraph style definition operations:
/// - create_style: Create a new paragraph style
/// - edit_style: Modify an existing paragraph style
/// - delete_style: Remove a paragraph style
/// 
/// Per spec: Only paragraph styles are supported. Character styles are excluded.
/// </summary>
public class StyleDefinitionCommands
{
    private readonly ILogger<StyleDefinitionCommands> _logger;

    public StyleDefinitionCommands(ILogger<StyleDefinitionCommands> logger)
    {
        _logger = logger;
    }

    public void Execute(Command command, CommandContext context, CommandResult result)
    {
        var commandType = command.GetCommandType();

        switch (commandType)
        {
            case CommandType.CreateStyle:
                CreateStyle(command, context, result);
                break;
            case CommandType.EditStyle:
                EditStyle(command, context, result);
                break;
            case CommandType.DeleteStyle:
                DeleteStyle(command, context, result);
                break;
            default:
                throw new InvalidCommandException($"StyleDefinitionCommands cannot handle: {commandType}");
        }
    }

    /// <summary>
    /// Creates a new paragraph style.
    /// </summary>
    public void CreateStyle(Command command, CommandContext context, CommandResult result)
    {
        var styleName = command.CreateStyle!;
        var styleId = StyleHelpers.GenerateStyleId(styleName);

        _logger.LogDebug("[STAGE] StyleCommands.CreateStyle: name={Name}, id={Id}", styleName, styleId);

        var styles = context.Structure.Styles;
        if (styles == null)
        {
            throw new InvalidCommandException(
                "Document has no styles part",
                "The document must have a styles.xml part to add styles");
        }

        // Check if style already exists
        var existingStyle = StyleHelpers.FindStyleById(styles, styleId);
        if (existingStyle != null)
        {
            throw new InvalidCommandException(
                $"Style '{styleId}' already exists",
                "Use edit_style to modify existing styles");
        }

        // Validate basedOn if specified (an ID or display name of an existing paragraph style)
        var basedOnId = command.BasedOn != null
            ? StyleHelpers.ResolveBasedOn(styles, command.BasedOn, styleId: null)
            : null;

        var nextStyleId = ResolveNextStyle(styles, command.EffectiveNextStyle, styleId, styleName);

        // Create the style element
        var styleElement = new XElement(Namespaces.W + "style",
            new XAttribute(Namespaces.W + "type", "paragraph"),
            new XAttribute(Namespaces.W + "styleId", styleId),
            new XElement(Namespaces.W + "name", new XAttribute(Namespaces.W + "val", styleName))
        );

        // Add basedOn
        if (basedOnId != null)
        {
            styleElement.Add(new XElement(Namespaces.W + "basedOn",
                new XAttribute(Namespaces.W + "val", basedOnId)));
        }

        // Add next style
        if (nextStyleId != null)
        {
            styleElement.Add(new XElement(Namespaces.W + "next",
                new XAttribute(Namespaces.W + "val", nextStyleId)));
        }

        // Style visibility: default to visible and in Quick Styles gallery
        if (command.Hidden == true)
        {
            styleElement.Add(new XElement(Namespaces.W + "hidden"));
        }

        if (command.UiPriority.HasValue)
        {
            styleElement.Add(new XElement(Namespaces.W + "uiPriority",
                new XAttribute(Namespaces.W + "val", command.UiPriority.Value)));
        }

        if (command.SemiHidden == true)
        {
            styleElement.Add(new XElement(Namespaces.W + "semiHidden"));
        }

        if (command.UnhideWhenUsed == true)
        {
            styleElement.Add(new XElement(Namespaces.W + "unhideWhenUsed"));
        }

        // Default: new styles get qFormat unless explicitly set to false
        if (command.EffectiveQFormat != false)
        {
            styleElement.Add(new XElement(Namespaces.W + "qFormat"));
        }

        // Build paragraph properties
        var pPr = StyleHelpers.BuildParagraphProperties(command);
        if (StyleHelpers.TurnsOffParagraphToggle(command))
        {
            pPr ??= new XElement(Namespaces.W + "pPr");
            StyleHelpers.TurnOffInheritedParagraphToggles(pPr, command, styles, basedOnId);
            if (!pPr.HasElements)
                pPr = null;
        }
        if (pPr != null)
        {
            styleElement.Add(pPr);
        }

        // Build run properties
        var rPr = StyleHelpers.BuildRunProperties(command);
        if (rPr != null)
        {
            styleElement.Add(rPr);
        }

        OoxmlOrder.Sort(styleElement, OoxmlOrder.Style);

        // Add to styles document
        var stylesRoot = styles.Root;
        if (stylesRoot == null)
        {
            throw new DocumentCorruptionException("Styles document has no root element");
        }

        stylesRoot.Add(styleElement);
        context.Structure.DirtyParts.Add("styles");

        string? numberingDetails = null;
        if (command.Numbering != null)
        {
            var link = StyleNumberingLinker.ApplyStyleNumbering(
                context, styleElement, styleId, command.Numbering, _logger);
            numberingDetails = link.NumId == 0
                ? "numbering disabled"
                : $"numbering numId={link.NumId}, level={link.Level}";
        }

        _logger.LogInformation("[STAGE] StyleCommands.CreateStyle: created style {StyleId}", styleId);

        result.ModifiedId = styleId;
        result.Details = $"Created paragraph style '{styleName}'" +
            (numberingDetails != null ? $" ({numberingDetails})" : "");
    }

    /// <summary>
    /// Edits an existing paragraph style.
    /// </summary>
    public void EditStyle(Command command, CommandContext context, CommandResult result)
    {
        var styleId = command.EditStyle!;

        _logger.LogDebug("[STAGE] StyleCommands.EditStyle: id={Id}", styleId);

        var styles = context.Structure.Styles;
        if (styles == null)
        {
            throw new InvalidCommandException("Document has no styles part");
        }

        // Find the style
        var styleElement = StyleHelpers.FindStyleByIdOrName(styles, styleId)
            ?? throw new StyleNotFoundException(styleId, StyleHelpers.GetAvailableParagraphStyleIds(styles));

        styleId = styleElement.Attribute(Namespaces.W + "styleId")!.Value;

        // Paragraph styles take every option; character styles (Header Char, Hyperlink, Strong, ...) take
        // the character options only.
        var type = styleElement.Attribute(Namespaces.W + "type")?.Value ?? "paragraph";
        if (type is not ("paragraph" or "character"))
        {
            throw new InvalidCommandException(
                $"Style '{styleId}' is a {type} style",
                "edit_style edits paragraph and character styles; table and numbering styles are not supported");
        }
        var isCharacterStyle = type == "character";
        if (isCharacterStyle)
            RejectParagraphOptionsForCharacterStyle(command, styleId);

        var nextStyleId = ResolveNextStyle(styles, command.EffectiveNextStyle, styleId,
            styleElement.Element(Namespaces.W + "name")?.Attribute(Namespaces.W + "val")?.Value);

        // Update basedOn if specified: it must name an existing style of the same type and must not create
        // an inheritance loop (self or a style that already inherits from this one).
        if (command.BasedOn != null)
        {
            var basedOnId = StyleHelpers.ResolveBasedOn(styles, command.BasedOn, styleId, type);
            OoxmlOrder.Set(styleElement, new XElement(Namespaces.W + "basedOn",
                new XAttribute(Namespaces.W + "val", basedOnId)), OoxmlOrder.Style);
        }

        // Update next style if specified
        if (nextStyleId != null)
        {
            OoxmlOrder.Set(styleElement, new XElement(Namespaces.W + "next",
                new XAttribute(Namespaces.W + "val", nextStyleId)), OoxmlOrder.Style);
        }

        // Update paragraph properties
        if (!isCharacterStyle)
            StyleHelpers.UpdateParagraphProperties(styleElement, command);

        // Update run properties
        StyleHelpers.UpdateRunProperties(styleElement, command);

        string? numberingDetails = null;
        if (command.Numbering != null)
        {
            var link = StyleNumberingLinker.ApplyStyleNumbering(
                context, styleElement, styleId, command.Numbering, _logger);
            numberingDetails = link.NumId == 0
                ? "numbering disabled"
                : $"numbering numId={link.NumId}, level={link.Level}";
        }

        // Clear specified properties
        var clearedProps = new List<string>();
        if (command.Clear != null && command.Clear.Length > 0)
        {
            var clearNumbering = command.Clear.Any(property =>
                property.Equals("numbering", StringComparison.OrdinalIgnoreCase));
            var ordinaryProperties = command.Clear.Where(property =>
                !property.Equals("numbering", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (ordinaryProperties.Length > 0)
                clearedProps = StyleHelpers.ClearStyleProperties(styleElement, ordinaryProperties);
            if (clearNumbering)
            {
                StyleNumberingLinker.ClearStyleNumbering(context, styleElement, styleId);
                clearedProps.Add("numbering");
                numberingDetails = "numbering link cleared";
            }
        }

        // Update style visibility properties
        StyleHelpers.UpdateStyleVisibility(styleElement, command);

        // Word keeps a linked paragraph/character style pair ("Header" and "Header Char") with the same
        // character formatting: changing either one's font, bold, color, ... changes the other (measured in
        // Word 16 via COM, both directions). The same character changes and clears apply to the linked style.
        var linkedStyleId = SyncLinkedStyle(styles, styleElement, type, command);

        context.Structure.DirtyParts.Add("styles");

        _logger.LogInformation("[STAGE] StyleCommands.EditStyle: modified style {StyleId}", styleId);

        result.ModifiedId = styleId;
        var details = $"Modified {type} style '{styleId}'" +
            (linkedStyleId != null ? $" and its linked {(isCharacterStyle ? "paragraph" : "character")} style '{linkedStyleId}'" : "");
        if (clearedProps.Count > 0)
        {
            details += $" (cleared: {string.Join(", ", clearedProps)})";
        }
        else if (numberingDetails != null)
        {
            details += $" ({numberingDetails})";
        }
        result.Details = details;
    }

    /// <summary>
    /// A character style has no paragraph formatting, numbering, or next style, so those options are refused
    /// rather than ignored.
    /// </summary>
    private static void RejectParagraphOptionsForCharacterStyle(Command command, string styleId)
    {
        var options = new List<string>();
        if (StyleHelpers.HasParagraphPropertyChanges(command)) options.Add("paragraph formatting (alignment, spacing, indent, tabs, borders, shading, keep options, ...)");
        if (command.Numbering != null) options.Add("numbering");
        if (command.EffectiveNextStyle != null) options.Add("next_style");
        var paragraphClears = (command.Clear ?? Array.Empty<string>())
            .Where(property => property.Equals("numbering", StringComparison.OrdinalIgnoreCase) || StyleHelpers.IsParagraphClearTarget(property))
            .ToList();
        if (paragraphClears.Count > 0) options.Add($"clear of {string.Join(", ", paragraphClears)}");
        if (options.Count == 0)
            return;
        throw new InvalidCommandException(
            $"Style '{styleId}' is a character style, which has no {string.Join("; ", options)}",
            "Character styles take character options: font, font_size, bold, italic, underline, strike, color, all_caps, " +
            "small_caps, based_on (a character style), visibility, and clear of those. Edit the linked paragraph style for paragraph formatting.");
    }

    /// <summary>
    /// Applies the command's character changes and character clears to the style linked to
    /// <paramref name="styleElement"/> (w:link: a paragraph style's "... Char" style, or a character style's
    /// paragraph style). Returns the linked style's ID when it changed, else null.
    /// </summary>
    private static string? SyncLinkedStyle(XDocument styles, XElement styleElement, string type, Command command)
    {
        var runClears = (command.Clear ?? Array.Empty<string>()).Where(StyleHelpers.IsRunClearTarget).ToArray();
        if (!StyleHelpers.HasRunPropertyChanges(command) && runClears.Length == 0)
            return null;

        var linkedId = styleElement.Element(Namespaces.W + "link")?.Attribute(Namespaces.W + "val")?.Value;
        var linked = linkedId == null ? null : StyleHelpers.FindStyleById(styles, linkedId);
        var linkedType = type == "paragraph" ? "character" : "paragraph";
        if (linked == null || (linked.Attribute(Namespaces.W + "type")?.Value ?? "paragraph") != linkedType)
            return null;

        StyleHelpers.UpdateRunProperties(linked, command);
        if (runClears.Length > 0)
            StyleHelpers.ClearStyleProperties(linked, runClears);
        return linkedId;
    }

    /// <summary>
    /// Deletes a paragraph style.
    /// </summary>
    public void DeleteStyle(Command command, CommandContext context, CommandResult result)
    {
        var styleId = command.DeleteStyle!;

        _logger.LogDebug("[STAGE] StyleCommands.DeleteStyle: id={Id}", styleId);

        var styles = context.Structure.Styles;
        if (styles == null)
        {
            throw new InvalidCommandException("Document has no styles part");
        }

        // Find the style
        var styleElement = StyleHelpers.FindStyleByIdOrName(styles, styleId)
            ?? throw new StyleNotFoundException(styleId, StyleHelpers.GetAvailableParagraphStyleIds(styles));

        styleId = styleElement.Attribute(Namespaces.W + "styleId")!.Value;

        // Verify it's a paragraph style
        var type = styleElement.Attribute(Namespaces.W + "type")?.Value;
        if (type != null && type != "paragraph")
        {
            throw new InvalidCommandException(
                $"Style '{styleId}' is a {type} style, not a paragraph style",
                "Only paragraph styles can be deleted with this command");
        }

        // Check if it's a built-in style (has uiPriority - these are usually protected)
        var isBuiltIn = styleElement.Element(Namespaces.W + "uiPriority") != null;
        var isDefault = styleElement.Attribute(Namespaces.W + "default")?.Value == "1";

        if (isDefault)
        {
            throw new InvalidCommandException(
                $"Cannot delete default style '{styleId}'",
                "The default paragraph style cannot be removed");
        }

        // Paragraphs (in any part, including tracked previous properties) that still use the style would be
        // left pointing at a missing style, so deletion is refused until they are moved to another style.
        var usingParagraphs = FindParagraphsUsingStyle(context.Structure, styleId);
        if (usingParagraphs.Count > 0)
        {
            throw new InvalidCommandException(
                $"Cannot delete style '{styleId}': {usingParagraphs.Count} paragraph(s) still use it: " +
                string.Join(", ", usingParagraphs.Take(10)) + (usingParagraphs.Count > 10 ? ", ..." : ""),
                $"Move them to another style first, e.g. {{\"change_style\": \"{styleId}\", \"to\": \"{StyleDefaults.GetDefaultParagraphStyleId(styles)}\"}}.");
        }

        // Check for styles that depend on this one
        var dependentStyles = StyleHelpers.FindDependentStyles(styles, styleId);
        if (dependentStyles.Count > 0)
        {
            _logger.LogWarning("Deleting style {StyleId} which has {Count} dependent styles: {Dependents}",
                styleId, dependentStyles.Count, string.Join(", ", dependentStyles));
        }

        // Remove the reverse level association before deleting a numbered style.
        StyleNumberingLinker.ClearStyleNumbering(context, styleElement, styleId);

        // Rewrite style-to-style references so nothing dangles, as Word does when a style is deleted:
        // dependents are re-based on the deleted style's parent, and w:next / w:link pointing at it are dropped.
        var parentId = styleElement.Element(Namespaces.W + "basedOn")?.Attribute(Namespaces.W + "val")?.Value;
        if (parentId != null && StyleHelpers.FindStyleById(styles, parentId) == null)
            parentId = null;
        var nextOrLink = RewriteStyleReferences(styles, styleElement, styleId, parentId);

        // Word deletes a paragraph style's linked character style ("Heading 1 Char") with it. It is kept,
        // unlinked, while runs still use it, so no w:rStyle is left dangling.
        string? linkedCharacterStyle = null;
        var linkId = styleElement.Element(Namespaces.W + "link")?.Attribute(Namespaces.W + "val")?.Value;
        if (linkId != null && StyleHelpers.FindStyleById(styles, linkId) is { } linked
            && linked.Attribute(Namespaces.W + "type")?.Value == "character"
            && !context.Structure.ContentParts().Any(part => part.Content.Descendants(Namespaces.W + "rStyle")
                .Any(r => MatchesStyle(r, linkId))))
        {
            linkedCharacterStyle = linked.Attribute(Namespaces.W + "styleId")?.Value;
            linked.Remove();
        }

        // Remove the style
        styleElement.Remove();
        context.Structure.DirtyParts.Add("styles");

        _logger.LogInformation("[STAGE] StyleCommands.DeleteStyle: deleted style {StyleId}", styleId);

        result.ModifiedId = styleId;
        var notes = new List<string>();
        if (dependentStyles.Count > 0)
        {
            notes.Add(parentId != null
                ? $"{dependentStyles.Count} style(s) based on it now based on '{parentId}'"
                : $"{dependentStyles.Count} style(s) based on it no longer have a base style");
        }
        if (nextOrLink > 0)
            notes.Add($"{nextOrLink} next/link reference(s) removed");
        if (linkedCharacterStyle != null)
            notes.Add($"its linked character style '{linkedCharacterStyle}' deleted too");
        result.Details = notes.Count > 0
            ? $"Deleted paragraph style '{styleId}' ({string.Join("; ", notes)})"
            : $"Deleted paragraph style '{styleId}'";
    }

    private static bool MatchesStyle(XElement? element, string styleId) => string.Equals(
        element?.Attribute(Namespaces.W + "val")?.Value, styleId, StringComparison.OrdinalIgnoreCase);

    private static List<string> FindParagraphsUsingStyle(DocumentStructure structure, string styleId)
    {
        var paragraphs = new List<string>();
        foreach (var (part, content) in structure.ContentParts())
        {
            foreach (var pStyle in content.Descendants(Namespaces.W + "pStyle").Where(s => MatchesStyle(s, styleId)))
            {
                paragraphs.Add(pStyle.Ancestors(Namespaces.W + "p").FirstOrDefault()?
                    .Attribute(Namespaces.W14 + "paraId")?.Value ?? $"(in {part})");
            }
        }
        return paragraphs.Distinct().ToList();
    }

    private static int RewriteStyleReferences(XDocument styles, XElement deletedStyle, string styleId, string? parentId)
    {
        bool Matches(XElement? element) => MatchesStyle(element, styleId);

        var nextOrLink = 0;
        foreach (var style in styles.Root!.Elements(Namespaces.W + "style").Where(s => s != deletedStyle))
        {
            var basedOn = style.Element(Namespaces.W + "basedOn");
            if (Matches(basedOn))
            {
                if (parentId != null)
                    basedOn!.SetAttributeValue(Namespaces.W + "val", parentId);
                else
                    basedOn!.Remove();
            }

            foreach (var reference in new[] { style.Element(Namespaces.W + "next"), style.Element(Namespaces.W + "link") })
            {
                if (Matches(reference))
                {
                    reference!.Remove();
                    nextOrLink++;
                }
            }
        }

        return nextOrLink;
    }

    /// <summary>
    /// Resolves next_style (a paragraph style ID or unambiguous display name, like based_on) to the style ID
    /// written to w:next, or null when the command does not set it. The style being created or edited may
    /// name itself, by ID or name.
    /// </summary>
    private static string? ResolveNextStyle(XDocument styles, string? reference, string currentStyleId, string? currentStyleName)
    {
        if (reference == null)
            return null;
        if (string.IsNullOrWhiteSpace(reference))
            throw new InvalidCommandException("next_style must be a non-empty paragraph style ID or name");
        if (reference.Equals(currentStyleId, StringComparison.OrdinalIgnoreCase)
            || (currentStyleName != null && reference.Equals(currentStyleName, StringComparison.OrdinalIgnoreCase)))
        {
            return currentStyleId;
        }

        var nextStyle = StyleHelpers.FindStyleByIdOrName(styles, reference)
            ?? throw new StyleNotFoundException(reference, StyleHelpers.GetAvailableParagraphStyleIds(styles), "Next style");
        var nextStyleId = nextStyle.Attribute(Namespaces.W + "styleId")?.Value
            ?? throw new InvalidCommandException($"Next style '{reference}' has no style ID");

        var type = nextStyle.Attribute(Namespaces.W + "type")?.Value;
        if (type != null && type != "paragraph")
        {
            throw new InvalidCommandException(
                $"Next style '{nextStyleId}' is a {type} style, not a paragraph style");
        }
        return nextStyleId;
    }
}

