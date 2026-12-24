using System.Xml.Linq;
using DocuPatch.Commands.List;
using DocuPatch.Engine;

namespace DocuPatch.Tests;

/// <summary>
/// A new bullet list that starts deeper than level 0 shows Word's "•" on its starting level, as Word 16's
/// Bullets button does on a level-1 item under a numbered item (measured: new list, level 1 = Symbol U+F0B7).
/// </summary>
public class NestedBulletGlyphTests
{
    private static readonly XNamespace W = Namespaces.W;

    private static (string Text, string? Font) Glyph(EditFixture fixture, string paragraphText, int level)
    {
        var numbering = fixture.Read("word/numbering.xml");
        var numId = int.Parse(fixture.Paragraph(paragraphText).Descendants(W + "numId").Single().Attribute(W + "val")!.Value);
        var abstractNumId = ListHelpers.GetNumAbstractNumId(ListHelpers.FindNum(numbering, numId)!)!.Value;
        var lvl = ListHelpers.GetListLevel(numbering, abstractNumId, level)!;
        return (lvl.Element(W + "lvlText")!.Attribute(W + "val")!.Value,
            lvl.Element(W + "rPr")?.Element(W + "rFonts")?.Attribute(W + "ascii")?.Value);
    }

    [Fact]
    public void Bullet_UnderNumberedItem_UsesWordsBulletOnItsLevel()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { numbered = new[] { "One" } },
            new Dictionary<string, object?> { ["bullet"] = new[] { "Sub" }, ["indent_level"] = 1 });

        Assert.Equal(("", "Symbol"), Glyph(fixture, "Sub", 1));
        Assert.Equal(("", "Wingdings"), Glyph(fixture, "Sub", 2)); // deeper levels keep the sequence
    }

    [Fact]
    public void Bullet_WithBulletChar_UnderNumberedItem_UsesThatCharOnItsLevel()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { numbered = new[] { "One" } },
            new Dictionary<string, object?> { ["bullet"] = new[] { "Sub" }, ["indent_level"] = 1, ["bullet_char"] = "–" });

        Assert.Equal("–", Glyph(fixture, "Sub", 1).Text);
    }

    [Fact]
    public void SetList_Bullet_AtLevelOne_UsesWordsBullet()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Plain" });
        fixture.Edit(new Dictionary<string, object?> { ["set_list"] = fixture.ParagraphId("Plain"), ["type"] = "bullet", ["indent_level"] = 1 });

        Assert.Equal(("", "Symbol"), Glyph(fixture, "Plain", 1));
    }

    [Fact]
    public void NestedItem_InABulletList_KeepsTheLevelOneGlyph()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { bullet = new[] { "Top" } },
            new Dictionary<string, object?> { ["bullet"] = new[] { "Nested" }, ["indent_level"] = 1, ["continue_from"] = "PREV" });

        Assert.Equal(("o", "Courier New"), Glyph(fixture, "Nested", 1));
    }
}
