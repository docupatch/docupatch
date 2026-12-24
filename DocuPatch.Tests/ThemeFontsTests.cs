using System.Xml.Linq;
using DocuPatch.Engine;

namespace DocuPatch.Tests;

/// <summary>
/// set_theme_fonts changes the theme's heading/body Latin fonts as Word's Design > Fonts does (Word 16 via
/// COM changes only a:majorFont/a:minorFont a:latin typeface), and the styles view reports theme fonts.
/// </summary>
public class ThemeFontsTests
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace A = Namespaces.A;

    private static XElement Latin(EditFixture fixture, string font) =>
        fixture.Read("word/theme/theme1.xml").Descendants(A + font).Single().Element(A + "latin")!;

    [Fact]
    public void SetThemeFonts_ChangesBothLatinFonts_AndDropsTheOldPanose()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { set_theme_fonts = new { heading = "Georgia", body = "Verdana" } });

        Assert.Equal("Georgia", Latin(fixture, "majorFont").Attribute("typeface")!.Value);
        Assert.Equal("Verdana", Latin(fixture, "minorFont").Attribute("typeface")!.Value);
        Assert.Null(Latin(fixture, "majorFont").Attribute("panose"));
        Assert.Contains("**Theme fonts:** heading Georgia, body Verdana", fixture.Explore("styles"));
    }

    [Fact]
    public void SetThemeFonts_OneKey_LeavesTheOtherFont()
    {
        using var fixture = new EditFixture();
        var heading = Latin(fixture, "majorFont").Attribute("typeface")!.Value;

        fixture.Edit(new { set_theme_fonts = new { body = "Verdana" } });

        Assert.Equal(heading, Latin(fixture, "majorFont").Attribute("typeface")!.Value);
        Assert.Equal("Verdana", Latin(fixture, "minorFont").Attribute("typeface")!.Value);
    }

    [Fact]
    public void SetThemeFonts_NamesStylesWithAFixedFont()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "Letterhead", based_on = "Normal", font = "Arial" });

        var result = fixture.Edit(new { set_theme_fonts = new { body = "Verdana" } });

        Assert.Contains("Letterhead (Arial)", result);
    }

    [Fact]
    public void StylesView_ShowsThemeFontReferences()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { set_theme_fonts = new { heading = "Georgia" } });

        Assert.Contains("theme heading font (Georgia)", fixture.Explore("styles", "Heading1"));
    }

    [Theory]
    [InlineData("{\"title\":\"Georgia\"}", "Unknown set_theme_fonts key")]
    [InlineData("{\"body\":\"  \"}", "must be a font name")]
    [InlineData("{}", "requires heading and/or body")]
    [InlineData("\"Georgia\"", "requires an object")]
    public void SetThemeFonts_RejectsInvalidInput(string value, string message)
    {
        using var fixture = new EditFixture();
        var json = System.Text.Json.JsonDocument.Parse(value).RootElement;
        fixture.EditFails(message, new Dictionary<string, object?> { ["set_theme_fonts"] = json });
    }

    [Fact]
    public void EditColor_ReplacesAThemeColor()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Colored" });
        fixture.Rewrite("word/document.xml", document =>
        {
            var run = document.Descendants(W + "r").First(r => r.Value == "Colored");
            run.AddFirst(new XElement(W + "rPr", new XElement(W + "color", new XAttribute(W + "val", "4472C4"),
                new XAttribute(W + "themeColor", "accent1"), new XAttribute(W + "themeShade", "BF"))));
        });

        fixture.Edit(new { edit = fixture.ParagraphId("Colored"), color = "FF0000" });

        var color = fixture.Paragraph("Colored").Descendants(W + "r").First().Element(W + "rPr")!.Element(W + "color")!;
        Assert.Equal("FF0000", color.Attribute(W + "val")!.Value);
        Assert.Null(color.Attribute(W + "themeColor"));
        Assert.Null(color.Attribute(W + "themeShade"));
    }
}
