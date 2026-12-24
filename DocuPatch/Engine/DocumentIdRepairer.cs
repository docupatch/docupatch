using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using DocuPatch.Exceptions;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Engine;

/// <summary>
/// Adds missing Word paragraph/row identity metadata to supported content parts.
/// Existing IDs and document content are preserved.
/// </summary>
public sealed class DocumentIdRepairer
{
    private readonly ILogger<DocumentIdRepairer> _logger;

    public DocumentIdRepairer(ILogger<DocumentIdRepairer> logger)
    {
        _logger = logger;
    }

    /// <param name="packageBytes">The document.</param>
    /// <param name="outputPath">Where it will be saved, when known: the package type then follows its extension, as for any save.</param>
    public DocumentIdRepairOutcome Repair(byte[] packageBytes, string? outputPath = null)
    {
        ArgumentNullException.ThrowIfNull(packageBytes);

        try
        {
            using var packageStream = new MemoryStream();
            packageStream.Write(packageBytes);
            packageStream.Position = 0;

            var outcome = new DocumentIdRepairOutcome();
            using (var archive = new ZipArchive(packageStream, ZipArchiveMode.Update, leaveOpen: true))
            {
                PackageXml.RequireWithinLimits(archive);
                PackageXml.RequireMainPart(archive, "Document package");
                if (outputPath != null)
                    PackageKind.RequireCompatibleOutput(TemplateFiller.ReadMainContentType(archive), outputPath);

                // The reader's registration order (document, headers/footers in relationship order,
                // comments, footnotes, endnotes), so the copy that explore resolved keeps its ID.
                var partNames = GetContentPartNames(archive);

                var parts = new List<(string Name, XDocument Document)>();
                var usedParaIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var usedTextIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var partName in partNames)
                {
                    var entry = PackageXml.FindEntry(archive, partName)!;
                    var document = LoadXml(entry);
                    parts.Add((partName, document));

                    // Include mc:Fallback copies so newly generated IDs never collide with them.
                    foreach (var element in document.Descendants())
                    {
                        var paraId = element.Attribute(Namespaces.W14 + "paraId")?.Value;
                        if (!string.IsNullOrWhiteSpace(paraId))
                        {
                            usedParaIds.Add(paraId);
                        }

                        var textId = element.Attribute(Namespaces.W14 + "textId")?.Value;
                        if (!string.IsNullOrWhiteSpace(textId))
                        {
                            usedTextIds.Add(textId);
                        }
                    }
                }

                // Addressable IDs (outside mc:Fallback) seen so far; the reader registers the first copy,
                // so every later copy of an ID gets a fresh one. Unique IDs are never changed.
                var seenParaIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (partName, document) in parts)
                {
                    var partModified = false;
                    foreach (var element in DocumentReader.AddressableDescendants(document.Root!))
                    {
                        var existingParaId = element.Attribute(Namespaces.W14 + "paraId")?.Value;
                        if (existingParaId != null && !seenParaIds.Add(existingParaId))
                        {
                            var freshId = WordIdGenerator.GenerateUnique(usedParaIds);
                            element.SetAttributeValue(Namespaces.W14 + "paraId", freshId);
                            seenParaIds.Add(freshId);
                            outcome.DuplicateIdsReplaced++;
                            partModified = true;
                        }
                    }

                    foreach (var element in GetAddressableElements(document))
                    {
                        // Out-of-range or malformed IDs (00000000, 80000000-FFFFFFFF, wrong length) are
                        // replaced: Word does not accept them, so they are not stable targets.
                        if (element.Attribute(Namespaces.W14 + "paraId") is { } invalidId &&
                            !WordIdGenerator.IsValidParaId(invalidId.Value))
                        {
                            invalidId.Value = WordIdGenerator.GenerateUnique(usedParaIds);
                            outcome.InvalidIdsReplaced++;
                            partModified = true;
                        }

                        if (element.Attribute(Namespaces.W14 + "paraId") == null)
                        {
                            element.Add(new XAttribute(
                                Namespaces.W14 + "paraId",
                                WordIdGenerator.GenerateUnique(usedParaIds)));

                            if (element.Name == Namespaces.W + "tr")
                            {
                                outcome.RowIdsAdded++;
                            }
                            else
                            {
                                outcome.ParagraphIdsAdded++;
                            }

                            partModified = true;
                        }

                        if (element.Attribute(Namespaces.W14 + "textId") == null)
                        {
                            element.Add(new XAttribute(
                                Namespaces.W14 + "textId",
                                WordIdGenerator.GenerateUnique(usedTextIds)));
                            outcome.TextIdsAdded++;
                            partModified = true;
                        }
                    }

                    if (!partModified)
                    {
                        continue;
                    }

                    EnsureWord2010CompatibilityNamespaces(document, partName);
                    outcome.ModifiedParts.Add(partName);
                }

                foreach (var (partName, document) in parts.Where(part => outcome.ModifiedParts.Contains(part.Name)))
                {
                    ReplaceXmlEntry(archive, partName, document);
                }

                if (outputPath != null) TemplateFiller.EnsureMainContentType(archive, outputPath);
            }

