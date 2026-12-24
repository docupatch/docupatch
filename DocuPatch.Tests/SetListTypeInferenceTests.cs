using System.Xml.Linq;
using DocuPatch.Commands.List;
using DocuPatch.Engine;

namespace DocuPatch.Tests;

/// <summary>
/// set_list without `type` takes the kind from a list style in `style` (a numbered list style numbers the
/// paragraph, as applying it does in Word) or from numbered-only options, instead of always making a bullet.
/// </summary>
public class SetListTypeInferenceTests
{
    private static readonly XNamespace W = Namespaces.W;

    private static void CreateListStyle(EditFixture fixture, string styleId, string kind) =>
        fixture.Edit(
            new { create_style = styleId, based_on = "Normal", indent = new { left = 0.6 } },
            new Dictionary<string, object?>
            {
                ["create_abstract_num"] = kind,
                ["level_formats"] = new[] { new { level = 0, style = styleId } }
            });

    private static bool? IsBullet(EditFixture fixture, string text, string styleId)
    {
        var numPr = fixture.Paragraph(text).Element(W + "pPr")?.Element(W + "numPr");
        var numId = numPr != null
            ? int.Parse(numPr.Element(W + "numId")!.Attribute(W + "val")!.Value)
            : ListHelpers.GetStyleNumberingInfo(fixture.Read("word/styles.xml"), styleId)!.Value.numId;
        return ListHelpers.IsBulletListLevel(fixture.Read("word/numbering.xml"), numId, 0);
    }

    [Fact]
    public void SetList_NumberedListStyle_NoType_JoinsAsNumbered()
    {
        using var fixture = new EditFixture();
        CreateListStyle(fixture, "DemoNumber", "numbered");
        fixture.Edit(new { p = "Item" });

        var result = fixture.Edit(new { set_list = fixture.ParagraphId("Item"), style = "DemoNumber" });

        Assert.Contains("to numbered list, joining the list of style 'DemoNumber'", result);
        Assert.Null(fixture.Paragraph("Item").Element(W + "pPr")!.Element(W + "numPr"));
        Assert.False(IsBullet(fixture, "Item", "DemoNumber"));
    }

    [Fact]
    public void SetList_NumberedListStyle_NoType_WithStart_RestartsTheStylesList()
    {
        using var fixture = new EditFixture();
        CreateListStyle(fixture, "DemoNumber", "numbered");
        fixture.Edit(new { p = "Item" });

        var result = fixture.Edit(new { set_list = fixture.ParagraphId("Item"), style = "DemoNumber", start = 3 });

        Assert.Contains("restarting the list of style 'DemoNumber' at 3", result);
    }

    [Fact]
    public void SetList_BulletListStyle_NoType_JoinsAsBullet()
    {
        using var fixture = new EditFixture();
        CreateListStyle(fixture, "DemoBullet", "bullet");
        fixture.Edit(new { p = "Item" });

        var result = fixture.Edit(new { set_list = fixture.ParagraphId("Item"), style = "DemoBullet" });

        Assert.Contains("to bullet list, joining the list of style 'DemoBullet'", result);
    }

    [Fact]
    public void SetList_NoTypeNoStyle_IsStillABullet()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Item" });

        Assert.Contains("to bullet list", fixture.Edit(new { set_list = fixture.ParagraphId("Item") }));
    }

    [Fact]
    public void SetList_NoType_NumberFormat_IsNumbered()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Item" });

        Assert.Contains("to numbered list",
            fixture.Edit(new { set_list = fixture.ParagraphId("Item"), number_format = "upperRoman" }));
    }

    [Fact]
    public void SetList_NumberedListStyle_NoType_WithBulletChar_IsRejected()
    {
        using var fixture = new EditFixture();
        CreateListStyle(fixture, "DemoNumber", "numbered");
        fixture.Edit(new { p = "Item" });

        fixture.EditFails("is a numbered list style, but bullet_char is a bullet option",
            new { set_list = fixture.ParagraphId("Item"), style = "DemoNumber", bullet_char = "-" });
    }

    [Fact]
    public void SetList_ExplicitType_StillOverridesTheStyle()
    {
        using var fixture = new EditFixture();
        CreateListStyle(fixture, "DemoNumber", "numbered");
        fixture.Edit(new { p = "Item" });

        var result = fixture.Edit(new { set_list = fixture.ParagraphId("Item"), type = "bullet", style = "DemoNumber" });

        Assert.Contains("to bullet list", result);
        Assert.True(IsBullet(fixture, "Item", "DemoNumber"));
    }

    [Fact]
    public void SetList_UnknownType_IsRejected()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Item" });

        fixture.EditFails("Invalid set_list type 'checkbox'", new { set_list = fixture.ParagraphId("Item"), type = "checkbox" });
    }
}
