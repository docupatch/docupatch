namespace DocuPatch.Engine;

/// <summary>
/// Process-wide safety policy for DocuPatch.
/// </summary>
public sealed class DocuPatchOptions
{
    /// <summary>
    /// When enabled, all edit operations are rejected while exploration remains available.
    /// </summary>
    public bool ReadOnly { get; init; }
}
