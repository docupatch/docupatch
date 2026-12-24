namespace DocuPatch.Models;

/// <summary>
/// Tracks the state of an edit session for safety validation.
/// </summary>
public class EditSession
{
    /// <summary>
    /// Fingerprints of non-targeted elements (paraId → content hash).
    /// </summary>
    public Dictionary<string, string> Fingerprints { get; } = new();

    /// <summary>
    /// Ordered list of all paraIds in the document at edit start.
    /// </summary>
    public List<string> OriginalOrder { get; } = new();

    /// <summary>
    /// Set of paraIds that are targets of edit commands.
    /// </summary>
    public HashSet<string> TargetIds { get; } = new();

    /// <summary>
    /// Set of paraIds that were deleted during this session.
    /// </summary>
    public HashSet<string> DeletedIds { get; } = new();

    /// <summary>Comments deleted by a command, as opposed to ones that went with deleted text.</summary>
    public HashSet<string> RemovedCommentIds { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// List of (paraId, insertAfterParaId) for new elements.
    /// </summary>
    public List<(string newId, string afterId)> InsertedIds { get; } = new();

    /// <summary>
    /// Optional: Original XML of fingerprinted elements (for debug mode).
    /// </summary>
    public Dictionary<string, string>? OriginalXml { get; set; }

    /// <summary>
    /// Optional: Element locations for error messages.
    /// </summary>
    public Dictionary<string, string>? ElementLocations { get; set; }
}
