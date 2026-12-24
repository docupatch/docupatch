namespace DocuPatch.Models;

/// <summary>
/// Describes what a caller intends to do with a loaded document.
/// </summary>
public enum DocumentAccessMode
{
    ReadOnly,
    Editable,
    /// <summary>Editable, with every difference saved as a tracked change; pending changes are allowed.</summary>
    Tracked
}
