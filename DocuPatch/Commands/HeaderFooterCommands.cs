using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using DocuPatch.Parsing;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands;

/// <summary>
/// Handles header and footer operations:
/// - Set/create headers and footers (default, first, even)
/// - Remove headers and footers
/// - Edit header/footer content (via paragraph IDs)
/// - Page number fields
///
/// Header/footer types:
/// - "default": All pages (unless overridden)
/// - "first": First page only (requires titlePg in sectPr)
/// - "even": Even-numbered pages (requires evenAndOddHeaders in settings)
///
/// Sections without their own reference of a type inherit that type from the previous section
/// (ECMA-376 §17.10.5), and several sections may reference the same part. Edits are therefore
/// copy-on-write: a part referenced by another section is never rewritten for one section.
/// </summary>
public class HeaderFooterCommands : ICommandHandler
{
    private readonly ILogger<HeaderFooterCommands> _logger;

    public HeaderFooterCommands(ILogger<HeaderFooterCommands> logger)
    {
        _logger = logger;
    }

    public void Execute(Command command, CommandContext context, CommandResult result)
    {
        var commandType = command.GetCommandType();

        switch (commandType)
        {
            case CommandType.SetHeader:
                SetHeaderFooter("header", command.SetHeader ?? "default", command, context, result);
                break;
            case CommandType.SetFooter:
                SetHeaderFooter("footer", command.SetFooter ?? "default", command, context, result);
                break;
            case CommandType.RemoveHeader:
                RemoveHeaderFooter("header", command.RemoveHeader ?? "default", command, context, result);
                break;
            case CommandType.RemoveFooter:
                RemoveHeaderFooter("footer", command.RemoveFooter ?? "default", command, context, result);
                break;
            default:
                throw new InvalidCommandException($"HeaderFooterCommands cannot handle: {commandType}");
        }
    }

    #region Header/Footer Operations

    private void SetHeaderFooter(string kind, string type, Command command, CommandContext context, CommandResult result)
    {
        ValidateHeaderFooterType(type);

        var sectPr = GetSectionSectPr(context, command.Section);
        var sectionInfo = command.Section != null ? $" (section {command.Section})" : " (final section)";
        var sectionIndex = GetSectionIndex(context, sectPr);

        // Check if a part of this type is referenced by the section itself
        var existingRef = FindReference(sectPr, kind, type);

        XDocument partDoc;
        string rId;
        var copiedOnWrite = false;

        if (existingRef != null)
        {
            var oldRId = existingRef.Attribute(Namespaces.R + "id")?.Value
                ?? throw new DocumentCorruptionException($"{Capitalize(kind)} reference missing r:id");
            var hfPart = context.Structure.HeaderFooterParts.Values
                .FirstOrDefault(p => p.RId == oldRId)
                ?? throw new DocumentCorruptionException($"{Capitalize(kind)} document not found for relationship {oldRId}");

            if (IsReferencedElsewhere(context, oldRId, existingRef))
            {
                // Copy-on-write: another section shows this part, so give this section its own part.
                (rId, partDoc) = CreatePart(kind, context);
                existingRef.SetAttributeValue(Namespaces.R + "id", rId);
                hfPart.UsedBySections.Remove(sectionIndex);
                RecordUsage(context, rId, sectionIndex, type);
                copiedOnWrite = true;
                _logger.LogDebug("Shared {Kind} {OldRId} copied on write to {RId}{Section}", kind, oldRId, rId, sectionInfo);
            }
            else
            {
                rId = oldRId;
                partDoc = hfPart.Content;
                ClearHeaderFooterContent(partDoc, context);
                _logger.LogDebug("Updating existing {Kind}: type={Type}, rId={RId}{Section}", kind, type, rId, sectionInfo);
            }
        }
        else
        {
            // Create new part and reference it from this section only
            (rId, partDoc) = CreatePart(kind, context);
            OoxmlOrder.Insert(sectPr, CreateReference(kind, type, rId), OoxmlOrder.SectionProperties);
            RecordUsage(context, rId, sectionIndex, type);
            _logger.LogDebug("Created new {Kind}: type={Type}, rId={RId}{Section}", kind, type, rId, sectionInfo);
        }

        // Enable special header modes if needed
        EnableSpecialHeaderMode(type, sectPr, context);

        // Add content
        AddContentToHeaderFooter(partDoc, command.HeaderContent ?? command.Content, context, kind, command);

        // Mark parts as dirty
        context.Writer.MarkDirty(context.Structure, $"{kind}:{rId}");
        context.Writer.MarkDirty(context.Structure, "document");

        result.CreatedId = rId;
        result.DoesNotAffectPrev = true;  // Headers/footers don't create body content
        result.Details = copiedOnWrite
            ? $"Set {type} {kind}{sectionInfo} - created a separate part because the previous one is shared with other sections"
            : $"Set {type} {kind}{sectionInfo}";
        _logger.LogInformation("Set {Kind}: type={Type}, rId={RId}{Section}", kind, type, rId, sectionInfo);
    }

