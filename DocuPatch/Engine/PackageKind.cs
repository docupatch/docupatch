using DocuPatch.Exceptions;

namespace DocuPatch.Engine;

/// <summary>
/// The four WordprocessingML package kinds and their main-part content types. Word decides how to
/// open a file from its extension and refuses a package whose main part content type does not
/// match it (a .docx whose main part says "template"), so the saved content type must follow the
/// output extension.
/// </summary>
public static class PackageKind
{
    public const string DocumentMain = "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml";
    public const string TemplateMain = "application/vnd.openxmlformats-officedocument.wordprocessingml.template.main+xml";
    public const string MacroDocumentMain = "application/vnd.ms-word.document.macroEnabled.main+xml";
    public const string MacroTemplateMain = "application/vnd.ms-word.template.macroEnabledTemplate.main+xml";

    /// <summary>The main-part content type Word expects for the path's extension, or null for other extensions.</summary>
    public static string? MainContentTypeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".docx" => DocumentMain,
        ".dotx" => TemplateMain,
        ".docm" => MacroDocumentMain,
        ".dotm" => MacroTemplateMain,
        _ => null
    };

    public static bool IsMacroEnabled(string? contentType) =>
        contentType is MacroDocumentMain or MacroTemplateMain;

    /// <summary>
    /// Rejects saving a macro-enabled package (.docm/.dotm) as a macro-free one (.docx/.dotx):
    /// Word refuses to open a .docx that still carries a VBA project, and silently dropping the
    /// macros would lose content.
    /// </summary>
    public static void RequireCompatibleOutput(string? sourceMainContentType, string outputPath)
    {
        var target = MainContentTypeFor(outputPath);
        if (target == null || !IsMacroEnabled(sourceMainContentType) || IsMacroEnabled(target))
            return;

        throw new DocuPatchException(
            $"Cannot save a macro-enabled document as '{Path.GetExtension(outputPath)}': {outputPath}",
            "INCOMPATIBLE_OUTPUT_TYPE",
            "Save macro-enabled documents and templates with a .docm or .dotm extension. Nothing was changed.");
    }
}
