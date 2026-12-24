using System.Xml.Linq;
using DocuPatch.Commands.List;
using DocuPatch.Engine;
using DocuPatch.Models;

namespace DocuPatch.Tests;

/// <summary>
/// Items given a list style (a paragraph style that bullets or numbers its paragraphs) join that style's
/// list; numbering tab stops follow indent changes on levels that omit w:suff; and the styles and lists views
/// report list overrides and style-only list references.
/// </summary>
public class ListStyleJoinTests
{
    private static readonly XNamespace W = Namespaces.W;

    /// <summary>Creates paragraph style <paramref name="styleId"/> linked to level 0 of a new list of the given kind.</summary>
    private static void CreateListStyle(EditFixture fixture, string styleId, string kind)
    {
        fixture.Edit(
            new { create_style = styleId, based_on = "Normal", indent = new { left = 0.6 } },
            new Dictionary<string, object?>
            {
                ["create_abstract_num"] = kind,
                ["level_formats"] = new[] { new { level = 0, style = styleId } }
            });
    }

    private static XElement? NumPr(EditFixture fixture, string text) =>
        fixture.Paragraph(text).Element(W + "pPr")?.Element(W + "numPr");

    private static int NumCount(EditFixture fixture) =>
        fixture.Read("word/numbering.xml").Root!.Elements(W + "num").Count();

    private static int StyleNumId(EditFixture fixture, string styleId) =>
        ListHelpers.GetStyleNumberingInfo(fixture.Read("word/styles.xml"), styleId)!.Value.numId;

    [Fact]
    public void Bullet_WithBulletListStyle_JoinsTheStylesList()
    {
        using var fixture = new EditFixture();
        CreateListStyle(fixture, "DemoBullet", "bullet");
        var numsBefore = NumCount(fixture);

        fixture.Edit(new { bullet = new[] { "One", "Two" }, style = "DemoBullet" });

        Assert.Equal("DemoBullet", fixture.Paragraph("One").Element(W + "pPr")!.Element(W + "pStyle")!.Attribute(W + "val")!.Value);
        Assert.Null(NumPr(fixture, "One"));
        Assert.Null(NumPr(fixture, "Two"));
        Assert.Equal(numsBefore, NumCount(fixture));
    }

    [Fact]
    public void Numbered_WithNumberedListStyle_JoinsTheStylesList_AndContinues()
    {
        using var fixture = new EditFixture();
        CreateListStyle(fixture, "DemoNumber", "numbered");
        var numsBefore = NumCount(fixture);

        fixture.Edit(new { numbered = new[] { "First" }, style = "DemoNumber" },
            new Dictionary<string, object?> { ["numbered"] = new[] { "Second" }, ["continue_from"] = "PREV" });

        Assert.Null(NumPr(fixture, "First"));
        Assert.Null(NumPr(fixture, "Second"));
        Assert.Equal(numsBefore, NumCount(fixture));
    }

    [Fact]
    public void Bullet_WithListStyle_AtDeeperLevel_UsesTheStylesListWithDirectLevel()
    {
        using var fixture = new EditFixture();
        CreateListStyle(fixture, "DemoBullet", "bullet");

        fixture.Edit(new Dictionary<string, object?> { ["bullet"] = new[] { "Deep" }, ["style"] = "DemoBullet", ["indent_level"] = 1 });

        var numPr = NumPr(fixture, "Deep")!;
        Assert.Equal(StyleNumId(fixture, "DemoBullet").ToString(), numPr.Element(W + "numId")!.Attribute(W + "val")!.Value);
        Assert.Equal("1", numPr.Element(W + "ilvl")!.Attribute(W + "val")!.Value);
    }

    [Fact]
    public void Numbered_WithBulletListStyle_StillStartsItsOwnList()
    {
        using var fixture = new EditFixture();
        CreateListStyle(fixture, "DemoBullet", "bullet");

        fixture.Edit(new { numbered = new[] { "Counted" }, style = "DemoBullet" });

        var numId = NumPr(fixture, "Counted")!.Element(W + "numId")!.Attribute(W + "val")!.Value;
        Assert.NotEqual(StyleNumId(fixture, "DemoBullet").ToString(), numId);
    }

