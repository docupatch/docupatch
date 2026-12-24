using System.Globalization;
using System.Xml.Linq;
using DocuPatch.Engine;

namespace DocuPatch.Tests;

/// <summary>
/// Theme colors: set_theme_colors (Word's Design > Colors), color options that name theme colors, and the
/// cached hex values Word recomputes. Expected values were measured in Word 16 via COM.
/// </summary>
public class ThemeColorsTests
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace A = Namespaces.A;

    [Theory]
    [InlineData("4472C4", "33", null, "D9E2F3")]   // Lighter 80%
    [InlineData("4472C4", "66", null, "B4C6E7")]   // Lighter 60%
    [InlineData("4472C4", "99", null, "8EAADB")]   // Lighter 40%
    [InlineData("4472C4", "BF", null, "7295D2")]
    [InlineData("4472C4", null, "BF", "2F5496")]   // Darker 25%
    [InlineData("156082", null, "BF", "0F4761")]   // Office 2024 Heading 1
    [InlineData("8B0000", null, "BF", "680000")]
    public void Apply_MatchesWord(string hex, string? tint, string? shade, string expected)
    {
        Assert.Equal(expected, ThemeColors.Apply(hex, tint, shade));
    }

    [Theory]
    [InlineData("4472C4", "7F", "1F3763")]   // Darker 50%
    [InlineData("4472C4", "E5", "3964B4")]   // Darker 10%
    public void Apply_IsWithinOneStepOfWord_ForTheRest(string hex, string shade, string expected)
    {
        var actual = ThemeColors.Apply(hex, null, shade);
        for (var i = 0; i < 6; i += 2)
        {
            var difference = int.Parse(actual.Substring(i, 2), NumberStyles.HexNumber) - int.Parse(expected.Substring(i, 2), NumberStyles.HexNumber);
            Assert.InRange(difference, -1, 1);
        }
    }

    [Theory]
    [InlineData("accent1", "accent1", null, null)]
    [InlineData("accent1 lighter 40%", "accent1", "99", null)]
    [InlineData("Accent2 darker 25%", "accent2", null, "BF")]
    [InlineData("text1 lighter 50%", "text1", "7F", null)]
    [InlineData("followed_hyperlink", "followedHyperlink", null, null)]
    public void ParseSpec_UsesWordsSpellings(string value, string themeColor, string? tint, string? shade)
    {
        Assert.Equal(new ThemeColors.ThemeColorSpec(themeColor, tint, shade), ThemeColors.ParseSpec(value));
    }

    private static XElement Slot(EditFixture fixture, string slot) =>
        fixture.Read("word/theme/theme1.xml").Descendants(A + "clrScheme").Single().Element(A + slot)!;

    private static XElement StyleColor(EditFixture fixture, string styleId) =>
        fixture.Read("word/styles.xml").Root!.Elements(W + "style")
            .Single(s => s.Attribute(W + "styleId")?.Value == styleId).Element(W + "rPr")!.Element(W + "color")!;

    [Fact]
    public void SetThemeColors_ChangesTheScheme_AndRefreshesThemeColoredValues()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "Brand", based_on = "Normal", color = "accent1 darker 25%" });

        var result = fixture.Edit(new { set_theme_colors = new { accent1 = "8B0000", text1 = "333333" } });

        Assert.Equal("8B0000", Slot(fixture, "accent1").Element(A + "srgbClr")!.Attribute("val")!.Value);
        Assert.Equal("333333", Slot(fixture, "dk1").Element(A + "srgbClr")!.Attribute("val")!.Value); // sysClr replaced, as Word does
        var color = StyleColor(fixture, "Brand");
        Assert.Equal("accent1", color.Attribute(W + "themeColor")!.Value);
        Assert.Equal("680000", color.Attribute(W + "val")!.Value);
        Assert.Contains("stored color value", result);
    }

    [Fact]
    public void Color_ThemeName_WritesThemeReferenceAndCurrentHex()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { set_theme_colors = new { accent2 = "4472C4" } },
            new { p = "Tinted", color = "accent2 lighter 80%" },
            new { p = "Edited" });
        fixture.Edit(new { edit = fixture.ParagraphId("Edited"), color = "accent2" });

        var tinted = fixture.Paragraph("Tinted").Descendants(W + "color").First();
        Assert.Equal(("D9E2F3", "accent2", "33"), (tinted.Attribute(W + "val")!.Value,
            tinted.Attribute(W + "themeColor")!.Value, tinted.Attribute(W + "themeTint")!.Value));
        var edited = fixture.Paragraph("Edited").Descendants(W + "color").First();
        Assert.Equal(("4472C4", "accent2"), (edited.Attribute(W + "val")!.Value, edited.Attribute(W + "themeColor")!.Value));
        Assert.Null(edited.Attribute(W + "themeTint"));
    }

    [Fact]
    public void EditStyle_ThemeColor_ThenHex_RemovesTheThemeReference()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "Brand", based_on = "Normal", color = "accent1" });
        Assert.Equal("accent1", StyleColor(fixture, "Brand").Attribute(W + "themeColor")!.Value);

        fixture.Edit(new { edit_style = "Brand", color = "1F4E79" });

        var color = StyleColor(fixture, "Brand");
        Assert.Equal("1F4E79", color.Attribute(W + "val")!.Value);
        Assert.Null(color.Attribute(W + "themeColor"));
    }

    [Fact]
    public void Views_ShowThemeColorsByName()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "Brand", based_on = "Normal", color = "accent1 darker 25%" });

        Assert.Contains("**Theme colors:**", fixture.Explore("styles"));
        Assert.Contains("accent1 darker 25%", fixture.Explore("styles", "Brand"));
    }

    [Theory]
    [InlineData("{\"accent7\":\"112233\"}", "Unknown set_theme_colors key")]
    [InlineData("{\"accent1\":\"auto\"}", "must be a hex color")]
    [InlineData("{\"accent1\":\"blue\"}", "Invalid color")]
    [InlineData("{\"text1\":\"111111\",\"dark1\":\"222222\"}", "sets dark1 twice")]
    [InlineData("{}", "at least one color")]
    public void SetThemeColors_RejectsInvalidInput(string value, string message)
    {
        using var fixture = new EditFixture();
        var json = System.Text.Json.JsonDocument.Parse(value).RootElement;
        fixture.EditFails(message, new Dictionary<string, object?> { ["set_theme_colors"] = json });
    }

    [Fact]
    public void Color_UnknownThemeName_IsRejected()
    {
        using var fixture = new EditFixture();
        fixture.EditFails("Invalid color", new { p = "Text", color = "accent9" });
    }
}
