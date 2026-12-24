using System.IO.Compression;
using System.Xml.Linq;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Engine;

/// <summary>
/// Loads and parses DOCX files into DocumentStructure.
/// Uses raw ZIP and XDocument for maximum control.
/// </summary>
public class DocumentReader
{
    private static readonly HashSet<XName> RevisionElementNames = new()
    {
        Namespaces.W + "ins",
        Namespaces.W + "del",
        Namespaces.W + "moveFrom",
        Namespaces.W + "moveTo",
        Namespaces.W + "conflictIns",
        Namespaces.W + "conflictDel",
        Namespaces.W + "pPrChange",
        Namespaces.W + "rPrChange",
        Namespaces.W + "sectPrChange",
        Namespaces.W + "tblPrChange",
        Namespaces.W + "tblGridChange",
        Namespaces.W + "trPrChange",
        Namespaces.W + "tcPrChange",
        Namespaces.W + "numberingChange",
        Namespaces.W + "cellIns",
        Namespaces.W + "cellDel",
        Namespaces.W + "cellMerge",
        Namespaces.W + "customXmlInsRangeStart",
        Namespaces.W + "customXmlInsRangeEnd",
        Namespaces.W + "customXmlDelRangeStart",
        Namespaces.W + "customXmlDelRangeEnd",
        Namespaces.W + "customXmlMoveFromRangeStart",
        Namespaces.W + "customXmlMoveFromRangeEnd",
        Namespaces.W + "customXmlMoveToRangeStart",
        Namespaces.W + "customXmlMoveToRangeEnd"
    };

    private static readonly HashSet<XName> ExcludedCurrentViewContainers = new()
    {
        Namespaces.W + "del",
        Namespaces.W + "moveFrom",
        Namespaces.W + "conflictDel"
    };

    private static readonly HashSet<XName> IncludedCurrentViewContainers = new()
    {
        Namespaces.W + "ins",
        Namespaces.W + "moveTo",
        Namespaces.W + "conflictIns"
    };

    private readonly ILogger<DocumentReader> _logger;
    private readonly DocumentCache _cache;
    private readonly IdRegistry _idRegistry;

    public DocumentReader(
        ILogger<DocumentReader> logger,
        DocumentCache cache,
        IdRegistry idRegistry)
    {
        _logger = logger;
        _cache = cache;
        _idRegistry = idRegistry;
    }

    /// <summary>
    /// Loads a document, using cache if available.
    /// </summary>
    public DocumentStructure Load(string path, DocumentAccessMode accessMode = DocumentAccessMode.Editable)
    {
        var fullPath = Path.GetFullPath(path);

        // Check cache first
        var cached = _cache.Get(fullPath);
        if (cached != null)
        {
            // Rebuild ID registry from cached doc (includes all relationships)
            _idRegistry.BuildFromDocument(
                cached.Document,
                cached.HeaderFooterParts,
                cached.Comments,
                cached.Footnotes,
                cached.Endnotes,
                cached.Numbering,
                cached.DocumentRelationships,
                cached.PartRelationships,
                fullPath);
            
            _logger.LogDebug("[STAGE] DocumentReader.CacheHit: rebuilt IdRegistry from cache");
            ValidateAccess(cached, accessMode);
            ValidateUniqueIds(cached, accessMode);
            ValidateParaIdRange(cached, accessMode);
            return cached;
        }

        _logger.LogInformation("[STAGE] DocumentReader.Load: path={Path}", fullPath);

        if (!File.Exists(fullPath))
            throw new DocumentNotFoundException(fullPath);

        DocumentStructure structure;
        try
        {
            structure = LoadFromDisk(fullPath);
        }
        catch (InvalidDataException ex)
        {
            _logger.LogError(ex, "[STAGE] DocumentReader.Load: not a ZIP package: {Path}", fullPath);
            throw new DocuPatchException(
                $"File is not a valid Word document (not a DOCX ZIP package): {fullPath}",
                "DOCUMENT_CORRUPTION", ex,
                "Check that the path points to a .docx/.dotx/.docm/.dotm file. If Word can open it, re-save it there as a Word Document (.docx) and retry.");
        }
        catch (DocuPatchException ex) when (ex.ErrorCode == "DOCUMENT_CORRUPTION")
        {
            _logger.LogError(ex, "[STAGE] DocumentReader.Load: corrupt package {Path}", fullPath);
            throw;
        }

        // Cache the result
        _logger.LogDebug("[STAGE] DocumentReader.Cache: caching document");
        _cache.Set(fullPath, structure);

        _logger.LogInformation("[STAGE] DocumentReader.Complete: {ElementCount} elements, {SectionCount} sections",
            structure.AllElements.Count, structure.Sections.Count);

        ValidateAccess(structure, accessMode);
        ValidateUniqueIds(structure, accessMode);
        ValidateParaIdRange(structure, accessMode);
        return structure;
    }

    private const string StrictWordprocessingNamespace = "http://purl.oclc.org/ooxml/wordprocessingml/main";

    /// <summary>
    /// Rejects main document parts DocuPatch cannot interpret: ISO Strict Open XML (a different
    /// namespace for every element), or a part without the w:document/w:body skeleton.
    /// </summary>
    private static void ValidateMainDocument(XDocument document, string path)
    {
        var root = document.Root;
        if (root?.Name.NamespaceName == StrictWordprocessingNamespace)
        {
            throw new UnsupportedDocumentException(
                $"Document '{path}' is saved as Strict Open XML, which DocuPatch does not support.",
                "UNSUPPORTED_FORMAT",
                "Open it in Word and use Save As > Word Document (*.docx) (not \"Strict Open XML Document\"), then retry.");
        }

        if (root?.Name != Namespaces.W + "document" || root.Element(Namespaces.W + "body") == null)
        {
            throw new DocumentCorruptionException(
                $"The main document part of '{path}' has no w:document/w:body content (root element: {root?.Name.ToString() ?? "none"})");
        }
    }

    /// <summary>Reads the main part's content type from [Content_Types].xml (null when undeclared).</summary>
    private static string? ReadMainContentType(ZipArchive archive, string mainPart)
    {
        var entry = archive.GetEntry("[Content_Types].xml");
        if (entry == null) return null;
        var types = LoadXml(entry);
        XNamespace ns = "http://schemas.openxmlformats.org/package/2006/content-types";
        return types.Root?.Elements(ns + "Override")
            .FirstOrDefault(o => PackagePaths.SamePartName(o.Attribute("PartName")?.Value ?? "", mainPart))?
            .Attribute("ContentType")?.Value;
    }

