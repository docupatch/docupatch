namespace DocuPatch.Exceptions;

/// <summary>
/// Base exception for all DocuPatch exceptions.
/// All exceptions include:
/// - Error code (for programmatic matching)
/// - Human-readable message
/// - Suggestion for resolution
/// - Relevant context (IDs, paths, etc.)
/// </summary>
public class DocuPatchException : Exception
{
    public string ErrorCode { get; }
    public string? Suggestion { get; }
    public Dictionary<string, object>? Context { get; }

    public DocuPatchException(string message, string errorCode, string? suggestion = null, Dictionary<string, object>? context = null)
        : base(message)
    {
        ErrorCode = errorCode;
        Suggestion = suggestion;
        Context = context;
    }

    public DocuPatchException(string message, string errorCode, Exception innerException, string? suggestion = null, Dictionary<string, object>? context = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        Suggestion = suggestion;
        Context = context;
    }

    /// <summary>
    /// Formats the exception for MCP response output.
    /// </summary>
    public virtual string ToFormattedString()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"✗ [{ErrorCode}] {Message}");
        
        if (Suggestion != null)
        {
            sb.AppendLine($"  Suggestion: {Suggestion}");
        }
        
        if (Context != null)
        {
            foreach (var (key, value) in Context)
            {
                if (value is IEnumerable<string> list)
                {
                    sb.AppendLine($"  {key}: {string.Join(", ", list.Take(10))}");
                }
                else if (value != null)
                {
                    sb.AppendLine($"  {key}: {value}");
                }
            }
        }
        
        return sb.ToString();
    }
}

/// <summary>
/// Thrown when a command contains invalid syntax or unknown keys.
/// </summary>
public class InvalidCommandException : DocuPatchException
{
    public string? UnknownKey { get; }
    public string? SuggestedKey { get; }

    public InvalidCommandException(string message, string? suggestion = null)
        : base(message, "INVALID_COMMAND", suggestion)
    {
    }

    public InvalidCommandException(string message, string? unknownKey, string? suggestedKey, IEnumerable<string>? validKeys = null)
        : base(
            message, 
            "INVALID_COMMAND", 
            suggestedKey != null ? $"Did you mean '{suggestedKey}'?" : "Check the command documentation for valid keys",
            validKeys != null ? new Dictionary<string, object> { ["valid_keys"] = validKeys.ToList() } : null)
    {
        UnknownKey = unknownKey;
        SuggestedKey = suggestedKey;
    }
}

/// <summary>
/// Thrown when a target element ID doesn't exist.
/// </summary>
public class ElementNotFoundException : DocuPatchException
{
    public string ElementId { get; }

    public ElementNotFoundException(string elementId, IEnumerable<string>? availableIds = null)
        : base(
            $"Element '{elementId}' not found in document",
            "ELEMENT_NOT_FOUND",
            "Use explore() to get current element IDs",
            availableIds != null ? new Dictionary<string, object>
            {
                ["requested_id"] = elementId,
                ["available_ids"] = availableIds.Take(10).ToList()
            } : null)
    {
        ElementId = elementId;
    }
}

/// <summary>
/// Thrown when the document structure is invalid or corrupted.
/// </summary>
public class DocumentCorruptionException : DocuPatchException
{
    public DocumentCorruptionException(string message)
        : base(message, "DOCUMENT_CORRUPTION", "The document may need to be repaired in Word")
    {
    }

    public DocumentCorruptionException(string message, Exception innerException)
        : base(message, "DOCUMENT_CORRUPTION", innerException, "The document may need to be repaired in Word")
    {
    }
}

/// <summary>
/// Thrown when safety validation fails (collateral damage detected).
/// </summary>
public class CollateralDamageException : DocuPatchException
{
    public string? AffectedId { get; }

    public CollateralDamageException(string message, string errorCode, string? affectedId = null)
        : base(message, errorCode, "No changes were saved. Original document is unchanged.")
    {
        AffectedId = affectedId;
    }
}

/// <summary>
/// Thrown when a document doesn't meet requirements (e.g., missing w14:paraId).
/// </summary>
public class UnsupportedDocumentException : DocuPatchException
{
    public UnsupportedDocumentException(string message, string errorCode, string? suggestion = null)
        : base(message, errorCode, suggestion ?? "Please open and re-save the document in Word 2010 or later")
    {
    }
}

