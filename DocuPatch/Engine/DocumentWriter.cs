using System.IO.Compression;
using System.Xml.Linq;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Engine;

/// <summary>
/// Saves documents and manages relationships.
/// </summary>
public class DocumentWriter
{
    private readonly ILogger<DocumentWriter> _logger;
    private readonly DocumentCache _cache;
    private readonly IdRegistry _idRegistry;

    public DocumentWriter(
        ILogger<DocumentWriter> logger,
        DocumentCache cache,
        IdRegistry idRegistry)
    {
        _logger = logger;
        _cache = cache;
        _idRegistry = idRegistry;
    }

    /// <summary>
    /// Saves a modified document structure to disk.
    /// </summary>
    public void Save(DocumentStructure structure, string? outputPath = null, FileVersion? outputVersion = null,
        bool validateOnly = false, EditResult? validationResult = null)
    {
        var sourcePath = Path.GetFullPath(structure.FilePath);
        var targetPath = outputPath ?? structure.FilePath;
        var fullPath = Path.GetFullPath(targetPath);

        _logger.LogInformation("[STAGE] DocumentWriter.Save: path={Path}, dirtyParts={Parts}",
            fullPath, string.Join(", ", structure.DirtyParts));

        // Validation-only saves check the destination exactly like real ones.
        FileVersion.RequireUsableDestination(fullPath);
        PackageKind.RequireCompatibleOutput(structure.MainContentType, fullPath);

        // Keep a separate source locked through publication of an output copy.
        FileStream? sourceLock;
        byte[] packageBytes;
        try
        {
            sourceLock = FileVersion.SamePath(sourcePath, fullPath) ? null
                : new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var sourceBytes = new MemoryStream();
            if (sourceLock != null) sourceLock.CopyTo(sourceBytes);
            else
            {
                using var sourceStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                sourceStream.CopyTo(sourceBytes);
            }
            packageBytes = sourceBytes.ToArray();
        }
        catch (Exception missing) when (missing is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new DocuPatchException($"Document was moved or deleted during the operation: {sourcePath}", "DOCUMENT_CHANGED",
                "Explore the document at its current path before retrying the edit. Nothing was changed.");
        }
        using var heldSourceLock = sourceLock;
        var loadedVersion = structure.SourceVersion ?? FileVersion.FromBytes(packageBytes);
        loadedVersion.RequireMatch(FileVersion.FromBytes(packageBytes), sourcePath);
        outputVersion ??= FileVersion.SamePath(sourcePath, fullPath) ? loadedVersion : FileVersion.Capture(fullPath);

        // A save that changes the document records itself in core.xml, as Word and LibreOffice do. The
        // stamp goes on a copy so that a validation-only (dry-run) or failed save leaves the loaded
        // properties as they were; the copy replaces them only once the file is written.
        var coreToWrite = structure.CoreProperties;
        var stampSave = false;
        if (coreToWrite?.Root != null && structure.DirtyParts.Count > 0)
        {
            coreToWrite = new XDocument(coreToWrite);
            CorePropertyStamp.StampSave(coreToWrite.Root!, structure.PendingSaveTimeUtc ?? DateTime.UtcNow);
            stampSave = true;
        }

        using var memoryStream = new MemoryStream();
        memoryStream.Write(packageBytes);
        memoryStream.Position = 0;

        var addedRelationships = new List<AddedRelationship>();
        List<string> deletedParts;
        string? mainContentType;
        using (var archive = new ZipArchive(memoryStream, ZipArchiveMode.Update, leaveOpen: true))
        {
            foreach (var (part, type) in new[]
            {
                ("styles", Namespaces.RelationshipTypes.Styles), ("settings", Namespaces.RelationshipTypes.Settings),
                ("numbering", Namespaces.RelationshipTypes.Numbering), ("comments", Namespaces.RelationshipTypes.Comments),
                ("footnotes", Namespaces.RelationshipTypes.Footnotes), ("endnotes", Namespaces.RelationshipTypes.Endnotes)
            })
                if (structure.DirtyParts.Contains(part)) EnsureDocumentPartRelationship(structure, part, type);

            // Delete orphaned relationships (per plan Section 6.1.5)
            DeleteOrphanedRelationships(archive, structure);

            // Delete orphaned parts like images (per plan Section 6.1.5)
            deletedParts = DeleteOrphanedParts(archive, structure);

            // Save main document if dirty
            if (structure.DirtyParts.Contains("document"))
            {
                SaveXml(archive, structure.GetPartPath("document"), structure.Document);
            }

            // Save modified headers and footers
            foreach (var hfPart in structure.HeaderFooterParts.Values)
            {
                var partPrefix = hfPart.PartType == "header" ? "header" : "footer";
                if (structure.DirtyParts.Contains($"{partPrefix}:{hfPart.RId}"))
                {
                    var contentType = hfPart.PartType == "header" 
                        ? Namespaces.ContentTypes.Header 
                        : Namespaces.ContentTypes.Footer;
                    SaveXml(archive, hfPart.PartPath, hfPart.Content);
                    EnsureContentType(archive, hfPart.PartPath, contentType);
                }
            }

            // Save other parts if dirty
            if (structure.Styles != null && structure.DirtyParts.Contains("styles"))
            {
                SaveXml(archive, structure.GetPartPath("styles"), structure.Styles);
                EnsureContentType(archive, structure.GetPartPath("styles"), Namespaces.ContentTypes.Styles);
            }

            if (structure.Numbering != null && structure.DirtyParts.Contains("numbering"))
            {
                SaveXml(archive, structure.GetPartPath("numbering"), structure.Numbering);
                EnsureContentType(archive, structure.GetPartPath("numbering"), Namespaces.ContentTypes.Numbering);
            }

            if (structure.Comments != null && structure.DirtyParts.Contains("comments"))
            {
                SaveXml(archive, structure.GetPartPath("comments"), structure.Comments);
                EnsureContentType(archive, structure.GetPartPath("comments"), Namespaces.ContentTypes.Comments);
            }

            foreach (var (key, metadata) in structure.CommentMetadata)
                if (structure.DirtyParts.Contains(key))
                {
                    SaveXml(archive, structure.GetPartPath(key), metadata);
                    if (key == "commentsExtended")
                        EnsureContentType(archive, structure.GetPartPath(key), Namespaces.ContentTypes.CommentsExtended);
                }

            if (structure.Footnotes != null && structure.DirtyParts.Contains("footnotes"))
            {
                SaveXml(archive, structure.GetPartPath("footnotes"), structure.Footnotes);
                EnsureContentType(archive, structure.GetPartPath("footnotes"), Namespaces.ContentTypes.Footnotes);
            }

            if (structure.Endnotes != null && structure.DirtyParts.Contains("endnotes"))
            {
                SaveXml(archive, structure.GetPartPath("endnotes"), structure.Endnotes);
                EnsureContentType(archive, structure.GetPartPath("endnotes"), Namespaces.ContentTypes.Endnotes);
            }

            if (structure.Settings != null && structure.DirtyParts.Contains("settings"))
            {
                SaveXml(archive, structure.GetPartPath("settings"), structure.Settings);
                EnsureContentType(archive, structure.GetPartPath("settings"), Namespaces.ContentTypes.Settings);
            }

            // set_theme_fonts edits the theme the document already has; it never creates one.
            if (structure.Theme != null && structure.DirtyParts.Contains("theme"))
            {
                SaveXml(archive, structure.GetPartPath("theme"), structure.Theme);
                EnsureContentType(archive, structure.GetPartPath("theme"), Namespaces.ContentTypes.Theme);
            }

            // Save document properties if dirty
            if (coreToWrite != null && (stampSave || structure.DirtyParts.Contains("core")))
            {
                SaveDocumentProperties(archive, structure, coreToWrite, addedRelationships);
            }

            // Add pending images to package
            AddPendingImages(archive, structure);

            // Add pending relationships to .rels files
            AddPendingRelationships(archive, structure, addedRelationships);

            // A template saved as a document (or the reverse) must declare the matching main part type.
            mainContentType = EnsureMainContentType(archive, structure.GetPartPath("document"), fullPath) ?? structure.MainContentType;
        }

        // Both preflight and publication validate the exact candidate package.
        memoryStream.Position = 0;
        if (validationResult != null) validationResult.PackageIntegrityValid = false;
        ValidateDocxPackage(memoryStream, structure, addedRelationships, deletedParts, packageBytes);
        if (validationResult != null) validationResult.PackageIntegrityValid = true;
        if (validateOnly) return;

        // Write to a temp file in the target directory, then replace
        // the destination. Never truncate the target until the complete DOCX package
        // has been produced successfully.
        memoryStream.Position = 0;
        FileVersion.RequireUsableDestination(fullPath);
        var tempPath = FileVersion.SiblingPath(FileVersion.ResolveFinalTarget(fullPath), ".tmp");
        try
        {
            using (var fileStream = File.Create(tempPath))
            {
                memoryStream.CopyTo(fileStream);
                fileStream.Flush(flushToDisk: true);
            }

            var recoveryPath = FileVersion.Commit(tempPath, fullPath, outputVersion);
            if (recoveryPath != null)
            {
                _logger.LogWarning("Saved successfully; previous file retained at {Path}", recoveryPath);
                validationResult?.Warnings.Add(FileVersion.RecoveryWarning(recoveryPath));
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }

        // Update structure state
        structure.FilePath = fullPath;
        structure.LastModified = File.GetLastWriteTimeUtc(fullPath);
        structure.SourceVersion = FileVersion.FromStream(memoryStream);
        structure.MainContentType = mainContentType;
        if (stampSave) structure.CoreProperties = coreToWrite;
        structure.PendingSaveTimeUtc = null;
        structure.DirtyParts.Clear();

        // A structure loaded from the source is cached by reference. When saving a
        // copy, that same instance now represents the output document, so the source
        // cache entry must be discarded before it can be returned for later edits.
        if (!string.Equals(sourcePath, fullPath, StringComparison.Ordinal))
        {
            _cache.Invalidate(sourcePath);
        }

        // Update cache
        _cache.UpdateAfterEdit(fullPath, structure);

        _logger.LogInformation("[STAGE] DocumentWriter.Complete: path={Path}", fullPath);
    }

    private void SaveXml(ZipArchive archive, string entryPath, XDocument document)
    {
        var entry = PackageXml.FindEntry(archive, entryPath);
        if (entry != null)
        {
            entryPath = entry.FullName;
            entry.Delete();
        }

        entry = archive.CreateEntry(entryPath, CompressionLevel.Optimal);
        using var stream = entry.Open();
        
        // Use XmlWriter with UTF-8 encoding WITHOUT BOM
        // Office Open XML files must not have BOM - Word may crash or show corruption errors
        var settings = new System.Xml.XmlWriterSettings
        {
            Encoding = new System.Text.UTF8Encoding(false), // false = no BOM
            OmitXmlDeclaration = false,
            Indent = false
        };
        
        using var writer = System.Xml.XmlWriter.Create(stream, settings);
        WriteXml(document, writer, entryPath);
    }

    /// <summary>
    /// Writes a part, turning the XmlWriter's refusal of a character XML 1.0 does not allow (such as
    /// U+0001 in a style name, font, or title) into an error naming the character and where it is.
    /// </summary>
    private static void WriteXml(XDocument document, System.Xml.XmlWriter writer, string entryPath)
    {
        try
        {
            document.Save(writer);
        }
        catch (ArgumentException ex)
        {
            var (code, location) = FindInvalidXmlCharacter(document);
            throw new InvalidCommandException(
                code != null
                    ? $"The edit would write character {code}, which Word documents cannot contain, into {location} of {entryPath}"
                    : $"The edit would write content that is not valid XML into {entryPath}: {ex.Message}",
                "Remove control characters (U+0000-U+001F other than tab, line feed and carriage return) and other " +
                "non-XML characters from text, names, fonts, titles and other values. Nothing was saved.");
        }
    }

    private static (string? Code, string? Location) FindInvalidXmlCharacter(XDocument document)
    {
        foreach (var element in document.Descendants())
        {
            foreach (var attribute in element.Attributes())
                if (FirstInvalid(attribute.Value) is { } bad)
                    return (bad, $"attribute {attribute.Name.LocalName} of <{element.Name.LocalName}>");
            foreach (var text in element.Nodes().OfType<XText>())
                if (FirstInvalid(text.Value) is { } bad)
                    return (bad, $"the text of <{element.Name.LocalName}>");
        }
        return (null, null);

        static string? FirstInvalid(string value)
        {
            for (var i = 0; i < value.Length; i++)
            {
                if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])) { i++; continue; }
                if (!System.Xml.XmlConvert.IsXmlChar(value[i]))
                    return $"U+{(int)value[i]:X4}";
            }
            return null;
        }
    }

    private void EnsureDocumentPartRelationship(DocumentStructure structure, string part, string type)
    {
        var ns = XNamespace.Get("http://schemas.openxmlformats.org/package/2006/relationships");
        if (structure.DocumentRelationships?.Root?.Elements(ns + "Relationship").Any(e =>
                e.Attribute("Type")?.Value == type) == true) return;
        if (!structure.PendingRelationships.TryGetValue("document", out var pending))
            structure.PendingRelationships["document"] = pending = new List<(string, string, string)>();
        if (!pending.Any(r => r.Type == type))
            pending.Add((_idRegistry.GenerateRId("document"), type,
                PackagePaths.Relative(structure.GetPartPath("document"), structure.GetPartPath(part))));
    }

    /// <summary>A relationship this save wrote into a .rels part.</summary>
    private readonly record struct AddedRelationship(string RelsPath, string Id);

    private static void ValidateDocxPackage(Stream stream, DocumentStructure structure,
        IReadOnlyCollection<AddedRelationship> addedRelationships, IReadOnlyCollection<string> deletedParts, byte[] sourceBytes)
    {
        var path = structure.FilePath;
        try
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            if (archive.GetEntry("[Content_Types].xml") == null ||
                PackageXml.FindEntry(archive, structure.GetPartPath("document")) == null)
            {
                throw new DocumentCorruptionException(
                    $"Generated package is missing required DOCX parts: {path}");
            }

            var relNs = XNamespace.Get("http://schemas.openxmlformats.org/package/2006/relationships");
            // Check the real targets of relationships written by this save, not merely the presence
            // of a ZIP directory. Pre-existing relationships are not re-validated: a dangling link
            // to a removed customXml item, a case-only mismatch, or similar imperfection that Word
            // tolerates must not make every later save fail.
            var partNames = new HashSet<string>(archive.Entries.Select(e => PackagePaths.NormalizePartName(e.FullName)),
                StringComparer.Ordinal);
            foreach (var group in addedRelationships.GroupBy(r => r.RelsPath, StringComparer.OrdinalIgnoreCase))
            {
                var entry = PackageXml.FindEntry(archive, group.Key)
                    ?? throw new DocumentCorruptionException($"Missing relationships part {group.Key}");
                var relationships = PackageXml.Load(entry).Root!.Elements(relNs + "Relationship").ToList();
                foreach (var added in group)
                {
                    var matches = relationships.Where(r => r.Attribute("Id")?.Value == added.Id).ToList();
                    if (matches.Count != 1)
                        throw new DocumentCorruptionException($"Invalid or duplicate relationship {added.Id} in {entry.FullName}");
                    var relationship = matches[0];
                    var target = relationship.Attribute("Target")?.Value;
                    if (string.IsNullOrEmpty(target))
                        throw new DocumentCorruptionException($"Relationship {added.Id} in {entry.FullName} has no target");
                    if (string.Equals(relationship.Attribute("TargetMode")?.Value, "External", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var resolved = ResolveRelationshipTarget(entry.FullName, target);
                    if (!partNames.Contains(PackagePaths.NormalizePartName(resolved)))
                        throw new DocumentCorruptionException($"Relationship {added.Id} in {entry.FullName} targets missing part {resolved}");
                }
            }

            // A part removed by this save must not still be the target of any relationship.
            if (deletedParts.Count > 0)
            {
                var removed = deletedParts.Select(PackagePaths.NormalizePartName).ToHashSet(StringComparer.Ordinal);
                foreach (var entry in archive.Entries.Where(e => e.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)))
                {
                    XDocument relationships;
                    try
                    {
                        relationships = PackageXml.Load(entry);
                    }
                    catch (System.Xml.XmlException)
                    {
                        continue; // A pre-existing unreadable .rels part is not this save's concern.
                    }

                    foreach (var relationship in relationships.Root?.Elements(relNs + "Relationship") ?? [])
                    {
                        var target = relationship.Attribute("Target")?.Value;
                        if (string.IsNullOrEmpty(target) ||
                            string.Equals(relationship.Attribute("TargetMode")?.Value, "External", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (removed.Contains(PackagePaths.NormalizePartName(ResolveRelationshipTarget(entry.FullName, target))))
                            throw new DocumentCorruptionException(
                                $"Relationship {relationship.Attribute("Id")?.Value} in {entry.FullName} targets removed part {target}");
                    }
                }
            }

            foreach (var part in structure.DirtyParts.Where(p => p == "document" || p == "comments" ||
                         p == "footnotes" || p == "endnotes" || p.StartsWith("header:") || p.StartsWith("footer:")))
            {
                var partPath = structure.GetPartPath(part);
                var entry = PackageXml.FindEntry(archive, partPath);
                if (entry == null) throw new DocumentCorruptionException($"Missing edited part {partPath}");
                var content = PackageXml.Load(entry);
                if (content.Descendants().Any(e => (e.Name == Namespaces.W + "p" || e.Name == Namespaces.W + "tr") &&
                    e.Attribute(Namespaces.W14 + "paraId") == null))
                    throw new DocumentCorruptionException($"Edited part {partPath} contains paragraphs or rows without IDs");
                foreach (var sectionType in content.Descendants(Namespaces.W + "sectPr").Elements(Namespaces.W + "type"))
                    if (sectionType.Attribute(Namespaces.W + "val")?.Value is not (null or "nextPage" or "nextColumn" or "continuous" or "evenPage" or "oddPage"))
                        throw new DocumentCorruptionException($"Invalid section break type in {partPath}");

                // Word tolerates references that were already empty or dangling; only a new one is this save's fault.
                var unresolved = UnresolvedReferences(archive, partPath, content);
                if (unresolved.Count == 0) continue;
                using var source = new ZipArchive(new MemoryStream(sourceBytes), ZipArchiveMode.Read);
                if (PackageXml.FindEntry(source, partPath) is { } sourceEntry)
                    unresolved.ExceptWith(UnresolvedReferences(source, partPath, PackageXml.Load(sourceEntry)));
                if (unresolved.Count > 0)
                    throw new DocumentCorruptionException(
                        $"Edited part {partPath} contains unresolved relationship references: {string.Join(", ", unresolved.Order(StringComparer.Ordinal))}");
            }
        }
        catch (InvalidDataException ex)
        {
            throw new DocumentCorruptionException(
                $"Generated package is not a valid DOCX ZIP: {path}", ex);
        }
        catch (System.Xml.XmlException ex)
        {
            throw new DocumentCorruptionException($"Generated package contains invalid XML: {path}", ex);
        }
    }

    /// <summary>Relationship IDs a part uses that its relationships do not define. Empty references are ignored.</summary>
    private static HashSet<string> UnresolvedReferences(ZipArchive archive, string partPath, XDocument content)
    {
        var references = content.Descendants().Attributes().Where(a => a.Name.Namespace == Namespaces.R && a.Value.Length > 0)
            .Select(a => a.Value).ToHashSet(StringComparer.Ordinal);
        if (references.Count > 0 && PackageXml.FindEntry(archive, PackagePaths.Relationships(partPath)) is { } relationships)
            references.ExceptWith(PackageXml.Load(relationships).Root!.Elements().Select(e => e.Attribute("Id")?.Value).OfType<string>());
        return references;
    }

    /// <summary>
    /// Saves an XDocument to a stream without UTF-8 BOM.
    /// Office Open XML files must not have BOM or Word may crash.
    /// </summary>
    private static void SaveXmlWithoutBom(XDocument document, Stream stream, string entryPath = "a package part")
    {
        var settings = new System.Xml.XmlWriterSettings
        {
            Encoding = new System.Text.UTF8Encoding(false), // false = no BOM
            OmitXmlDeclaration = false,
            Indent = false
        };

        using var writer = System.Xml.XmlWriter.Create(stream, settings);
        WriteXml(document, writer, entryPath);
    }

    /// <summary>
    /// Deletes orphaned relationships from .rels files.
    /// Per plan Section 6.1.5: Clean up relationships when elements are deleted.
    /// Also updates in-memory DocumentRelationships/PartRelationships to keep cache in sync.
    /// </summary>
    private void DeleteOrphanedRelationships(ZipArchive archive, DocumentStructure structure)
    {
        if (structure.DeletedRelationships.Count == 0) return;

        var ns = XNamespace.Get("http://schemas.openxmlformats.org/package/2006/relationships");
        var candidateImageParts = new HashSet<string>(StringComparer.Ordinal);
        var candidateHeaderFooterParts = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (partUri, rIds) in structure.DeletedRelationships)
        {
            // Map part URI to .rels file path using helper
            var relsPath = GetRelsPathForPart(partUri, structure);

            var relsEntry = PackageXml.FindEntry(archive, relsPath);
            if (relsEntry == null) continue;

            var rels = PackageXml.Load(relsEntry);

            var modified = false;
            foreach (var rId in rIds)
            {
                var rel = rels.Descendants(ns + "Relationship")
                    .FirstOrDefault(r => r.Attribute("Id")?.Value == rId);

                if (rel != null)
                {
                    // Get target path before removing (for image cleanup)
                    var target = rel.Attribute("Target")?.Value;
                    var relationshipType = rel.Attribute("Type")?.Value;
                    var targetMode = rel.Attribute("TargetMode")?.Value;
                    if (target != null &&
                        relationshipType?.EndsWith("/image", StringComparison.Ordinal) == true &&
                        !string.Equals(targetMode, "External", StringComparison.OrdinalIgnoreCase))
                    {
                        candidateImageParts.Add(ResolveRelationshipTarget(relsPath, target));
                    }
                    else if (target != null &&
                        (relationshipType == Namespaces.RelationshipTypes.Header ||
                         relationshipType == Namespaces.RelationshipTypes.Footer) &&
                        !string.Equals(targetMode, "External", StringComparison.OrdinalIgnoreCase))
                    {
                        candidateHeaderFooterParts.Add(ResolveRelationshipTarget(relsPath, target));
                    }

                    rel.Remove();
                    modified = true;
                    _logger.LogDebug("Removed relationship {rId} from {RelsPath}", rId, relsPath);

                    // CRITICAL: Also update in-memory relationships to keep cache in sync
                    // This prevents IdRegistry from seeing stale relationships on reload
                    if (partUri == "document" && structure.DocumentRelationships != null)
                    {
                        var memRel = structure.DocumentRelationships.Descendants(ns + "Relationship")
                            .FirstOrDefault(r => r.Attribute("Id")?.Value == rId);
                        memRel?.Remove();
                    }
                    else if (structure.PartRelationships != null && 
                             structure.PartRelationships.TryGetValue(partUri, out var partRels))
                    {
                        var memRel = partRels.Descendants(ns + "Relationship")
                            .FirstOrDefault(r => r.Attribute("Id")?.Value == rId);
                        memRel?.Remove();
                    }
                }
            }

            if (modified)
            {
                // Rewrite the .rels file
                relsEntry.Delete();
                var newEntry = archive.CreateEntry(relsPath, CompressionLevel.Optimal);
                using var writeStream = newEntry.Open();
                SaveXmlWithoutBom(rels, writeStream);
            }
        }

        // A header or footer no section references any more goes with its relationships part, as in
        // Word; otherwise its text, pictures, and content type would linger in the package.
        foreach (var headerFooterPart in candidateHeaderFooterParts)
        {
            if (IsPartReferencedByAnyRelationship(archive, headerFooterPart))
                continue;

            var partRelsPath = PackagePaths.Relationships(headerFooterPart);
            if (PackageXml.FindEntry(archive, partRelsPath) is { } partRels)
            {
                var relationships = PackageXml.Load(partRels);
                foreach (var relationship in relationships.Descendants(ns + "Relationship"))
                {
                    var target = relationship.Attribute("Target")?.Value;
                    if (target != null &&
                        relationship.Attribute("Type")?.Value?.EndsWith("/image", StringComparison.Ordinal) == true &&
                        !string.Equals(relationship.Attribute("TargetMode")?.Value, "External", StringComparison.OrdinalIgnoreCase))
                        candidateImageParts.Add(ResolveRelationshipTarget(partRelsPath, target));
                }
                partRels.Delete();
                structure.DeletedParts.Add(partRelsPath);
            }

            structure.DeletedParts.Add(headerFooterPart);
            _logger.LogDebug("Removing unreferenced header/footer part {Path}", headerFooterPart);
        }

        foreach (var imagePart in candidateImageParts)
        {
            if (!IsPartReferencedByAnyRelationship(archive, imagePart))
            {
                structure.DeletedParts.Add(imagePart);
            }
        }

        structure.DeletedRelationships.Clear();
    }

    private static bool IsPartReferencedByAnyRelationship(ZipArchive archive, string partPath)
    {
        var ns = XNamespace.Get("http://schemas.openxmlformats.org/package/2006/relationships");
        foreach (var entry in archive.Entries.Where(entry =>
                     entry.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)))
        {
            var relationships = PackageXml.Load(entry);

            foreach (var relationship in relationships.Descendants(ns + "Relationship"))
            {
                if (string.Equals(
                        relationship.Attribute("TargetMode")?.Value,
                        "External",
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var target = relationship.Attribute("Target")?.Value;
                if (target != null &&
                    PackagePaths.SamePartName(ResolveRelationshipTarget(entry.FullName, target), partPath))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string ResolveRelationshipTarget(string relsPath, string target) =>
        PackagePaths.Resolve(PackagePaths.SourcePart(relsPath), target);

    /// <summary>
    /// Saves document properties (docProps/core.xml and docProps/app.xml).
    /// Ensures proper content types and relationships exist.
    /// </summary>
    private void SaveDocumentProperties(ZipArchive archive, DocumentStructure structure, XDocument core,
        List<AddedRelationship> addedRelationships)
    {
        // Save core.xml
        {
            var corePath = structure.GetPartPath("core");
            var entry = PackageXml.FindEntry(archive, corePath);
            if (entry != null)
            {
                entry.Delete();
            }
            entry = archive.CreateEntry(corePath, CompressionLevel.Optimal);
            using var stream = entry.Open();
            SaveXmlWithoutBom(core, stream, corePath);
            
            _logger.LogDebug("[STAGE] DocumentWriter.SavedCore: {Path}", corePath);

            // set_metadata may have created core.xml; a package part without a content type
            // (or without the package relationship) is invalid OPC, so ensure both.
            EnsureContentType(archive, corePath, CorePropertiesContentType);
            EnsurePackageRelationship(archive,
                "http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties",
                corePath, addedRelationships);
        }

        // Save app.xml if present
        if (structure.AppProperties != null && structure.DirtyParts.Contains("app"))
        {
            var appPath = structure.GetPartPath("app");
            var entry = PackageXml.FindEntry(archive, appPath);
            if (entry != null)
            {
                entry.Delete();
            }
            entry = archive.CreateEntry(appPath, CompressionLevel.Optimal);
            using var stream = entry.Open();
            SaveXmlWithoutBom(structure.AppProperties, stream, appPath);
            
            _logger.LogDebug("[STAGE] DocumentWriter.SavedApp: {Path}", appPath);
            EnsureContentType(archive, appPath, AppPropertiesContentType);
            EnsurePackageRelationship(archive,
                "http://schemas.openxmlformats.org/officeDocument/2006/relationships/extended-properties",
                appPath, addedRelationships);
        }
    }

    private const string CorePropertiesContentType = "application/vnd.openxmlformats-package.core-properties+xml";
    private const string AppPropertiesContentType = "application/vnd.openxmlformats-officedocument.extended-properties+xml";

    /// <summary>
    /// Ensures a package-level relationship exists for docProps.
    /// </summary>
    private void EnsurePackageRelationship(ZipArchive archive, string relationshipType, string target,
        List<AddedRelationship> addedRelationships)
    {
        var relsPath = "_rels/.rels";
        var relsEntry = PackageXml.FindEntry(archive, relsPath);
        
        XDocument rels;
        if (relsEntry != null)
        {
            try { rels = PackageXml.Load(relsEntry); }
            catch (System.Xml.XmlException ex)
            {
                throw new DocumentCorruptionException($"Package part {relsPath} contains malformed XML: {ex.Message}", ex);
            }
        }
        else
        {
            var ns = XNamespace.Get("http://schemas.openxmlformats.org/package/2006/relationships");
            rels = new XDocument(new XElement(ns + "Relationships"));
        }

        var relNs = XNamespace.Get("http://schemas.openxmlformats.org/package/2006/relationships");
        
        // Check if relationship already exists
        var existing = rels.Root?.Descendants(relNs + "Relationship")
            .FirstOrDefault(r => r.Attribute("Type")?.Value == relationshipType);
        
        if (existing != null) return;
        
        // Generate unique rId by finding max existing rId number
        var existingRIds = rels.Root?.Elements(relNs + "Relationship")
            .Select(r => r.Attribute("Id")?.Value)
            .Where(id => id != null && id.StartsWith("rId"))
            .Select(id => int.TryParse(id![3..], out var n) ? n : 0)
            .ToList() ?? new List<int>();
        var nextRIdNum = existingRIds.Count > 0 ? existingRIds.Max() + 1 : 1;
        var rId = $"rId{nextRIdNum}";
        
        rels.Root?.Add(new XElement(relNs + "Relationship",
            new XAttribute("Id", rId),
            new XAttribute("Type", relationshipType),
            new XAttribute("Target", target)));
        addedRelationships.Add(new AddedRelationship(relsPath, rId));

        // Save
        if (relsEntry != null) relsEntry.Delete();
        var newEntry = archive.CreateEntry(relsPath, CompressionLevel.Optimal);
        using var writeStream = newEntry.Open();
        SaveXmlWithoutBom(rels, writeStream);
    }

    /// <summary>
    /// Deletes orphaned parts (like image files) from the package.
    /// Per plan Section 6.1.5: Remove media files to prevent package bloat.
    /// </summary>
    private List<string> DeleteOrphanedParts(ZipArchive archive, DocumentStructure structure)
    {
        var deleted = new List<string>();
        foreach (var partPath in structure.DeletedParts)
        {
            var entry = PackageXml.FindEntry(archive, partPath);
            if (entry != null)
            {
                entry.Delete();
                deleted.Add(partPath);
                _logger.LogDebug("Deleted orphaned part: {Path}", partPath);
            }
            else if (partPath.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
            {
                deleted.Add(partPath); // Already removed together with its source part.
            }
        }

        RemoveContentTypeOverrides(archive, deleted);
        structure.DeletedParts.Clear();
        return deleted;
    }

    /// <summary>An Override for a part that no longer exists is invalid OPC, so it goes with the part.</summary>
    private void RemoveContentTypeOverrides(ZipArchive archive, IReadOnlyCollection<string> deletedParts)
    {
        var contentTypesEntry = archive.GetEntry("[Content_Types].xml");
        if (deletedParts.Count == 0 || contentTypesEntry == null) return;

        var ns = XNamespace.Get("http://schemas.openxmlformats.org/package/2006/content-types");
        XDocument contentTypes;
        contentTypes = PackageXml.Load(contentTypesEntry);

        var stale = contentTypes.Root!.Elements(ns + "Override")
            .Where(o => deletedParts.Any(part => PackagePaths.SamePartName(o.Attribute("PartName")?.Value ?? "", "/" + part)))
            .ToList();
        if (stale.Count == 0) return;

        stale.Remove();
        contentTypesEntry.Delete();
        var newEntry = archive.CreateEntry("[Content_Types].xml", CompressionLevel.Optimal);
        using var writeStream = newEntry.Open();
        SaveXmlWithoutBom(contentTypes, writeStream, "[Content_Types].xml");
    }

    /// <summary>
    /// Adds pending images to the package and ensures content types exist.
    /// </summary>
    private void AddPendingImages(ZipArchive archive, DocumentStructure structure)
    {
        if (structure.PendingImages.Count == 0) return;

        // Collect extensions that need content types
        var extensionsNeeded = new HashSet<string>();
        
        foreach (var (path, imageData) in structure.PendingImages)
        {
            // Create the image entry
            var entry = archive.CreateEntry(path, CompressionLevel.NoCompression);
            using var stream = entry.Open();
            stream.Write(imageData, 0, imageData.Length);
            _logger.LogDebug("Added image to package: {Path} ({Size} bytes)", path, imageData.Length);
            
            // Track extension for content type
            var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
            extensionsNeeded.Add(ext);
        }

        // Ensure content types exist for all image extensions
        EnsureImageContentTypes(archive, extensionsNeeded);

        structure.PendingImages.Clear();
    }

    /// <summary>
    /// Ensures [Content_Types].xml has Default entries for image extensions.
    /// </summary>
    private void EnsureImageContentTypes(ZipArchive archive, HashSet<string> extensions)
    {
        var contentTypesEntry = archive.GetEntry("[Content_Types].xml");
        if (contentTypesEntry == null) return;

        var ns = XNamespace.Get("http://schemas.openxmlformats.org/package/2006/content-types");
        XDocument contentTypes;
        
        contentTypes = PackageXml.Load(contentTypesEntry);

        var root = contentTypes.Root!;
        var existingDefaults = root.Elements(ns + "Default")
            .Select(d => d.Attribute("Extension")?.Value?.ToLowerInvariant())
            .Where(e => e != null)
            .ToHashSet();

        var modified = false;
        foreach (var ext in extensions)
        {
            if (!existingDefaults.Contains(ext))
            {
                var contentType = ext switch
                {
                    "png" => "image/png",
                    "jpg" or "jpeg" => "image/jpeg",
                    "gif" => "image/gif",
                    "bmp" => "image/bmp",
                    "tiff" or "tif" => "image/tiff",
                    "webp" => "image/webp",
                    _ => $"image/{ext}"
                };

                root.AddFirst(new XElement(ns + "Default",
                    new XAttribute("Extension", ext),
                    new XAttribute("ContentType", contentType)));
                
                modified = true;
                _logger.LogDebug("Added content type for extension: {Ext} -> {ContentType}", ext, contentType);
            }
        }

        if (modified)
        {
            contentTypesEntry.Delete();
            var newEntry = archive.CreateEntry("[Content_Types].xml", CompressionLevel.Optimal);
            using var writeStream = newEntry.Open();
            SaveXmlWithoutBom(contentTypes, writeStream);
        }
    }

    /// <summary>
    /// Sets the main document part's content type to the one Word expects for the output extension
    /// (.docx, .dotx, .docm, .dotm). Returns the type written, or null when the extension is not one
    /// of those and the declared type is kept.
    /// </summary>
    private string? EnsureMainContentType(ZipArchive archive, string mainPart, string outputPath)
    {
        var expected = PackageKind.MainContentTypeFor(outputPath);
        var contentTypesEntry = archive.GetEntry("[Content_Types].xml");
        if (expected == null || contentTypesEntry == null) return null;

        var ns = XNamespace.Get("http://schemas.openxmlformats.org/package/2006/content-types");
        XDocument contentTypes;
        contentTypes = PackageXml.Load(contentTypesEntry);

        var root = contentTypes.Root!;
        var mainOverride = root.Elements(ns + "Override")
            .FirstOrDefault(o => PackagePaths.SamePartName(o.Attribute("PartName")?.Value ?? "", mainPart));
        if (mainOverride?.Attribute("ContentType")?.Value == expected) return expected;

        if (mainOverride == null)
            root.Add(new XElement(ns + "Override",
                new XAttribute("PartName", "/" + mainPart),
                new XAttribute("ContentType", expected)));
        else
            mainOverride.SetAttributeValue("ContentType", expected);
        _logger.LogInformation("[STAGE] DocumentWriter.MainContentType: {ContentType} for {Path}", expected, outputPath);

        contentTypesEntry.Delete();
        var newEntry = archive.CreateEntry("[Content_Types].xml", CompressionLevel.Optimal);
        using var writeStream = newEntry.Open();
        SaveXmlWithoutBom(contentTypes, writeStream);
        return expected;
    }

    /// <summary>
    /// Ensures [Content_Types].xml has an Override entry for a specific part.
    /// </summary>
    private void EnsureContentType(ZipArchive archive, string partPath, string contentType)
    {
        var contentTypesEntry = archive.GetEntry("[Content_Types].xml");
        if (contentTypesEntry == null) return;

        var ns = XNamespace.Get("http://schemas.openxmlformats.org/package/2006/content-types");
        XDocument contentTypes;
        
        contentTypes = PackageXml.Load(contentTypesEntry);

        var root = contentTypes.Root!;
        var partUri = partPath.StartsWith("/") ? partPath : $"/{partPath}";
        
        // Check if override already exists
        var existingOverride = root.Elements(ns + "Override")
            .FirstOrDefault(o => PackagePaths.SamePartName(o.Attribute("PartName")?.Value ?? "", partUri));
        
        if (existingOverride == null)
        {
            root.Add(new XElement(ns + "Override",
                new XAttribute("PartName", partUri),
                new XAttribute("ContentType", contentType)));
            
            _logger.LogDebug("Added content type override: {PartUri} -> {ContentType}", partUri, contentType);
            
            contentTypesEntry.Delete();
            var newEntry = archive.CreateEntry("[Content_Types].xml", CompressionLevel.Optimal);
            using var writeStream = newEntry.Open();
            SaveXmlWithoutBom(contentTypes, writeStream);
        }
    }

    /// <summary>
    /// Adds pending relationships to .rels files.
    /// Also updates the in-memory DocumentRelationships/PartRelationships to keep cache in sync.
    /// </summary>
    private void AddPendingRelationships(ZipArchive archive, DocumentStructure structure,
        List<AddedRelationship> addedRelationships)
    {
        var ns = XNamespace.Get("http://schemas.openxmlformats.org/package/2006/relationships");

        foreach (var (partUri, relationships) in structure.PendingRelationships)
        {
            // Map part URI to .rels file path
            // For headers/footers, we need to look up the actual file path from HeaderFooterParts
            var relsPath = GetRelsPathForPart(partUri, structure);

            var relsEntry = PackageXml.FindEntry(archive, relsPath);
            XDocument rels;

            if (relsEntry != null)
            {
                rels = PackageXml.Load(relsEntry);
            }
            else
            {
                // Create new .rels file
                rels = new XDocument(
                    new XDeclaration("1.0", "UTF-8", "yes"),
                    new XElement(ns + "Relationships"));
            }

            // Collect existing rIds to detect duplicates
            var existingRIds = rels.Root!.Elements(ns + "Relationship")
                .Select(r => r.Attribute("Id")?.Value)
                .Where(id => id != null)
                .ToHashSet();

            foreach (var (rId, type, target) in relationships)
            {
                // CRITICAL: Fail loudly on duplicate rId - this indicates an IdRegistry bug
                if (existingRIds.Contains(rId))
                {
                    _logger.LogError("[ERROR] Duplicate rId detected: {rId} already exists in {RelsPath}. " +
                        "Existing targets: {Existing}. New target: {Target}. This is an IdRegistry bug.",
                        rId, relsPath,
                        string.Join(", ", rels.Root.Elements(ns + "Relationship")
                            .Where(r => r.Attribute("Id")?.Value == rId)
                            .Select(r => r.Attribute("Target")?.Value)),
                        target);
                    throw new DocumentCorruptionException(
                        $"Duplicate relationship ID '{rId}' detected when adding '{target}' to '{relsPath}'. " +
                        "This would corrupt the document. Please report this bug.");
                }

                var relElement = new XElement(ns + "Relationship",
                    new XAttribute("Id", rId),
                    new XAttribute("Type", type),
                    new XAttribute("Target", target));
                
                // External relationships (like hyperlinks) need TargetMode
                if (type.Contains("hyperlink") || target.StartsWith("http://") || target.StartsWith("https://"))
                {
                    relElement.Add(new XAttribute("TargetMode", "External"));
                }
                
                rels.Root!.Add(relElement);
                existingRIds.Add(rId); // Track newly added rIds too
                addedRelationships.Add(new AddedRelationship(relsPath, rId));
                _logger.LogDebug("Added relationship {rId} -> {Target} to {RelsPath}", rId, target, relsPath);

                // CRITICAL: Also update in-memory relationships to keep cache in sync
                // This prevents duplicate rId errors when the document is reloaded from cache
                if (partUri == "document")
                {
                    structure.DocumentRelationships ??= CreateEmptyRelationships();
                    structure.DocumentRelationships.Root!.Add(new XElement(relElement));
                }
                else if (structure.PartRelationships != null && 
                         structure.PartRelationships.TryGetValue(partUri, out var partRels))
                {
                    partRels.Root?.Add(new XElement(relElement));
                }
            }

            // Rewrite the .rels file
            if (relsEntry != null)
            {
                relsEntry.Delete();
            }
            var newEntry = archive.CreateEntry(relsPath, CompressionLevel.Optimal);
            using var writeStream = newEntry.Open();
            SaveXmlWithoutBom(rels, writeStream);
        }

        structure.PendingRelationships.Clear();
    }

    /// <summary>
    /// Maps a part URI to its corresponding .rels file path.
    /// Handles document, header, and footer parts.
    /// </summary>
    private static string GetRelsPathForPart(string partUri, DocumentStructure structure) =>
        PackagePaths.Relationships(structure.GetPartPath(partUri));

    /// <summary>
    /// Adds an image to the package and creates a relationship.
    /// </summary>
    public string AddImage(DocumentStructure structure, string partUri, byte[] imageData, string extension)
    {
        var imagePath = GetNextMediaPath(structure, extension);
        
        // Store image data to be written during save
        structure.PendingImages[imagePath] = imageData;
        
        // Generate relationship ID
        var rId = _idRegistry.GenerateRId(partUri);
        
        // Queue relationship to be added during save
        var relType = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/image";
        // Target is relative to word/ folder
        var target = PackagePaths.Relative(structure.GetPartPath(partUri), imagePath);
        
        if (!structure.PendingRelationships.ContainsKey(partUri))
        {
            structure.PendingRelationships[partUri] = new List<(string, string, string)>();
        }
        structure.PendingRelationships[partUri].Add((rId, relType, target));
        
        _logger.LogDebug("Created image relationship: {rId} -> {Path}", rId, imagePath);
        
        return rId;
    }

    /// <summary>
    /// Links may go to web, mail, and phone addresses or a relative path. Script, data, and local or
    /// network file targets are refused, as in HYPERLINK fields: a reader only sees the link text.
    /// </summary>
    internal static void RequireSafeLinkTarget(string url)
    {
        var target = url.Trim();
        var scheme = System.Text.RegularExpressions.Regex.Match(target, @"^([A-Za-z][A-Za-z0-9+.\-]*):");
        var refused = scheme.Success
            ? scheme.Groups[1].Value.ToLowerInvariant() is not ("http" or "https" or "mailto" or "tel" or "sms" or "ftp" or "ftps")
            : target.StartsWith(@"\\", StringComparison.Ordinal) || target.StartsWith("//", StringComparison.Ordinal);
        if (refused || !Uri.TryCreate(target, UriKind.RelativeOrAbsolute, out _))
            throw new InvalidCommandException(
                $"Link target is not allowed: {url}",
                "Use an http, https, mailto, tel, sms, or ftp address, a relative path, or a bookmark.");
    }

    /// <summary>
    /// Creates a hyperlink relationship.
    /// </summary>
    public string AddHyperlink(DocumentStructure structure, string partUri, string url)
    {
        RequireSafeLinkTarget(url);
        var rId = _idRegistry.GenerateRId(partUri);
        
        // Queue hyperlink relationship to be added during save
        var relType = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink";
        
        if (!structure.PendingRelationships.ContainsKey(partUri))
        {
            structure.PendingRelationships[partUri] = new List<(string, string, string)>();
        }
        // External relationships use TargetMode="External" - we'll handle this specially
        structure.PendingRelationships[partUri].Add((rId, relType, url));
        
        _logger.LogDebug("Created hyperlink relationship: {rId} -> {Url}", rId, url);
        return rId;
    }

    /// <summary>
    /// Marks a relationship for deletion during save.
    /// Per plan Section 6.1.5: Clean up orphaned relationships to match Word's behavior.
    /// </summary>
    public void DeleteRelationship(DocumentStructure structure, string partUri, string rId)
    {
        // Track relationships to delete
        if (!structure.DeletedRelationships.ContainsKey(partUri))
        {
            structure.DeletedRelationships[partUri] = new HashSet<string>();
        }
        structure.DeletedRelationships[partUri].Add(rId);
        _logger.LogDebug("Marked relationship for deletion: {rId} from {Part}", rId, partUri);
    }

    /// <summary>
    /// Deletes a relationship only after its last reference has been removed from the owning part.
    /// </summary>
    public void DeleteRelationshipIfUnused(DocumentStructure structure, string partUri, string rId)
    {
        XDocument? document = partUri == "document"
            ? structure.Document
            : partUri == "comments" ? structure.Comments
            : partUri == "footnotes" ? structure.Footnotes
            : partUri == "endnotes" ? structure.Endnotes
            : structure.HeaderFooterParts.Values
                .FirstOrDefault(part => $"{part.PartType}:{part.RId}" == partUri)
                ?.Content;

        var isStillReferenced = document?.Descendants()
            .SelectMany(element => element.Attributes())
            .Any(attribute => attribute.Name.Namespace == Namespaces.R && attribute.Value == rId) == true;

        if (!isStillReferenced)
        {
            if (structure.PendingRelationships.TryGetValue(partUri, out var pending))
            {
                foreach (var relationship in pending.Where(r => r.RId == rId).ToList())
                {
                    pending.Remove(relationship);
                    if (relationship.Type == Namespaces.RelationshipTypes.Image)
                        structure.PendingImages.Remove(PackagePaths.Resolve(structure.GetPartPath(partUri), relationship.Target));
                }
            }
            DeleteRelationship(structure, partUri, rId);
        }
    }

    /// <summary>
    /// Marks an image for deletion from the package during save.
    /// Per plan Section 6.1.5: Remove image files to prevent package bloat.
    /// </summary>
    public void DeleteImage(DocumentStructure structure, string imagePath)
    {
        structure.DeletedParts.Add(imagePath);
        _logger.LogDebug("Marked image for deletion: {Path}", imagePath);
    }

    /// <summary>
    /// Creates a new header part.
    /// </summary>
    public (string rId, XDocument header) CreateHeaderPart(DocumentStructure structure, string type)
    {
        var rId = _idRegistry.GenerateRId("document");
        var header = CreateEmptyHeader();
        var partPath = GetNextPartPath(structure, "header");
        var headerPart = new HeaderFooterPart
        {
            RId = rId,
            PartPath = partPath,
            Content = header,
            PartType = "header"
        };
        structure.HeaderFooterParts[rId] = headerPart;
        structure.PartRelationships[$"header:{rId}"] = CreateEmptyRelationships();
        
        // Add relationship to PendingRelationships so it gets written to document.xml.rels
        if (!structure.PendingRelationships.ContainsKey("document"))
        {
            structure.PendingRelationships["document"] = new List<(string, string, string)>();
        }
        var target = Path.GetFileName(partPath);
        structure.PendingRelationships["document"].Add((rId, Namespaces.RelationshipTypes.Header, target));
        _logger.LogDebug("Created header relationship: {rId} -> {Target}", rId, target);
        
        structure.DirtyParts.Add($"header:{rId}");
        return (rId, header);
    }

    /// <summary>
    /// Creates a new footer part.
    /// </summary>
    public (string rId, XDocument footer) CreateFooterPart(DocumentStructure structure, string type)
    {
        var rId = _idRegistry.GenerateRId("document");
        var footer = CreateEmptyFooter();
        var partPath = GetNextPartPath(structure, "footer");
        var footerPart = new HeaderFooterPart
        {
            RId = rId,
            PartPath = partPath,
            Content = footer,
            PartType = "footer"
        };
        structure.HeaderFooterParts[rId] = footerPart;
        structure.PartRelationships[$"footer:{rId}"] = CreateEmptyRelationships();
        
        // Add relationship to PendingRelationships so it gets written to document.xml.rels
        if (!structure.PendingRelationships.ContainsKey("document"))
        {
            structure.PendingRelationships["document"] = new List<(string, string, string)>();
        }
        var target = Path.GetFileName(partPath);
        structure.PendingRelationships["document"].Add((rId, Namespaces.RelationshipTypes.Footer, target));
        _logger.LogDebug("Created footer relationship: {rId} -> {Target}", rId, target);
        
        structure.DirtyParts.Add($"footer:{rId}");
        return (rId, footer);
    }

    private string GetNextMediaPath(DocumentStructure structure, string extension)
    {
        extension = extension.Trim().TrimStart('.').ToLowerInvariant();
        var supportedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "png", "jpg", "jpeg", "gif", "bmp", "tif", "tiff", "webp"
        };
        if (!supportedExtensions.Contains(extension))
        {
            throw new InvalidCommandException(
                $"Unsupported image format: {extension}",
                "Use png, jpg, jpeg, gif, bmp, tif, tiff, or webp.");
        }

        var occupiedPaths = GetOccupiedPackagePaths(structure);
        const int MaxAttempts = 10000;
        int n = 1;
        string path;
        
        // Check both pending images and what would already exist in package
        do
        {
            path = $"word/media/image{n++}.{extension}";
            
            if (n > MaxAttempts)
            {
                throw new InvalidOperationException(
                    $"Unable to find available media path after {MaxAttempts} attempts. " +
                    $"Document may contain too many images.");
            }
        } while (occupiedPaths.Contains(path) || structure.PendingImages.ContainsKey(path));
        
        return path;
    }

    private static string GetNextPartPath(DocumentStructure structure, string partPrefix)
    {
        var occupiedPaths = GetOccupiedPackagePaths(structure);
        for (var n = 1; n <= 10000; n++)
        {
            var candidate = $"word/{partPrefix}{n}.xml";
            if (!occupiedPaths.Contains(candidate))
            {
                return candidate;
            }
        }

        throw new DocumentCorruptionException(
            $"Unable to allocate a new {partPrefix} part name.");
    }

    private static HashSet<string> GetOccupiedPackagePaths(DocumentStructure structure)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in structure.HeaderFooterParts.Values)
        {
            paths.Add(part.PartPath);
        }
        paths.UnionWith(structure.PendingImages.Keys);

        using var stream = File.OpenRead(structure.FilePath);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        paths.UnionWith(archive.Entries.Select(entry => entry.FullName));
        return paths;
    }

    private static XDocument CreateEmptyRelationships()
    {
        var ns = XNamespace.Get("http://schemas.openxmlformats.org/package/2006/relationships");
        return new XDocument(new XElement(ns + "Relationships"));
    }

    private XElement CreateSeparatorParagraph(string kind)
    {
        var (paraId, textId) = _idRegistry.GenerateParaIds();
        return new XElement(Namespaces.W + "p",
            new XAttribute(Namespaces.W14 + "paraId", paraId),
            new XAttribute(Namespaces.W14 + "textId", textId),
            new XElement(Namespaces.W + "r", new XElement(Namespaces.W + kind)));
    }

    private XDocument CreateEmptyHeader()
    {
        return new XDocument(
            new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(Namespaces.W + "hdr",
                new XAttribute(XNamespace.Xmlns + "w", Namespaces.W),
                new XAttribute(XNamespace.Xmlns + "w14", Namespaces.W14),
                new XAttribute(XNamespace.Xmlns + "r", Namespaces.R)
            )
        );
    }

    private XDocument CreateEmptyFooter()
    {
        return new XDocument(
            new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(Namespaces.W + "ftr",
                new XAttribute(XNamespace.Xmlns + "w", Namespaces.W),
                new XAttribute(XNamespace.Xmlns + "w14", Namespaces.W14),
                new XAttribute(XNamespace.Xmlns + "r", Namespaces.R)
            )
        );
    }

    /// <summary>
    /// Marks a part as dirty (modified).
    /// </summary>
    public void MarkDirty(DocumentStructure structure, string partName)
    {
        structure.DirtyParts.Add(partName);
    }

    /// <summary>
    /// Creates a comments part if it doesn't exist.
    /// </summary>
    public XDocument CreateCommentsPart(DocumentStructure structure)
    {
        if (structure.Comments != null)
            return structure.Comments;

        structure.Comments = new XDocument(
            new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(Namespaces.W + "comments",
                new XAttribute(XNamespace.Xmlns + "w", Namespaces.W),
                new XAttribute(XNamespace.Xmlns + "w14", Namespaces.W14),
                new XAttribute(XNamespace.Xmlns + "r", Namespaces.R)
            )
        );
        structure.PartRelationships["comments"] = CreateEmptyRelationships();
        structure.DirtyParts.Add("comments");
        
        // Add relationship to document
        var rId = _idRegistry.GenerateRId("document");
        if (!structure.PendingRelationships.ContainsKey("document"))
            structure.PendingRelationships["document"] = new List<(string, string, string)>();
        structure.PendingRelationships["document"].Add((rId, Namespaces.RelationshipTypes.Comments, "comments.xml"));
        
        _logger.LogDebug("Created new comments part with relationship {RId}", rId);
        return structure.Comments;
    }

    /// <summary>The part that links comment replies and marks threads resolved, created when missing.</summary>
    public XDocument EnsureCommentsExtendedPart(DocumentStructure structure)
    {
        if (structure.CommentMetadata.TryGetValue("commentsExtended", out var existing)) return existing;
        var part = new XDocument(new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(Namespaces.W15 + "commentsEx", new XAttribute(XNamespace.Xmlns + "w15", Namespaces.W15)));
        var folder = structure.GetPartPath("document");
        structure.PartPaths["commentsExtended"] = folder[..(folder.LastIndexOf('/') + 1)] + "commentsExtended.xml";
        structure.CommentMetadata["commentsExtended"] = part;
        if (!structure.PendingRelationships.TryGetValue("document", out var pending))
            structure.PendingRelationships["document"] = pending = [];
        pending.Add((_idRegistry.GenerateRId("document"), Namespaces.RelationshipTypes.CommentsExtended, "commentsExtended.xml"));
        structure.DirtyParts.Add("commentsExtended");
        return part;
    }

    /// <summary>
    /// Creates a footnotes part if it doesn't exist.
    /// </summary>
    public XDocument CreateFootnotesPart(DocumentStructure structure)
    {
        if (structure.Footnotes != null)
            return structure.Footnotes;

        structure.Footnotes = new XDocument(
            new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(Namespaces.W + "footnotes",
                new XAttribute(XNamespace.Xmlns + "w", Namespaces.W),
                new XAttribute(XNamespace.Xmlns + "w14", Namespaces.W14),
                new XAttribute(XNamespace.Xmlns + "r", Namespaces.R),
                // Standard separator footnotes
                new XElement(Namespaces.W + "footnote",
                    new XAttribute(Namespaces.W + "type", "separator"),
                    new XAttribute(Namespaces.W + "id", "-1"),
                    CreateSeparatorParagraph("separator")),
                new XElement(Namespaces.W + "footnote",
                    new XAttribute(Namespaces.W + "type", "continuationSeparator"),
                    new XAttribute(Namespaces.W + "id", "0"),
                    CreateSeparatorParagraph("continuationSeparator"))
            )
        );
        structure.PartRelationships["footnotes"] = CreateEmptyRelationships();
        structure.DirtyParts.Add("footnotes");
        
        // Add relationship to document
        var rId = _idRegistry.GenerateRId("document");
        if (!structure.PendingRelationships.ContainsKey("document"))
            structure.PendingRelationships["document"] = new List<(string, string, string)>();
        structure.PendingRelationships["document"].Add((rId, Namespaces.RelationshipTypes.Footnotes, "footnotes.xml"));
        
        _logger.LogDebug("Created new footnotes part with relationship {RId}", rId);
        return structure.Footnotes;
    }

    /// <summary>
    /// Creates an endnotes part if it doesn't exist.
    /// </summary>
    public XDocument CreateEndnotesPart(DocumentStructure structure)
    {
        if (structure.Endnotes != null)
            return structure.Endnotes;

        structure.Endnotes = new XDocument(
            new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(Namespaces.W + "endnotes",
                new XAttribute(XNamespace.Xmlns + "w", Namespaces.W),
                new XAttribute(XNamespace.Xmlns + "w14", Namespaces.W14),
                new XAttribute(XNamespace.Xmlns + "r", Namespaces.R),
                // Standard separator endnotes
                new XElement(Namespaces.W + "endnote",
                    new XAttribute(Namespaces.W + "type", "separator"),
                    new XAttribute(Namespaces.W + "id", "-1"),
                    CreateSeparatorParagraph("separator")),
                new XElement(Namespaces.W + "endnote",
                    new XAttribute(Namespaces.W + "type", "continuationSeparator"),
                    new XAttribute(Namespaces.W + "id", "0"),
                    CreateSeparatorParagraph("continuationSeparator"))
            )
        );
        structure.PartRelationships["endnotes"] = CreateEmptyRelationships();
        structure.DirtyParts.Add("endnotes");
        
        // Add relationship to document
        var rId = _idRegistry.GenerateRId("document");
        if (!structure.PendingRelationships.ContainsKey("document"))
            structure.PendingRelationships["document"] = new List<(string, string, string)>();
        structure.PendingRelationships["document"].Add((rId, Namespaces.RelationshipTypes.Endnotes, "endnotes.xml"));
        
        _logger.LogDebug("Created new endnotes part with relationship {RId}", rId);
        return structure.Endnotes;
    }
}
