using DocuPatch.Engine;
using DocuPatch.Exceptions;

namespace DocuPatch.Tests;

/// <summary>Save handoff: the conflict check reads the file that was actually moved aside.</summary>
public class CommitClaimTests
{
    private static readonly byte[] Original = "original"u8.ToArray();
    private static readonly byte[] Ours = "ours"u8.ToArray();
    private static readonly byte[] Theirs = "theirs"u8.ToArray();

    [Fact]
    public void DestinationReplacedBeforeTheMove_IsReportedAsChangedAndTheirFileIsKept()
    {
        var dir = Directory.CreateTempSubdirectory("docupatch-claim-").FullName;
        try
        {
            var destination = Path.Combine(dir, "doc.docx");
            var prepared = Path.Combine(dir, "prepared.tmp");
            File.WriteAllBytes(destination, Original);
            File.WriteAllBytes(prepared, Ours);
            var expected = FileVersion.Capture(destination);

            // Another program saves by writing a new file and renaming it over the destination,
            // after Commit opened (and on Unix locked) the old one but before Commit moves it.
            FileVersion.BeforeClaimMove = path =>
            {
                if (!FileVersion.SamePath(path, destination)) return;  // other tests may commit in parallel
                var replacement = Path.Combine(dir, "replacement.tmp");
                File.WriteAllBytes(replacement, Theirs);
                File.Move(replacement, path, overwrite: true);
            };
            DocuPatchException error;
            try { error = Assert.Throws<DocuPatchException>(() => FileVersion.Commit(prepared, destination, expected)); }
            finally { FileVersion.BeforeClaimMove = null; }

            Assert.Equal("DOCUMENT_CHANGED", error.ErrorCode);
            Assert.Equal(Theirs, File.ReadAllBytes(destination));
            Assert.Equal(Ours, File.ReadAllBytes(prepared));
            Assert.Empty(Directory.GetFiles(dir, "*.recovery.docx", new EnumerationOptions { AttributesToSkip = 0 }));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void DestinationHeldOpenByAnotherHandle_FailsBeforeAnythingMoves()
    {
        var dir = Directory.CreateTempSubdirectory("docupatch-claim-").FullName;
        try
        {
            var destination = Path.Combine(dir, "doc.docx");
            var prepared = Path.Combine(dir, "prepared.tmp");
            File.WriteAllBytes(destination, Original);
            File.WriteAllBytes(prepared, Ours);
            var expected = FileVersion.Capture(destination);

            using (new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var error = Assert.ThrowsAny<IOException>(() => FileVersion.Commit(prepared, destination, expected));
                Assert.NotNull(FileLockedException.From(error, destination));
            }

            Assert.Equal(Original, File.ReadAllBytes(destination));
            Assert.Equal(Ours, File.ReadAllBytes(prepared));
            Assert.Empty(Directory.GetFiles(dir, "*.recovery.docx", new EnumerationOptions { AttributesToSkip = 0 }));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void UncontendedSave_PublishesAndRemovesTheRecoveryCopy()
    {
        var dir = Directory.CreateTempSubdirectory("docupatch-claim-").FullName;
        try
        {
            var destination = Path.Combine(dir, "doc.docx");
            var prepared = Path.Combine(dir, "prepared.tmp");
            File.WriteAllBytes(destination, Original);
            File.WriteAllBytes(prepared, Ours);

            Assert.Null(FileVersion.Commit(prepared, destination, FileVersion.Capture(destination)));
            Assert.Equal(Ours, File.ReadAllBytes(destination));
            Assert.False(File.Exists(prepared));
            Assert.Empty(Directory.GetFiles(dir, "*.recovery.docx", new EnumerationOptions { AttributesToSkip = 0 }));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