    private DocumentStructure LoadFromDisk(string fullPath)
    {
        var structure = new DocumentStructure
        {
            FilePath = fullPath,
            LastModified = File.GetLastWriteTimeUtc(fullPath)
        };

        _logger.LogDebug("[STAGE] DocumentReader.OpenArchive: opening ZIP");
        using var stream = File.OpenRead(fullPath);
        structure.SourceVersion = FileVersion.FromStream(stream);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        PackageXml.RequireWithinLimits(archive);

        // Load main document
        _logger.LogDebug("[STAGE] DocumentReader.LoadMainDoc: loading the main document part");
        var mainPart = PackageXml.FindMainPart(archive)
            ?? throw new DocumentCorruptionException($"Package has no main document part in its word folder (usually word/document.xml): {fullPath}");
        structure.PartPaths["document"] = mainPart;
        var documentEntry = PackageXml.FindEntry(archive, mainPart)!;

        structure.Document = LoadXml(documentEntry);
        ValidateMainDocument(structure.Document, fullPath);
        structure.MainContentType = ReadMainContentType(archive, mainPart);

        // Load relationships to find parts
        _logger.LogDebug("[STAGE] DocumentReader.LoadRelationships: loading _rels");
        var relsEntry = PackageXml.FindEntry(archive, PackagePaths.Relationships(mainPart));
        var relationships = relsEntry != null ? LoadXml(relsEntry) : null;
        
        // Store relationships for later lookups (e.g., hyperlink URLs)
        structure.DocumentRelationships = relationships;

        if (relationships != null)
        {
            _logger.LogDebug("[STAGE] DocumentReader.LoadParts: loading headers/footers/etc");
            LoadRelatedParts(archive, relationships, structure);
        }

        // Load document properties (docProps)
        _logger.LogDebug("[STAGE] DocumentReader.LoadDocProps: loading metadata");
        LoadDocumentProperties(archive, structure);

        // Detect revisions before projecting the parsed structure into the current/final view.
        _logger.LogDebug("[STAGE] DocumentReader.DetectRevisions: checking Track Changes state");
        DetectRevisionState(structure);
        if (structure.HasTrackedRevisions)
        {
            ProjectCurrentRevisionView(structure);
        }

        // Verify all addressable elements in the projected view have Word IDs.
        _logger.LogDebug("[STAGE] DocumentReader.ValidateFormat: checking w14:paraId");
        ValidateModernFormat(structure.Document, fullPath, mainPart);
        ValidateRelatedPartIds(structure, fullPath);

        // Build global element lookup
        _logger.LogDebug("[STAGE] DocumentReader.BuildLookup: indexing elements");
        BuildElementLookup(structure);

        // Parse sections and associate headers/footers
        _logger.LogDebug("[STAGE] DocumentReader.ParseSections: building section model");
        ParseSections(structure);

        // Build ID registry with all relationships included
        // This collects all ID types including rIds from .rels files
        _logger.LogDebug("[STAGE] DocumentReader.BuildRegistry: collecting IDs");
        _idRegistry.BuildFromDocument(
            structure.Document,
            structure.HeaderFooterParts,
            structure.Comments,
            structure.Footnotes,
            structure.Endnotes,
            structure.Numbering,
            structure.DocumentRelationships,
            structure.PartRelationships,
            fullPath);

        return structure;
    }

    /// <summary>
    /// Repeated w14:paraId values make edit targets ambiguous (an edit could hit the wrong element
    /// and the shadowed copy would escape fingerprinting). Explore still works; edits require repair.
    /// </summary>
    private static void ValidateUniqueIds(DocumentStructure structure, DocumentAccessMode accessMode)
    {
        if (accessMode == DocumentAccessMode.ReadOnly || structure.DuplicateParaIds.Count == 0)
        {
            return;
        }

        var examples = string.Join(", ", structure.DuplicateParaIds.OrderBy(id => id, StringComparer.Ordinal).Take(5));
        throw new UnsupportedDocumentException(
            $"Document '{structure.FilePath}' has {structure.DuplicateParaIds.Count} w14:paraId value(s) used by more than " +
            $"one paragraph or row (e.g. {examples}), so edit targets would be ambiguous. " +
            "Run DocuPatch repair before editing it.",
            "DUPLICATE_PARA_IDS",
            "Run edit with the single command {\"repair_missing_ids\":true} to assign fresh IDs to the repeated copies, " +
            "then explore again and retry.");
    }

    /// <summary>
    /// Creates a copy of the document from template for editing.
    /// </summary>
    public DocumentStructure CreateFromTemplate(string templatePath, string outputPath)
    {
        var fullTemplatePath = Path.GetFullPath(templatePath);
        var fullOutputPath = Path.GetFullPath(outputPath);

        if (!File.Exists(fullTemplatePath))
            throw new DocumentNotFoundException(fullTemplatePath);

        // Reject invalid or read-only templates, or an unusable destination, before creating a file.
        var template = Load(fullTemplatePath);
        FileVersion.RequireUsableDestination(fullOutputPath);
        PackageKind.RequireCompatibleOutput(template.MainContentType, fullOutputPath);

        // Copy template to output location. Do not overwrite existing files;
        // callers must choose a new path before creating from template.
        File.Copy(fullTemplatePath, fullOutputPath, overwrite: false);
        // File.Copy carries attributes over; the new document must not inherit a read-only template's flag.
        var copiedAttributes = File.GetAttributes(fullOutputPath);
        if (copiedAttributes.HasFlag(FileAttributes.ReadOnly))
            File.SetAttributes(fullOutputPath, copiedAttributes & ~FileAttributes.ReadOnly);

        _logger.LogInformation("Created document from template: {Template} -> {Output}",
            fullTemplatePath, fullOutputPath);

        DocumentStructure structure;
        try
        {
            structure = Load(fullOutputPath);
        }
        catch
        {
            // Never strand the copy this method just created.
            _cache.Invalidate(fullOutputPath);
            try { File.Delete(fullOutputPath); }
            catch (Exception cleanupError)
            {
                _logger.LogWarning(cleanupError, "Failed to remove template copy {Path}", fullOutputPath);
            }
            throw;
        }

        ResetNewDocumentProperties(structure);

        // Detect blank template placeholder: if body has exactly one empty paragraph, mark it for replacement
        var body = GetBody(structure);
        var contentElements = body.Elements()
            .Where(e => e.Name == Namespaces.W + "p" || e.Name == Namespaces.W + "tbl" || e.Name == Namespaces.W + "sdt")
            .ToList();

        if (contentElements.Count == 1 && contentElements[0].Name == Namespaces.W + "p")
        {
            var para = contentElements[0];
            if (IsEmptyPlaceholderParagraph(para))
            {
                var placeholderId = para.Attribute(Namespaces.W14 + "paraId")?.Value;
                if (placeholderId != null)
                {
                    structure.TemplatePlaceholderId = placeholderId;
                    _logger.LogDebug("[STAGE] DocumentReader.DetectedPlaceholder: {Id}", placeholderId);
                }
            }
        }

        return structure;
    }

