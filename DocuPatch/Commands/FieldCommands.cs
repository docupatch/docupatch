using System.Text.RegularExpressions;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Commands;

/// <summary>
/// Handles field-related operations:
/// - Insert field codes (PAGE, NUMPAGES, DATE, TIME, etc.)
/// - Create bookmarks
/// - Create cross-references (REF fields)
/// - Create hyperlinks with proper relationships
/// 
/// Per REWRITE_PLAN.md Part 12:
/// - Fields consist of fldChar begin/separate/end markers with instrText
/// - REF fields point to bookmarks
/// - Hyperlinks are created with relationships, not dp:url markers
/// </summary>
public partial class FieldCommands : ICommandHandler
{
    private readonly ILogger<FieldCommands> _logger;

    /// <summary>
    /// Field types Word knows (Insert > Field). Any other first word must be a bookmark name, which Word
    /// treats as a REF to it; a formula field starts with '='.
    /// </summary>
    private static readonly HashSet<string> WordFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ADDRESSBLOCK", "ADVANCE", "ASK", "AUTHOR", "AUTONUM", "AUTONUMLGL", "AUTONUMOUT", "AUTOTEXT",
        "AUTOTEXTLIST", "BARCODE", "BIBLIOGRAPHY", "BIDIOUTLINE", "CITATION", "COMMENTS", "COMPARE",
        "CREATEDATE", "DATABASE", "DATE", "DISPLAYBARCODE", "DOCPROPERTY", "DOCVARIABLE", "EDITTIME", "EQ",
        "FILENAME", "FILESIZE", "FILLIN", "FORMCHECKBOX", "FORMDROPDOWN", "FORMTEXT", "GOTOBUTTON",
        "GREETINGLINE", "HYPERLINK", "IF", "INCLUDEPICTURE", "INCLUDETEXT", "INDEX", "INFO", "KEYWORDS",
        "LASTSAVEDBY", "LINK", "LISTNUM", "MACROBUTTON", "MERGEBARCODE", "MERGEFIELD", "MERGEREC", "MERGESEQ",
        "NEXT", "NEXTIF", "NOTEREF", "NUMCHARS", "NUMPAGES", "NUMWORDS", "PAGE", "PAGEREF", "PRINT",
        "PRINTDATE", "PRIVATE", "QUOTE", "RD", "REF", "REVNUM", "SAVEDATE", "SECTION", "SECTIONPAGES", "SEQ",
        "SET", "SKIPIF", "STYLEREF", "SUBJECT", "SYMBOL", "TA", "TC", "TEMPLATE", "TIME", "TITLE", "TOA", "TOC",
        "USERADDRESS", "USERINITIALS", "USERNAME", "XE", "DDE", "DDEAUTO", "IMPORT"
    };

    /// <summary>Fields whose first argument names a bookmark that must exist.</summary>
    private static readonly HashSet<string> BookmarkFields = new(StringComparer.OrdinalIgnoreCase) { "REF", "PAGEREF", "NOTEREF" };

    public FieldCommands(ILogger<FieldCommands> logger)
    {
        _logger = logger;
    }

    public void Execute(Command command, CommandContext context, CommandResult result)
    {
        var commandType = command.GetCommandType();

        switch (commandType)
        {
            case CommandType.AddBookmark:
                AddBookmark(command, context, result);
                break;
            case CommandType.DeleteBookmark:
                DeleteBookmark(command, context, result);
                break;
            case CommandType.AddHyperlink:
                AddHyperlink(command, context, result);
                break;
            case CommandType.EditHyperlink:
                EditHyperlink(command, context, result);
                break;
            case CommandType.DeleteHyperlink:
                DeleteHyperlinkCommand(command, context, result);
                break;
            case CommandType.AddMath:
                AddMath(command, context, result);
                break;
            case CommandType.AddField:
                AddField(command, context, result);
                break;
            case CommandType.AddToc:
                AddToc(command, context, result);
                break;
            case CommandType.AddSeq:
                AddSeq(command, context, result);
                break;
            case CommandType.UpdateFields:
                UpdateFields(command, context, result);
                break;
            default:
                throw new InvalidCommandException($"FieldCommands cannot handle: {commandType}");
        }
    }

    #region Field Code Creation

    /// <summary>
    /// Creates the runs of a complex field: begin, instruction, separate, cached result, end.
    /// </summary>
    public static IEnumerable<XElement> CreateFieldRuns(string fieldCode, string cachedResult)
    {
        yield return new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "fldChar", new XAttribute(Namespaces.W + "fldCharType", "begin")));
        yield return new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "instrText", new XAttribute(XNamespace.Xml + "space", "preserve"), $" {fieldCode} "));
        yield return new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "fldChar", new XAttribute(Namespaces.W + "fldCharType", "separate")));
        yield return new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), cachedResult));
        yield return new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "fldChar", new XAttribute(Namespaces.W + "fldCharType", "end")));
    }

    /// <summary>
    /// Gets a placeholder value for a field code.
    /// </summary>
    public static string GetFieldPlaceholder(string fieldCode, DateTime? created = null,
        System.Globalization.CultureInfo? culture = null)
    {
        // Date and time fields show the date as Word would: the \@ picture, or Word's default for the field.
        if (FieldDateFormatter.Format(fieldCode, DateTime.Now, created, culture) is { } date)
            return date;

        // Extract just the field name (remove switches like \@ "format")
        var fieldName = fieldCode.Split(' ', '\\')[0].ToUpperInvariant();

        return fieldName switch
        {
            "PAGE" => "1",
            "NUMPAGES" => "1",
            "AUTHOR" => "",
            "TITLE" => "",
            "SUBJECT" => "",
            "FILENAME" => "",
            "FILESIZE" => "0",
            "NUMWORDS" => "0",
            "NUMCHARS" => "0",
            _ => ""
        };
    }

    /// <summary>
    /// The result Word shows for a new field before it is updated. Word-authored files always carry the
    /// computed result, so it is computed where DocuPatch knows the value: a REF (or bare bookmark)
    /// field shows the bookmarked text, and AUTHOR, TITLE, and SUBJECT show the document properties.
    /// Other fields get a placeholder that Word replaces when fields update.
    /// </summary>
    private static string CachedResult(string fieldCode, CommandContext context)
    {
        var tokens = FieldTokens(fieldCode);
        var name = tokens[0].ToUpperInvariant();
        // Only the hyperlink switch and MERGEFORMAT leave the displayed text unchanged.
        var plain = tokens.Skip(1).Where(t => t.StartsWith('\\')).All(t => t is "\\h" or "\\*") &&
                    tokens.SkipWhile(t => t != "\\*").Skip(1).Take(1).All(t => t.Equals("MERGEFORMAT", StringComparison.OrdinalIgnoreCase));
        if (plain && (name == "REF" && tokens.Count > 1 || !WordFieldNames.Contains(name)) &&
            BookmarkText(context, name == "REF" ? tokens[1] : tokens[0]) is { } text)
            return text;
        if (plain && tokens.Count(t => !t.StartsWith('\\') && t != "MERGEFORMAT") == 1 &&
            context.Structure.CoreProperties?.Root is { } core)
        {
            XNamespace dc = "http://purl.org/dc/elements/1.1/";
            var property = name switch { "AUTHOR" => "creator", "TITLE" => "title", "SUBJECT" => "subject", _ => null };
            if (property != null)
                return core.Element(dc + property)?.Value ?? "";
        }
        return GetFieldPlaceholder(fieldCode, DocumentCreated(context), DocumentCulture(context));
    }

    /// <summary>The document's creation time (core property dcterms:created) in local time, or null.</summary>
    private static DateTime? DocumentCreated(CommandContext context)
    {
        XNamespace dcterms = "http://purl.org/dc/terms/";
        var value = context.Structure.CoreProperties?.Root?.Element(dcterms + "created")?.Value;
        return DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
            out var created)
            ? created.ToLocalTime()
            : null;
    }

    /// <summary>Month and day names follow the document's default language (docDefaults w:lang), as in Word.</summary>
    private static System.Globalization.CultureInfo DocumentCulture(CommandContext context) =>
        FieldDateFormatter.CultureFor(context.Structure.Styles?.Root?
            .Element(Namespaces.W + "docDefaults")?.Element(Namespaces.W + "rPrDefault")?
            .Element(Namespaces.W + "rPr")?.Element(Namespaces.W + "lang")?.Attribute(Namespaces.W + "val")?.Value);

    /// <summary>Text of a bookmark whose range lies within one paragraph, or null.</summary>
    private static string? BookmarkText(CommandContext context, string bookmarkName)
    {
        var start = context.Structure.Document.Descendants(Namespaces.W + "bookmarkStart")
            .FirstOrDefault(b => string.Equals(b.Attribute(Namespaces.W + "name")?.Value, bookmarkName, StringComparison.OrdinalIgnoreCase));
        var paragraph = start?.Ancestors(Namespaces.W + "p").FirstOrDefault();
        var id = start?.Attribute(Namespaces.W + "id")?.Value;
        var end = paragraph?.Descendants(Namespaces.W + "bookmarkEnd").FirstOrDefault(e => e.Attribute(Namespaces.W + "id")?.Value == id);
        if (start == null || end == null || !start.IsBefore(end))
            return null;
        return string.Concat(paragraph!.Descendants(Namespaces.W + "t")
            .Where(t => t.IsAfter(start) && t.IsBefore(end) && !t.Ancestors(Namespaces.W + "del").Any())
            .Select(t => t.Value));
    }

    /// <summary>Instruction tokens: quoted arguments stay whole (without quotes).</summary>
    private static List<string> FieldTokens(string fieldCode) =>
        Regex.Matches(fieldCode.Trim(), "\"[^\"]*\"|\\S+").Select(m => m.Value.Trim('"')).ToList();

    #endregion

    #region Bookmarks

    /// <summary>
    /// Adds a bookmark to wrap content in a paragraph.
    /// Bookmarks are used as targets for cross-references (REF fields).
    /// </summary>
    private void AddBookmark(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.AddBookmark!);
        var paragraph = context.GetTargetElement(targetId);
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;

        var bookmarkName = command.BookmarkName 
            ?? throw new InvalidCommandException("Bookmark name is required");

        // Validate bookmark name (Word rules: no spaces, specific chars only)
        if (!IsValidBookmarkName(bookmarkName))
        {
            throw new InvalidCommandException(
                $"Invalid bookmark name: '{bookmarkName}'",
                "Bookmark names must start with a letter and contain only letters, numbers, and underscores");
        }

        if (context.Structure.ContentParts().Any(part => part.Content.Descendants(Namespaces.W + "bookmarkStart")
                .Any(e => string.Equals(e.Attribute(Namespaces.W + "name")?.Value, bookmarkName, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidCommandException($"Bookmark '{bookmarkName}' already exists");

        // Generate bookmark ID
        var bookmarkId = context.IdRegistry.GenerateBookmarkId();

        // Add bookmarkStart at beginning of paragraph content
        var bookmarkStart = new XElement(Namespaces.W + "bookmarkStart",
            new XAttribute(Namespaces.W + "id", bookmarkId),
            new XAttribute(Namespaces.W + "name", bookmarkName));

        // Add bookmarkEnd at end of paragraph content
        var bookmarkEnd = new XElement(Namespaces.W + "bookmarkEnd",
            new XAttribute(Namespaces.W + "id", bookmarkId));

        // Insert markers - use Descendants to find runs even inside wrappers
        var firstRun = paragraph.Descendants(Namespaces.W + "r").FirstOrDefault();
        if (firstRun != null)
        {
            firstRun.AddBeforeSelf(bookmarkStart);
        }
        else
        {
            var pPr = paragraph.Element(Namespaces.W + "pPr");
            if (pPr != null)
                pPr.AddAfterSelf(bookmarkStart);
            else
                paragraph.AddFirst(bookmarkStart);
        }

        paragraph.Add(bookmarkEnd);

        context.Writer.MarkDirty(context.Structure, "document");

        result.CreatedId = $"bookmark-{bookmarkId}";
        result.Details = $"Added bookmark '{bookmarkName}' to {paraId}";
        _logger.LogInformation("Added bookmark '{Name}' (id={Id}) to {ParaId}", bookmarkName, bookmarkId, paraId);
    }

    /// <summary>
    /// Deletes a bookmark by name. Searches all document parts (main body, headers, footers).
    /// </summary>
    private void DeleteBookmark(Command command, CommandContext context, CommandResult result)
    {
        var bookmarkName = command.DeleteBookmark
            ?? throw new InvalidCommandException("Bookmark name is required");

        var matches = context.Structure.ContentParts()
            .SelectMany(part => part.Content.Descendants(Namespaces.W + "bookmarkStart")
                .Where(e => string.Equals(e.Attribute(Namespaces.W + "name")?.Value, bookmarkName, StringComparison.OrdinalIgnoreCase))
                .Select(e => (part.Part, part.Content, Start: e))).ToList();
        if (matches.Count != 1)
            throw new InvalidCommandException(matches.Count == 0
                ? $"Bookmark '{bookmarkName}' not found"
                : $"Bookmark '{bookmarkName}' is ambiguous: multiple ranges share the name");
        var (foundInPart, content, bookmarkStart) = matches[0];
        var bookmarkId = bookmarkStart.Attribute(Namespaces.W + "id")?.Value
            ?? throw new DocumentCorruptionException("Bookmark start is missing w:id");
        var ends = content.Descendants(Namespaces.W + "bookmarkEnd")
            .Where(e => e.Attribute(Namespaces.W + "id")?.Value == bookmarkId).ToList();
        if (ends.Count != 1)
            throw new InvalidCommandException($"Bookmark '{bookmarkName}' must have exactly one matching end in its part");
        bookmarkStart.Remove();
        ends[0].Remove();
        context.Writer.MarkDirty(context.Structure, foundInPart);

        result.DeletedId = $"bookmark-{bookmarkId}";
        result.Details = $"Deleted bookmark '{bookmarkName}'";
        _logger.LogInformation("Deleted bookmark '{Name}' from {Part}", bookmarkName, foundInPart);
    }

    /// <summary>
    /// Validates a bookmark name according to Word's rules.
    /// </summary>
    private static bool IsValidBookmarkName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 40)
            return false;

        // Must start with letter or underscore
        if (!char.IsLetter(name[0]) && name[0] != '_')
            return false;

        // Can only contain letters, numbers, underscores
        return name.All(c => char.IsLetterOrDigit(c) || c == '_');
    }

    #endregion

    #region Hyperlinks

    /// <summary>
    /// Adds a hyperlink to a paragraph with proper relationship.
    /// Per REWRITE_PLAN.md 6.1.2: Create relationship immediately, use rId directly.
    /// </summary>
    private void AddHyperlink(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.AddHyperlink!);
        var paragraph = context.GetTargetElement(targetId);
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;
        var partUri = context.GetPartNameForElement(paragraph);

        var bookmarkName = command.BookmarkName;
        var url = command.Url;

        ValidateLinkTarget(url, bookmarkName, context, required: true);

        var displayText = command.Text?.ToString() ?? url ?? bookmarkName!;
        RunBuilder.ValidateText(displayText, "Link text");
        if (displayText.Length == 0)
            throw new InvalidCommandException("Link text must not be empty", "Omit 'text' to show the URL or bookmark name.");

        XElement hyperlink;
        string resultId;

        if (bookmarkName != null)
        {
            // Internal hyperlink to bookmark - use w:anchor attribute
            hyperlink = new XElement(Namespaces.W + "hyperlink",
                new XAttribute(Namespaces.W + "anchor", bookmarkName));
            resultId = $"bookmark:{bookmarkName}";
        }
        else
        {
            // External hyperlink - create relationship and use r:id
            var rId = context.Writer.AddHyperlink(context.Structure, partUri, url!);
            hyperlink = new XElement(Namespaces.W + "hyperlink",
                new XAttribute(Namespaces.R + "id", rId));
            resultId = rId;
        }

        // Add run with hyperlink style; tabs and line breaks become w:tab / w:br as elsewhere.
        var run = new XElement(Namespaces.W + "r", HyperlinkRunProperties());
        RunBuilder.AddText(run, displayText);

        hyperlink.Add(run);

        // Add to paragraph
        CommandHelpers.PlaceInline(paragraph, command, hyperlink);

        context.Writer.MarkDirty(context.Structure, partUri);

        result.CreatedId = resultId;
        var linkTarget = bookmarkName != null ? $"bookmark '{bookmarkName}'" : url!;
        result.Details = $"Added hyperlink to {linkTarget} in {paraId}";
        _logger.LogInformation("Added hyperlink {ResultId} to {ParaId}", resultId, paraId);
    }

    /// <summary>
    /// Edits an existing hyperlink in a paragraph.
    /// Preserves surrounding paragraph content - only modifies the hyperlink itself.
    /// </summary>
    private void EditHyperlink(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.EditHyperlink!);
        var paragraph = context.GetTargetElement(targetId);
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;
        var partUri = context.GetPartNameForElement(paragraph);

        var hyperlinkIndex = command.HyperlinkIndex ?? 0;
        var hyperlinks = paragraph.Elements(Namespaces.W + "hyperlink").ToList();

        if (hyperlinks.Count == 0)
        {
            throw new InvalidCommandException(
                $"No hyperlinks found in paragraph '{paraId}'",
                "Use explore(view=\"links\") to see paragraphs with hyperlinks, or add_hyperlink to create one");
        }

        if (hyperlinkIndex < 0 || hyperlinkIndex >= hyperlinks.Count)
        {
            throw new InvalidCommandException(
                $"Hyperlink index {hyperlinkIndex} out of range. Paragraph has {hyperlinks.Count} hyperlink(s) (0-{hyperlinks.Count - 1})",
                hyperlinks.Count == 1 ? "Omit hyperlink_index to edit the only hyperlink" : $"Use hyperlink_index 0 to {hyperlinks.Count - 1}");
        }

        var hyperlink = hyperlinks[hyperlinkIndex];

        // Capture before state for diff
        var beforeText = GetHyperlinkText(hyperlink);
        var beforeTarget = GetHyperlinkTarget(hyperlink, context);
        result.Before = $"[{beforeText}]({beforeTarget})";
        result.ChangeType = Models.ChangeType.Modified;
        result.ElementType = "hyperlink";

        var newUrl = command.Url;
        var newBookmark = command.BookmarkName;
        var newText = command.Text?.ToString();
        RunBuilder.ValidateText(newText, "Link text");

        // At least one of url, bookmark_name, or text must be provided
        if (newUrl == null && newBookmark == null && newText == null)
        {
            throw new InvalidCommandException(
                "At least one of 'url', 'bookmark_name', or 'text' is required",
                "Provide 'url' to change the link target, 'text' to change display text, or both");
        }
        ValidateLinkTarget(newUrl, newBookmark, context, required: false);
        if (newText?.Length == 0)
            throw new InvalidCommandException("Link text must not be empty",
                "To remove the link but keep its text use delete_hyperlink; to remove both, edit the paragraph text.");

        // Update URL/bookmark if specified
        if (newUrl != null || newBookmark != null)
        {
            // Remove old relationship if it was an external link
            var oldRId = hyperlink.Attribute(Namespaces.R + "id")?.Value;
            // Clear old attributes
            hyperlink.Attribute(Namespaces.R + "id")?.Remove();
            hyperlink.Attribute(Namespaces.W + "anchor")?.Remove();

            if (newBookmark != null)
            {
                // Internal bookmark link
                hyperlink.SetAttributeValue(Namespaces.W + "anchor", newBookmark);
            }
            else if (newUrl != null)
            {
                // External link - create new relationship
                var newRId = context.Writer.AddHyperlink(context.Structure, partUri, newUrl);
                hyperlink.SetAttributeValue(Namespaces.R + "id", newRId);
            }

            if (oldRId != null)
            {
                context.Writer.DeleteRelationshipIfUnused(context.Structure, partUri, oldRId);
            }
        }

        // Update text if specified
        if (newText != null)
        {
            // The new text replaces all of the link's runs with one run in the first run's formatting;
            // tabs and line breaks become w:tab / w:br. Bookmarks and other markers in the link stay.
            var runs = hyperlink.Elements(Namespaces.W + "r").ToList();
            var properties = runs.FirstOrDefault()?.Element(Namespaces.W + "rPr") is { } first
                ? new XElement(first)
                : HyperlinkRunProperties();
            var run = new XElement(Namespaces.W + "r", properties);
            RunBuilder.AddText(run, newText);
            if (runs.Count > 0) runs[0].AddBeforeSelf(run);
            else hyperlink.Add(run);
            runs.Remove();
            if (hyperlink.Descendants(Namespaces.W + "r").Any(r => r != run))
                throw new InvalidCommandException(
                    "Part of this link's text is inside nested content (a content control, field, or tracked change), which 'text' cannot replace",
                    "Change the link text with {\"edit\": ID, \"find\": \"old\", \"replace_with\": \"new\"}.");
        }

        context.Writer.MarkDirty(context.Structure, partUri);

        // Capture after state for diff
        // Use the known new values directly instead of GetHyperlinkTarget to avoid
        // "unresolved" messages (new relationships are pending until save)
        var afterText = GetHyperlinkText(hyperlink);
        string afterTarget;
        if (newBookmark != null)
        {
            afterTarget = $"#{newBookmark}";
        }
        else if (newUrl != null)
        {
            afterTarget = newUrl;
        }
        else
        {
            // Only text changed, URL is unchanged
            afterTarget = beforeTarget;
        }
        result.After = $"[{afterText}]({afterTarget})";

        result.ModifiedId = paraId;
        result.Details = $"Edited hyperlink in {paraId}";
        _logger.LogInformation("Edited hyperlink in {ParaId}", paraId);
    }

    /// <summary>
    /// Deletes a hyperlink from a paragraph, preserving the link text as plain text.
    /// </summary>
    private void DeleteHyperlinkCommand(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.DeleteHyperlink!);
        var paragraph = context.GetTargetElement(targetId);
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;
        var partUri = context.GetPartNameForElement(paragraph);

        var hyperlinkIndex = command.HyperlinkIndex ?? 0;
        var hyperlinks = paragraph.Elements(Namespaces.W + "hyperlink").ToList();

        if (hyperlinks.Count == 0)
        {
            throw new InvalidCommandException(
                $"No hyperlinks found in paragraph '{paraId}'",
                "Use explore(view=\"links\") to see paragraphs with hyperlinks");
        }

        if (hyperlinkIndex < 0 || hyperlinkIndex >= hyperlinks.Count)
        {
            throw new InvalidCommandException(
                $"Hyperlink index {hyperlinkIndex} out of range. Paragraph has {hyperlinks.Count} hyperlink(s) (0-{hyperlinks.Count - 1})",
                hyperlinks.Count == 1 ? "Omit hyperlink_index to delete the only hyperlink" : $"Use hyperlink_index 0 to {hyperlinks.Count - 1}");
        }

        var hyperlink = hyperlinks[hyperlinkIndex];
        var linkText = GetHyperlinkText(hyperlink);
        var linkTarget = GetHyperlinkTarget(hyperlink, context);

        // Delete relationship if external
        var rId = hyperlink.Attribute(Namespaces.R + "id")?.Value;
        // Unwrap the link: everything inside it (runs, bookmarks, content controls, ...) moves to
        // the paragraph in place, and its runs lose the Hyperlink style.
        foreach (var properties in hyperlink.Descendants(Namespaces.W + "r").Select(r => r.Element(Namespaces.W + "rPr")).OfType<XElement>().ToList())
        {
            ParagraphTextEditor.RemoveHyperlinkStyle(properties);
            if (!properties.HasElements && !properties.HasAttributes) properties.Remove();
        }
        var content = hyperlink.Nodes().ToList();
        content.Remove();
        hyperlink.AddBeforeSelf(content);
        hyperlink.Remove();

        if (rId != null)
        {
            context.Writer.DeleteRelationshipIfUnused(context.Structure, partUri, rId);
        }

        context.Writer.MarkDirty(context.Structure, partUri);

        result.DeletedId = $"hyperlink:{paraId}[{hyperlinkIndex}]";
        result.Details = $"Deleted hyperlink [{linkText}]({linkTarget}) from {paraId}, preserved text";
        _logger.LogInformation("Deleted hyperlink from {ParaId}, preserved text '{Text}'", paraId, linkText);
    }

    /// <summary>
    /// Gets the display text of a hyperlink.
    /// </summary>
    private static string GetHyperlinkText(XElement hyperlink)
    {
        var text = string.Concat(hyperlink.Descendants(Namespaces.W + "t").Select(t => t.Value));
        return text.Length > 0 ? text : "(no text)";
    }

    private static XElement HyperlinkRunProperties() => new(Namespaces.W + "rPr",
        new XElement(Namespaces.W + "rStyle", new XAttribute(Namespaces.W + "val", "Hyperlink")));

    /// <summary>
    /// A link targets exactly one of a URL or a bookmark that exists in the document (Word resolves
    /// w:anchor against the main document's bookmarks). With <paramref name="required"/> false, neither may be given.
    /// </summary>
    private static void ValidateLinkTarget(string? url, string? bookmarkName, CommandContext context, bool required)
    {
        RunBuilder.ValidateText(url, "Link URL");
        RunBuilder.ValidateText(bookmarkName, "Bookmark name");
        if (url != null && bookmarkName != null)
            throw new InvalidCommandException("Give either 'url' or 'bookmark_name', not both",
                "Use 'url' for an external link or 'bookmark_name' for a link to a bookmark in this document.");
        if (required && url == null && bookmarkName == null)
            throw new InvalidCommandException(
                "Either 'url' or 'bookmark_name' is required for hyperlink",
                "Use 'url' for external links or 'bookmark_name' for internal document links");
        if (url != null && url.Trim().Length == 0)
            throw new InvalidCommandException("Link URL must not be empty");
        if (bookmarkName == null)
            return;
        var exists = context.Structure.Document.Descendants(Namespaces.W + "bookmarkStart")
            .Any(b => string.Equals(b.Attribute(Namespaces.W + "name")?.Value, bookmarkName, StringComparison.OrdinalIgnoreCase));
        if (!exists)
            throw new InvalidCommandException($"Bookmark '{bookmarkName}' not found in the document body",
                "Create it first with {\"add_bookmark\": ID, \"bookmark_name\": \"...\"} (it can be earlier in the same batch), " +
                "or use explore(view=\"targets\") to list bookmarks.");
    }

    /// <summary>
    /// Gets the target URL or bookmark of a hyperlink.
    /// </summary>
    private static string GetHyperlinkTarget(XElement hyperlink, CommandContext context)
    {
        // Check for external link via r:id
        var rId = hyperlink.Attribute(Namespaces.R + "id")?.Value;
        if (!string.IsNullOrEmpty(rId))
        {
            var rels = context.Structure.DocumentRelationships;
            if (rels != null)
            {
                var ns = XNamespace.Get("http://schemas.openxmlformats.org/package/2006/relationships");
                var rel = rels.Root?
                    .Elements(ns + "Relationship")
                    .FirstOrDefault(r => r.Attribute("Id")?.Value == rId);
                return rel?.Attribute("Target")?.Value ?? $"(unresolved: {rId})";
            }
            return $"(unresolved: {rId})";
        }

        // Check for internal bookmark anchor
        var anchor = hyperlink.Attribute(Namespaces.W + "anchor")?.Value;
        if (!string.IsNullOrEmpty(anchor))
        {
            return $"#{anchor}";
        }

        return "(unknown)";
    }

    #endregion

    #region Math Equations

    /// <summary>
    /// Adds an OMML (Office Math Markup Language) equation to a paragraph.
    /// 
    /// OMML can be inserted in two ways:
    /// 1. Inline math (m:oMath) - flows with text in a paragraph
    /// 2. Display math (m:oMathPara) - centered equation on its own line
    /// 
    /// The `omml` parameter must contain valid OMML XML. For inline math,
    /// provide the content that goes inside m:oMath. For display math,
    /// set math_paragraph=true and the content will be wrapped in m:oMathPara.
    /// 
    /// AI agents should generate OMML using the Office Math namespace (m:).
    /// Common elements:
    /// - m:r with m:t for text/variables
    /// - m:f for fractions (m:num, m:den)
    /// - m:rad for radicals (m:deg, m:e)
    /// - m:sSup/m:sSub for superscript/subscript
    /// - m:nary for summation, integral, etc.
    /// - m:d for delimiters (parentheses, brackets)
    /// - m:m for matrices
    /// </summary>
    private void AddMath(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.AddMath!);
        var paragraph = context.GetTargetElement(targetId);
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;

        var ommlContent = command.Omml
            ?? throw new InvalidCommandException(
                "OMML content is required for math equations",
                "Provide raw OMML XML in the 'omml' property");

        var mathElement = ParseOmmlContent(ommlContent, command.MathParagraph ?? false);
        OmmlValidator.Validate(mathElement);

        // Insert the math element into the paragraph
        CommandHelpers.PlaceInline(paragraph, command, mathElement);

        context.Writer.MarkDirty(context.Structure, context.GetPartNameForElement(paragraph));

        result.ModifiedId = paraId;
        result.Details = command.MathParagraph == true 
            ? $"Added display math equation to {paraId}" 
            : $"Added inline math equation to {paraId}";
        _logger.LogInformation("Added math equation to {ParaId}, display={IsDisplay}", 
            paraId, command.MathParagraph ?? false);
    }

    /// <summary>
    /// Parses an OMML fragment: one m:oMath or m:oMathPara, or math elements (wrapped in m:oMath).
    /// The m: and w: prefixes are predeclared, so fragments may omit the namespace declarations.
    /// </summary>
    private static XElement ParseOmmlContent(string ommlContent, bool isDisplayMath)
    {
        XElement wrapper;
        try
        {
            wrapper = XElement.Parse($"<omml xmlns:m=\"{Namespaces.M}\" xmlns:w=\"{Namespaces.W}\">{ommlContent}</omml>",
                LoadOptions.PreserveWhitespace);
        }
        catch (System.Xml.XmlException ex)
        {
            throw new InvalidCommandException(
                $"Invalid OMML XML: {ex.Message}",
                "Provide well-formed XML such as <m:oMath><m:r><m:t>x</m:t></m:r></m:oMath>; the m: and w: prefixes need no declaration.");
        }

        // Layout whitespace between elements is not content; spaces inside m:t are.
        wrapper.DescendantNodes().OfType<XText>()
            .Where(t => string.IsNullOrWhiteSpace(t.Value) && t.Parent?.Name != Namespaces.M + "t").ToList()
            .ForEach(t => t.Remove());
        if (wrapper.Nodes().OfType<XText>().Any())
            throw new InvalidCommandException("OMML content must be XML elements; text goes inside <m:r><m:t>...</m:t></m:r>");

        var roots = wrapper.Elements().ToList();
        if (roots.Count == 0)
            throw new InvalidCommandException("OMML content is empty", "Example: <m:oMath><m:r><m:t>x</m:t></m:r></m:oMath>");
        foreach (var root in roots)
            root.Remove();

        XElement math;
        if (roots.Count == 1 && roots[0].Name == Namespaces.M + "oMathPara")
            math = roots[0];
        else if (roots.Count == 1 && roots[0].Name == Namespaces.M + "oMath")
            math = roots[0];
        else if (roots.Any(r => r.Name == Namespaces.M + "oMath" || r.Name == Namespaces.M + "oMathPara"))
            throw new InvalidCommandException(
                "OMML content must be a single m:oMath or m:oMathPara, or the math elements of one equation",
                "Add each equation with its own add_math command, or put several m:oMath elements in one m:oMathPara with math_paragraph: true.");
        else
            math = new XElement(Namespaces.M + "oMath", roots);

        if (isDisplayMath)
            return math.Name == Namespaces.M + "oMathPara" ? math : new XElement(Namespaces.M + "oMathPara", math);

        // Inline math is a single m:oMath; a display paragraph with several equations cannot be inline.
        if (math.Name == Namespaces.M + "oMath")
            return math;
        var equations = math.Elements(Namespaces.M + "oMath").ToList();
        if (equations.Count != 1 || math.Elements().Any(e => e.Name != Namespaces.M + "oMath" && e.Name != Namespaces.M + "oMathParaPr"))
            throw new InvalidCommandException(
                $"This m:oMathPara holds {equations.Count} equations, which only display math can show",
                "Set \"math_paragraph\": true, or give a single m:oMath for inline math.");
        equations[0].Remove();
        return equations[0];
    }
    #endregion

    #region Generic Field Insertion

    /// <summary>
    /// Adds a generic field code to a paragraph.
    /// This allows insertion of any Word field code (DATE, TIME, AUTHOR, etc.)
    /// with custom formatting switches.
    /// </summary>
    private void AddField(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.AddField!);
        var paragraph = context.GetTargetElement(targetId);
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;

        var fieldCode = command.FieldCode
            ?? throw new InvalidCommandException(
                "Field code is required",
                "Provide the field instruction in 'field_code', e.g., \"DATE \\\\@ \\\"MMMM d, yyyy\\\"\"");
        RunBuilder.ValidateText(fieldCode, "Field code");
        ValidateFieldInstruction(fieldCode);
        ValidateFieldSyntax(fieldCode, context);
        fieldCode = fieldCode.Trim();

        // Create the field runs
        CommandHelpers.PlaceInline(paragraph, command, CreateFieldRuns(fieldCode, CachedResult(fieldCode, context)).ToArray());
        var tokens = FieldTokens(fieldCode);
        if (tokens[0].Equals("SEQ", StringComparison.OrdinalIgnoreCase))
            ReleaseRenumbered(SeqFieldNumbering.Renumber(paragraph, tokens[1]), context);

        context.Writer.MarkDirty(context.Structure, context.GetPartNameForElement(paragraph));

        result.ModifiedId = paraId;
        result.Details = $"Added field '{fieldCode}' to {paraId}";
        _logger.LogInformation("Added field '{FieldCode}' to {ParaId}", fieldCode, paraId);
    }

    /// <summary>
    /// Field types that execute commands or pull external content into the document when Word updates
    /// fields (DDE/DDEAUTO launch applications; INCLUDE*/LINK/IMPORT read local, UNC, or remote files;
    /// DATABASE queries external data sources through ODBC/OLE DB connection strings).
    /// </summary>
    private static readonly HashSet<string> BlockedFieldTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "DDE", "DDEAUTO", "INCLUDE", "INCLUDETEXT", "INCLUDEPICTURE", "LINK", "IMPORT", "DATABASE"
    };

    /// <summary>
    /// Rejects field instructions that could run commands or fetch external resources: the blocked field
    /// types (also when nested after '{'), and any UNC path, file: URI, or URL outside a HYPERLINK field.
    /// HYPERLINK targets must be http, https, or mailto. Ordinary fields (PAGE, NUMPAGES, DATE, REF, TOC,
    /// SEQ, IF, formulas, ...) are unaffected.
    /// </summary>
    internal static void ValidateFieldInstruction(string fieldCode)
    {
        var instruction = fieldCode.Trim().TrimStart('{').Trim();
        if (instruction.Length == 0)
            throw new InvalidCommandException("Field code is empty");

        var fieldTypes = Regex.Matches(fieldCode, @"(?:^|\{)\s*([A-Za-z]+)")
            .Select(m => m.Groups[1].Value).ToList();
        var blocked = fieldTypes.FirstOrDefault(BlockedFieldTypes.Contains);
        if (blocked != null)
            throw new InvalidCommandException(
                $"Field type {blocked.ToUpperInvariant()} is not allowed",
                "DDE, DDEAUTO, INCLUDETEXT, INCLUDEPICTURE, INCLUDE, LINK, and IMPORT fields can run programs or load external content.");

        // In field syntax a literal backslash is written "\\", so file paths (and UNC paths) contain two
        // consecutive backslashes; ordinary switches (\@, \*, \h, \o, ...) never do. "//host" is a UNC/URL form.
        var referencesPath = fieldCode.Contains(@"\\", StringComparison.Ordinal) ||
                             Regex.IsMatch(fieldCode, @"(?:^|[\s""'])//");
        var schemes = Regex.Matches(fieldCode, @"\b([A-Za-z][A-Za-z0-9+.\-]*):(?=//|\\\\)|\b(file|mailto):",
                RegexOptions.IgnoreCase)
            .Select(m => (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).ToLowerInvariant())
            .ToList();

        if (fieldTypes.Count > 0 && fieldTypes[0].Equals("HYPERLINK", StringComparison.OrdinalIgnoreCase))
        {
            if (referencesPath || schemes.Any(s => s is not ("http" or "https" or "mailto")))
                throw new InvalidCommandException(
                    "HYPERLINK fields may only target http, https, or mailto addresses (or a bookmark with \\l)",
                    "Use add_hyperlink for links; file and network (UNC) paths are not allowed.");
            return;
        }

        if (referencesPath || schemes.Count > 0)
            throw new InvalidCommandException(
                "Field instructions may not reference file paths, network (UNC) paths, file: URIs, or URLs",
                "Use add_hyperlink for web links; insert images with add_image.");
    }

    /// <summary>
    /// Rejects instructions Word would show as an error: braces (a nested field is a field inside the
    /// instruction, not literal "{...}" text, and field_code builds one field), an unknown field type
    /// that is not a bookmark name either, and a REF/PAGEREF/NOTEREF to a missing bookmark.
    /// </summary>
    private static void ValidateFieldSyntax(string fieldCode, CommandContext context)
    {
        if (fieldCode.IndexOfAny(['{', '}']) >= 0)
            throw new InvalidCommandException(
                "Field codes cannot contain braces; give the instruction without them, and nested fields are not supported",
                "Use \"field_code\": \"PAGE\", not \"{PAGE}\".");
        var tokens = FieldTokens(fieldCode);
        var name = tokens[0];
        if (name.StartsWith('='))
            return;
        bool BookmarkExists(string bookmark) => context.Structure.Document.Descendants(Namespaces.W + "bookmarkStart")
            .Any(b => string.Equals(b.Attribute(Namespaces.W + "name")?.Value, bookmark, StringComparison.OrdinalIgnoreCase));
        if (!WordFieldNames.Contains(name))
        {
            if (!BookmarkExists(name))
                throw new InvalidCommandException(
                    $"Unknown field type '{name}' (and no bookmark has that name)",
                    "Use a Word field name such as PAGE, NUMPAGES, DATE, REF, SEQ, or IF, or '=' for a formula.");
            return;
        }
        if (BookmarkFields.Contains(name) && (tokens.Count < 2 || tokens[1].StartsWith('\\') || !BookmarkExists(tokens[1])))
            throw new InvalidCommandException(
                tokens.Count < 2 || tokens[1].StartsWith('\\')
                    ? $"{name.ToUpperInvariant()} needs a bookmark name"
                    : $"Bookmark '{tokens[1]}' not found; Word would show \"Error! Bookmark not defined.\"",
                "Create it first with add_bookmark (it can be earlier in the same batch).");
        if (name.Equals("SEQ", StringComparison.OrdinalIgnoreCase))
        {
            ValidateSequenceName(tokens.Count > 1 && !tokens[1].StartsWith('\\') ? tokens[1] : null);
            // A second word is a bookmark (the number of the last SEQ before it).
            if (tokens.Count > 2 && !tokens[2].StartsWith('\\') && !BookmarkExists(tokens[2]))
                throw new InvalidCommandException(
                    $"Bookmark '{tokens[2]}' not found; Word would show \"Error! Bookmark not defined.\"",
                    "A sequence name is one word without spaces; a second word names a bookmark.");
        }
    }

    /// <summary>A SEQ identifier is one word like a bookmark name: a letter, then letters, digits, or underscores (40 at most).</summary>
    private static void ValidateSequenceName(string? name)
    {
        if (name == null || name.Length > 40 || !char.IsLetter(name[0]) || !name.All(c => char.IsLetterOrDigit(c) || c == '_'))
            throw new InvalidCommandException(
                $"Invalid sequence name '{name}'",
                "A sequence name starts with a letter and contains only letters, digits, and underscores (no spaces), at most 40 characters, e.g. \"Figure\" or \"Table\".");
    }

    #endregion

    #region Table of Contents

    /// <summary>
    /// Adds a Table of Contents field to the document.
    /// 
    /// The TOC is a field code that Word evaluates and populates.
    /// DocuPatch inserts the field structure with placeholder text;
    /// the user must update the field in Word (right-click > Update Field)
    /// to populate it with actual headings and page numbers.
    /// 
    /// Options:
    /// - levels: Heading levels to include, e.g., "1-3" (default: "1-3")
    /// - title: Optional heading before the TOC
    /// </summary>
    private void AddToc(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.AddToc!);
        var levels = command.TocLevels ?? "1-3";
        var levelMatch = System.Text.RegularExpressions.Regex.Match(levels, @"^([1-9])-([1-9])$");
        if (!levelMatch.Success || levelMatch.Groups[1].Value[0] > levelMatch.Groups[2].Value[0])
            throw new InvalidCommandException(
                $"Invalid toc_levels '{levels}'",
                "Use a heading level range such as \"1-3\" (levels 1-9, first not greater than last)");
        var title = command.TocTitle;
        var levelRange = Regex.Match(levels, @"^([1-9])-([1-9])$");
        if (!levelRange.Success || levelRange.Groups[1].Value[0] > levelRange.Groups[2].Value[0])
            throw new InvalidCommandException($"Invalid toc_levels '{levels}'",
                "Use a heading level range from 1 to 9 such as \"1-3\" (lowest level first).");
        RunBuilder.ValidateText(title, "TOC title");
        if (title != null && title.Trim().Length == 0)
            throw new InvalidCommandException("toc_title must not be empty", "Omit toc_title for a table of contents without a title.");

        // Determine insertion position
        XElement? insertAfter = null;
        XElement? insertBefore = null;
        XElement body = context.Structure.Document.Descendants(Namespaces.W + "body").First();

        if (targetId.Equals("first", StringComparison.OrdinalIgnoreCase))
        {
            // Insert at document start (after sectPr if present at start, or as first element)
            insertBefore = body.Elements().FirstOrDefault(e => e.Name == Namespaces.W + "p" || e.Name == Namespaces.W + "tbl");
        }
        else if (targetId.Equals("last", StringComparison.OrdinalIgnoreCase))
        {
            // Insert at end (before final sectPr, or after the last block when there is none)
            var lastSectPr = body.Elements(Namespaces.W + "sectPr").LastOrDefault();
            insertBefore = lastSectPr;
            insertAfter = lastSectPr == null ? body.Elements().LastOrDefault() : null;
        }
        else
        {
            // Insert after specified paragraph
            var targetPara = context.GetTargetElement(targetId);
            // Use helper to escape SDT containers
            insertAfter = CommandHelpers.GetInsertionAnchor(targetPara);
        }

        var createdIds = new List<string>();
        var createdParagraphs = new List<XElement>();

        // Add title paragraph if specified
        if (!string.IsNullOrEmpty(title))
        {
            var titlePara = CreateTocTitleParagraph(title, context);
            var titleId = titlePara.Attribute(Namespaces.W14 + "paraId")?.Value;
            createdParagraphs.Add(titlePara);
            
            if (insertAfter != null)
            {
                insertAfter.AddAfterSelf(titlePara);
            }
            else if (insertBefore != null)
            {
                insertBefore.AddBeforeSelf(titlePara);
            }
            else
            {
                body.AddFirst(titlePara);
            }
            // The TOC field always follows its title
            insertAfter = titlePara;
            insertBefore = null;

            if (titleId != null) createdIds.Add(titleId);
        }

        // Create the TOC field paragraph
        var tocPara = CreateTocParagraph(levels, context);
        var tocId = tocPara.Attribute(Namespaces.W14 + "paraId")?.Value;

        if (insertAfter != null)
        {
            insertAfter.AddAfterSelf(tocPara);
        }
        else if (insertBefore != null)
        {
            insertBefore.AddBeforeSelf(tocPara);
        }
        else
        {
            body.AddFirst(tocPara);
        }

        if (tocId != null) createdIds.Add(tocId);

        // Register the new paragraphs so later commands (and PREV) in the same batch can target them
        foreach (var created in createdParagraphs.Append(tocPara))
        {
            var id = created.Attribute(Namespaces.W14 + "paraId")!.Value;
            context.Structure.AllElements[id] = (context.GetPartNameForElement(created), created);
        }

        context.Writer.MarkDirty(context.Structure, "document");

        result.CreatedId = tocId;
        result.Details = $"Added Table of Contents (levels {levels}). Update field in Word to populate.";
        _logger.LogInformation("Added TOC with levels {Levels}, created IDs: {Ids}", levels, string.Join(", ", createdIds));
    }

    /// <summary>
    /// Creates a TOC title paragraph (e.g., "Contents" or "Table of Contents").
    /// </summary>
    private XElement CreateTocTitleParagraph(string title, CommandContext context)
    {
        var paraId = context.IdRegistry.GenerateParaId();

        // The title is ordinary paragraph text: Markdown, tab markers, and line breaks apply as in "p".
        var paragraph = new XElement(Namespaces.W + "p",
            new XAttribute(Namespaces.W14 + "paraId", paraId),
            new XAttribute(Namespaces.W14 + "textId", context.IdRegistry.GenerateTextId()),
            new XElement(Namespaces.W + "pPr",
                new XElement(Namespaces.W + "pStyle",
                    new XAttribute(Namespaces.W + "val", "TOCHeading"))),
            Parsing.MarkdownParser.Parse(title).SelectMany(run => CommandHelpers.BuildInlineContent(run, null, context)));

        return paragraph;
    }

    /// <summary>
    /// Creates the TOC field paragraph with proper field codes.
    /// </summary>
    private XElement CreateTocParagraph(string levels, CommandContext context)
    {
        var paraId = context.IdRegistry.GenerateParaId();

        // TOC field code: TOC \o "1-3" \h \z \u
        // \o = outline levels
        // \h = hyperlinks
        // \z = hide tab leaders and page numbers in Web view
        // \u = use applied paragraph outline level
        var fieldInstruction = $" TOC \\o \"{levels}\" \\h \\z \\u ";

        var paragraph = new XElement(Namespaces.W + "p",
            new XAttribute(Namespaces.W14 + "paraId", paraId),
            new XAttribute(Namespaces.W14 + "textId", context.IdRegistry.GenerateTextId()));

        // Add TOC style
        paragraph.Add(new XElement(Namespaces.W + "pPr",
            new XElement(Namespaces.W + "pStyle",
                new XAttribute(Namespaces.W + "val", "TOC1"))));

        // Field begin
        paragraph.Add(new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "fldChar",
                new XAttribute(Namespaces.W + "fldCharType", "begin"))));

        // Field instruction
        paragraph.Add(new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "instrText",
                new XAttribute(XNamespace.Xml + "space", "preserve"),
                fieldInstruction)));

        // Field separate
        paragraph.Add(new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "fldChar",
                new XAttribute(Namespaces.W + "fldCharType", "separate"))));

        // Placeholder text
        paragraph.Add(new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "t", "Update this field to show table of contents.")));

        // Field end
        paragraph.Add(new XElement(Namespaces.W + "r",
            new XElement(Namespaces.W + "fldChar",
                new XAttribute(Namespaces.W + "fldCharType", "end"))));

        return paragraph;
    }

    #endregion

    #region Sequence Fields

    /// <summary>
    /// Adds a SEQ (sequence) field for auto-numbering figures, tables, etc.
    /// 
    /// SEQ fields increment automatically and are commonly used for:
    /// - Figure 1, Figure 2, Figure 3...
    /// - Table 1, Table 2, Table 3...
    /// - Equation (1), Equation (2)...
    /// 
    /// The seq_name identifies the sequence - all SEQ fields with the same
    /// name share the same counter.
    /// </summary>
    private void AddSeq(Command command, CommandContext context, CommandResult result)
    {
        var targetId = context.ResolveTargetId(command.AddSeq!);
        var paragraph = context.GetTargetElement(targetId);
        var paraId = paragraph.Attribute(Namespaces.W14 + "paraId")?.Value ?? targetId;

        var seqName = command.SeqName
            ?? throw new InvalidCommandException(
                "Sequence name is required",
                "Provide the sequence identifier in 'seq_name', e.g., \"Figure\" or \"Table\"");

        // Optional label text before the number
        var labelText = command.Text?.ToString();
        ValidateSequenceName(seqName);
        RunBuilder.ValidateText(labelText, "Label text");

        var content = new List<XElement>();

        // Add label text if provided (e.g., "Figure ")
        if (!string.IsNullOrEmpty(labelText))
        {
            var label = new XElement(Namespaces.W + "r");
            RunBuilder.AddText(label, labelText);
            content.Add(label);
        }

        // Create SEQ field runs; the cached number is the one Word shows after updating fields, and
        // later fields of the same sequence are renumbered.
        content.AddRange(CreateFieldRuns($"SEQ {seqName}", "1"));
        CommandHelpers.PlaceInline(paragraph, command, content.ToArray());
        ReleaseRenumbered(SeqFieldNumbering.Renumber(paragraph, seqName), context);

        context.Writer.MarkDirty(context.Structure, context.GetPartNameForElement(paragraph));

        result.ModifiedId = paraId;
        result.Details = $"Added SEQ field '{seqName}' to {paraId}";
        _logger.LogInformation("Added SEQ field '{SeqName}' to {ParaId}", seqName, paraId);
    }

    /// <summary>Renumbered SEQ results in other paragraphs are an intended side effect, not collateral damage.</summary>
    internal static void ReleaseRenumbered(IEnumerable<XElement> paragraphs, CommandContext context)
    {
        foreach (var paragraph in paragraphs)
        {
            context.ReleaseFromSafetyCheck(paragraph);
            context.Writer.MarkDirty(context.Structure, context.GetPartNameForElement(paragraph));
        }
    }

    #endregion
}