    private void RemoveHeaderFooter(string kind, string type, Command command, CommandContext context, CommandResult result)
    {
        ValidateHeaderFooterType(type);

        var sectPr = GetSectionSectPr(context, command.Section);
        var sectionInfo = command.Section != null ? $" (section {command.Section})" : " (final section)";
        var sectionIndex = GetSectionIndex(context, sectPr);

        var reference = FindReference(sectPr, kind, type);
        var inheritsFrom = FindInheritedReference(context, sectPr, kind, type);

        if (reference == null && inheritsFrom == null)
        {
            result.Details = $"No {type} {kind} to remove{sectionInfo}";
            _logger.LogDebug("No {Type} {Kind} found to remove{Section}", type, kind, sectionInfo);
            return;
        }

        var oldRId = reference?.Attribute(Namespaces.R + "id")?.Value;

        if (inheritsFrom != null)
        {
            // Dropping the reference would make the section inherit an earlier section's part, so the
            // header/footer would keep showing. Point the section at an empty part instead.
            var ownPart = oldRId == null ? null
                : context.Structure.HeaderFooterParts.Values.FirstOrDefault(p => p.RId == oldRId);
            if (ownPart != null && !IsReferencedElsewhere(context, oldRId!, reference!))
            {
                ClearHeaderFooterContent(ownPart.Content, context);
                AddContentToHeaderFooter(ownPart.Content, null, context, kind);
                context.Writer.MarkDirty(context.Structure, $"{kind}:{oldRId}");
                result.ModifiedId = oldRId;
            }
            else
            {
                var (rId, partDoc) = CreatePart(kind, context);
                AddContentToHeaderFooter(partDoc, null, context, kind);
                if (reference != null)
                {
                    reference.SetAttributeValue(Namespaces.R + "id", rId);
                    if (ownPart != null) ownPart.UsedBySections.Remove(sectionIndex);
                }
                else
                {
                    OoxmlOrder.Insert(sectPr, CreateReference(kind, type, rId), OoxmlOrder.SectionProperties);
                }
                RecordUsage(context, rId, sectionIndex, type);
                context.Writer.MarkDirty(context.Structure, $"{kind}:{rId}");
                result.CreatedId = rId;
                result.DoesNotAffectPrev = true;
            }

            context.Writer.MarkDirty(context.Structure, "document");
            result.DeletedId = oldRId;
            result.Details = $"Removed {type} {kind}{sectionInfo} - the section now uses an empty {kind} " +
                $"so it does not inherit the previous section's {kind}";
            _logger.LogInformation("Removed {Kind} by blanking: type={Type}{Section}", kind, type, sectionInfo);
            return;
        }

        // No earlier section supplies this type, so removing the reference really removes it.
        reference!.Remove();
        ReleaseHeaderFooterIfUnused(oldRId, context);

        // Disable special modes if no longer needed
        DisableSpecialModeIfNeeded(type, sectPr, context);

        context.Writer.MarkDirty(context.Structure, "document");

        result.DeletedId = oldRId;
        result.Details = $"Removed {type} {kind}{sectionInfo}";
        _logger.LogInformation("Removed {Kind}: type={Type}, rId={RId}{Section}", kind, type, oldRId, sectionInfo);
    }

    #endregion

    #region Helper Methods

    private static XElement? FindReference(XElement sectPr, string kind, string type) =>
        sectPr.Elements(Namespaces.W + $"{kind}Reference")
            .FirstOrDefault(r => (r.Attribute(Namespaces.W + "type")?.Value ?? "default") == type);

