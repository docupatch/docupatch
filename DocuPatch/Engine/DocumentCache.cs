using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Engine;

/// <summary>
/// Caches parsed document structures with automatic invalidation and LRU eviction.
/// </summary>
public class DocumentCache
{
    private readonly ILogger<DocumentCache> _logger;
    private readonly Dictionary<string, CacheEntry> _cache = new();
    private readonly LinkedList<string> _lruOrder = new(); // Most recent at end
    private readonly object _lock = new();
    
    /// <summary>
    /// Maximum cache size in bytes (500MB).
    /// </summary>
    public const long MaxCacheBytes = 500 * 1024 * 1024;
    
    /// <summary>
    /// Estimated bytes per element in document structure for size calculation.
    /// </summary>
    private const int EstimatedBytesPerElement = 2048;

    private class CacheEntry
    {
        public required DateTime Mtime { get; init; }
        public required DocumentStructure Document { get; init; }
        public required long EstimatedSize { get; init; }
        public LinkedListNode<string>? LruNode { get; set; }
    }

    public DocumentCache(ILogger<DocumentCache> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Gets a cached document or returns null if not cached or stale.
    /// Updates LRU order on access.
    /// </summary>
    public DocumentStructure? Get(string path)
    {
        var normalizedPath = Path.GetFullPath(path);
        
        lock (_lock)
        {
            if (!_cache.TryGetValue(normalizedPath, out var entry))
            {
                _logger.LogDebug("[STAGE] DocumentCache.Get: miss path={Path}", path);
                return null;
            }

            try
            {
                var currentMtime = File.GetLastWriteTimeUtc(normalizedPath);
                if (currentMtime != entry.Mtime || !File.Exists(normalizedPath) ||
                    (entry.Document.SourceVersion != null && entry.Document.SourceVersion != FileVersion.Capture(normalizedPath)))
                {
                    _logger.LogDebug("[STAGE] DocumentCache.Get: stale path={Path} (modified externally)", path);
                    RemoveEntry(normalizedPath, entry);
                    return null;
                }

                // Update LRU order - move to end (most recently used)
                UpdateLruOrder(normalizedPath, entry);

                _logger.LogDebug("[STAGE] DocumentCache.Get: hit path={Path}", path);
                return entry.Document;
            }
            catch (FileNotFoundException)
            {
                RemoveEntry(normalizedPath, entry);
                return null;
            }
        }
    }

    /// <summary>
    /// Stores a document structure in the cache.
    /// Evicts LRU entries if cache exceeds size limit.
    /// </summary>
    public void Set(string path, DocumentStructure doc)
    {
        var normalizedPath = Path.GetFullPath(path);
        
        lock (_lock)
        {
            try
            {
                var mtime = File.GetLastWriteTimeUtc(normalizedPath);
                doc.FilePath = normalizedPath;
                doc.LastModified = mtime;

                var estimatedSize = EstimateDocumentSize(doc);

                // Remove existing entry if present
                if (_cache.TryGetValue(normalizedPath, out var existingEntry))
                {
                    RemoveEntry(normalizedPath, existingEntry);
                }

                // Evict LRU entries until we have room
                EvictIfNeeded(estimatedSize);

                // Add new entry
                var entry = new CacheEntry
                {
                    Mtime = mtime,
                    Document = doc,
                    EstimatedSize = estimatedSize
                };
                entry.LruNode = _lruOrder.AddLast(normalizedPath);
                _cache[normalizedPath] = entry;

                _logger.LogDebug("[STAGE] DocumentCache.Set: cached path={Path}, size={Size}KB, total={Count} entries", 
                    path, estimatedSize / 1024, _cache.Count);
            }
            catch (FileNotFoundException)
            {
                // File was deleted, don't cache
            }
        }
    }

    /// <summary>
    /// Updates the cache after an edit operation.
    /// </summary>
    public void UpdateAfterEdit(string path, DocumentStructure updatedDoc)
    {
        var normalizedPath = Path.GetFullPath(path);
        
        lock (_lock)
        {
            try
            {
                var mtime = File.GetLastWriteTimeUtc(normalizedPath);
                updatedDoc.FilePath = normalizedPath;
                updatedDoc.LastModified = mtime;

                var estimatedSize = EstimateDocumentSize(updatedDoc);

                // Remove existing entry if present
                if (_cache.TryGetValue(normalizedPath, out var existingEntry))
                {
                    RemoveEntry(normalizedPath, existingEntry);
                }

                // Evict LRU entries until we have room
                EvictIfNeeded(estimatedSize);

                // Add updated entry
                var entry = new CacheEntry
                {
                    Mtime = mtime,
                    Document = updatedDoc,
                    EstimatedSize = estimatedSize
                };
                entry.LruNode = _lruOrder.AddLast(normalizedPath);
                _cache[normalizedPath] = entry;

                _logger.LogDebug("[STAGE] DocumentCache.UpdateAfterEdit: path={Path}", path);
            }
            catch (FileNotFoundException)
            {
                // File was deleted
            }
        }
    }

    /// <summary>
    /// Removes a document from the cache.
    /// </summary>
    public void Invalidate(string path)
    {
        var normalizedPath = Path.GetFullPath(path);
        
        lock (_lock)
        {
            if (_cache.TryGetValue(normalizedPath, out var entry))
            {
                RemoveEntry(normalizedPath, entry);
                _logger.LogDebug("Invalidated cache for {Path}", path);
            }
        }
    }

    /// <summary>
    /// Clears the entire cache.
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            _cache.Clear();
            _lruOrder.Clear();
            _logger.LogInformation("Cache cleared");
        }
    }

    /// <summary>
    /// Gets the current estimated cache size in bytes.
    /// </summary>
    public long GetCurrentSizeBytes()
    {
        lock (_lock)
        {
            return _cache.Values.Sum(e => e.EstimatedSize);
        }
    }

    /// <summary>
    /// Gets the current number of cached documents.
    /// </summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _cache.Count;
            }
        }
    }

    private void RemoveEntry(string path, CacheEntry entry)
    {
        _cache.Remove(path);
        if (entry.LruNode != null)
        {
            _lruOrder.Remove(entry.LruNode);
        }
    }

    private void UpdateLruOrder(string path, CacheEntry entry)
    {
        if (entry.LruNode != null)
        {
            _lruOrder.Remove(entry.LruNode);
        }
        entry.LruNode = _lruOrder.AddLast(path);
    }

    private void EvictIfNeeded(long newEntrySize)
    {
        var currentSize = _cache.Values.Sum(e => e.EstimatedSize);
        var targetSize = MaxCacheBytes - newEntrySize;

        while (currentSize > targetSize && _lruOrder.Count > 0)
        {
            var oldestPath = _lruOrder.First?.Value;
            if (oldestPath == null) break;

            if (_cache.TryGetValue(oldestPath, out var entry))
            {
                currentSize -= entry.EstimatedSize;
                RemoveEntry(oldestPath, entry);
                _logger.LogDebug("[STAGE] DocumentCache.Evict: evicted LRU path={Path}, freed={Size}KB", 
                    oldestPath, entry.EstimatedSize / 1024);
            }
            else
            {
                // Orphaned LRU node, remove it
                _lruOrder.RemoveFirst();
            }
        }
    }

    private static long EstimateDocumentSize(DocumentStructure doc)
    {
        // Estimate based on element count - each element has XML, attributes, etc.
        long size = doc.AllElements.Count * EstimatedBytesPerElement;
        
        // Add overhead for headers/footers
        size += doc.HeaderFooterParts.Count * 4096;
        
        // Add overhead for other parts
        if (doc.Comments != null) size += 8192;
        if (doc.Footnotes != null) size += 8192;
        if (doc.Endnotes != null) size += 8192;
        if (doc.Numbering != null) size += 16384;
        if (doc.Styles != null) size += 32768;
        
        // Minimum size
        return Math.Max(size, 16384);
    }
}
