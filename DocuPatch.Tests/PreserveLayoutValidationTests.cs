using System.Text.Json;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocuPatch.Tests;

public class PreserveLayoutValidationTests
{
    private readonly CommandValidator _validator =
        new(NullLogger<CommandValidator>.Instance);

    [Theory]
    [InlineData("[{\"edit\":\"A1B2C3D4\",\"text\":\"Replacement text\"}]")]
    [InlineData("[{\"p\":\"New paragraph\"}]")]
    [InlineData("[{\"set_metadata\":{\"title\":\"Report\"}}]")]
    public void PreserveLayout_AllowsContentAndMetadataEdits(string json)
    {
        using var document = JsonDocument.Parse(json);

        _validator.ValidateCommands(document.RootElement);
        _validator.ValidatePreserveLayout(document.RootElement);
    }

    [Theory]
    [InlineData("[{\"edit_section\":\"document\",\"margins\":{\"top\":\"1in\"}}]", "edit_section")]
    [InlineData("[{\"set_footer\":\"default\",\"content\":\"Draft\"}]", "set_footer")]
    [InlineData("[{\"edit\":\"A1B2C3D4\",\"text\":\"Replacement\",\"spacing\":{\"before\":12}}]", "spacing")]
    [InlineData("[{\"edit\":\"A1B2C3D4\",\"style\":\"Heading1\"}]", "style")]
    [InlineData("[{\"p\":\"New\",\"outline_level\":2}]", "outline_level")]
    public void PreserveLayout_RejectsExplicitLayoutOrFormattingChanges(string json, string expectedKey)
    {
        using var document = JsonDocument.Parse(json);

        _validator.ValidateCommands(document.RootElement);
        var exception = Assert.Throws<InvalidCommandException>(() =>
            _validator.ValidatePreserveLayout(document.RootElement));

        Assert.Contains(expectedKey, exception.Message, StringComparison.OrdinalIgnoreCase);
    }
}
