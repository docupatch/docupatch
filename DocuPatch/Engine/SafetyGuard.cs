using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Engine;

/// <summary>
/// Implements fingerprint-based safety validation.
/// Ensures untouched elements remain byte-for-byte identical.
/// </summary>
public class SafetyGuard
{
    private readonly ILogger<SafetyGuard> _logger;

    public SafetyGuard(ILogger<SafetyGuard> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Begins an edit session by fingerprinting all non-targeted elements.
    /// </summary>
    public EditSession BeginEdit(DocumentStructure structure, HashSet<string> targetIds)
    {
        _logger.LogDebug("[STAGE] SafetyGuard.BeginEdit: {TargetCount} targets", targetIds.Count);

        var session = new EditSession();
        session.TargetIds.UnionWith(targetIds);

        // Build set of all ancestor IDs of targets (to exclude from fingerprinting)
        var ancestorIds = new HashSet<string>();
        foreach (var targetId in targetIds)
        {
            if (structure.AllElements.TryGetValue(targetId, out var tuple))
            {
                var current = tuple.Element.Parent;
                while (current != null)
                {
                    var parentId = current.Attribute(Namespaces.W14 + "paraId")?.Value;
                    if (parentId != null)
                        ancestorIds.Add(parentId);
                    current = current.Parent;
                }
            }
        }

        // Build set of all descendant IDs of targets (to exclude from fingerprinting)
        // This is important for table operations where targeting a row should exclude
        // all paragraphs inside the row's cells from fingerprinting
        var descendantIds = new HashSet<string>();
        foreach (var targetId in targetIds)
        {
            if (structure.AllElements.TryGetValue(targetId, out var tuple))
            {
                foreach (var descendant in tuple.Element.Descendants())
                {
                    var descId = descendant.Attribute(Namespaces.W14 + "paraId")?.Value;
                    if (descId != null)
                        descendantIds.Add(descId);
                }
            }
        }

        // Log exclusions for debugging
        if (ancestorIds.Count > 0)
            _logger.LogDebug("[STAGE] SafetyGuard.BeginEdit: excluding {Count} ancestors of targets", ancestorIds.Count);
        if (descendantIds.Count > 0)
            _logger.LogDebug("[STAGE] SafetyGuard.BeginEdit: excluding {Count} descendants of targets", descendantIds.Count);

        // Fingerprint all non-targeted elements
        foreach (var (paraId, tuple) in structure.AllElements)
        {
            // Skip if this is a target
            if (targetIds.Contains(paraId))
                continue;

            // Skip if this is an ancestor of a target
            if (ancestorIds.Contains(paraId))
                continue;

            // Skip if this is a descendant of a target
            if (descendantIds.Contains(paraId))
                continue;

            // Skip if any ancestor is a target (nested elements - belt and suspenders)
            if (HasTargetAncestor(tuple.Element, targetIds))
                continue;

            var fingerprint = ComputeFingerprint(tuple.Element);
            session.Fingerprints[paraId] = fingerprint;
        }

        // Record original element order
        foreach (var paraId in structure.AllElements.Keys)
        {
            session.OriginalOrder.Add(paraId);
        }

        // Log summary: total elements, targets, excluded, fingerprinted
        var totalElements = structure.AllElements.Count;
        var excluded = targetIds.Count + ancestorIds.Count + descendantIds.Count;
        _logger.LogDebug("[STAGE] SafetyGuard.BeginEdit: {Total} total elements, {Targets} targets, {Excluded} excluded, {Fingerprinted} fingerprinted",
            totalElements, targetIds.Count, excluded, session.Fingerprints.Count);

        return session;
    }

    /// <summary>
    /// Validates that no fingerprinted elements have changed.
    /// </summary>
    public void ValidateNoCollateralDamage(DocumentStructure structure, EditSession session)
    {
        _logger.LogDebug("[STAGE] SafetyGuard.Validate: checking {Count} fingerprints", session.Fingerprints.Count);

        foreach (var (paraId, expectedHash) in session.Fingerprints)
        {
            // Check if element still exists
            if (!structure.AllElements.TryGetValue(paraId, out var tuple))
            {
                throw new CollateralDamageException(
                    $"Element [{paraId}] was deleted unexpectedly.",
                    "ELEMENT_DELETED",
                    paraId);
            }

            // Verify element is still attached to the document
            if (tuple.Element.Document == null)
            {
                // Provide detailed information about the detached element
                var elementType = tuple.Element.Name.LocalName;
                var partName = tuple.Part;
                var textPreview = GetTextPreview(tuple.Element, 50);
                
                _logger.LogError("[STAGE] SafetyGuard.DetachedElement: id={Id}, type={Type}, part={Part}, text=\"{Text}\"",
                    paraId, elementType, partName, textPreview);
                
                throw new CollateralDamageException(
                    $"Element [{paraId}] was detached from the document unexpectedly.\n" +
                    $"Type: {elementType}\n" +
                    $"Part: {partName}\n" +
                    $"Text: \"{textPreview}\"\n\n" +
                    "This is likely a bug in DocuPatch. As a workaround, try:\n" +
                    "1. Close and re-open the document (clears cache)\n" +
                    "2. Use smaller edit batches\n" +
                    "3. Avoid editing elements that contain nested structures",
                    "ELEMENT_DETACHED",
                    paraId);
            }

            // Verify hash matches
            var actualHash = ComputeFingerprint(tuple.Element);
            if (actualHash != expectedHash)
            {
                var preview = GetTextPreview(tuple.Element, 50);
                throw new CollateralDamageException(
                    $"Element [{paraId}] was modified unexpectedly.\n" +
                    $"Type: {tuple.Element.Name.LocalName}\n" +
                    $"Text preview: \"{preview}\"",
                    "ELEMENT_MODIFIED",
                    paraId);
            }
        }

        _logger.LogDebug("[STAGE] SafetyGuard.Validate: all elements intact");
    }

    /// <summary>
    /// Computes SHA256 fingerprint of an element including all descendants.
    /// </summary>
    public string ComputeFingerprint(XElement element)
    {
        // Serialize element with all descendants to canonical XML
        var xml = element.ToString(SaveOptions.DisableFormatting);

        // SHA256 hash → 64-char hex string
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(xml));
        return Convert.ToHexString(bytes);
    }