    private static XElement CreateReference(string kind, string type, string rId) =>
        new(Namespaces.W + $"{kind}Reference",
            new XAttribute(Namespaces.W + "type", type),
            new XAttribute(Namespaces.R + "id", rId));

    private static (string RId, XDocument Content) CreatePart(string kind, CommandContext context) =>
        kind == "header"
            ? context.Writer.CreateHeaderPart(context.Structure, "default")
            : context.Writer.CreateFooterPart(context.Structure, "default");

    private static void RecordUsage(CommandContext context, string rId, int sectionIndex, string type)
    {
        if (context.Structure.HeaderFooterParts.TryGetValue(rId, out var part))
            part.UsedBySections[sectionIndex] = type;
    }

    /// <summary>True when anything other than <paramref name="reference"/> in the main document uses the part.</summary>
    private static bool IsReferencedElsewhere(CommandContext context, string rId, XElement reference) =>
        context.Structure.Document.Descendants()
            .Where(e => e != reference)
            .Any(e => e.Attributes().Any(a => a.Name.Namespace == Namespaces.R && a.Value == rId));

    /// <summary>
    /// Section properties in document order: section-ending paragraphs in the body, then the final sectPr.
    /// Uses the reader's section-break rule so section numbers match explore and structure.Sections.
    /// </summary>
    private static List<XElement> GetAllSectionProperties(XElement body) => SectionBreaks.AllSectionProperties(body);

    private static int GetSectionIndex(CommandContext context, XElement sectPr) =>
        GetAllSectionProperties(context.Reader.GetBody(context.Structure)).IndexOf(sectPr) + 1;

    /// <summary>
    /// Returns the reference this section would inherit for <paramref name="type"/> if it had none of its own:
    /// the same-type reference of the nearest earlier section that has one.
    /// </summary>
    private static XElement? FindInheritedReference(CommandContext context, XElement sectPr, string kind, string type)
    {
        var sections = GetAllSectionProperties(context.Reader.GetBody(context.Structure));
        var index = sections.IndexOf(sectPr);
        for (var i = index - 1; i >= 0; i--)
        {
            var reference = FindReference(sections[i], kind, type);
            if (reference != null) return reference;
        }
        return null;
    }