            outcome.PackageBytes = packageStream.ToArray();
            ValidateOutcome(outcome);

            _logger.LogInformation(
                "[STAGE] DocumentIdRepairer.Complete: paragraphs={Paragraphs}, rows={Rows}, textIds={TextIds}, duplicates={Duplicates}, parts={Parts}",
                outcome.ParagraphIdsAdded,
                outcome.RowIdsAdded,
                outcome.TextIdsAdded,
                outcome.DuplicateIdsReplaced,
                outcome.ModifiedParts.Count);

            return outcome;
        }
        catch (DocuPatchException)
        {
            throw;
        }
        catch (InvalidDataException ex)
        {
            throw new DocumentCorruptionException("Document is not a valid DOCX ZIP package", ex);
        }
        catch (XmlException ex)
        {
            throw new DocumentCorruptionException("Document contains invalid XML", ex);
        }
    }

    /// <summary>
    /// Publishes the package atomically. Returns the path of a retained recovery copy of the
    /// previous file when it could not be removed after a successful save; otherwise null.
    /// </summary>
    public static string? WriteAtomically(byte[] packageBytes, string targetPath, FileVersion? expectedVersion = null)
    {
        ArgumentNullException.ThrowIfNull(packageBytes);
        var fullTargetPath = Path.GetFullPath(targetPath);
        expectedVersion ??= FileVersion.Capture(fullTargetPath);
        var targetDirectory = Path.GetDirectoryName(fullTargetPath);
        if (string.IsNullOrWhiteSpace(targetDirectory) || !Directory.Exists(targetDirectory))
        {
            throw new InvalidCommandException(
                $"Output directory does not exist: {targetDirectory ?? "(none)"}");
        }

        var tempPath = FileVersion.SiblingPath(FileVersion.ResolveFinalTarget(fullTargetPath), ".tmp");

        try
        {
            using (var stream = new FileStream(
                       tempPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 81920,
                       FileOptions.WriteThrough))
            {
                stream.Write(packageBytes);
                stream.Flush(flushToDisk: true);
            }

            return FileVersion.Commit(tempPath, fullTargetPath, expectedVersion);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private static IEnumerable<XElement> GetAddressableElements(XDocument document)
    {
        return document
            .Descendants()
            .Where(element => element.Name == Namespaces.W + "p" ||
                              element.Name == Namespaces.W + "tr");
    }

    /// <summary>
    /// ZIP entry names of the content parts the reader loads, found through the main document's
    /// relationships (so non-standard part names are included) and in the reader's registration order:
    /// the document, headers and footers in relationship order (each part once), then comments,
    /// footnotes, and endnotes. Template fill uses the same part list.
    /// </summary>
    internal static List<string> GetContentPartNames(ZipArchive archive)
    {
        var mainPart = PackageXml.RequireMainPart(archive, "Document package");
        var names = new List<string> { mainPart };
        var relationshipsEntry = PackageXml.FindEntry(archive, PackagePaths.Relationships(mainPart));
        if (relationshipsEntry == null) return names;

        var relationships = LoadXml(relationshipsEntry).Root?
            .Elements(XNamespace.Get("http://schemas.openxmlformats.org/package/2006/relationships") + "Relationship")
            .Where(r => r.Attribute("TargetMode")?.Value != "External")
            .Select(r => (Type: r.Attribute("Type")?.Value, Target: r.Attribute("Target")?.Value))
            .Where(r => r.Type != null && r.Target != null)
            .ToList() ?? [];

        void AddParts(params string[] types)
        {
            foreach (var (type, target) in relationships.Where(r => types.Contains(r.Type)))
            {
                var path = PackagePaths.Resolve(mainPart, target!);
                var entry = archive.Entries.FirstOrDefault(e => PackagePaths.SamePartName(e.FullName, path));
                if (entry != null && !names.Contains(entry.FullName, StringComparer.OrdinalIgnoreCase))
                    names.Add(entry.FullName);
            }
        }

        AddParts(Namespaces.RelationshipTypes.Header, Namespaces.RelationshipTypes.Footer);
        AddParts(Namespaces.RelationshipTypes.Comments);
        AddParts(Namespaces.RelationshipTypes.Footnotes);
        AddParts(Namespaces.RelationshipTypes.Endnotes);

        // Unreferenced parts with standard names are repaired too (after the loaded parts, so they never
        // take an ID from a part explore shows); Word ignores them, but IDs keep them consistent if relinked.
        names.AddRange(archive.Entries.Select(e => e.FullName)
            .Where(IsStandardContentPartName)
            .Where(name => !names.Contains(name, StringComparer.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal));
        return names;
    }

    private static bool IsStandardContentPartName(string partName) =>
        partName.Equals("word/comments.xml", StringComparison.OrdinalIgnoreCase) ||
        partName.Equals("word/footnotes.xml", StringComparison.OrdinalIgnoreCase) ||
        partName.Equals("word/endnotes.xml", StringComparison.OrdinalIgnoreCase) ||
        ((partName.StartsWith("word/header", StringComparison.OrdinalIgnoreCase) ||
          partName.StartsWith("word/footer", StringComparison.OrdinalIgnoreCase)) &&
         partName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));

    private static void EnsureWord2010CompatibilityNamespaces(XDocument document, string partName)
    {
        var root = document.Root
            ?? throw new DocumentCorruptionException($"XML part has no root element: {partName}");

        var existingW14 = root.Attributes()
            .FirstOrDefault(attribute => attribute.IsNamespaceDeclaration &&
                                         attribute.Name.LocalName == "w14");
        if (existingW14 != null && existingW14.Value != Namespaces.W14.NamespaceName)
        {
            throw new DocumentCorruptionException(
                $"XML part binds the w14 prefix to an unexpected namespace: {partName}");
        }

        root.SetAttributeValue(XNamespace.Xmlns + "w14", Namespaces.W14.NamespaceName);
        root.SetAttributeValue(XNamespace.Xmlns + "mc", Namespaces.Mc.NamespaceName);

        var ignorableAttribute = root.Attribute(Namespaces.Mc + "Ignorable");
        var ignorablePrefixes = (ignorableAttribute?.Value ?? string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .ToList();
        if (!ignorablePrefixes.Contains("w14", StringComparer.Ordinal))
        {
            ignorablePrefixes.Add("w14");
        }

        root.SetAttributeValue(Namespaces.Mc + "Ignorable", string.Join(" ", ignorablePrefixes));
    }

    private static XDocument LoadXml(ZipArchiveEntry entry)
    {
        return PackageXml.Load(entry, LoadOptions.PreserveWhitespace);
    }

    private static void ReplaceXmlEntry(ZipArchive archive, string partName, XDocument document)
    {
        if (PackageXml.FindEntry(archive, partName) is { } existing)
        {
            partName = existing.FullName;
            existing.Delete();
        }
        var entry = archive.CreateEntry(partName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        var settings = new XmlWriterSettings
        {
            Encoding = new System.Text.UTF8Encoding(false),
            OmitXmlDeclaration = false,
            Indent = false
        };
        using var writer = XmlWriter.Create(stream, settings);
        document.Save(writer);
    }

    private static void ValidateOutcome(DocumentIdRepairOutcome outcome)
    {
        if (!outcome.HasChanges)
        {
            return;
        }

        using var stream = new MemoryStream(outcome.PackageBytes);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var addressableIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in GetContentPartNames(archive).Select(name => PackageXml.FindEntry(archive, name)!))
        {
            var document = LoadXml(entry);
            foreach (var element in DocumentReader.AddressableDescendants(document.Root!))
            {
                var paraId = element.Attribute(Namespaces.W14 + "paraId")?.Value;
                if (paraId != null && !addressableIds.Add(paraId))
                {
                    throw new DocumentCorruptionException(
                        $"Repair validation failed: duplicate paragraph ID {paraId} remains in {entry.FullName}");
                }
            }

            foreach (var element in GetAddressableElements(document))
            {
                if (element.Attribute(Namespaces.W14 + "paraId") is not { } paraId ||
                    !WordIdGenerator.IsValidParaId(paraId.Value) ||
                    element.Attribute(Namespaces.W14 + "textId") == null)
                {
                    throw new DocumentCorruptionException(
                        $"Repair validation failed for XML part: {entry.FullName}");
                }
            }
        }
    }
}

public sealed class DocumentIdRepairOutcome
{
    public byte[] PackageBytes { get; set; } = Array.Empty<byte>();
    public int ParagraphIdsAdded { get; set; }
    public int RowIdsAdded { get; set; }
    public int TextIdsAdded { get; set; }
    /// <summary>Later copies of a repeated w14:paraId that received a fresh ID.</summary>
    public int DuplicateIdsReplaced { get; set; }
    /// <summary>Paragraph/row IDs outside Word's valid range that received a fresh ID.</summary>
    public int InvalidIdsReplaced { get; set; }
    public List<string> ModifiedParts { get; } = new();
    public bool HasChanges => ParagraphIdsAdded > 0 || RowIdsAdded > 0 || TextIdsAdded > 0 ||
        DuplicateIdsReplaced > 0 || InvalidIdsReplaced > 0;
}