    private bool HasTargetAncestor(XElement element, HashSet<string> targetIds)
    {
        var current = element.Parent;
        while (current != null)
        {
            var parentId = current.Attribute(Namespaces.W14 + "paraId")?.Value;
            if (parentId != null && targetIds.Contains(parentId))
                return true;
            current = current.Parent;
        }
        return false;
    }

    private string GetTextPreview(XElement element, int maxLength)
    {
        // Collect text and tabs in document order
        var sb = new System.Text.StringBuilder();
        foreach (var descendant in element.Descendants())
        {
            if (descendant.Name == Namespaces.W + "t")
                sb.Append(descendant.Value);
            else if (descendant.Name == Namespaces.W + "tab")
                sb.Append('\t');
        }
        var text = sb.ToString();
        if (text.Length <= maxLength)
            return text;
        return text[..maxLength] + "...";
    }

    /// <summary>
    /// Validates element order hasn't changed unexpectedly.
    /// </summary>
    public void ValidateElementOrder(DocumentStructure structure, EditSession session)
    {
        // Get current order
        var currentOrder = new List<string>();
        foreach (var paraId in structure.AllElements.Keys)
        {
            if (!session.DeletedIds.Contains(paraId))
                currentOrder.Add(paraId);
        }

        // Build expected order (original minus deleted, plus inserted at correct positions)
        var expectedOrder = session.OriginalOrder
            .Where(id => !session.DeletedIds.Contains(id))
            .ToList();

        // Insert new elements at their expected positions
        foreach (var (newId, afterId) in session.InsertedIds)
        {
            var afterIndex = expectedOrder.IndexOf(afterId);
            if (afterIndex >= 0)
                expectedOrder.Insert(afterIndex + 1, newId);
            else
                expectedOrder.Add(newId);
        }

        // Compare (simplified - full comparison would be more complex)
        // For now, just verify all expected elements exist
        foreach (var id in expectedOrder)
        {
            if (!structure.AllElements.ContainsKey(id) && !session.DeletedIds.Contains(id))
            {
                throw new CollateralDamageException(
                    $"Element [{id}] is missing from document.",
                    "ELEMENT_MISSING",
                    id);
            }
        }
    }
}