    [Fact]
    public void Bullet_WithListStyle_AndNewListOptions_StartsItsOwnList()
    {
        using var fixture = new EditFixture();
        CreateListStyle(fixture, "DemoBullet", "bullet");

        fixture.Edit(new Dictionary<string, object?> { ["bullet"] = new[] { "Dash" }, ["style"] = "DemoBullet", ["bullet_char"] = "-" });

        Assert.NotNull(NumPr(fixture, "Dash"));
    }

    [Fact]
    public void SetList_WithListStyle_JoinsTheStylesList()
    {
        using var fixture = new EditFixture();
        CreateListStyle(fixture, "DemoBullet", "bullet");
        fixture.Edit(new { p = "Plain" });

        var result = fixture.Edit(new { set_list = fixture.ParagraphId("Plain"), type = "bullet", style = "DemoBullet" });

        Assert.Null(NumPr(fixture, "Plain"));
        Assert.Contains("joining the list of style 'DemoBullet'", result);
    }

    [Fact]
    public void EditListLevel_MovesNumberingTab_WhenSuffIsOmitted()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { bullet = new[] { "Item" } });
        var numId = NumPr(fixture, "Item")!.Element(W + "numId")!.Attribute(W + "val")!.Value;

        // Word omits w:suff when the number is followed by a tab; give level 0 a num tab away from its indent.
        fixture.Rewrite("word/numbering.xml", numbering =>
        {
            var lvl = Level0(numbering, numId);
            lvl.Element(W + "suff")?.Remove();
            var pPr = lvl.Element(W + "pPr")!;
            pPr.Element(W + "tabs")?.Remove();
            pPr.AddFirst(new XElement(W + "tabs",
                new XElement(W + "tab", new XAttribute(W + "val", "num"), new XAttribute(W + "pos", "1000"))));
        });

        fixture.Edit(new { edit_list_level = fixture.ParagraphId("Item"), list_indent = "1in" });

        var tab = Level0(fixture.Read("word/numbering.xml"), numId).Descendants(W + "tab").Single();
        Assert.Equal("1440", tab.Attribute(W + "pos")!.Value);
    }

    [Fact]
    public void StylesView_ReportsParagraphsWhoseNumPrOverridesTheStylesList()
    {
        using var fixture = new EditFixture();
        CreateListStyle(fixture, "DemoBullet", "bullet");
        fixture.Edit(new Dictionary<string, object?> { ["bullet"] = new[] { "Private" }, ["style"] = "DemoBullet", ["bullet_char"] = "-" });

        var styles = fixture.Explore("styles");

        Assert.Contains("List Overrides Detected", styles);
        Assert.Contains(fixture.ParagraphId("Private"), styles);
        Assert.DoesNotContain("No Direct Formatting Issues", styles);
    }

    [Fact]
    public void StylesView_DoesNotReportItemsInTheStylesOwnList()
    {
        using var fixture = new EditFixture();
        CreateListStyle(fixture, "DemoBullet", "bullet");
        fixture.Edit(new { bullet = new[] { "Joined" }, style = "DemoBullet" });

        Assert.DoesNotContain("List Overrides Detected", fixture.Explore("styles"));
    }

    [Fact]
    public void ListsView_DoesNotCallAStyleOnlyListUnused()
    {
        using var fixture = new EditFixture();
        CreateListStyle(fixture, "DemoBullet", "bullet");
        var numId = StyleNumId(fixture, "DemoBullet");

        var lists = fixture.Explore("lists");

        Assert.DoesNotContain($"{numId} *(unused)*", lists);
        Assert.Contains($"{numId} (no items; used by style `DemoBullet`)", lists);
    }

    private static Dictionary<string, string> DisplayNumbers(EditFixture fixture)
    {
        var structure = new DocumentStructure
        {
            Document = fixture.Read("word/document.xml"),
            Styles = fixture.Read("word/styles.xml"),
            Numbering = fixture.Read("word/numbering.xml"),
            FilePath = fixture.Path
        };
        var byId = new ListNumberCalculator(structure).GetAllListNumbers();
        return structure.Document.Descendants(W + "p")
            .Where(p => byId.ContainsKey(p.Attribute(Namespaces.W14 + "paraId")!.Value))
            .ToDictionary(p => p.Value, p => byId[p.Attribute(Namespaces.W14 + "paraId")!.Value].DisplayNumber);
    }

    private static int? DefinitionOf(EditFixture fixture, int numId) =>
        ListHelpers.GetNumAbstractNumId(ListHelpers.FindNum(fixture.Read("word/numbering.xml"), numId)!);

    [Fact]
    public void Numbered_WithListStyleAndStart_RestartsOnTheStylesOwnDefinition()
    {
        using var fixture = new EditFixture();
        CreateListStyle(fixture, "DemoNumber", "numbered");
        var definitionsBefore = fixture.Read("word/numbering.xml").Root!.Elements(W + "abstractNum").Count();

        fixture.Edit(new { numbered = new[] { "A1", "A2" }, style = "DemoNumber" },
            new { p = "Between" },
            new Dictionary<string, object?> { ["numbered"] = new[] { "B1", "B2" }, ["style"] = "DemoNumber", ["start"] = 1 });

        var styleNumId = StyleNumId(fixture, "DemoNumber");
        var restart = int.Parse(NumPr(fixture, "B1")!.Element(W + "numId")!.Attribute(W + "val")!.Value);
        Assert.NotEqual(styleNumId, restart);
        Assert.Equal(DefinitionOf(fixture, styleNumId), DefinitionOf(fixture, restart));
        Assert.Null(NumPr(fixture, "B2"));
        Assert.Equal(definitionsBefore, fixture.Read("word/numbering.xml").Root!.Elements(W + "abstractNum").Count());

        var numbers = DisplayNumbers(fixture);
        Assert.Equal("1.", numbers["A1"]);
        Assert.Equal("2.", numbers["A2"]);
        Assert.Equal("1.", numbers["B1"]);
        Assert.Equal("2.", numbers["B2"]);
    }

    [Fact]
    public void SetList_WithListStyleAndStart_RestartsOnTheStylesOwnDefinition()
    {
        using var fixture = new EditFixture();
        CreateListStyle(fixture, "DemoNumber", "numbered");
        fixture.Edit(new { numbered = new[] { "A1" }, style = "DemoNumber" }, new { p = "Restarted" });

        fixture.Edit(new { set_list = fixture.ParagraphId("Restarted"), type = "numbered", style = "DemoNumber", start = 1 });

        var styleNumId = StyleNumId(fixture, "DemoNumber");
        var restart = int.Parse(NumPr(fixture, "Restarted")!.Element(W + "numId")!.Attribute(W + "val")!.Value);
        Assert.NotEqual(styleNumId, restart);
        Assert.Equal(DefinitionOf(fixture, styleNumId), DefinitionOf(fixture, restart));
        Assert.Equal("1.", DisplayNumbers(fixture)["Restarted"]);
    }

    [Fact]
    public void StylesView_DoesNotReportRestartsOnTheStylesOwnDefinition()
    {
        using var fixture = new EditFixture();
        CreateListStyle(fixture, "DemoNumber", "numbered");
        fixture.Edit(new { numbered = new[] { "A1", "A2" }, style = "DemoNumber" },
            new Dictionary<string, object?> { ["numbered"] = new[] { "B1", "B2" }, ["style"] = "DemoNumber", ["start"] = 1 });

        Assert.DoesNotContain("List Overrides Detected", fixture.Explore("styles"));
    }

    private static XElement Level0(XDocument numbering, string numId)
    {
        var num = ListHelpers.FindNum(numbering, int.Parse(numId))!;
        var abstractId = ListHelpers.GetNumAbstractNumId(num)!.Value;
        return ListHelpers.GetListLevel(numbering, abstractId, 0)!;
    }
}
