using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Models;

namespace DocuPatch.Tests;

/// <summary>
/// Regressions from the November 2026 review: list consolidation, bullet glyph fonts, legal lists, and
/// list number display.
/// </summary>
public class ListReviewRound3Tests
{
    private static readonly XNamespace W = EditFixture.W;
    private static readonly XNamespace W14 = EditFixture.W14;

    /// <summary>Displayed list numbers of the body's list items, in document order.</summary>
    private static List<string> Numbers(EditFixture fixture)
    {
        var document = fixture.Read("word/document.xml");
        var numbers = new ListNumberCalculator(new DocumentStructure
        {
            Document = document,
            Numbering = fixture.Read("word/numbering.xml"),
            Styles = fixture.Read("word/styles.xml"),
            FilePath = fixture.Path
        }).GetAllListNumbers();
        return document.Descendants(W + "p")
            .Select(p => p.Attribute(W14 + "paraId")?.Value)
            .Where(id => id != null && numbers.ContainsKey(id))
            .Select(id => numbers[id!].DisplayNumber).ToList();
    }

    private static int NumId(EditFixture fixture, string text) =>
        int.Parse(fixture.Paragraph(text).Element(W + "pPr")!.Element(W + "numPr")!.Element(W + "numId")!.Attribute(W + "val")!.Value);

    private static int AbstractOf(EditFixture fixture, string text)
    {
        var numId = NumId(fixture, text).ToString();
        return int.Parse(fixture.Read("word/numbering.xml").Root!.Elements(W + "num")
            .Single(n => n.Attribute(W + "numId")!.Value == numId)
            .Element(W + "abstractNumId")!.Attribute(W + "val")!.Value);
    }

    private static XElement Level(EditFixture fixture, string text, int level) =>
        fixture.Read("word/numbering.xml").Root!.Elements(W + "abstractNum")
            .Single(a => a.Attribute(W + "abstractNumId")!.Value == AbstractOf(fixture, text).ToString())
            .Elements(W + "lvl").Single(l => l.Attribute(W + "ilvl")!.Value == level.ToString());

    private static string? Font(XElement level) =>
        level.Element(W + "rPr")?.Element(W + "rFonts")?.Attribute(W + "ascii")?.Value;

    // ---- consolidate_lists / reassign_to keep the target definition's own lists ----

