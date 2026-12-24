using System.Text;

namespace DocuPatch.Engine;

/// <summary>Reads user text files strictly, so a file in another encoding is an error instead of "\uFFFD" in the document.</summary>
public static class Utf8Text
{
    /// <summary>
    /// The file's text: UTF-8, or UTF-16/UTF-32 when a byte order mark says so. Throws
    /// <see cref="DecoderFallbackException"/> when the bytes are not valid in that encoding.
    /// </summary>
    public static string Read(string path)
    {
        using var reader = new StreamReader(path, new UTF8Encoding(false, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