    /// <summary>
    /// A document created from a template is new, as when Word creates one: its revision restarts (the
    /// first save makes it 1), its creation and modification times are now, and the template author's
    /// identity (creator, last modified by, last printed) and editing time are not carried into it.
    /// DocuPatch does not know the user's Office name, so those identity fields are left empty rather
    /// than invented.
    /// </summary>
    private static void ResetNewDocumentProperties(DocumentStructure structure)
    {
        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        var cp = CorePropertyStamp.Cp;
        var dcterms = CorePropertyStamp.DcTerms;

        if (structure.CoreProperties?.Root is { } core)
        {
            core.Elements(dc + "creator").Remove();
            core.Elements(cp + "lastModifiedBy").Remove();
            core.Elements(cp + "lastPrinted").Remove();

            // The save stamp (DocumentWriter) counts this up to 1 when the new document is written.
            var now = DateTime.UtcNow;
            CorePropertyStamp.SetValue(core, cp + "revision", "0");
            CorePropertyStamp.SetDate(core, dcterms + "created", now);
            CorePropertyStamp.SetDate(core, dcterms + "modified", now);
            structure.DirtyParts.Add("core");
        }

        XNamespace ep = "http://schemas.openxmlformats.org/officeDocument/2006/extended-properties";
        if (structure.AppProperties?.Root?.Element(ep + "TotalTime") is { } totalTime && totalTime.Value != "0")
        {
            totalTime.Value = "0";
            structure.DirtyParts.Add("app");
        }
    }

    /// <summary>
    /// True when a paragraph carries no user-visible or structural content: only paragraph
    /// properties (without a section break) and runs that hold nothing but run properties and
    /// whitespace text. A textless logo, field, bookmark, or later text run is still content.
    /// Used both to detect a blank template's placeholder and, at removal time, to confirm the
    /// placeholder is still empty.
    /// </summary>
    public static bool IsEmptyPlaceholderParagraph(XElement paragraph)
    {
        if (paragraph.Name != Namespaces.W + "p")
            return false;

        return paragraph.Elements().All(e =>
            (e.Name == Namespaces.W + "pPr" && e.Element(Namespaces.W + "sectPr") == null) ||
            (e.Name == Namespaces.W + "r" && e.Elements().All(child => child.Name == Namespaces.W + "rPr" ||
                (child.Name == Namespaces.W + "t" && string.IsNullOrWhiteSpace(child.Value)))));
    }

    /// <summary>
    /// Rebuilds section ElementIds and AllElements lookup after editing.
    /// Must be called before caching the post-edit structure, otherwise
    /// newly inserted elements won't appear in section-filtered views.
    /// </summary>
    public void RebuildAfterEdit(DocumentStructure structure)
    {
        _logger.LogDebug("[STAGE] DocumentReader.RebuildAfterEdit: rebuilding sections and element lookup");

        // Clear and rebuild AllElements from all parts
        structure.AllElements.Clear();
        BuildElementLookup(structure);

        // Clear and rebuild sections (preserves section breaks, rebuilds ElementIds)
        structure.Sections.Clear();
        ParseSections(structure);

        _logger.LogDebug("[STAGE] DocumentReader.RebuildAfterEdit: {ElementCount} elements, {SectionCount} sections",
            structure.AllElements.Count, structure.Sections.Count);
    }

    private void ValidateModernFormat(XDocument document, string path, string partName)
    {
        var missingIdElement = document.Descendants()
            .FirstOrDefault(element =>
                (element.Name == Namespaces.W + "p" || element.Name == Namespaces.W + "tr") &&
                element.Attribute(Namespaces.W14 + "paraId") == null);

        if (missingIdElement != null)
        {
            throw new UnsupportedDocumentException(
                $"Document '{path}' has one or more paragraphs or rows without w14:paraId attributes " +
                $"in {partName}. " +
                "Run DocuPatch repair before exploring or editing it.",
                "MISSING_PARA_IDS",
                "Run edit with the single command {\"repair_missing_ids\":true}, then retry.");
        }
    }

    /// <summary>
    /// A w14:paraId outside Word's range (00000000, 80000000-FFFFFFFF, or not 8 hex digits) is replaced
    /// by Word when it next saves, so it is not a stable edit target. Explore still works; edits require
    /// repair, which replaces such IDs like missing ones.
    /// </summary>
    private static void ValidateParaIdRange(DocumentStructure structure, DocumentAccessMode accessMode)
    {
        if (accessMode == DocumentAccessMode.ReadOnly)
            return;

        foreach (var (part, content) in structure.ContentParts())
        {
            var invalid = content.Descendants()
                .Where(element => element.Name == Namespaces.W + "p" || element.Name == Namespaces.W + "tr")
                .Select(element => element.Attribute(Namespaces.W14 + "paraId")?.Value)
                .FirstOrDefault(id => id != null && !WordIdGenerator.IsValidParaId(id));
            if (invalid == null)
                continue;

            throw new UnsupportedDocumentException(
                $"Document '{structure.FilePath}' has paragraph or row IDs that Word does not accept " +
                $"(e.g. w14:paraId=\"{invalid}\" in {structure.GetPartPath(part)}; valid IDs are 8 hex digits " +
                "from 00000001 to 7FFFFFFF), so edits to them would not be stable. Run DocuPatch repair before editing it.",
                "INVALID_PARA_IDS",
                "Run edit with the single command {\"repair_missing_ids\":true} to replace them, then explore again and retry.");
        }
    }

