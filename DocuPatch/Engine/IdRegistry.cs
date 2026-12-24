using System.Security.Cryptography;
using System.Xml.Linq;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Engine;

/// <summary>
/// Centralized ID generation for all Word ID types.
/// Tracks IDs per-document to support concurrent document operations.
/// </summary>
public class IdRegistry
{
    private readonly ILogger<IdRegistry> _logger;
    
    // Track IDs per document path to avoid collisions in concurrent scenarios
    private readonly Dictionary<string, DocumentIdSet> _documentIds = new();
    private readonly object _lock = new();
    
    // Current active document path
    private string? _activeDocumentPath;

    public IdRegistry(ILogger<IdRegistry> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Gets or creates the ID set for a document.
    /// </summary>
    private DocumentIdSet GetOrCreateIdSet(string? documentPath = null)
    {
        var path = documentPath ?? _activeDocumentPath ?? "_default";
        
        lock (_lock)
        {
            if (!_documentIds.TryGetValue(path, out var idSet))
            {
                idSet = new DocumentIdSet();
                _documentIds[path] = idSet;
            }
            return idSet;
        }
    }

    /// <summary>
    /// Clears and rebuilds the registry for a specific document.
    /// Does not affect other documents' ID sets.
    /// </summary>
    public void BuildFromDocument(XDocument document, 
        Dictionary<string, HeaderFooterPart> headerFooterParts,
        XDocument? comments,
        XDocument? footnotes,
        XDocument? endnotes,
        XDocument? numbering,
        XDocument? documentRelationships,
        Dictionary<string, XDocument>? partRelationships,
        string? documentPath = null)
    {
        var path = documentPath ?? "_default";
        
        lock (_lock)
        {
            _activeDocumentPath = path;
            
            // Create fresh ID set for this document
            var idSet = new DocumentIdSet();
            _documentIds[path] = idSet;

            // Collect paraIds and textIds from all parts
            CollectParaIds(document, idSet);
            foreach (var part in headerFooterParts.Values)
                CollectParaIds(part.Content, idSet);
            if (comments != null)
                CollectParaIds(comments, idSet);
            if (footnotes != null)
                CollectParaIds(footnotes, idSet);
            if (endnotes != null)
                CollectParaIds(endnotes, idSet);

            // Collect drawing IDs from all parts
            CollectDrawingIds(document, idSet);
            foreach (var part in headerFooterParts.Values)
                CollectDrawingIds(part.Content, idSet);
            if (comments != null) CollectDrawingIds(comments, idSet);
            if (footnotes != null) CollectDrawingIds(footnotes, idSet);
            if (endnotes != null) CollectDrawingIds(endnotes, idSet);

            // Collect numbering IDs
            if (numbering != null)
                CollectNumberingIds(numbering, idSet);

            // A paragraph can carry a numId that numbering.xml does not define (Word shows it as plain
            // text). Such IDs are taken: a new list given one would turn that paragraph into its item.
            CollectReferencedNumIds(document, idSet);
            foreach (var part in headerFooterParts.Values)
                CollectReferencedNumIds(part.Content, idSet);
            if (comments != null) CollectReferencedNumIds(comments, idSet);
            if (footnotes != null) CollectReferencedNumIds(footnotes, idSet);
            if (endnotes != null) CollectReferencedNumIds(endnotes, idSet);

            // Collect bookmark IDs from every content part. Word keeps bookmark IDs unique across
            // the package, and delete_bookmark pairs markers by ID within a part, so an ID reused
            // in a header or note would let one deletion remove another bookmark's end marker.
            CollectBookmarkIds(document, idSet);
            foreach (var part in headerFooterParts.Values)
                CollectBookmarkIds(part.Content, idSet);
            if (comments != null) CollectBookmarkIds(comments, idSet);
            if (footnotes != null) CollectBookmarkIds(footnotes, idSet);
            if (endnotes != null) CollectBookmarkIds(endnotes, idSet);

            // Content control IDs are also unique across the package.
            CollectSdtIds(document, idSet);
            foreach (var part in headerFooterParts.Values)
                CollectSdtIds(part.Content, idSet);
            if (comments != null) CollectSdtIds(comments, idSet);
            if (footnotes != null) CollectSdtIds(footnotes, idSet);
            if (endnotes != null) CollectSdtIds(endnotes, idSet);

            // Collect comment/footnote/endnote reference IDs
            if (comments != null)
                CollectCommentIds(comments, idSet);
            if (footnotes != null)
                CollectFootnoteIds(footnotes, idSet);
            if (endnotes != null)
                CollectEndnoteIds(endnotes, idSet);

            // Collect relationship IDs from all .rels files
            // This is CRITICAL to avoid duplicate rIds on subsequent edits
            if (documentRelationships != null)
            {
                CollectRelationshipIds(documentRelationships, "document", idSet);
            }
            if (partRelationships != null)
            {
                foreach (var (partUri, rels) in partRelationships)
                {
                    CollectRelationshipIds(rels, partUri, idSet);
                }
            }

            _logger.LogDebug("[STAGE] IdRegistry.Build: path={Path}, {ParaCount} paraIds, {DocPrCount} docPrIds, {NumCount} numIds, {RIdCount} rId parts",
                path, idSet.ParaIds.Count, idSet.DocPrIds.Count, idSet.NumIds.Count, idSet.RIdsByPart.Count);
        }
    }

    private static void CollectRelationshipIds(XDocument rels, string partUri, DocumentIdSet idSet)
    {
        var ns = XNamespace.Get("http://schemas.openxmlformats.org/package/2006/relationships");
        var rIds = rels.Descendants(ns + "Relationship")
            .Select(r => r.Attribute("Id")?.Value)
            .Where(id => id != null)
            .Cast<string>()
            .ToList();

        if (rIds.Count > 0)
        {
            if (!idSet.RIdsByPart.TryGetValue(partUri, out var existing))
            {
                existing = new HashSet<string>();
                idSet.RIdsByPart[partUri] = existing;
            }
            foreach (var rId in rIds)
                existing.Add(rId);
        }
    }

    /// <summary>
    /// Culture-invariant integer parse for OOXML ID attributes (some cultures use U+2212 as the
    /// negative sign, which would make note separator IDs such as "-1" unparseable).
    /// </summary>
    private static bool TryParseId(string? value, out int id) =>
        int.TryParse(value, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out id);

    private static void CollectParaIds(XDocument doc, DocumentIdSet idSet)
    {
        foreach (var element in doc.Descendants())
        {
            var paraId = element.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (paraId != null)
                idSet.ParaIds.Add(paraId);

            var textId = element.Attribute(Namespaces.W14 + "textId")?.Value;
            if (textId != null)
                idSet.TextIds.Add(textId);
        }
    }

    private static void CollectDrawingIds(XDocument doc, DocumentIdSet idSet)
    {
        foreach (var docPr in doc.Descendants(Namespaces.Wp + "docPr"))
        {
            if (TryParseId(docPr.Attribute("id")?.Value, out var id))
                idSet.DocPrIds.Add(id);
        }

        foreach (var cNvPr in doc.Descendants(Namespaces.Pic + "cNvPr"))
        {
            if (TryParseId(cNvPr.Attribute("id")?.Value, out var id))
                idSet.PicIds.Add(id);
        }
    }

    private static void CollectNumberingIds(XDocument numbering, DocumentIdSet idSet)
    {
        foreach (var num in numbering.Descendants(Namespaces.W + "num"))
        {
            if (TryParseId(num.Attribute(Namespaces.W + "numId")?.Value, out var id))
                idSet.NumIds.Add(id);
        }

        foreach (var abstractNum in numbering.Descendants(Namespaces.W + "abstractNum"))
        {
            if (TryParseId(abstractNum.Attribute(Namespaces.W + "abstractNumId")?.Value, out var id))
                idSet.AbstractNumIds.Add(id);
        }
    }

    private static void CollectReferencedNumIds(XDocument content, DocumentIdSet idSet)
    {
        foreach (var reference in content.Descendants(Namespaces.W + "numPr").Elements(Namespaces.W + "numId"))
        {
            if (TryParseId(reference.Attribute(Namespaces.W + "val")?.Value, out var id) && id > 0)
                idSet.NumIds.Add(id);
        }
    }

    private static void CollectBookmarkIds(XDocument doc, DocumentIdSet idSet)
    {
        // Include bookmarkEnd so an orphaned end marker's ID is never reused either.
        foreach (var bookmark in doc.Descendants().Where(e =>
                     e.Name == Namespaces.W + "bookmarkStart" || e.Name == Namespaces.W + "bookmarkEnd"))
        {
            if (TryParseId(bookmark.Attribute(Namespaces.W + "id")?.Value, out var id))
                idSet.BookmarkIds.Add(id);
        }
    }

    private static void CollectSdtIds(XDocument doc, DocumentIdSet idSet)
    {
        foreach (var id in doc.Descendants(Namespaces.W + "sdtPr").Elements(Namespaces.W + "id"))
        {
            if (TryParseId(id.Attribute(Namespaces.W + "val")?.Value, out var value))
                idSet.SdtIds.Add(value);
        }
    }

    private static void CollectCommentIds(XDocument comments, DocumentIdSet idSet)
    {
        foreach (var comment in comments.Descendants(Namespaces.W + "comment"))
        {
            if (TryParseId(comment.Attribute(Namespaces.W + "id")?.Value, out var id))
                idSet.CommentIds.Add(id);
        }
    }

    private static void CollectFootnoteIds(XDocument footnotes, DocumentIdSet idSet)
    {
        foreach (var footnote in footnotes.Descendants(Namespaces.W + "footnote"))
        {
            if (TryParseId(footnote.Attribute(Namespaces.W + "id")?.Value, out var id))
                idSet.FootnoteIds.Add(id);
        }
    }

    private static void CollectEndnoteIds(XDocument endnotes, DocumentIdSet idSet)
    {
        foreach (var endnote in endnotes.Descendants(Namespaces.W + "endnote"))
        {
            if (TryParseId(endnote.Attribute(Namespaces.W + "id")?.Value, out var id))
                idSet.EndnoteIds.Add(id);
        }
    }

    /// <summary>
    /// Generates a new unique paraId and textId pair.
    /// </summary>
    public (string paraId, string textId) GenerateParaIds()
    {
        var idSet = GetOrCreateIdSet();

        var paraId = WordIdGenerator.GenerateUnique(idSet.ParaIds);
        var textId = WordIdGenerator.GenerateUnique(idSet.TextIds);
        return (paraId, textId);
    }

    /// <summary>
    /// Generates a new unique paraId.
    /// </summary>
    public string GenerateParaId()
    {
        var idSet = GetOrCreateIdSet();
        return WordIdGenerator.GenerateUnique(idSet.ParaIds);
    }

    /// <summary>
    /// Generates a new unique textId.
    /// </summary>
    public string GenerateTextId()
    {
        var idSet = GetOrCreateIdSet();
        return WordIdGenerator.GenerateUnique(idSet.TextIds);
    }

    /// <summary>
    /// Generates a new docPr id for drawings.
    /// </summary>
    public int GenerateDocPrId()
    {
        var idSet = GetOrCreateIdSet();
        var next = idSet.DocPrIds.Count == 0 ? 1 : idSet.DocPrIds.Max() + 1;
        idSet.DocPrIds.Add(next);
        return next;
    }

    /// <summary>
    /// Generates a new pic id for drawings.
    /// </summary>
    public int GeneratePicId()
    {
        var idSet = GetOrCreateIdSet();
        var next = idSet.PicIds.Count == 0 ? 1 : idSet.PicIds.Max() + 1;
        idSet.PicIds.Add(next);
        return next;
    }

    /// <summary>
    /// Generates a new numId for list instances.
    /// </summary>
    public int GenerateNumId()
    {
        var idSet = GetOrCreateIdSet();
        var next = idSet.NumIds.Count == 0 ? 1 : idSet.NumIds.Max() + 1;
        idSet.NumIds.Add(next);
        return next;
    }

    /// <summary>
    /// Generates a new abstractNumId for list definitions.
    /// </summary>
    public int GenerateAbstractNumId()
    {
        var idSet = GetOrCreateIdSet();
        var next = idSet.AbstractNumIds.Count == 0 ? 0 : idSet.AbstractNumIds.Max() + 1;
        idSet.AbstractNumIds.Add(next);
        return next;
    }

    /// <summary>
    /// Generates a new relationship ID for a specific part.
    /// </summary>
    public string GenerateRId(string partUri)
    {
        var idSet = GetOrCreateIdSet();
        
        if (!idSet.RIdsByPart.TryGetValue(partUri, out var rIds))
        {
            rIds = new HashSet<string>();
            idSet.RIdsByPart[partUri] = rIds;
        }

        int n = 1;
        string rId;
        do
        {
            rId = $"rId{n++}";
        } while (rIds.Contains(rId));
        rIds.Add(rId);
        return rId;
    }

    /// <summary>
    /// Registers existing relationship IDs from a part.
    /// </summary>
    public void RegisterExistingRIds(string partUri, IEnumerable<string> rIds)
    {
        var idSet = GetOrCreateIdSet();
        
        if (!idSet.RIdsByPart.TryGetValue(partUri, out var existing))
        {
            existing = new HashSet<string>();
            idSet.RIdsByPart[partUri] = existing;
        }

        foreach (var rId in rIds)
            existing.Add(rId);
    }

    /// <summary>
    /// Generates a new bookmark ID.
    /// </summary>
    public int GenerateBookmarkId()
    {
        var idSet = GetOrCreateIdSet();
        var next = idSet.BookmarkIds.Count == 0 ? 0 : idSet.BookmarkIds.Max() + 1;
        idSet.BookmarkIds.Add(next);
        return next;
    }

    /// <summary>
    /// Generates a new content control ID. Word assigns these at random, so existing IDs
    /// can sit anywhere in the integer range and counting up from the largest could overflow.
    /// </summary>
    public int GenerateSdtId()
    {
        var idSet = GetOrCreateIdSet();
        int next;
        do
        {
            next = RandomNumberGenerator.GetInt32(1, int.MaxValue);
        } while (!idSet.SdtIds.Add(next));
        return next;
    }

    /// <summary>
    /// Generates a new comment ID.
    /// </summary>
    public int GenerateCommentId()
    {
        var idSet = GetOrCreateIdSet();
        var next = idSet.CommentIds.Count == 0 ? 0 : idSet.CommentIds.Max() + 1;
        idSet.CommentIds.Add(next);
        return next;
    }

    /// <summary>
    /// Generates a new footnote ID.
    /// </summary>
    public int GenerateFootnoteId()
    {
        var idSet = GetOrCreateIdSet();
        var next = idSet.FootnoteIds.Count == 0 ? 1 : idSet.FootnoteIds.Max() + 1;
        idSet.FootnoteIds.Add(next);
        return next;
    }

    /// <summary>
    /// Generates a new endnote ID.
    /// </summary>
    public int GenerateEndnoteId()
    {
        var idSet = GetOrCreateIdSet();
        var next = idSet.EndnoteIds.Count == 0 ? 1 : idSet.EndnoteIds.Max() + 1;
        idSet.EndnoteIds.Add(next);
        return next;
    }

    /// <summary>
    /// Clears all collected IDs for the current active document.
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            if (_activeDocumentPath != null)
            {
                _documentIds.Remove(_activeDocumentPath);
            }
            _activeDocumentPath = null;
        }
    }

    /// <summary>
    /// Clears all collected IDs for all documents.
    /// </summary>
    public void ClearAll()
    {
        lock (_lock)
        {
            _documentIds.Clear();
            _activeDocumentPath = null;
        }
    }

    /// <summary>
    /// Removes ID tracking for a specific document.
    /// </summary>
    public void RemoveDocument(string documentPath)
    {
        lock (_lock)
        {
            _documentIds.Remove(documentPath);
            if (_activeDocumentPath == documentPath)
            {
                _activeDocumentPath = null;
            }
        }
    }

    /// <summary>
    /// Checks if a paraId exists.
    /// </summary>
    public bool HasParaId(string paraId)
    {
        var idSet = GetOrCreateIdSet();
        return idSet.ParaIds.Contains(paraId);
    }

    /// <summary>
    /// Gets all known paraIds.
    /// </summary>
    public IReadOnlySet<string> GetAllParaIds()
    {
        var idSet = GetOrCreateIdSet();
        return idSet.ParaIds;
    }

    /// <summary>
    /// Container for all IDs associated with a single document.
    /// </summary>
    private class DocumentIdSet
    {
        public HashSet<string> ParaIds { get; } = new();
        public HashSet<string> TextIds { get; } = new();
        public HashSet<int> DocPrIds { get; } = new();
        public HashSet<int> PicIds { get; } = new();
        public HashSet<int> NumIds { get; } = new();
        public HashSet<int> AbstractNumIds { get; } = new();
        public HashSet<int> BookmarkIds { get; } = new();
        public HashSet<int> SdtIds { get; } = new();
        public HashSet<int> CommentIds { get; } = new();
        public HashSet<int> FootnoteIds { get; } = new();
        public HashSet<int> EndnoteIds { get; } = new();
        public Dictionary<string, HashSet<string>> RIdsByPart { get; } = new();
    }
}
