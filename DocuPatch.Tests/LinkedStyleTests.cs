using System.Xml.Linq;
using DocuPatch.Engine;

namespace DocuPatch.Tests;

/// <summary>
/// edit_style on character styles, and linked paragraph/character style pairs kept in sync as Word does
/// (measured in Word 16 via COM: changing Heading 1's or Header's font/bold/italic changes Heading 1 Char /
/// Header Char identically, and changing Header Char changes Header).
/// </summary>
public class LinkedStyleTests
{
    private static readonly XNamespace W = Namespaces.W;

    private static XElement Style(EditFixture fixture, string styleId) =>
        fixture.Read("word/styles.xml").Root!.Elements(W + "style").Single(s => s.Attribute(W + "styleId")?.Value == styleId);

    private static string? Font(EditFixture fixture, string styleId) =>
        Style(fixture, styleId).Element(W + "rPr")?.Element(W + "rFonts")?.Attribute(W + "ascii")?.Value;

    private static bool Has(EditFixture fixture, string styleId, string property) =>
        Style(fixture, styleId).Element(W + "rPr")?.Element(W + property) != null;

    /// <summary>Adds Word's Header / Header Char pair with a fixed font on both, as a drifted template has.</summary>
    private static void AddHeaderPair(EditFixture fixture, string font = "Arial")
    {
        fixture.Rewrite("word/styles.xml", styles =>
        {
            XElement Fonts() => new(W + "rFonts", new XAttribute(W + "ascii", font), new XAttribute(W + "hAnsi", font));
            styles.Root!.Add(
                new XElement(W + "style", new XAttribute(W + "type", "paragraph"), new XAttribute(W + "styleId", "Header"),
                    new XElement(W + "name", new XAttribute(W + "val", "header")),
                    new XElement(W + "basedOn", new XAttribute(W + "val", "Normal")),
                    new XElement(W + "link", new XAttribute(W + "val", "HeaderChar")),
                    new XElement(W + "rPr", Fonts())),
                new XElement(W + "style", new XAttribute(W + "type", "character"), new XAttribute(W + "styleId", "HeaderChar"),
                    new XElement(W + "name", new XAttribute(W + "val", "Header Char")),
                    new XElement(W + "basedOn", new XAttribute(W + "val", "DefaultParagraphFont")),
                    new XElement(W + "link", new XAttribute(W + "val", "Header")),
                    new XElement(W + "rPr", Fonts())));
        });
    }

    [Fact]
    public void EditParagraphStyle_ChangesTheLinkedCharacterStyle()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { edit_style = "Heading1", font = "Georgia", bold = true });

        Assert.Equal("Georgia", Font(fixture, "Heading1Char"));
        Assert.True(Has(fixture, "Heading1Char", "b"));
    }

    [Fact]
    public void EditStyleFont_DropsTheLatinThemeFontReference()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { edit_style = "Heading1", font = "Georgia" });

        foreach (var styleId in new[] { "Heading1", "Heading1Char" })
        {
            var rFonts = Style(fixture, styleId).Element(W + "rPr")!.Element(W + "rFonts")!;
            Assert.Null(rFonts.Attribute(W + "asciiTheme"));
            Assert.Null(rFonts.Attribute(W + "hAnsiTheme"));
            Assert.Equal("Georgia", rFonts.Attribute(W + "hAnsi")!.Value);
        }
    }

    [Fact]
    public void ClearOnParagraphStyle_ClearsTheLinkedCharacterStyle()
    {
        using var fixture = new EditFixture();
        AddHeaderPair(fixture);

        fixture.Edit(new { edit_style = "Header", clear = new[] { "font" } });

        Assert.Null(Font(fixture, "Header"));
        Assert.Null(Font(fixture, "HeaderChar"));
    }

    [Fact]
    public void EditCharacterStyle_ByDisplayName_AlsoChangesItsParagraphStyle()
    {
        using var fixture = new EditFixture();
        AddHeaderPair(fixture);

        fixture.Edit(new { edit_style = "Header Char", font = "Courier New", bold = true });

        Assert.Equal("Courier New", Font(fixture, "HeaderChar"));
        Assert.Equal("Courier New", Font(fixture, "Header"));
        Assert.True(Has(fixture, "Header", "b"));
    }

    [Fact]
    public void ThemeHeadingFont_RepairsADriftedCharacterStyleAndItsPair()
    {
        using var fixture = new EditFixture();
        // Heading 3 Char names Calibri, as in the long-form files; Heading 3 itself uses the theme heading font.
        fixture.Edit(new { edit_style = "Heading3Char", font = "Calibri" });

        fixture.Edit(new { edit_style = "Heading 3 Char", font = "+Headings" });

        foreach (var styleId in new[] { "Heading3", "Heading3Char" })
        {
            var rFonts = Style(fixture, styleId).Element(W + "rPr")!.Element(W + "rFonts")!;
            Assert.Equal("majorHAnsi", rFonts.Attribute(W + "asciiTheme")!.Value);
            Assert.Equal("majorHAnsi", rFonts.Attribute(W + "hAnsiTheme")!.Value);
            Assert.Null(rFonts.Attribute(W + "ascii"));
        }
        Assert.Contains("theme heading font", fixture.Explore("styles", "Heading3"));
    }

    [Theory]
    [InlineData("+Body", "minorHAnsi")]
    [InlineData("theme_heading", "majorHAnsi")]
    public void ThemeFontNames_WorkOnNewStylesAndText(string font, string reference)
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "Themed", based_on = "Normal", font },
            new { p = "Themed text", font },
            new { p = "Edited text" });
        fixture.Edit(new { edit = fixture.ParagraphId("Edited text"), font });

        Assert.Equal(reference, Style(fixture, "Themed").Element(W + "rPr")!.Element(W + "rFonts")!.Attribute(W + "asciiTheme")!.Value);
        foreach (var text in new[] { "Themed text", "Edited text" })
        {
            var rFonts = fixture.Paragraph(text).Descendants(W + "rFonts").First();
            Assert.Equal(reference, rFonts.Attribute(W + "asciiTheme")!.Value);
            Assert.Null(rFonts.Attribute(W + "ascii"));
        }
    }

    [Fact]
    public void ParagraphFormatting_StaysOnTheParagraphStyle()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { edit_style = "Heading1", alignment = "center" });

        Assert.Null(Style(fixture, "Heading1Char").Element(W + "pPr"));
    }

    [Theory]
    [InlineData("alignment", "\"center\"", "has no paragraph formatting")]
    [InlineData("next_style", "\"Normal\"", "next_style")]
    [InlineData("clear", "[\"spacing\"]", "clear of spacing")]
    [InlineData("based_on", "\"Normal\"", "a character style can only be based on a character style")]
    public void CharacterStyle_RejectsParagraphOptions(string option, string valueJson, string message)
    {
        using var fixture = new EditFixture();
        var value = System.Text.Json.JsonDocument.Parse(valueJson).RootElement;
        fixture.EditFails(message, new Dictionary<string, object?> { ["edit_style"] = "Heading1Char", [option] = value });
    }

    [Fact]
    public void TableStyles_AreStillRejected()
    {
        using var fixture = new EditFixture();
        fixture.EditFails("table and numbering styles are not supported", new { edit_style = "TableNormal", bold = true });
    }
}