    private void ValidateRelatedPartIds(DocumentStructure structure, string path)
    {
        foreach (var part in structure.HeaderFooterParts.Values)
        {
            ValidateModernFormat(part.Content, path, part.PartPath);
        }

        if (structure.Comments != null)
        {
            ValidateModernFormat(structure.Comments, path, "word/comments.xml");
        }

        if (structure.Footnotes != null)
        {
            ValidateModernFormat(structure.Footnotes, path, "word/footnotes.xml");
        }

        if (structure.Endnotes != null)
        {
            ValidateModernFormat(structure.Endnotes, path, "word/endnotes.xml");
        }
    }

    /// <summary>
    /// Rejects writes to a source whose revision state requires read-only handling.
    /// This lightweight preflight is used by repair, which must run before normal ID validation.
    /// </summary>
    public void EnsureEditableSource(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new DocumentNotFoundException(fullPath);
        }

        var cached = _cache.Get(fullPath);
        if (cached != null)
        {
            ValidateAccess(cached, DocumentAccessMode.Editable);
            return;
        }

        try
        {
            using var stream = File.OpenRead(fullPath);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            PackageXml.RequireWithinLimits(archive);

            var inspection = new DocumentStructure { FilePath = fullPath };
            foreach (var entry in archive.Entries.Where(IsRevisionRelevantPart))
            {
                var document = LoadXml(entry);
                if (entry.FullName.Equals("word/settings.xml", StringComparison.OrdinalIgnoreCase))
                {
                    inspection.TrackChangesEnabled = IsTrackChangesEnabled(document);
                }

                CollectRevisionKinds(document, inspection.TrackedRevisionKinds);
            }

            ValidateAccess(inspection, DocumentAccessMode.Editable);
        }
        catch (DocuPatchException)
        {
            throw;
        }
        catch (InvalidDataException ex)
        {
            throw new DocumentCorruptionException("Document is not a valid DOCX ZIP package", ex);
        }
        catch (System.Xml.XmlException ex)
        {
            throw new DocumentCorruptionException("Document contains invalid XML", ex);
        }
    }

    private static bool IsRevisionRelevantPart(ZipArchiveEntry entry)
    {
        return entry.FullName.StartsWith("word/", StringComparison.OrdinalIgnoreCase) &&
               entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase);
    }

    private static void DetectRevisionState(DocumentStructure structure)
    {
        structure.TrackChangesEnabled = IsTrackChangesEnabled(structure.Settings);
        structure.TrackedRevisionKinds.Clear();

        foreach (var document in EnumerateContentDocuments(structure))
        {
            CollectRevisionKinds(document, structure.TrackedRevisionKinds);
        }
    }

    private static bool IsTrackChangesEnabled(XDocument? settings)
    {
        var trackRevisions = settings?
            .Descendants(Namespaces.W + "trackRevisions")
            .FirstOrDefault();
        if (trackRevisions == null)
        {
            return false;
        }

        var value = trackRevisions.Attribute(Namespaces.W + "val")?.Value;
        return value == null || !value.Equals("false", StringComparison.OrdinalIgnoreCase) &&
               value != "0" &&
               !value.Equals("off", StringComparison.OrdinalIgnoreCase) &&
               !value.Equals("no", StringComparison.OrdinalIgnoreCase);
    }

    private static void CollectRevisionKinds(XDocument document, ISet<string> kinds)
    {
        foreach (var element in document.Descendants().Where(element => RevisionElementNames.Contains(element.Name)))
        {
            kinds.Add(element.Name.LocalName);
        }
    }

    private static IEnumerable<XDocument> EnumerateContentDocuments(DocumentStructure structure)
    {
        yield return structure.Document;

        foreach (var part in structure.HeaderFooterParts.Values)
        {
            yield return part.Content;
        }

        if (structure.Comments != null) yield return structure.Comments;
        if (structure.Footnotes != null) yield return structure.Footnotes;
        if (structure.Endnotes != null) yield return structure.Endnotes;
        if (structure.Numbering != null) yield return structure.Numbering;
        if (structure.Styles != null) yield return structure.Styles;
    }

    private static void ProjectCurrentRevisionView(DocumentStructure structure)
    {
        foreach (var document in EnumerateContentDocuments(structure))
        {
            // Structural revision marks live inside property elements, so they must be applied
            // ("accept all") before the generic pass below strips them as metadata.
            ApplyStructuralDeletions(document);

            foreach (var excluded in document.Descendants()
                         .Where(element => ExcludedCurrentViewContainers.Contains(element.Name))
                         .ToList())
            {
                excluded.Remove();
            }

            foreach (var included in document.Descendants()
                         .Where(element => IncludedCurrentViewContainers.Contains(element.Name))
                         .Reverse()
                         .ToList())
            {
                included.ReplaceWith(included.Nodes().ToList());
            }

            // Property-change elements contain the previous value. Current values live on
            // their parent properties, so the historical payload must not reach the views.
            foreach (var metadata in document.Descendants()
                         .Where(element => RevisionElementNames.Contains(element.Name))
                         .ToList())
            {
                metadata.Remove();
            }
        }
    }

    /// <summary>
    /// Applies tracked deletions that are recorded as property markers rather than containers:
    /// deleted rows (w:trPr/w:del), deleted cells (w:tcPr/w:cellDel), and deleted or moved-away
    /// paragraph marks (w:pPr/w:rPr/w:del or w:moveFrom). A paragraph whose mark is deleted joins the
    /// following paragraph: its content is prepended there and the following paragraph keeps its own
    /// properties, as when Word accepts the deletion.
    /// </summary>
    private static void ApplyStructuralDeletions(XDocument document)
    {
        var w = Namespaces.W;

        var affectedTables = new HashSet<XElement>();
        foreach (var row in document.Descendants(w + "tr")
                     .Where(row => row.Element(w + "trPr")?.Element(w + "del") != null)
                     .ToList())
        {
            if (row.Ancestors(w + "tbl").FirstOrDefault() is { } owner) affectedTables.Add(owner);

            // A row-level content control or custom XML wrapper that holds only this row goes with it.
            var removable = row;
            while (removable.Parent is { } parent)
            {
                if (parent.Name == w + "sdtContent" && parent.Parent?.Name == w + "sdt" && parent.Elements().Count() == 1)
                    removable = parent.Parent;
                else if (parent.Name == w + "customXml" && parent.Elements().Count(e => e.Name != w + "customXmlPr") == 1)
                    removable = parent;
                else
                    break;
            }
            removable.Remove();
        }

        // A table whose rows were all deleted is deleted with them.
        foreach (var table in affectedTables.Where(table => table.Parent != null && !table.Descendants(w + "tr").Any()))
        {
            table.Remove();
        }

        foreach (var cell in document.Descendants(w + "tc")
                     .Where(cell => cell.Element(w + "tcPr")?.Element(w + "cellDel") != null)
                     .ToList())
        {
            cell.Remove();
        }

        foreach (var paragraph in document.Descendants(w + "p")
                     .Where(HasDeletedMark)
                     .ToList())
        {
            var pPr = paragraph.Element(w + "pPr");
            // The next block-level sibling (range markers such as bookmarks are skipped). Only an
            // immediately following paragraph can absorb the content; a table or a wrapper (content
            // control, custom XML, markup-compatibility block) stops the merge so text stays in order.
            var next = paragraph.ElementsAfterSelf().FirstOrDefault(IsBlockLevel);
            if (pPr?.Element(w + "sectPr") != null || next?.Name != w + "p")
            {
                // Word keeps a section break or a mark that cannot join a following paragraph.
                continue;
            }

            var content = paragraph.Nodes()
                .Where(node => node is not XElement element || element.Name != w + "pPr")
                .ToList();
            foreach (var node in content) node.Remove();

            var nextPPr = next.Element(w + "pPr");
            if (nextPPr != null) nextPPr.AddAfterSelf(content);
            else next.AddFirst(content);
            paragraph.Remove();
        }

        static bool IsBlockLevel(XElement element) =>
            element.Name == Namespaces.W + "p" || element.Name == Namespaces.W + "tbl" ||
            element.Name == Namespaces.W + "sdt" || element.Name == Namespaces.W + "customXml" ||
            element.Name == Namespaces.W + "altChunk" || element.Name == Namespaces.W + "sectPr" ||
            element.Name == Namespaces.W + "ins" || element.Name == Namespaces.W + "del" ||
            element.Name == Namespaces.W + "moveTo" || element.Name == Namespaces.W + "moveFrom" ||
            element.Name == Namespaces.Mc + "AlternateContent";

        static bool HasDeletedMark(XElement paragraph)
        {
            var markProperties = paragraph.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "rPr");
            return markProperties?.Element(Namespaces.W + "del") != null ||
                   markProperties?.Element(Namespaces.W + "moveFrom") != null;
        }
    }

    private static void ValidateAccess(DocumentStructure structure, DocumentAccessMode accessMode)
    {
        if (accessMode == DocumentAccessMode.ReadOnly)
        {
            return;
        }

        if (structure.HasTrackedRevisions)
        {
            throw new UnsupportedDocumentException(
                $"Document '{structure.FilePath}' contains tracked revisions and is available only in read-only mode.",
                "TRACKED_CHANGES_PRESENT",
                "Use explore to inspect the current/final view, or accept/reject all changes in Word before editing.");
        }

        if (structure.TrackChangesEnabled)
        {
            throw new UnsupportedDocumentException(
                $"Document '{structure.FilePath}' has Track Changes enabled and is available only in read-only mode.",
                "TRACK_CHANGES_ENABLED",
                "Use explore to inspect it, or disable Track Changes in Word before editing.");
        }
    }

    private void LoadRelatedParts(ZipArchive archive, XDocument relationships, DocumentStructure structure)
    {
        var ns = XNamespace.Get("http://schemas.openxmlformats.org/package/2006/relationships");

        // NOTE: rId registration is now handled centrally by BuildFromDocument
        // which processes DocumentRelationships and PartRelationships together

        // OPC allows several relationships to target one header/footer part; they share one loaded copy
        // so its paragraphs are one set of elements (not duplicates of each other).
        var headerFooterContent = new Dictionary<string, XDocument>(StringComparer.OrdinalIgnoreCase);
        XDocument LoadHeaderFooter(string path, ZipArchiveEntry entry)
        {
            if (!headerFooterContent.TryGetValue(path, out var content))
                headerFooterContent[path] = content = LoadXml(entry);
            return content;
        }

        foreach (var rel in relationships.Descendants(ns + "Relationship"))
        {
            var type = rel.Attribute("Type")?.Value;
            var target = rel.Attribute("Target")?.Value;
            var rId = rel.Attribute("Id")?.Value;

            if (type == null || target == null || rId == null) continue;

            // Normalize target path
            if (rel.Attribute("TargetMode")?.Value == "External") continue;
            var partPath = PackagePaths.Resolve(structure.GetPartPath("document"), target);

            var entry = PackageXml.FindEntry(archive, partPath);
            if (entry == null) continue;
            partPath = entry.FullName; // The name as stored, so a save replaces this entry.

            var partKey = type switch
            {
                Namespaces.RelationshipTypes.Comments => "comments",
                Namespaces.RelationshipTypes.Footnotes => "footnotes",
                Namespaces.RelationshipTypes.Endnotes => "endnotes",
                Namespaces.RelationshipTypes.Numbering => "numbering",
                Namespaces.RelationshipTypes.Styles => "styles",
                Namespaces.RelationshipTypes.Settings => "settings",
                Namespaces.RelationshipTypes.Theme => "theme",
                _ => null
            };
            if (partKey != null)
            {
                structure.PartPaths[partKey] = partPath;
                LoadPartRelationships(archive, partPath, partKey, structure);
            }

            switch (type)
            {
                case Namespaces.RelationshipTypes.Header:
                    var headerDoc = LoadHeaderFooter(partPath, entry);
                    structure.HeaderFooterParts[rId] = new HeaderFooterPart
                    {
                        RId = rId,
                        PartPath = partPath,
                        Content = headerDoc,
                        PartType = "header"
                    };
                    // Load header's .rels file if it exists (for images, hyperlinks in headers)
                    LoadPartRelationships(archive, partPath, $"header:{rId}", structure);
                    break;

                case Namespaces.RelationshipTypes.Footer:
                    var footerDoc = LoadHeaderFooter(partPath, entry);
                    structure.HeaderFooterParts[rId] = new HeaderFooterPart
                    {
                        RId = rId,
                        PartPath = partPath,
                        Content = footerDoc,
                        PartType = "footer"
                    };
                    // Load footer's .rels file if it exists (for images, hyperlinks in footers)
                    LoadPartRelationships(archive, partPath, $"footer:{rId}", structure);
                    break;

                case Namespaces.RelationshipTypes.Comments:
                    structure.Comments = LoadXml(entry);
                    break;

                case Namespaces.RelationshipTypes.CommentsExtended:
                case Namespaces.RelationshipTypes.CommentsIds:
                case Namespaces.RelationshipTypes.CommentsExtensible:
                    var metadataKey = Namespaces.RelationshipTypes.CommentMetadataKey(type);
                    structure.CommentMetadata[metadataKey] = LoadXml(entry);
                    structure.PartPaths[metadataKey] = partPath;
                    break;

                case Namespaces.RelationshipTypes.Footnotes:
                    structure.Footnotes = LoadXml(entry);
                    break;

                case Namespaces.RelationshipTypes.Endnotes:
                    structure.Endnotes = LoadXml(entry);
                    break;

                case Namespaces.RelationshipTypes.Numbering:
                    structure.Numbering = LoadXml(entry);
                    break;

                case Namespaces.RelationshipTypes.Styles:
                    structure.Styles = LoadXml(entry);
                    break;

                case Namespaces.RelationshipTypes.Settings:
                    structure.Settings = LoadXml(entry);
                    break;

                case Namespaces.RelationshipTypes.Theme:
                    structure.Theme = LoadXml(entry);
                    break;
            }
        }
    }

    /// <summary>
    /// Loads the .rels file for a specific part (header, footer, etc.) if it exists.
    /// This is needed to track existing rIds for images/hyperlinks in those parts.
    /// </summary>
    private void LoadPartRelationships(ZipArchive archive, string partPath, string partUri, DocumentStructure structure)
    {
        // Compute .rels path: word/header1.xml -> word/_rels/header1.xml.rels
        var relsPath = PackagePaths.Relationships(partPath);
        structure.PartPaths[partUri] = partPath;
        
        var relsEntry = PackageXml.FindEntry(archive, relsPath);
        if (relsEntry != null)
        {
            var rels = LoadXml(relsEntry);
            structure.PartRelationships[partUri] = rels;
            _logger.LogDebug("[STAGE] DocumentReader.LoadPartRels: {Path} for {PartUri}", relsPath, partUri);
        }
        else
            structure.PartRelationships[partUri] = new XDocument(new XElement(
                XNamespace.Get("http://schemas.openxmlformats.org/package/2006/relationships") + "Relationships"));
    }

    /// <summary>
    /// Loads document properties from docProps folder.
    /// </summary>
    private void LoadDocumentProperties(ZipArchive archive, DocumentStructure structure)
    {
        // Core properties (title, author, subject, keywords)
        var coreEntry = PackageXml.FindEntry(archive, structure.PartPaths["core"] = PackageXml.CorePropertiesPart(archive));
        if (coreEntry != null)
        {
            structure.CoreProperties = LoadXml(coreEntry);
            _logger.LogDebug("[STAGE] DocumentReader.LoadedCore: {Path}", coreEntry.FullName);
        }

        // App properties (company, template, etc.)
        var appEntry = PackageXml.FindEntry(archive, structure.PartPaths["app"] = PackageXml.AppPropertiesPart(archive));
        if (appEntry != null)
        {
            structure.AppProperties = LoadXml(appEntry);
            _logger.LogDebug("[STAGE] DocumentReader.LoadedApp: {Path}", appEntry.FullName);
        }
    }

    /// <summary>
    /// Parses document sections and builds the section model with header/footer associations.
    /// </summary>
    private void ParseSections(DocumentStructure structure)
    {
        foreach (var part in structure.HeaderFooterParts.Values)
            part.UsedBySections.Clear();
        var body = GetBody(structure);

        // Section breaks follow Word: sectPr in block-level body paragraphs (also inside block-level
        // content controls and custom XML), then the body's final sectPr (SectionBreaks).
        var breakParagraphs = SectionBreaks.BreakParagraphs(body).ToList();
        var sectionBreaks = breakParagraphs
            .Select(paragraph => (ParaId: paragraph.Attribute(Namespaces.W14 + "paraId")?.Value,
                SectPr: paragraph.Element(Namespaces.W + "pPr")!.Element(Namespaces.W + "sectPr")!))
            .ToList();

        // Final section's sectPr is direct child of body
        var finalSectPr = body.Element(Namespaces.W + "sectPr");
        if (finalSectPr == null)
        {
            // Create a default sectPr if none exists
            finalSectPr = CreateDefaultSectPr();
            _logger.LogDebug("[STAGE] DocumentReader.ParseSections: created default sectPr");
        }
        sectionBreaks.Add((null, finalSectPr));

        _logger.LogDebug("[STAGE] DocumentReader.ParseSections: found {Count} sections", sectionBreaks.Count);

        var sections = sectionBreaks.Select((entry, index) => new WordSection
        {
            Index = index + 1,
            EndParagraphId = entry.ParaId,
            SectPr = entry.SectPr
        }).ToList();

        // Element IDs (paragraphs and rows, including cell, text-box, and content-control content) in
        // document order. A section-ending paragraph and everything inside it belong to the section it ends.
        var current = 0;
        XElement? pendingBreak = null;
        foreach (var element in AddressableDescendants(body))
        {
            if (pendingBreak != null && !element.Ancestors().Contains(pendingBreak))
            {
                current = Math.Min(current + 1, sections.Count - 1);
                pendingBreak = null;
            }

            if (element.Name != Namespaces.W + "p" && element.Name != Namespaces.W + "tr") continue;
            var paraId = element.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (paraId != null) sections[current].ElementIds.Add(paraId);
            if (current < breakParagraphs.Count && element == breakParagraphs[current]) pendingBreak = element;
        }

        foreach (var section in sections)
        {
            ParseSectionProperties(section, section.SectPr);
            ParseHeaderFooterRefs(section, section.SectPr, structure);
            structure.Sections.Add(section);

            _logger.LogDebug("[STAGE] DocumentReader.ParseSections: section {Index}: {ElementCount} elements, {HeaderCount} headers, {FooterCount} footers",
                section.Index, section.ElementIds.Count, section.HeaderRefs.Count, section.FooterRefs.Count);
        }

        // Log header/footer usage summary
        foreach (var part in structure.HeaderFooterParts.Values)
        {
            if (part.UsedBySections.Count > 0)
            {
                _logger.LogDebug("[STAGE] DocumentReader.ParseSections: {RId} ({Type}) used by sections: {Sections}",
                    part.RId, part.PartType, string.Join(", ", part.UsedBySections.Select(kv => $"{kv.Key}({kv.Value})")));
            }
        }
    }

    /// <summary>
    /// Parses section properties from sectPr element.
    /// </summary>
    private void ParseSectionProperties(WordSection section, XElement sectPr)
    {
        // Break type (for non-final sections)
        var typeEl = sectPr.Element(Namespaces.W + "type");
        section.BreakType = typeEl?.Attribute(Namespaces.W + "val")?.Value;

        // Page size
        var pgSz = sectPr.Element(Namespaces.W + "pgSz");
        if (pgSz != null)
        {
            if (int.TryParse(pgSz.Attribute(Namespaces.W + "w")?.Value, out var w))
                section.PageWidth = w;
            if (int.TryParse(pgSz.Attribute(Namespaces.W + "h")?.Value, out var h))
                section.PageHeight = h;

            var orient = pgSz.Attribute(Namespaces.W + "orient")?.Value;
            section.Orientation = orient == "landscape" ? "landscape" : "portrait";
        }

        // Margins
        var pgMar = sectPr.Element(Namespaces.W + "pgMar");
        if (pgMar != null)
        {
            if (int.TryParse(pgMar.Attribute(Namespaces.W + "top")?.Value, out var top))
                section.Margins.Top = top;
            if (int.TryParse(pgMar.Attribute(Namespaces.W + "bottom")?.Value, out var bottom))
                section.Margins.Bottom = bottom;
            if (int.TryParse(pgMar.Attribute(Namespaces.W + "left")?.Value, out var left))
                section.Margins.Left = left;
            if (int.TryParse(pgMar.Attribute(Namespaces.W + "right")?.Value, out var right))
                section.Margins.Right = right;
            if (int.TryParse(pgMar.Attribute(Namespaces.W + "header")?.Value, out var header))
                section.Margins.Header = header;
            if (int.TryParse(pgMar.Attribute(Namespaces.W + "footer")?.Value, out var footer))
                section.Margins.Footer = footer;
            if (int.TryParse(pgMar.Attribute(Namespaces.W + "gutter")?.Value, out var gutter))
                section.Margins.Gutter = gutter;
        }

        // Columns
        var cols = sectPr.Element(Namespaces.W + "cols");
        if (cols != null && int.TryParse(cols.Attribute(Namespaces.W + "num")?.Value, out var colNum))
        {
            section.Columns = colNum;
        }

        // Title page (different first page header/footer)
        // w:titlePg is an on/off property: <w:titlePg w:val="0"/> turns it off.
        section.HasTitlePage = sectPr.Element(Namespaces.W + "titlePg") is { } titlePg &&
                               StyleDefaults.IsOn(titlePg.Attribute(Namespaces.W + "val")?.Value);
    }

    /// <summary>
    /// Parses header and footer references from sectPr and updates HeaderFooterParts metadata.
    /// A section without a reference of some type inherits ("Link to Previous") the previous
    /// section's effective part of that type; inherited parts Word displays for the section are
    /// recorded on the part so views can show them as shared.
    /// </summary>
    private void ParseHeaderFooterRefs(WordSection section, XElement sectPr, DocumentStructure structure)
    {
        // Sections are parsed in order and appended after this call, so the last one is the previous section.
        var previous = structure.Sections.LastOrDefault();
        if (previous == null)
        {
            foreach (var part in structure.HeaderFooterParts.Values)
                part.InheritedBySections.Clear();
        }

        var evenAndOdd = structure.Settings?.Root?.Element(Namespaces.W + "evenAndOddHeaders") is { } evenSetting &&
                         StyleDefaults.IsOn(evenSetting.Attribute(Namespaces.W + "val")?.Value);

        ParseReferences("headerReference", section.HeaderRefs, section.EffectiveHeaderRefs, previous?.EffectiveHeaderRefs);
        ParseReferences("footerReference", section.FooterRefs, section.EffectiveFooterRefs, previous?.EffectiveFooterRefs);

        void ParseReferences(string referenceName, Dictionary<string, string> explicitRefs,
            Dictionary<string, (string RId, int SourceSection)> effectiveRefs,
            Dictionary<string, (string RId, int SourceSection)>? previousRefs)
        {
            foreach (var reference in sectPr.Elements(Namespaces.W + referenceName))
            {
                var type = reference.Attribute(Namespaces.W + "type")?.Value ?? "default";
                var rId = reference.Attribute(Namespaces.R + "id")?.Value;
                if (rId == null) continue;

                explicitRefs[type] = rId;
                effectiveRefs[type] = (rId, section.Index);

                // Update HeaderFooterPart metadata
                if (structure.HeaderFooterParts.TryGetValue(rId, out var part))
                {
                    part.UsedBySections[section.Index] = type;
                }
            }

            if (previousRefs == null) return;
            foreach (var (type, inherited) in previousRefs)
            {
                if (effectiveRefs.ContainsKey(type)) continue;
                effectiveRefs[type] = inherited;

                var displayed = type switch
                {
                    "first" => section.HasTitlePage,
                    "even" => evenAndOdd,
                    _ => true
                };
                if (displayed && structure.HeaderFooterParts.TryGetValue(inherited.RId, out var part))
                {
                    part.InheritedBySections[section.Index] = type;
                }
            }
        }
    }

    /// <summary>
    /// Creates default section properties.
    /// </summary>
    private static XElement CreateDefaultSectPr()
    {
        return new XElement(Namespaces.W + "sectPr",
            new XElement(Namespaces.W + "pgSz",
                new XAttribute(Namespaces.W + "w", "12240"),
                new XAttribute(Namespaces.W + "h", "15840")),
            new XElement(Namespaces.W + "pgMar",
                new XAttribute(Namespaces.W + "top", "1440"),
                new XAttribute(Namespaces.W + "right", "1440"),
                new XAttribute(Namespaces.W + "bottom", "1440"),
                new XAttribute(Namespaces.W + "left", "1440"),
                new XAttribute(Namespaces.W + "header", "720"),
                new XAttribute(Namespaces.W + "footer", "720"),
                new XAttribute(Namespaces.W + "gutter", "0")));
    }

    private void BuildElementLookup(DocumentStructure structure)
    {
        structure.DuplicateParaIds.Clear();

        // Add elements from main document
        AddElementsFromDocument(structure, structure.Document, "document");

        // Add elements from headers and footers (a part shared by several relationships once)
        var registeredParts = new HashSet<XDocument>(ReferenceEqualityComparer.Instance);
        foreach (var part in structure.HeaderFooterParts.Values)
        {
            if (!registeredParts.Add(part.Content)) continue;
            var partPrefix = part.PartType == "header" ? "header" : "footer";
            AddElementsFromDocument(structure, part.Content, $"{partPrefix}:{part.RId}");
        }

        // Add elements from comments
        if (structure.Comments != null)
        {
            AddElementsFromDocument(structure, structure.Comments, "comments");
        }

        // Add elements from footnotes
        if (structure.Footnotes != null)
        {
            AddElementsFromDocument(structure, structure.Footnotes, "footnotes");
        }

        // Add elements from endnotes
        if (structure.Endnotes != null)
        {
            AddElementsFromDocument(structure, structure.Endnotes, "endnotes");
        }
    }

    private void AddElementsFromDocument(DocumentStructure structure, XDocument doc, string partName)
    {
        if (doc.Root == null) return;
        foreach (var element in AddressableDescendants(doc.Root))
        {
            var paraId = element.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (paraId == null) continue;

            // First registration wins; a repeated ID makes the target ambiguous, so it is recorded
            // and editing is refused until repair assigns fresh IDs to the later copies.
            if (!structure.AllElements.TryAdd(paraId, (partName, element)))
            {
                structure.DuplicateParaIds.Add(paraId);
            }
        }
    }

    /// <summary>
    /// Enumerates descendants (and the root) in document order, skipping mc:Fallback subtrees.
    /// Word renders mc:Choice; the Fallback branch is a legacy (VML) copy of the same content
    /// that commonly repeats the Choice branch's w14:paraId values, so it is not addressable.
    /// </summary>
    public static IEnumerable<XElement> AddressableDescendants(XElement root)
    {
        var stack = new Stack<XElement>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var element = stack.Pop();
            yield return element;

            // Not PreviousNode: LINQ to XML searches from the first sibling for each step back.
            var children = element.Elements().ToList();
            for (var i = children.Count - 1; i >= 0; i--)
                if (children[i].Name != Namespaces.Mc + "Fallback")
                    stack.Push(children[i]);
        }
    }

    private static XDocument LoadXml(ZipArchiveEntry entry)
    {
        try
        {
            return PackageXml.Load(entry, LoadOptions.PreserveWhitespace);
        }
        catch (System.Xml.XmlException ex)
        {
            throw new DocuPatchException(
                $"Package part {entry.FullName} contains malformed XML: {ex.Message}",
                "DOCUMENT_CORRUPTION", ex,
                "Open the document in Word and let it repair the file, then save it and retry.");
        }
    }

    /// <summary>
    /// Finds an element by its w14:paraId across all parts.
    /// </summary>
    public XElement? FindByParaId(DocumentStructure structure, string paraId)
    {
        if (structure.AllElements.TryGetValue(paraId, out var tuple))
            return tuple.Element;
        return null;
    }

    /// <summary>
    /// Gets all w14:paraId values in document order.
    /// </summary>
    public List<string> GetAllParaIdsInOrder(DocumentStructure structure)
    {
        var result = new List<string>();

        // Body elements first
        foreach (var element in structure.Document.Descendants())
        {
            var paraId = element.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (paraId != null)
                result.Add(paraId);
        }

        // Then headers and footers
        foreach (var part in structure.HeaderFooterParts.Values)
        {
            foreach (var element in part.Content.Descendants())
            {
                var paraId = element.Attribute(Namespaces.W14 + "paraId")?.Value;
                if (paraId != null)
                    result.Add(paraId);
            }
        }

        return result;
    }

    /// <summary>
    /// Gets the document body element.
    /// </summary>
    public XElement GetBody(DocumentStructure structure)
    {
        return structure.Document.Descendants(Namespaces.W + "body").First();
    }
}