/// <summary>
/// Thrown when an edit is requested while the server is running read-only.
/// </summary>
public class ReadOnlyModeException : DocuPatchException
{
    public ReadOnlyModeException()
        : base(
            "DocuPatch is running in read-only mode. Edit operations are disabled.",
            "READ_ONLY_MODE",
            "Restart DocuPatch without --read-only to enable editing.")
    {
    }
}

/// <summary>
/// Thrown when a relationship operation fails.
/// </summary>
public class RelationshipException : DocuPatchException
{
    public RelationshipException(string message)
        : base(message, "RELATIONSHIP_ERROR")
    {
    }

    public RelationshipException(string message, string? relationType, string? targetPath)
        : base(message, "RELATIONSHIP_ERROR", "Check that the target exists and is accessible",
            new Dictionary<string, object>
            {
                ["relationship_type"] = relationType ?? "unknown",
                ["target_path"] = targetPath ?? "unknown"
            })
    {
    }
}

/// <summary>
/// Thrown when a document file is not found.
/// </summary>
public class DocumentNotFoundException : DocuPatchException
{
    public string FilePath { get; }

    public DocumentNotFoundException(string filePath)
        : base($"Document not found: {filePath}", "DOCUMENT_NOT_FOUND", "Verify the file path is correct",
            new Dictionary<string, object> { ["file_path"] = filePath })
    {
        FilePath = filePath;
    }
}

/// <summary>
/// Thrown when another program (typically Word) holds the document open, so it cannot be read or
/// saved. This is an expected condition, not a DocuPatch bug: closing the file and retrying fixes it.
/// </summary>
public class FileLockedException : DocuPatchException
{
    public string FilePath { get; }

    /// <summary>The editor's owner file (Word's "~$...", LibreOffice's ".~lock...#") found beside the document, when there is one.</summary>
    public string? LockFile { get; }

    public FileLockedException(string filePath, string? lockFile, Exception? innerException = null)
        : base(
            lockFile != null
                ? $"The document is open in {EditorName(lockFile)} (lock file {Path.GetFileName(lockFile)} found): {filePath}"
                : $"The document is open in another program, which is blocking DocuPatch from reading or saving it: {filePath}",
            "FILE_LOCKED",
            innerException ?? new IOException(filePath),
            lockFile != null
                ? $"Close it in {EditorName(lockFile)}, then retry. If no program has it open, the lock file is left over " +
                  $"from a crash: delete {lockFile} and retry. Nothing was changed."
                : "Close it in the program that has it open, then retry. Nothing was changed.",
            new Dictionary<string, object> { ["file_path"] = filePath })
    {
        FilePath = filePath;
        LockFile = lockFile;
    }

