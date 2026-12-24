using System.Xml.Linq;
using DocuPatch.Engine;

namespace DocuPatch.Tests;

/// <summary>
/// contextual_spacing (Word's "Don't add space between paragraphs of the same style") on styles and paragraphs.
/// </summary>
public class ContextualSpacingTests
{
    private static readonly XNamespace W = Namespaces.W;

    private static XElement? StyleSetting(EditFixture fixture, string styleId) =>
        fixture.Read("word/styles.xml").Root!.Elements(W + "style")
            .Single(s => s.Attribute(W + "styleId")?.Value == styleId)
            .Element(W + "pPr")?.Element(W + "contextualSpacing");

    private static XElement? ParagraphSetting(EditFixture fixture, string text) =>
        fixture.Paragraph(text).Element(W + "pPr")?.Element(W + "contextualSpacing");

    [Fact]
    public void CreateStyle_True_WritesContextualSpacing_AndStylesViewShowsIt()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "DemoBullet", based_on = "Normal", contextual_spacing = true });

        var setting = StyleSetting(fixture, "DemoBullet");
        Assert.NotNull(setting);
        Assert.Null(setting!.Attribute(W + "val"));
        Assert.Contains("Contextual Spacing", fixture.Explore("styles", "DemoBullet"));
    }

    [Fact]
    public void CreateStyle_False_WritesExplicitOff_OnlyWhenTheBaseStyleTurnsItOn()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "SpacedBase", based_on = "Normal", contextual_spacing = true },
            new { create_style = "SpacedList", based_on = "SpacedBase", contextual_spacing = false },
            new { create_style = "PlainOff", based_on = "Normal", contextual_spacing = false });

        Assert.Equal("0", StyleSetting(fixture, "SpacedList")!.Attribute(W + "val")!.Value);
        Assert.Null(StyleSetting(fixture, "PlainOff"));
    }

    [Fact]
    public void EditStyle_SetsTurnsOffAndClears()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "SpacedBase", based_on = "Normal", contextual_spacing = true },
            new { create_style = "Child", based_on = "SpacedBase" });

        fixture.Edit(new { edit_style = "Child", contextual_spacing = false });
        Assert.Equal("0", StyleSetting(fixture, "Child")!.Attribute(W + "val")!.Value);

        fixture.Edit(new { edit_style = "Child", contextual_spacing = true });
        Assert.Null(StyleSetting(fixture, "Child")!.Attribute(W + "val"));

        fixture.Edit(new { edit_style = "Child", clear = new[] { "contextual_spacing" } });
        Assert.Null(StyleSetting(fixture, "Child"));
    }

    [Fact]
    public void Paragraphs_TakeContextualSpacing_OnCreateAndEdit()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "SpacedBase", based_on = "Normal", contextual_spacing = true },
            new { p = "New", contextual_spacing = true },
            new { p = "Inherited off", style = "SpacedBase", contextual_spacing = false },
            new { p = "Edited" });

        Assert.NotNull(ParagraphSetting(fixture, "New"));
        Assert.Equal("0", ParagraphSetting(fixture, "Inherited off")!.Attribute(W + "val")!.Value);

        fixture.Edit(new { edit = fixture.ParagraphId("Edited"), contextual_spacing = true });
        Assert.NotNull(ParagraphSetting(fixture, "Edited"));
    }
}