    private static void ReleaseHeaderFooterIfUnused(string? rId, CommandContext context)
    {
        if (rId == null || context.Structure.Document.Descendants()
            .Attributes(Namespaces.R + "id").Any(a => a.Value == rId)) return;
        // Remove the document relationship too, otherwise a fresh load rediscovers the removed part.
        context.Writer.DeleteRelationshipIfUnused(context.Structure, "document", rId);
        if (!context.Structure.HeaderFooterParts.Remove(rId, out var part)) return;
        var partKey = $"{part.PartType}:{rId}";
        context.Structure.DirtyParts.Remove(partKey);
        // Images added to this part earlier in the batch are not saved either, unless another part
        // added in the same batch points at the same file.
        if (context.Structure.PendingRelationships.Remove(partKey, out var pending))
        {
            string MediaPath(string owner, string target) => PackagePaths.Resolve(context.Structure.GetPartPath(owner), target);
            var stillUsed = context.Structure.PendingRelationships
                .SelectMany(other => other.Value.Where(r => r.Type == Namespaces.RelationshipTypes.Image)
                    .Select(r => MediaPath(other.Key, r.Target)))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var relationship in pending.Where(r => r.Type == Namespaces.RelationshipTypes.Image))
            {
                var path = PackagePaths.Resolve(part.PartPath, relationship.Target);
                if (!stillUsed.Contains(path))
                    context.Structure.PendingImages.Remove(path);
            }
        }
        context.Structure.DeletedRelationships.Remove(partKey);
        context.Structure.PartRelationships.Remove(partKey);
        foreach (var element in part.Content.Descendants())
        {
            var id = element.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (id != null)
            {
                context.Structure.AllElements.Remove(id);
                context.Session.DeletedIds.Add(id);
            }
        }
    }

    private static void ValidateHeaderFooterType(string type)
    {
        if (type != "default" && type != "first" && type != "even")
        {
            throw new InvalidCommandException(
                $"Invalid header/footer type '{type}'. Valid types: default, first, even");
        }
    }

    private static string Capitalize(string kind) => char.ToUpperInvariant(kind[0]) + kind[1..];

    /// <summary>
    /// Gets the sectPr element for the specified section.
    /// If no section is specified, gets the final section's sectPr.
    /// </summary>
    private XElement GetSectionSectPr(CommandContext context, int? sectionIndex)
    {
        var body = context.Reader.GetBody(context.Structure);

        if (sectionIndex == null)
        {
            // Default: use final section (sectPr at body level)
            var sectPr = body.Element(Namespaces.W + "sectPr");
            if (sectPr == null)
            {
                sectPr = new XElement(Namespaces.W + "sectPr");
                body.Add(sectPr);
                _logger.LogDebug("Created final section sectPr");
            }
            return sectPr;
        }

        // Earlier commands in this batch may have inserted section breaks.
        var sections = GetAllSectionProperties(body);
        if (sectionIndex < 1 || sectionIndex > sections.Count)
        {
            throw new InvalidCommandException(
                $"Section {sectionIndex} not found. Document has {sections.Count} sections.");
        }
        return sections[sectionIndex.Value - 1];
    }

    private void EnableSpecialHeaderMode(string type, XElement sectPr, CommandContext context)
    {
        if (type == "first")
        {
            // Enable first page header/footer with titlePg element
            if (sectPr.Element(Namespaces.W + "titlePg") == null)
            {
                OoxmlOrder.Insert(sectPr, new XElement(Namespaces.W + "titlePg"), OoxmlOrder.SectionProperties);
                _logger.LogDebug("Enabled titlePg for first page header/footer");
            }
        }
        else if (type == "even")
        {
            // Enable even/odd headers in settings
            EnableEvenAndOddHeaders(context);
        }
    }

    private void DisableSpecialModeIfNeeded(string type, XElement sectPr, CommandContext context)
    {
        if (type == "first")
        {
            // Keep titlePg while the section still has (or inherits) a first-page header or footer
            var hasFirst = FindReference(sectPr, "header", "first") != null ||
                           FindReference(sectPr, "footer", "first") != null ||
                           FindInheritedReference(context, sectPr, "header", "first") != null ||
                           FindInheritedReference(context, sectPr, "footer", "first") != null;

            if (!hasFirst)
            {
                sectPr.Element(Namespaces.W + "titlePg")?.Remove();
                _logger.LogDebug("Disabled titlePg - no more first page header/footer");
            }
        }
        else if (type == "even")
        {
            DisableEvenAndOddHeadersIfNeeded(context);
        }
    }

    private void EnableEvenAndOddHeaders(CommandContext context)
    {
        var settings = context.Structure.Settings;
        if (settings == null)
        {
            // Create a minimal settings document
            settings = new XDocument(
                new XDeclaration("1.0", "UTF-8", "yes"),
                new XElement(Namespaces.W + "settings",
                    new XAttribute(XNamespace.Xmlns + "w", Namespaces.W)));
            context.Structure.Settings = settings;
        }

        var root = settings.Root!;
        if (root.Element(Namespaces.W + "evenAndOddHeaders") == null)
        {
            OoxmlOrder.Insert(root, new XElement(Namespaces.W + "evenAndOddHeaders"), OoxmlOrder.Settings);
            context.Writer.MarkDirty(context.Structure, "settings");
            _logger.LogDebug("Enabled evenAndOddHeaders in settings");
        }
    }

    private void DisableEvenAndOddHeadersIfNeeded(CommandContext context)
    {
        // Check all sections for even headers/footers
        var body = context.Reader.GetBody(context.Structure);
        var hasEvenHeaderOrFooter = body.Descendants(Namespaces.W + "headerReference")
            .Concat(body.Descendants(Namespaces.W + "footerReference"))
            .Any(r => r.Attribute(Namespaces.W + "type")?.Value == "even");

        if (!hasEvenHeaderOrFooter && context.Structure.Settings?.Root?.Element(Namespaces.W + "evenAndOddHeaders") is { } flag)
        {
            flag.Remove();
            context.Writer.MarkDirty(context.Structure, "settings");
            _logger.LogDebug("Disabled evenAndOddHeaders - no more even headers/footers");
        }
    }

    private void ClearHeaderFooterContent(XDocument partDoc, CommandContext context)
    {
        var root = partDoc.Root;
        if (root == null) return;
        var partUri = context.GetPartNameForElement(root);
        var relationshipIds = CollectRelationshipIds(root);

        // Clean up AllElements for any elements being removed to prevent ELEMENT_DETACHED errors
        var removedCount = 0;
        foreach (var element in root.Descendants().ToList())
        {
            var paraId = element.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (paraId != null)
            {
                context.Structure.AllElements.Remove(paraId);
                context.Session.DeletedIds.Add(paraId);
                removedCount++;
            }
        }

        if (removedCount > 0)
            _logger.LogDebug("[STAGE] HeaderFooterCommands.Clear: cleaned up {Count} element IDs from AllElements", removedCount);

        // Remove all content elements but keep the root
        root.Elements().Remove();
        foreach (var rId in relationshipIds)
        {
            context.Writer.DeleteRelationshipIfUnused(context.Structure, partUri, rId);
        }
    }

    private static HashSet<string> CollectRelationshipIds(XElement root)
    {
        return root.Descendants()
            .SelectMany(element => element.Attributes())
            .Where(attribute => attribute.Name.Namespace == Namespaces.R)
            .Select(attribute => attribute.Value)
            .ToHashSet(StringComparer.Ordinal);
    }

    private void AddContentToHeaderFooter(XDocument doc, object? content, CommandContext context, string partType, Command? parentCommand = null)
    {
        var root = doc.Root;
        if (root == null)
            throw new DocumentCorruptionException($"{partType} document has no root element");
        var partUri = context.GetPartNameForElement(root);

        if (content is System.Text.Json.JsonElement jsonElement)
        {
            if (jsonElement.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                // Array of commands (structured content)
                foreach (var item in jsonElement.EnumerateArray())
                {
                    AddContentElement(root, item, context, partUri);
                }
            }
            else if (jsonElement.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                // Simple text content - apply parent command formatting if available
                var text = jsonElement.GetString() ?? "";
                AddTextParagraph(root, text, context, parentCommand, partUri);
            }
            else if (jsonElement.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                // Single command
                AddContentElement(root, jsonElement, context, partUri);
            }
            else if (jsonElement.ValueKind is not (System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined))
            {
                // The part's existing content has already been cleared, so content that cannot be
                // used must fail the command rather than leave an empty header or footer behind.
                throw new InvalidCommandException(
                    $"set_{partType} content must be text, a content object, or an array of them, not {jsonElement.ValueKind.ToString().ToLowerInvariant()}",
                    ContentSuggestion);
            }
        }
        else if (content is string textContent)
        {
            AddTextParagraph(root, textContent, context, parentCommand, partUri);
        }

        // A header/footer must contain at least one block and, like Word, end with a paragraph
        // (covers no content, an empty content array, and content ending in a table).
        if (root.Elements().LastOrDefault()?.Name != Namespaces.W + "p")
        {
            var paraId = context.IdRegistry.GenerateParaId();
            var textId = context.IdRegistry.GenerateTextId();
            var paragraph = CreateEmptyParagraph(paraId, textId);
            root.Add(paragraph);
            context.Structure.AllElements[paraId] = (partUri, paragraph);
        }
    }

    private void AddContentElement(
        XElement root,
        System.Text.Json.JsonElement element,
        CommandContext context,
        string partUri)
    {
        if (element.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            Command command;
            try
            {
                command = Command.FromJson(element);
            }
            catch (System.Text.Json.JsonException ex)
            {
                throw new InvalidCommandException($"Invalid header/footer content: {ex.Message}");
            }
            var commandType = command.GetCommandType();

            switch (commandType)
            {
                case CommandType.AddParagraph:
                    AddTextParagraph(root, command.P ?? "", context, command, partUri);
                    break;

                case CommandType.AddHeading:
                    AddHeadingParagraph(root, command, context, partUri);
                    break;

                case CommandType.AddTable:
                    AddTableElement(root, command, context, partUri);
                    break;

                default:
                    if (commandType != CommandType.Unknown)
                        throw new InvalidCommandException(
                            $"Header/footer content supports p, h1-h6, and table, not {commandType}",
                            "Set the text first, find its paragraph ID with explore, then use commands such as add_image on that paragraph.");

                    // Try to extract text from various command properties
                    var text = command.P ?? GetTextAsString(command.Text) ?? GetTextAsString(command.Content) ?? "";
                    AddTextParagraph(root, text, context, command, partUri);
                    break;
            }
        }
        else if (element.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            AddTextParagraph(root, element.GetString() ?? "", context, partUri: partUri);
        }
        else
        {
            throw new InvalidCommandException(
                $"Header/footer content items must be text or a content object, not {element.ValueKind.ToString().ToLowerInvariant()}",
                ContentSuggestion);
        }
    }

    private const string ContentSuggestion =
        "Use text (\"Page {PAGE}\"), one object ({\"p\": \"text\"}, {\"h1\": \"text\"}, {\"table\": [[\"Left\", \"Right\"]]}), or an array of them. Nothing was changed.";

    private void AddTextParagraph(
        XElement root,
        string text,
        CommandContext context,
        Command? command = null,
        string partUri = "document")
    {
        var paraId = context.IdRegistry.GenerateParaId();
        var textId = context.IdRegistry.GenerateTextId();

        // Expand field codes in text (e.g., {PAGE}, {NUMPAGES})
        var paragraph = CreateParagraphWithContent(paraId, textId, text, command, context, partUri);
        root.Add(paragraph);

        // Register the new element under its real part key (e.g. "header:rId7")
        context.Structure.AllElements[paraId] = (partUri, paragraph);
    }

    private void AddHeadingParagraph(
        XElement root,
        Command command,
        CommandContext context,
        string partUri)
    {
        var paraId = context.IdRegistry.GenerateParaId();
        var textId = context.IdRegistry.GenerateTextId();
        var level = CommandHelpers.GetHeadingLevel(command);
        var text = command.H1 ?? command.H2 ?? command.H3 ?? command.H4 ??
                   command.H5 ?? command.H6 ?? "";

        var paragraph = CreateHeadingParagraph(paraId, textId, text, level, command, context, partUri);
        root.Add(paragraph);

        context.Structure.AllElements[paraId] = (partUri, paragraph);
    }

    private void AddTableElement(
        XElement root,
        Command command,
        CommandContext context,
        string partUri)
    {
        // Basic table support in headers/footers. A malformed table is rejected, as in the body:
        // skipping it would leave the header or footer cleared and report success.
        const string tableSuggestion = "Use a 2D array such as {\"table\": [[\"Left\", \"Right\"]]}. Nothing was changed.";
        if (command.Table is not System.Text.Json.JsonElement tableElement ||
            tableElement.ValueKind != System.Text.Json.JsonValueKind.Array)
            throw new InvalidCommandException("Header/footer table must be an array of rows", tableSuggestion);

        var rowsData = new List<List<System.Text.Json.JsonElement>>();
        foreach (var row in tableElement.EnumerateArray())
        {
            if (row.ValueKind != System.Text.Json.JsonValueKind.Array)
                throw new InvalidCommandException(
                    $"Header/footer table row {rowsData.Count} must be an array of cell values", tableSuggestion);
            rowsData.Add(row.EnumerateArray().ToList());
        }
        var columnCount = rowsData.Count == 0 ? 0 : rowsData.Max(row => row.Count);
        if (columnCount == 0)
            throw new InvalidCommandException("Header/footer tables must have at least one row and column");

        var table = new XElement(Namespaces.W + "tbl");

        // Minimal table properties and the grid every table requires
        table.Add(new XElement(Namespaces.W + "tblPr",
            new XElement(Namespaces.W + "tblW",
                new XAttribute(Namespaces.W + "w", "5000"),
                new XAttribute(Namespaces.W + "type", "pct"))));
        var columnWidth = 9360 / columnCount;
        table.Add(new XElement(Namespaces.W + "tblGrid",
            Enumerable.Range(0, columnCount).Select(_ =>
                new XElement(Namespaces.W + "gridCol", new XAttribute(Namespaces.W + "w", columnWidth)))));

        foreach (var rowData in rowsData)
        {
            table.Add(CreateTableRow(rowData, columnCount, context, partUri));
        }

        root.Add(table);
        foreach (var element in table.Descendants().Where(e => e.Name == Namespaces.W + "tr" || e.Name == Namespaces.W + "p"))
        {
            var id = element.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (id != null) context.Structure.AllElements[id] = (partUri, element);
        }
    }

    private XElement CreateTableRow(
        List<System.Text.Json.JsonElement> rowData,
        int columnCount,
        CommandContext context,
        string partUri)
    {
        var rowId = context.IdRegistry.GenerateParaId();
        var textId = context.IdRegistry.GenerateTextId();

        var row = new XElement(Namespaces.W + "tr",
            new XAttribute(Namespaces.W14 + "paraId", rowId),
            new XAttribute(Namespaces.W14 + "textId", textId));

        // Short rows are padded with empty cells so every row covers the whole grid
        for (var i = 0; i < columnCount; i++)
        {
            var cell = new XElement(Namespaces.W + "tc");

            // Cell properties
            cell.Add(new XElement(Namespaces.W + "tcPr"));

            // Cell content
            var cellText = i >= rowData.Count ? ""
                : rowData[i].ValueKind == System.Text.Json.JsonValueKind.String
                    ? rowData[i].GetString() ?? ""
                    : rowData[i].ToString();

            var paraId = context.IdRegistry.GenerateParaId();
            var paraTextId = context.IdRegistry.GenerateTextId();
            var paragraph = CreateParagraphWithContent(paraId, paraTextId, cellText, null, context, partUri);
            cell.Add(paragraph);

            row.Add(cell);
        }

        return row;
    }

    private static XElement CreateEmptyParagraph(string paraId, string textId)
    {
        return new XElement(Namespaces.W + "p",
            new XAttribute(Namespaces.W14 + "paraId", paraId),
            new XAttribute(Namespaces.W14 + "textId", textId));
    }

    private XElement CreateParagraphWithContent(
        string paraId,
        string textId,
        string text,
        Command? command,
        CommandContext? context = null,
        string partUri = "document")
    {
        var paragraph = new XElement(Namespaces.W + "p",
            new XAttribute(Namespaces.W14 + "paraId", paraId),
            new XAttribute(Namespaces.W14 + "textId", textId));

        // Add paragraph properties if specified
        if (command != null)
        {
            var pPr = CommandHelpers.BuildParagraphProperties(command, context?.Structure.Styles);
            if (pPr != null)
                paragraph.Add(pPr);
        }

        foreach (var run in MarkdownParser.Parse(text))
        {
            paragraph.Add(CommandHelpers.BuildInlineContent(run, command, context, partUri));
        }

        return paragraph;
    }

    private XElement CreateHeadingParagraph(
        string paraId,
        string textId,
        string text,
        int level,
        Command command,
        CommandContext context,
        string partUri)
    {
        var paragraph = new XElement(Namespaces.W + "p",
            new XAttribute(Namespaces.W14 + "paraId", paraId),
            new XAttribute(Namespaces.W14 + "textId", textId));

        var styleId = level switch
        {
            1 => "Heading1",
            2 => "Heading2",
            3 => "Heading3",
            4 => "Heading4",
            5 => "Heading5",
            6 => "Heading6",
            _ => "Heading1"
        };

        var pPr = CommandHelpers.BuildParagraphProperties(command, context.Structure.Styles, styleId);
        paragraph.Add(pPr);

        var runs = MarkdownParser.Parse(text);
        foreach (var run in runs)
        {
            paragraph.Add(CommandHelpers.BuildInlineContent(run, command, context, partUri));
        }

        return paragraph;
    }

    /// <summary>
    /// Extracts string from Text/Content, rejecting arrays with clear error.
    /// </summary>
    private static string? GetTextAsString(object? value)
    {
        if (value == null) return null;

        if (value is System.Text.Json.JsonElement jsonElement)
        {
            if (jsonElement.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                throw new InvalidCommandException(
                    "The 'text' or 'content' property must be a string, not an array. " +
                    "Use markdown formatting within the string (e.g., **bold**, *italic*).",
                    "Change \"text\": [...] to \"text\": \"your text with **markdown**\"");
            }
            return jsonElement.GetString();
        }
        return value.ToString();
    }

    #endregion
}
