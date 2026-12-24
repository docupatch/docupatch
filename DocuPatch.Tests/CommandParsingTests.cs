using System.Text.Json;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocuPatch.Tests;

public class CommandParsingTests
{
    [Fact]
    public void FromJson_MapsDocumentedSharedFormattingKeysByCommandContext()
    {
        var paragraph = Parse("""{"edit":"A1B2C3D4","borders":{"bottom":"single"},"shading":false,"indent":{"left":0.5,"firstLine":0.25}}""");
        var cell = Parse("""{"edit_cell":"A1B2C3D4[0]","borders":{"bottom":"single"},"padding":{"left":"0.1in"}}""");
        var table = Parse("""{"edit_table":"A1B2C3D4","borders":"single","indent":"0.5in"}""");
        var caption = Parse("""{"add_caption":"A1B2C3D4","text":"Caption","position":"above"}""");

        Assert.NotNull(paragraph.ParagraphBorders);
        Assert.NotNull(paragraph.ParagraphShading);
        Assert.Equal(0.25, paragraph.Indent?.FirstLine);
        Assert.NotNull(cell.BordersObject);
        Assert.NotNull(cell.PaddingObject);
        Assert.Equal("single", table.Borders);
        Assert.Equal("0.5in", table.TableIndent);
        Assert.Equal("above", caption.CaptionPosition);
    }

    [Theory]
    [InlineData("paragraph_borders")]
    [InlineData("paragraph_shading")]
    [InlineData("borders_object")]
    [InlineData("padding_object")]
    [InlineData("table_indent")]
    [InlineData("caption_position")]
    public void Validator_RejectsInternalAliasKeys(string internalKey)
    {
        using var document = JsonDocument.Parse($"{{\"edit\":\"A1B2C3D4\",\"{internalKey}\":false}}");
        var validator = new CommandValidator(NullLogger<CommandValidator>.Instance);

        var exception = Assert.Throws<InvalidCommandException>(() =>
            validator.ValidateCommand(document.RootElement, 0));

        Assert.Contains("Unknown key", exception.Message);
    }

    [Fact]
    public void Validator_RejectsDuplicateKeysCaseInsensitively()
    {
        using var document = JsonDocument.Parse("""{"edit":"A1B2C3D4","STYLE":"Normal","style":"Heading1"}""");
        var validator = new CommandValidator(NullLogger<CommandValidator>.Instance);

        var exception = Assert.Throws<InvalidCommandException>(() =>
            validator.ValidateCommand(document.RootElement, 0));

        Assert.Contains("Duplicate key", exception.Message);
    }

    [Fact]
    public void Validator_AcceptsStyleAndListLevelNumberingLinks()
    {
        using var styleCommand = JsonDocument.Parse(
            """{"edit_style":"Heading1","numbering":{"abstract_num_id":4,"level":0}}""");
        using var listCommand = JsonDocument.Parse(
            """{"edit_abstract_num":4,"indent_level":0,"level_style":"Heading1"}""");
        using var formatsCommand = JsonDocument.Parse(
            """{"create_abstract_num":"numbered","level_formats":[{"level":0,"style":"Heading1"}]}""");
        var validator = new CommandValidator(NullLogger<CommandValidator>.Instance);

        validator.ValidateCommand(styleCommand.RootElement, 0);
        validator.ValidateCommand(listCommand.RootElement, 1);
        validator.ValidateCommand(formatsCommand.RootElement, 2);
    }

    [Fact]
    public void NextStyle_AcceptsCanonicalAndLegacyKeys()
    {
        using var canonicalJson = JsonDocument.Parse(
            """{"edit_style":"Heading1","next_style":"BodyText"}""");
        using var legacyJson = JsonDocument.Parse(
            """{"edit_style":"Heading1","next_style_name":"BodyText"}""");
        var validator = new CommandValidator(NullLogger<CommandValidator>.Instance);

        validator.ValidateCommand(canonicalJson.RootElement, 0);
        validator.ValidateCommand(legacyJson.RootElement, 1);

        Assert.Equal("BodyText", Command.FromJson(canonicalJson.RootElement).EffectiveNextStyle);
        Assert.Equal("BodyText", Command.FromJson(legacyJson.RootElement).EffectiveNextStyle);
    }