/// <summary>
/// The one section-break rule shared by the reader, the views, and the header/footer commands, following
/// Word: a section ends at a paragraph carrying w:pPr/w:sectPr that sits at block level of the body, also
/// when that paragraph is inside block-level wrappers (content controls, custom XML, the mc:Choice of a
/// markup-compatibility block). Word ignores sectPr in table cells and text boxes. The final section's
/// properties are the body's own w:sectPr.
/// </summary>
public static class SectionBreaks
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace Mc = Namespaces.Mc;

    /// <summary>Block-level wrappers whose paragraphs are still body-level blocks.</summary>
    private static bool IsBlockWrapper(XElement element) =>
        element.Name == W + "sdt" || element.Name == W + "sdtContent" || element.Name == W + "customXml" ||
        element.Name == W + "ins" || element.Name == W + "moveTo" ||
        element.Name == Mc + "AlternateContent" || element.Name == Mc + "Choice";

    /// <summary>Whether the paragraph is a block of the body: only block wrappers lie between it and w:body.</summary>
    public static bool IsBodyBlock(XElement paragraph)
    {
        var parent = paragraph.Parent;
        while (parent != null && IsBlockWrapper(parent)) parent = parent.Parent;
        return parent?.Name == W + "body";
    }

    /// <summary>Whether the element is a paragraph that ends a (non-final) section.</summary>
    public static bool EndsSection(XElement element) =>
        element.Name == W + "p" && element.Element(W + "pPr")?.Element(W + "sectPr") != null && IsBodyBlock(element);

    /// <summary>Section-ending paragraphs of the body in document order.</summary>
    public static IEnumerable<XElement> BreakParagraphs(XElement body) =>
        body.Descendants(W + "p").Where(EndsSection);

    /// <summary>
    /// Section properties in document order: those of the section-ending paragraphs, then the body's
    /// final w:sectPr when present. Index i holds section i + 1.
    /// </summary>
    public static List<XElement> AllSectionProperties(XElement body)
    {
        var result = BreakParagraphs(body)
            .Select(paragraph => paragraph.Element(W + "pPr")!.Element(W + "sectPr")!)
            .ToList();
        if (body.Element(W + "sectPr") is { } final) result.Add(final);
        return result;
    }
}
