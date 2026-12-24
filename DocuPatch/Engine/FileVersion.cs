using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using DocuPatch.Exceptions;

namespace DocuPatch.Engine;

/// <summary>A content version, independent of timestamp precision or preserved mtimes.</summary>
public sealed record FileVersion(bool Exists, string? Hash)
{
    /// <summary>
    /// Whether two paths name the same file, after following symbolic links in every part of the path.
    /// Windows and macOS volumes ignore case by default, so names differing only in case count as one file.
    /// </summary>
    public static bool SamePath(string left, string right) => string.Equals(
        RealPath(left), RealPath(right), OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>The full path with linked folders, and a linked file, replaced by what they point to.</summary>
    private static string RealPath(string path)
    {
        var resolved = ResolveFinalTarget(path);
        try
        {
            // Each pass replaces the outermost linked folder; the bound stops link cycles.
            for (var pass = 0; pass < 64; pass++)
            {
                var linked = Ancestors(resolved).FirstOrDefault(folder => folder.LinkTarget != null);
                if (linked?.ResolveLinkTarget(returnFinalTarget: true) is not { } target) return resolved;
                resolved = Path.GetFullPath(Path.Combine(target.FullName, Path.GetRelativePath(linked.FullName, resolved)));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return resolved;

        static IEnumerable<DirectoryInfo> Ancestors(string file)
        {
            var folders = new Stack<DirectoryInfo>();
            for (var folder = new FileInfo(file).Directory; folder != null; folder = folder.Parent) folders.Push(folder);
            return folders;
        }
    }

    /// <summary>
    /// The full path of the file <paramref name="path"/> really names: a symbolic link is followed to its
    /// final target, so a save replaces the linked document instead of turning the link into a separate copy.
    /// A path that is not a link (or cannot be resolved) is returned as its full path.
    /// </summary>
    public static string ResolveFinalTarget(string path)
    {
        var fullPath = Path.GetFullPath(path);
        try
        {
            var info = new FileInfo(fullPath);
            if (info.LinkTarget != null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                return Path.GetFullPath(target.FullName);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return fullPath;
    }

    /// <summary>
    /// A hidden, unique working file beside <paramref name="destination"/> ending in <paramref name="suffix"/>.
    /// The document's own name is shortened when needed so the name stays within the 255-byte limit of
    /// common file systems; it is kept as a prefix so a leftover file is recognizable.
    /// </summary>
    public static string SiblingPath(string destination, string suffix)
    {
        const int maxNameBytes = 255;
        var name = Path.GetFileName(destination);
        var tail = $".{Guid.NewGuid():N}{suffix}";
        while (name.Length > 0 && Encoding.UTF8.GetByteCount("." + name + tail) > maxNameBytes)
            name = name[..^(char.IsLowSurrogate(name[^1]) && name.Length > 1 ? 2 : 1)];
        return Path.Combine(Path.GetDirectoryName(destination)!, "." + name + tail);
    }

    public static FileVersion FromBytes(byte[] bytes) => new(true, Convert.ToHexString(SHA256.HashData(bytes)));

    public static FileVersion FromStream(Stream stream)
    {
        var position = stream.Position;
        stream.Position = 0;
        var version = new FileVersion(true, Convert.ToHexString(SHA256.HashData(stream)));
        stream.Position = position;
        return version;
    }

    public static FileVersion Capture(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return FromStream(stream);
        }
        catch (FileNotFoundException) { return new(false, null); }
        catch (DirectoryNotFoundException) { return new(false, null); }
        // A symbolic link whose target does not exist (yet): a save creates the target.
        catch (IOException) when (File.ResolveLinkTarget(path, returnFinalTarget: true) is { Exists: false }) { return new(false, null); }
    }

    public void RequireMatch(FileVersion actual, string path)
    {
        if (this != actual)
            throw new DocuPatchException($"Document changed during the operation: {path}", "DOCUMENT_CHANGED",
                "Explore the current document again before retrying the edit.");
    }

    /// <summary>
    /// Rejects an existing destination that carries the read-only file attribute. Replacing it
    /// would discard the attribute the user set (and leave an undeletable recovery copy behind),
    /// so the save is refused before anything on disk changes.
    /// </summary>
    public static void RequireWritableDestination(string destination)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(destination); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }

        if ((attributes & FileAttributes.Directory) == 0 && (attributes & FileAttributes.ReadOnly) != 0)
            throw new DocuPatchException($"Destination file is read-only: {destination}", "DESTINATION_READ_ONLY",
                "Clear the file's read-only attribute, or save to a different output path. Nothing was changed.");
    }

    /// <summary>
    /// Checks everything about a save destination that can be known before any work: its folder
    /// exists, it is not a folder itself, and it is not read-only. Dry runs run the same checks so
    /// they never pass where the real save would fail.
    /// </summary>
    public static void RequireUsableDestination(string destination)
    {
        var fullPath = Path.GetFullPath(destination);
        if (Directory.Exists(fullPath))
            throw new DocuPatchException($"Output path is a folder, not a file: {fullPath}", "INVALID_OUTPUT_PATH",
                "Give a path that ends in a file name, such as ...\\report.docx. Nothing was changed.");

        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            throw new DocuPatchException($"Output folder does not exist: {directory ?? "(none)"}", "OUTPUT_DIRECTORY_NOT_FOUND",
                "Create the folder first or choose an output path in an existing folder. Nothing was changed.");

        RequireWritableDestination(fullPath);
        RequireNotOpenInEditor(fullPath);
    }

    /// <summary>User-facing warning for a recovery copy that could not be removed after saving.</summary>
    public static string RecoveryWarning(string recoveryPath) =>
        $"Saved successfully, but the previous version could not be removed and remains at {recoveryPath}. " +
        "Delete it once you have confirmed the saved document.";

    /// <summary>
    /// Claims an existing destination by moving it to a unique recovery path, then
    /// checks the claimed file while denying writers. Publishing never overwrites
    /// a file created concurrently at the destination. No check/overwrite race.
    /// A crash during the handoff leaves the complete original in the recovery file.
    /// Returns a retained recovery path if successful-save cleanup was not possible.
    /// </summary>
    public static string? Commit(string preparedPath, string destination, FileVersion expected)
    {
        // Publish to the real file behind a symbolic link. Callers prepare the file beside it
        // (SiblingPath of ResolveFinalTarget), so the final rename stays on one file system.
        var linkPath = destination;
        destination = ResolveFinalTarget(destination);
        if (!expected.Exists)
        {
            try { MoveNoReplace(preparedPath, destination); }
            catch (IOException) when (File.Exists(destination))
            {
                throw new DocuPatchException($"Output was created by another operation: {destination}", "DOCUMENT_CHANGED");
            }
            return null;
        }

        RequireWritableDestination(destination);
        RequireNotOpenInEditor(linkPath);
        var originalAttributes = TryGet(() => File.GetAttributes(destination));
        var originalCreationTime = TryGet(() => File.GetCreationTimeUtc(destination));
        // The saved file keeps the original's permissions; a new file would get the default (umask) mode.
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(preparedPath, File.GetUnixFileMode(destination));

        var recoveryPath = SiblingPath(destination, ".recovery.docx");
        // On Windows the move below fails with a sharing violation while another program has the
        // destination open. A Unix rename ignores open files, so first take the exclusive advisory lock
        // .NET uses for FileShare (flock): it fails with EWOULDBLOCK while another process holds the file
        // open through a FileStream, and nothing has moved yet. The lock is held only across the move:
        // the handle belongs to whatever file was at the destination when it was opened, and another
        // program may replace the destination before the move, so the check below must read the file
        // that was actually moved, at the recovery path (a reopen there would conflict with our own lock).
        using (OperatingSystem.IsWindows() ? null
            : new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            BeforeClaimMove?.Invoke(destination);
            MoveNoReplace(destination, recoveryPath);
        }
        try
        {
            using var claimed = new FileStream(recoveryPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            expected.RequireMatch(FromStream(claimed), destination);
            MoveNoReplace(preparedPath, destination);
        }
        catch (Exception failure)
        {
            try { MoveNoReplace(recoveryPath, destination); }
            catch (Exception restoreFailure)
            {
                throw new DocuPatchException(
                    $"Save could not complete. The original file is preserved at {recoveryPath}. " +
                    $"The destination was not overwritten during recovery: {restoreFailure.Message}",
                    "DOCUMENT_RECOVERY_REQUIRED", failure);
            }
            throw;
        }

        // Best effort: the replacement should look like the file it replaced (hidden, archive,
        // not-content-indexed, creation time). Failure here never fails a completed save. Only Windows
        // and macOS keep a creation time; elsewhere .NET would set the modification time instead, so the
        // saved file would look unmodified to sync tools and editors.
        try
        {
            if (originalAttributes is FileAttributes attributes)
                File.SetAttributes(destination, attributes & ~FileAttributes.ReadOnly);
            if (originalCreationTime is DateTime created && (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()))
                File.SetCreationTimeUtc(destination, created);
        }
        catch (Exception) { }

        try { File.Delete(recoveryPath); }
        catch (Exception) { return recoveryPath; }
        return null;
    }

    /// <summary>
    /// Refuses to replace a document an editor has open, as shown by its owner file beside it: Word's
    /// "~$name" or LibreOffice's ".~lock.name#". Windows already refuses through the open file's sharing
    /// mode, and a stale Word owner file there is common, so the check runs on other systems, where
    /// editors keep no lock DocuPatch can see.
    /// </summary>
    private static void RequireNotOpenInEditor(string destination)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(destination)) return;
        // An editor that opened the document through a symbolic link keeps its owner file beside the link.
        var target = ResolveFinalTarget(destination);
        if ((FileLockedException.FindEditorLockFile(destination) ?? FileLockedException.FindEditorLockFile(target)) is { } lockFile)
            throw new FileLockedException(destination, lockFile);
    }

    /// <summary>
    /// Renames <paramref name="source"/> to <paramref name="destination"/>, failing with an IOException if
    /// the destination exists. .NET checks and renames in two steps on Unix, so a file created in between
    /// would be replaced; Linux renameat2(RENAME_NOREPLACE) and macOS renamex_np(RENAME_EXCL) make it one
    /// step. Where neither is available (older kernels, some network file systems) .NET's move is used.
    /// </summary>
    internal static void MoveNoReplace(string source, string destination)
    {
        try
        {
            int result;
            if (OperatingSystem.IsLinux())
                result = renameat2(AtFdCwd, source, AtFdCwd, destination, RenameNoReplace);
            else if (OperatingSystem.IsMacOS())
                result = renamex_np(source, destination, RenameExcl);
            else
            {
                File.Move(source, destination, overwrite: false);
                return;
            }
            if (result == 0) return;
            var errno = Marshal.GetLastPInvokeError();
            if (errno == EExist)
                throw new IOException($"The file '{destination}' already exists.", errno);
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException) { }
        // Not supported here (ENOSYS, EINVAL, ENOTSUP) or another error: .NET's move reports it normally.
        File.Move(source, destination, overwrite: false);
    }

    private const int AtFdCwd = -100;
    private const uint RenameNoReplace = 1;
    private const uint RenameExcl = 4;
    private const int EExist = 17;

    [DllImport("libc", SetLastError = true)]
    private static extern int renameat2(int oldDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string oldPath,
        int newDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath, uint flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int renamex_np([MarshalAs(UnmanagedType.LPUTF8Str)] string oldPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath, uint flags);

    /// <summary>Test seam: runs after the Unix lock is taken and before the destination is moved.</summary>
    internal static Action<string>? BeforeClaimMove;

    private static T? TryGet<T>(Func<T> read) where T : struct
    {
        try { return read(); }
        catch (Exception) { return null; }
    }
}
