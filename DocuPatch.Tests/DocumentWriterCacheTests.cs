using DocuPatch.Engine;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocuPatch.Tests;

public class DocumentWriterCacheTests
{
    [Fact]
    public void SaveToDifferentOutput_InvalidatesSourceCacheEntry()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"docupatch-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var sourcePath = Path.Combine(tempDirectory, "source.docx");
            var outputPath = Path.Combine(tempDirectory, "output.docx");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), sourcePath);

            var cache = new DocumentCache(NullLogger<DocumentCache>.Instance);
            var idRegistry = new IdRegistry(NullLogger<IdRegistry>.Instance);
            var reader = new DocumentReader(NullLogger<DocumentReader>.Instance, cache, idRegistry);
            var writer = new DocumentWriter(NullLogger<DocumentWriter>.Instance, cache, idRegistry);

            var sourceDocument = reader.Load(sourcePath);
            writer.Save(sourceDocument, outputPath);

            var reloadedSource = reader.Load(sourcePath);

            Assert.NotSame(sourceDocument, reloadedSource);
            Assert.Equal(Path.GetFullPath(sourcePath), reloadedSource.FilePath);
            Assert.Equal(Path.GetFullPath(outputPath), sourceDocument.FilePath);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }
}