    [Fact]
    public void NextStyle_RejectsCanonicalAndLegacyKeysTogether()
    {
        using var document = JsonDocument.Parse(
            """{"edit_style":"Heading1","next_style":"BodyText","next_style_name":"Normal"}""");
        var validator = new CommandValidator(NullLogger<CommandValidator>.Instance);

        var exception = Assert.Throws<InvalidCommandException>(() =>
            validator.ValidateCommand(document.RootElement, 0));

        Assert.Contains("not both", exception.Message);
    }

    [Fact]
    public void QFormat_AcceptsDocumentedAndLegacyKeys()
    {
        using var documentedJson = JsonDocument.Parse(
            """{"edit_style":"Heading1","qformat":false,"ui_priority":7}""");
        using var legacyJson = JsonDocument.Parse(
            """{"edit_style":"Heading1","q_format":true}""");
        var validator = new CommandValidator(NullLogger<CommandValidator>.Instance);

        validator.ValidateCommand(documentedJson.RootElement, 0);
        validator.ValidateCommand(legacyJson.RootElement, 1);

        var documented = Command.FromJson(documentedJson.RootElement);
        Assert.False(documented.EffectiveQFormat);
        Assert.Equal(7, documented.UiPriority);
        Assert.True(Command.FromJson(legacyJson.RootElement).EffectiveQFormat);
    }

    [Fact]
    public void QFormat_RejectsDocumentedAndLegacyKeysTogether()
    {
        using var document = JsonDocument.Parse(
            """{"edit_style":"Heading1","qformat":true,"q_format":false}""");
        var validator = new CommandValidator(NullLogger<CommandValidator>.Instance);

        var exception = Assert.Throws<InvalidCommandException>(() =>
            validator.ValidateCommand(document.RootElement, 0));

        Assert.Contains("not both", exception.Message);
    }

    [Theory]
    [InlineData("""{"bullet":["Item"],"bullet_preset":"word_default"}""", true)]
    [InlineData("""{"create_abstract_num":"bullet","bullet_preset":"word_default"}""", true)]
    [InlineData("""{"bullet":["Item"],"bullet_preset":"modern"}""", false)]
    [InlineData("""{"bullet":["Item"],"bullet_preset":"word_default","bullet_char":"•"}""", false)]
    [InlineData("""{"create_abstract_num":"bullet","bullet_preset":"word_default","level_formats":[{"level":0,"text":"•"}]}""", false)]
    [InlineData("""{"create_abstract_num":"numbered","bullet_preset":"word_default"}""", false)]
    public void Validator_ValidatesWordDefaultBulletPreset(string json, bool isValid)
    {
        using var document = JsonDocument.Parse(json);
        var validator = new CommandValidator(NullLogger<CommandValidator>.Instance);

        if (isValid)
            validator.ValidateCommand(document.RootElement, 0);
        else
            Assert.Throws<InvalidCommandException>(() => validator.ValidateCommand(document.RootElement, 0));
    }

    [Theory]
    [InlineData("""{"edit_style":"Heading1","numbering":true}""")]
    [InlineData("""{"edit_style":"Heading1","numbering":{"level":0}}""")]
    [InlineData("""{"edit_style":"Heading1","numbering":{"num_id":1,"abstract_num_id":2}}""")]
    [InlineData("""{"edit_style":"Heading1","numbering":{"num_id":1,"level":9}}""")]
    [InlineData("""{"edit_abstract_num":1,"level_style":true}""")]
    public void Validator_RejectsMalformedStyleNumberingLinks(string json)
    {
        using var document = JsonDocument.Parse(json);
        var validator = new CommandValidator(NullLogger<CommandValidator>.Instance);

        Assert.Throws<InvalidCommandException>(() =>
            validator.ValidateCommand(document.RootElement, 0));
    }

    [Theory]
    [InlineData("""{"p":"Added","cells":["ignored"]}""", "cells")]
    [InlineData("""{"p":"Added","padding":"0.1in"}""", "padding")]
    [InlineData("""{"p":"Added","toc_levels":"1-3"}""", "toc_levels")]
    public void Validator_RejectsOptionsThatBelongToAnotherOperation(string json, string option)
    {
        using var document = JsonDocument.Parse(json);
        var validator = new CommandValidator(NullLogger<CommandValidator>.Instance);

        var exception = Assert.Throws<InvalidCommandException>(() =>
            validator.ValidateCommand(document.RootElement, 0));

        Assert.Contains($"Option '{option}' is not valid", exception.Message);
    }

    private static Command Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Command.FromJson(document.RootElement);
    }
}