    [Fact]
    public void ConsolidateLists_IntoTheLaterList_KeepsThatListsNumbers()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { numbered = new[] { "A1", "A2" } }, new { p = "Between" }, new { numbered = new[] { "B1", "B2" } });

        var result = fixture.Edit(new { consolidate_lists = AbstractOf(fixture, "B1"), from_abstract_nums = new[] { AbstractOf(fixture, "A1") } });

        Assert.Equal(new[] { "1.", "2.", "1.", "2." }, Numbers(fixture));
        Assert.Equal(AbstractOf(fixture, "A1"), AbstractOf(fixture, "B1"));
        Assert.Contains("Kept the numbering of 1 list sequence", result);
    }

    [Fact]
    public void EditListsWhereReassign_IntoTheLaterList_KeepsThatListsNumbers()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { numbered = new[] { "A1", "A2" } }, new { p = "Between" }, new { numbered = new[] { "B1", "B2", "B3" } });

        fixture.Edit(new Dictionary<string, object?>
        {
            ["edit_lists_where"] = new { abstract_num_id = AbstractOf(fixture, "A1") },
            ["reassign_to"] = AbstractOf(fixture, "B1")
        });

        Assert.Equal(new[] { "1.", "2.", "1.", "2.", "3." }, Numbers(fixture));
    }

    [Fact]
    public void ConsolidateLists_WhenTheTargetListContinuesAfterAMovedList_KeepsCountingWhereItWas()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { numbered = new[] { "B1", "B2" } });
        fixture.Edit(new { numbered = new[] { "B3", "B4" }, continue_from = fixture.ParagraphId("B2") });
        fixture.Edit(new { add_after = fixture.ParagraphId("B2"), numbered = new[] { "A1", "A2", "A3" } });
        Assert.Equal(new[] { "1.", "2.", "1.", "2.", "3.", "3.", "4." }, Numbers(fixture));

        fixture.Edit(new { consolidate_lists = AbstractOf(fixture, "B1"), from_abstract_nums = new[] { AbstractOf(fixture, "A1") } });

        // B3 follows the moved list A in the shared counters; it must still read 3., not 4.
        Assert.Equal(new[] { "1.", "2.", "1.", "2.", "3.", "3.", "4." }, Numbers(fixture));
        Assert.NotEqual(NumId(fixture, "B2"), NumId(fixture, "B3"));
        Assert.Equal(NumId(fixture, "B2"), NumId(fixture, "B4"));
    }

    [Fact]
    public void ConsolidateLists_IntoTheEarlierList_AddsNoRestart()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { numbered = new[] { "A1", "A2" } }, new { p = "Between" }, new { numbered = new[] { "B1", "B2" } });
        var targetNumId = NumId(fixture, "A1");

        var result = fixture.Edit(new { consolidate_lists = AbstractOf(fixture, "A1"), from_abstract_nums = new[] { AbstractOf(fixture, "B1") } });

        Assert.Equal(new[] { "1.", "2.", "1.", "2." }, Numbers(fixture));
        Assert.DoesNotContain("Kept the numbering", result);
        Assert.Empty(fixture.Read("word/numbering.xml").Root!.Elements(W + "num")
            .Single(n => n.Attribute(W + "numId")!.Value == targetNumId.ToString()).Elements(W + "lvlOverride"));
    }

    // ---- custom bullet text on a Wingdings level ----

    [Fact]
    public void NewBulletList_OrdinaryTextOnAWingdingsLevel_GetsNoPictographFont()
    {
        using var fixture = new EditFixture();

        fixture.Edit(new { bullet = new[] { "top" }, level_formats = new[] { new { level = 2, text = "-" } } });

        var level = Level(fixture, "top", 2);
        Assert.Equal("-", level.Element(W + "lvlText")!.Attribute(W + "val")!.Value);
        Assert.Null(Font(level));
        Assert.Equal("Wingdings", Font(Level(fixture, "top", 5)));
    }

    [Fact]
    public void EditListLevel_BulletCharOnAWingdingsLevel_DropsThePictographFont()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { bullet = new[] { "top" } });
        var top = fixture.ParagraphId("top");
        Assert.Equal("Wingdings", Font(Level(fixture, "top", 2)));

        fixture.Edit(new { edit_list_level = top, indent_level = 2, bullet_char = "-" });
        Assert.Null(Font(Level(fixture, "top", 2)));

        fixture.Edit(new { edit_list_level = top, level_formats = new[] { new { level = 5, text = "*" } } });
        Assert.Null(Font(Level(fixture, "top", 5)));

        // A Wingdings glyph code keeps the font it belongs to.
        fixture.Edit(new { edit_list_level = top, indent_level = 8, bullet_char = "" });
        Assert.Equal("Wingdings", Font(Level(fixture, "top", 8)));
    }

    [Fact]
    public void EditListLevel_BulletCharOnANumberedWingdingsLevel_GetsNoPictographFont()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { numbered = new[] { "one" } });

        fixture.Edit(new { edit_list_level = fixture.ParagraphId("one"), indent_level = 2, bullet_char = "-" });

        var level = Level(fixture, "one", 2);
        Assert.Equal("bullet", level.Element(W + "numFmt")!.Attribute(W + "val")!.Value);
        Assert.Null(Font(level));
    }

    // ---- legal lists ----

    [Fact]
    public void LegalList_LevelFormatWithoutText_KeepsTheTrailingPeriod()
    {
        using var fixture = new EditFixture();

        fixture.Edit(new { numbered = new[] { "one" }, legal = true, level_formats = new[] { new { level = 1, indent = "1in" } } });

        Assert.Equal("%1.%2.", Level(fixture, "one", 1).Element(W + "lvlText")!.Attribute(W + "val")!.Value);
        Assert.Equal("%1.%2.%3.", Level(fixture, "one", 2).Element(W + "lvlText")!.Attribute(W + "val")!.Value);
    }

    [Fact]
    public void LegalList_LevelFormatSuffix_IsStillHonoured()
    {
        using var fixture = new EditFixture();

        fixture.Edit(new
        {
            numbered = new[] { "one" },
            legal = true,
            level_formats = new object[] { new { level = 1, suffix = ")" }, new { level = 2, suffix = "none" } }
        });

        Assert.Equal("%1.%2)", Level(fixture, "one", 1).Element(W + "lvlText")!.Attribute(W + "val")!.Value);
        Assert.Equal("%1.%2.%3", Level(fixture, "one", 2).Element(W + "lvlText")!.Attribute(W + "val")!.Value);
    }

    // ---- list number display ----

    [Fact]
    public void LetterNumbering_RepeatsTheLetterAfterZ()
    {
        using var fixture = new EditFixture();

        fixture.Edit(new { numbered = Enumerable.Range(1, 54).Select(i => $"item{i}").ToArray(), number_format = "lowerLetter" });

        var numbers = Numbers(fixture);
        Assert.Equal(new[] { "y.", "z.", "aa.", "bb.", "cc." }, numbers.Skip(24).Take(5));
        Assert.Equal(new[] { "zz.", "aaa.", "bbb." }, numbers.Skip(51).Take(3));
    }

    [Fact]
    public void EmptyLevelText_ShowsNoNumber()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { numbered = new[] { "one", "two" } });
        fixture.Edit(new { numbered = new[] { "sub a", "sub b" }, continue_from = fixture.ParagraphId("two"), indent_level = 1 });

        fixture.Edit(new { edit_list_level = fixture.ParagraphId("sub a"), level_formats = new[] { new { level = 1, text = "" } } });

        Assert.Equal(new[] { "1.", "2.", "", "" }, Numbers(fixture));
    }
}
