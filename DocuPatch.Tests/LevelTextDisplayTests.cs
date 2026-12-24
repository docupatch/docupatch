using DocuPatch.Engine;

namespace DocuPatch.Tests;

/// <summary>
/// Word's symbol-font bullets are private-use code points (Symbol U+F0B7) that print as nothing, so results
/// and views that echo a level's text show the code point and, when the font is known, its glyph.
/// </summary>
public class LevelTextDisplayTests
{
    [Theory]
    [InlineData("%1.", null, "%1.")]
    [InlineData("o", "Courier New", "o")]
    [InlineData("–", null, "–")]
    [InlineData("", "Symbol", "\"•\" (U+F0B7, Symbol)")]
    [InlineData("", "Wingdings", "\"▪\" (U+F0A7, Wingdings)")]
    [InlineData("", null, "U+F0B7")]
    [InlineData("", "Wingdings", "U+F0E8 (Wingdings)")]
    [InlineData("%1", "Symbol", "\"<U+F0B7>%1\" (Symbol)")]
    [InlineData("​", null, "U+200B")]
    [InlineData("😀", null, "😀")]
    public void Describe_ShowsNonPrintingCharactersReadably(string text, string? font, string expected) =>
        Assert.Equal(expected, LevelTextDisplay.Describe(text, font));

    [Fact]
    public void EditListLevel_LevelFormatsText_ShowsTheSymbolBullet()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { bullet = new[] { "Item" } });

        var result = fixture.Edit(new Dictionary<string, object?>
        {
            ["edit_list_level"] = fixture.ParagraphId("Item"),
            ["level_formats"] = new[] { new Dictionary<string, object?> { ["level"] = 0, ["text"] = "", ["font"] = "Symbol" } },
        });

        Assert.Contains("level 0 text=\"•\" (U+F0B7, Symbol)", result);
    }

    [Fact]
    public void EditListLevel_LevelFormatsText_UsesTheLevelsExistingFont()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { bullet = new[] { "Item" } });

        var result = fixture.Edit(new Dictionary<string, object?>
        {
            ["edit_list_level"] = fixture.ParagraphId("Item"),
            ["level_formats"] = new[] { new Dictionary<string, object?> { ["level"] = 2, ["text"] = "" } },
        });

        Assert.Contains("level 2 text=\"▪\" (U+F0A7, Wingdings)", result);
    }

    [Fact]
    public void EditListLevel_BulletChar_ShowsTheSymbolBullet()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { numbered = new[] { "Item" } });

        var result = fixture.Edit(new Dictionary<string, object?>
        {
            ["edit_list_level"] = fixture.ParagraphId("Item"),
            ["indent_level"] = 0,
            ["bullet_char"] = "",
        });

        Assert.Contains("bullet=\"•\" (U+F0B7, Symbol)", result);
    }

    [Fact]
    public void ListsView_Detail_ShowsTheSymbolBullet()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { bullet = new[] { "Item" } });

        var detail = fixture.Explore("lists", fixture.ParagraphId("Item"));

        Assert.Contains("| \"•\" (U+F0B7, Symbol) |", detail);
        Assert.Contains("| \"▪\" (U+F0A7, Wingdings) |", detail);
        Assert.Contains("| o |", detail);
    }
}

/// <summary>An all-digit paragraph ID given to the lists view is a paragraph, not a numId.</summary>
public class ListsViewTargetTests
{
    [Fact]
    public void ListsView_AllDigitParagraphId_IsReadAsAParagraph()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { bullet = new[] { "Item" } });
        var oldId = fixture.ParagraphId("Item");
        fixture.Rewrite("word/document.xml", document =>
            document.Descendants(EditFixture.W + "p").Single(p => p.Value == "Item")
                .SetAttributeValue(EditFixture.W14 + "paraId", "37229069"));
        Assert.NotEqual("37229069", oldId);

        var detail = fixture.Explore("lists", "37229069");

        Assert.Contains("Paragraph 37229069 uses numId=", detail);
        Assert.DoesNotContain("not found", detail);
    }
}
