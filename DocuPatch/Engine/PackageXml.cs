using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using DocuPatch.Exceptions;

namespace DocuPatch.Engine;

/// <summary>
/// Opens DOCX packages and parses their XML parts within fixed limits, so a small hostile file (a ZIP
/// bomb, or elements nested tens of thousands deep) is refused instead of exhausting memory or time.
/// </summary>
public static class PackageXml
{
    /// <summary>Largest uncompressed XML part.</summary>
    public const long MaxPartBytes = 128L * 1024 * 1024;
    /// <summary>Largest uncompressed total of all XML parts. Pictures and other binaries are not parsed or counted.</summary>
    public const long MaxTotalBytes = 256L * 1024 * 1024;
    /// <summary>Deepest element nesting; far beyond what Word writes.</summary>
    public const int MaxDepth = 1000;

    private const string RelationshipsNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string DefaultMainPart = "word/document.xml";

    /// <summary>
    /// Refuses a package whose XML parts are too large. Call it right after opening, before any entry is
    /// read. The declared sizes can be trusted: .NET never reads an entry past its declared size.
    /// </summary>
    public static void RequireWithinLimits(ZipArchive archive)
    {
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            if (!entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) &&
                !entry.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)) continue;
            if (entry.Length > MaxPartBytes)
                throw LimitExceeded($"Package part {entry.FullName} is {entry.Length / (1024 * 1024)} MB uncompressed; the limit is {MaxPartBytes / (1024 * 1024)} MB");
            total += entry.Length;
            if (total > MaxTotalBytes)
                throw LimitExceeded($"The package's XML parts exceed {MaxTotalBytes / (1024 * 1024)} MB uncompressed");
        }
    }

    /// <summary>Parses a part. Rejects DTDs (which OPC forbids) and excessive nesting.</summary>
    public static XDocument Load(ZipArchiveEntry entry, LoadOptions options = LoadOptions.None)
    {
        if (DeclaredLength(entry) is { } length && length > MaxPartBytes)
            throw LimitExceeded($"Package part {entry.FullName} is {length / (1024 * 1024)} MB uncompressed; the limit is {MaxPartBytes / (1024 * 1024)} MB");

        // Building a tree is slow for very deep nesting, so the depth is checked in a streaming pass first.
        using (var stream = entry.Open())
        using (var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Parse, XmlResolver = null }))
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.DocumentType)
                    throw new DocumentCorruptionException($"Package part {entry.FullName} contains a document type declaration (DTD), which Word documents may not have");
                if (reader.Depth > MaxDepth)
                    throw LimitExceeded($"Package part {entry.FullName} nests elements more than {MaxDepth} levels deep");
            }

        using var content = entry.Open();
        return XDocument.Load(content, options);
    }

    /// <summary>
    /// The entry of a package part. Part names ignore case and percent-encoding, so a ZIP item stored as
    /// "word/Styles.xml" or "word/header%201.xml" is found by any equivalent name.
    /// </summary>
    public static ZipArchiveEntry? FindEntry(ZipArchive archive, string partName) =>
        archive.GetEntry(partName) ?? archive.Entries.FirstOrDefault(entry => PackagePaths.SamePartName(entry.FullName, partName));

    /// <summary>ZIP entry name of the part a package-level relationship points to, by the end of its type; null when there is none.</summary>
    public static string? FindPackagePart(ZipArchive archive, string relationshipTypeSuffix)
    {
        if (FindEntry(archive, "_rels/.rels") is not { } relationships) return null;
        try
        {
            var target = Load(relationships).Root?.Elements(XName.Get("Relationship", RelationshipsNs))
                .FirstOrDefault(r => r.Attribute("Type")?.Value.EndsWith(relationshipTypeSuffix, StringComparison.Ordinal) == true &&
                                     r.Attribute("TargetMode")?.Value != "External")?
                .Attribute("Target")?.Value;
            return string.IsNullOrEmpty(target) ? null : FindEntry(archive, PackagePaths.Resolve("", target))?.FullName;
        }
        catch (XmlException) { return null; } // Unreadable package relationships: callers use the standard name.
    }

    /// <summary>ZIP entry name of the core properties part (title, author, ...).</summary>
    public static string CorePropertiesPart(ZipArchive archive) =>
        FindPackagePart(archive, "/metadata/core-properties") ?? "docProps/core.xml";

    /// <summary>ZIP entry name of the application properties part (company, template, ...).</summary>
    public static string AppPropertiesPart(ZipArchive archive) =>
        FindPackagePart(archive, "/extended-properties") ?? "docProps/app.xml";

    private static long? DeclaredLength(ZipArchiveEntry entry)
    {
        try { return entry.Length; }
        catch (InvalidOperationException) { return null; } // Already opened for update; checked when first read.
    }

    /// <summary>
    /// ZIP entry name of the main document part, found through the package relationships: usually
    /// word/document.xml, but some programs write word/document2.xml. Null when the package has none
    /// in the word folder.
    /// </summary>
    public static string? FindMainPart(ZipArchive archive)
    {
        if (FindPackagePart(archive, "/officeDocument") is { } main && main.StartsWith("word/", StringComparison.OrdinalIgnoreCase))
            return main;
        return FindEntry(archive, DefaultMainPart)?.FullName;
    }

    /// <summary>The main part's name, or <see cref="DocumentCorruptionException"/> when required parts are missing.</summary>
    public static string RequireMainPart(ZipArchive archive, string description)
    {
        if (archive.GetEntry("[Content_Types].xml") != null && FindMainPart(archive) is { } main) return main;
        throw new DocumentCorruptionException(
            $"{description} is missing [Content_Types].xml or a main document part in its word folder (usually {DefaultMainPart})");
    }

    private static DocuPatchException LimitExceeded(string message) => new(message, "DOCUMENT_LIMIT_EXCEEDED",
        "The file is unusually large or malformed. If you trust it, open it in Word, split or simplify it, and save it again. Nothing was changed.");
}