    /// <summary>
    /// A <see cref="FileLockedException"/> for <paramref name="exception"/> when it (or an exception it wraps)
    /// is a sharing or lock violation; otherwise null. The locked path is taken from the I/O error's message
    /// when it names one, else the first of <paramref name="candidatePaths"/>.
    /// </summary>
    public static FileLockedException? From(Exception exception, params string?[] candidatePaths)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is FileLockedException locked) return locked;
            if (current is not IOException io || current is FileNotFoundException or DirectoryNotFoundException) continue;
            if (!IsLockViolation(io.HResult)) continue;

            // The error names the file it could not open; that may be the document itself, or a temporary
            // or recovery file beside it, which still means the document (a candidate) is in use.
            var named = PathInMessage(io.Message);
            var candidates = candidatePaths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Path.GetFullPath(p!)).ToList();
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var document = candidates.FirstOrDefault(c => named != null && string.Equals(c, named, comparison))
                ?? candidates.FirstOrDefault(c => named == null ||
                    string.Equals(Path.GetDirectoryName(c), Path.GetDirectoryName(named), comparison))
                ?? named;
            return document == null ? null : new FileLockedException(document, FindEditorLockFile(document), io);
        }
        return null;
    }

    /// <summary>
    /// Whether an I/O error's HResult is a sharing or lock violation. Windows reports
    /// ERROR_SHARING_VIOLATION (32) or ERROR_LOCK_VIOLATION (33) as HRESULTs. On Unix, .NET enforces
    /// FileShare with advisory flock() and reports a conflict as the raw errno EWOULDBLOCK (11 on Linux,
    /// 35 on macOS/BSD); raw errnos 32 and 33 there are EPIPE and EDOM, so only the full HRESULTs count.
    /// A Windows file server (SMB/CIFS mount) reports a file another client has open as EBUSY (16).
    /// </summary>
    private static bool IsLockViolation(int hResult)
    {
        if (OperatingSystem.IsWindows()) return (hResult & 0xFFFF) is 32 or 33;
        if (hResult is unchecked((int)0x80070020) or unchecked((int)0x80070021)) return true;
        const int eBusy = 16; // the same on Linux and macOS/BSD
        return UnixWouldBlockErrno is { } wouldBlock && (hResult == wouldBlock || hResult == eBusy);
    }

    private static int? UnixWouldBlockErrno =>
        OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() ? 11
        : OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst() || OperatingSystem.IsIOS() ||
          OperatingSystem.IsTvOS() || OperatingSystem.IsFreeBSD() ? 35
        : null;

    private static string? PathInMessage(string message)
    {
        var start = message.IndexOf('\'');
        var end = start >= 0 ? message.IndexOf('\'', start + 1) : -1;
        if (end <= start + 1) return null;
        try { return Path.GetFullPath(message[(start + 1)..end]); }
        catch (Exception) { return null; }
    }

    /// <summary>The owner file an editor keeps beside an open document (Word's, then LibreOffice's), when it exists.</summary>
    public static string? FindEditorLockFile(string documentPath) =>
        FindWordLockFile(documentPath) ?? FindLibreOfficeLockFile(documentPath);

    private static string EditorName(string lockFile) =>
        Path.GetFileName(lockFile).StartsWith(".~lock.", StringComparison.Ordinal) ? "LibreOffice" : "Microsoft Word";

    /// <summary>LibreOffice's owner file for <paramref name="documentPath"/> (".~lock.NAME#") when it exists.</summary>
    private static string? FindLibreOfficeLockFile(string documentPath)
    {
        try
        {
            var directory = Path.GetDirectoryName(documentPath);
            var name = Path.GetFileName(documentPath);
            if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(name)) return null;
            var lockFile = Path.Combine(directory, $".~lock.{name}#");
            return File.Exists(lockFile) ? lockFile : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Word's owner file for <paramref name="documentPath"/>, when it exists. Word names it from the name
    /// without its extension: up to 6 characters get a "~$" prefix, 7 lose their first character to it,
    /// and 8 or more their first two. Names that differ only in those characters share one owner file, as
    /// they do for Word itself.
    /// </summary>
    public static string? FindWordLockFile(string documentPath)
    {
        try
        {
            var directory = Path.GetDirectoryName(documentPath);
            var name = Path.GetFileName(documentPath);
            if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(name)) return null;
            var baseLength = Path.GetFileNameWithoutExtension(name).Length;
            var ownerFile = Path.Combine(directory, "~$" + name[Math.Clamp(baseLength - 6, 0, 2)..]);
            return File.Exists(ownerFile) ? ownerFile : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}

/// <summary>
/// Thrown when a style is not found in the document.
/// </summary>
public class StyleNotFoundException : DocuPatchException
{
    public string StyleName { get; }

    /// <param name="role">What the style is for, e.g. "Base style" or "Target style"; "Style" by default.</param>
    public StyleNotFoundException(string styleName, IEnumerable<string>? availableStyles = null, string role = "Style")
        : base(
            $"{role} '{styleName}' not found in document",
            "STYLE_NOT_FOUND",
            "Use a style ID or name from explore(view:'styles'), or define the style first (create_style)",
            availableStyles != null ? new Dictionary<string, object>
            {
                ["requested_style"] = styleName,
                ["available_styles"] = availableStyles.Take(20).ToList()
            } : null)
    {
        StyleName = styleName;
    }
}

/// <summary>
/// Thrown when a table cell reference is invalid.
/// </summary>
public class InvalidCellReferenceException : DocuPatchException
{
    public string CellReference { get; }

    public InvalidCellReferenceException(string cellReference, string? reason = null)
        : base(
            $"Invalid cell reference: {cellReference}" + (reason != null ? $" ({reason})" : ""),
            "INVALID_CELL_REFERENCE",
            "Cell references should be in format 'ROW_ID[N]' where N is the cell index")
    {
        CellReference = cellReference;
    }
}
