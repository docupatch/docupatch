using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Commands.List;
using DocuPatch.Engine;
using DocuPatch.Models;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

/// <summary>
/// List commands reproduce what Word 16's Bullets, Numbering, and Increase/Decrease Indent buttons write,
/// as measured by driving those buttons through Word's ExecuteMso and reading the saved XML.
/// </summary>
public class WordListBehaviorTests
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace W14 = Namespaces.W14;

    // ---- Bullets/Numbering on a Normal paragraph: List Paragraph, level 0 at 0.5in ----

    [Fact]
    public void Bullet_OnNormal_UsesListParagraphWithWordIndents()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { bullet = new[] { "One", "Two" } },
            new Dictionary<string, object?> { ["bullet"] = new[] { "Nested" }, ["indent_level"] = 1, ["continue_from"] = "PREV" });

        Assert.Equal("ListParagraph", fixture.StyleOf("One"));
        Assert.Equal("ListParagraph", fixture.StyleOf("Nested"));
        Assert.Equal((720, 360), fixture.EffectiveIndent("One"));
        Assert.Equal((1440, 360), fixture.EffectiveIndent("Nested"));
    }

    [Fact]
    public void BulletAndNumbered_WithListParagraphStyle_DoNotAddItsIndent()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { bullet = new[] { "Bullet" }, style = "ListParagraph" },
            new { p = "Between" },
            new { numbered = new[] { "Number" }, style = "List Paragraph" });

        Assert.Equal((720, 360), fixture.EffectiveIndent("Bullet"));
        Assert.Equal((720, 360), fixture.EffectiveIndent("Number"));
    }

    [Fact]
    public void Bullet_WithIndentedStyle_KeepsStyleAndStartsHalfInchRightOfIt()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { create_style = "IndentedBody", based_on = "Normal", indent = new { left = 0.5 } },
            new { bullet = new[] { "Styled" }, style = "IndentedBody" });

        Assert.Equal("IndentedBody", fixture.StyleOf("Styled"));
        Assert.Equal((1440, 360), fixture.EffectiveIndent("Styled"));
    }

    [Fact]
    public void Bullet_AddsListParagraphStyleWhenDocumentLacksIt()
    {
        using var fixture = new DocumentFixture();
        fixture.Rewrite("word/styles.xml", styles => styles.Root!.Elements(W + "style")
            .Where(s => s.Attribute(W + "styleId")?.Value == "ListParagraph").Remove());

        fixture.Edit(new { bullet = new[] { "One" } });

        var style = fixture.Read("word/styles.xml").Root!.Elements(W + "style")
            .Single(s => s.Attribute(W + "styleId")?.Value == "ListParagraph");
        Assert.Equal("720", style.Descendants(W + "ind").Single().Attribute(W + "left")!.Value);
        Assert.NotNull(style.Descendants(W + "contextualSpacing").SingleOrDefault());
        Assert.Equal((720, 360), fixture.EffectiveIndent("One"));
    }

    [Fact]
    public void SetList_OnNormal_AppliesListParagraph_AndKeepsOtherStyles()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { p = "Plain" }, new { h2 = "Heading" });
        fixture.Edit(new { set_list = fixture.ParagraphId("Plain"), type = "bullet" },
            new { set_list = fixture.ParagraphId("Heading"), type = "bullet" });

        Assert.Equal("ListParagraph", fixture.StyleOf("Plain"));
        Assert.Equal("Heading2", fixture.StyleOf("Heading"));
        Assert.Equal((720, 360), fixture.EffectiveIndent("Plain"));
    }

    [Fact]
    public void SetList_OnIndentedStyle_StartsHalfInchRightOfIt()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { create_style = "IndentedBody", based_on = "Normal", indent = new { left = 0.5 } },
            new { p = "Styled", style = "IndentedBody" });
        fixture.Edit(new { set_list = fixture.ParagraphId("Styled"), type = "numbered" });

        Assert.Equal("IndentedBody", fixture.StyleOf("Styled"));
        Assert.Equal((1440, 360), fixture.EffectiveIndent("Styled"));
    }

    [Fact]
    public void SetList_OnDirectIndent_MeasuresFromItAndDropsIt()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { p = "Indented", indent = new { left = 1.0 } });
        fixture.Edit(new { set_list = fixture.ParagraphId("Indented"), type = "bullet" });

        Assert.Null(fixture.Paragraph("Indented").Element(W + "pPr")!.Element(W + "ind"));
        Assert.Equal((2160, 360), fixture.EffectiveIndent("Indented"));
    }

    // ---- Toggling bullets off resets List Paragraph to Normal ----

    [Fact]
    public void RemoveList_ResetsListParagraphToDefaultStyle_ButKeepsOtherStyles()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { bullet = new[] { "Item" } }, new { h2 = "Heading" });
        fixture.Edit(new { set_list = fixture.ParagraphId("Heading"), type = "bullet" });

        fixture.Edit(new { remove_list = fixture.ParagraphId("Item") },
            new { remove_list = fixture.ParagraphId("Heading") });

        Assert.Null(fixture.StyleOf("Item"));
        Assert.Equal("Heading2", fixture.StyleOf("Heading"));
        Assert.Equal((0, 0), fixture.EffectiveIndent("Item"));
    }

    // ---- Each list has its own definition; indent changes keep the hierarchy ----

    [Fact]
    public void SeparateBulletLists_GetOwnDefinitions_SoMovingOneLeavesTheOther()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { bullet = new[] { "A1" } }, new { p = "Between" }, new { bullet = new[] { "B1" } });

        fixture.Edit(new { edit_list_level = fixture.ParagraphId("A1"), indent_level = 0, list_indent = "1in" });

        Assert.Equal((1440, 360), fixture.EffectiveIndent("A1"));
        Assert.Equal((720, 360), fixture.EffectiveIndent("B1"));
        Assert.NotEqual(fixture.AbstractNumOf("A1"), fixture.AbstractNumOf("B1"));
    }

    [Fact]
    public void EditListLevel_MovesDeeperLevelsWithTheEditedLevel()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { bullet = new[] { "Top" } },
            new Dictionary<string, object?> { ["bullet"] = new[] { "Nested" }, ["indent_level"] = 1, ["continue_from"] = "PREV" });

        var details = fixture.Edit(new { edit_list_level = fixture.ParagraphId("Top"), indent_level = 0, list_indent = "0.75in" });

        Assert.Equal((1080, 360), fixture.EffectiveIndent("Top"));
        Assert.Equal((1800, 360), fixture.EffectiveIndent("Nested"));
        Assert.Contains("keep the hierarchy", details);
    }

    [Fact]
    public void EditListLevel_ExplicitDeeperLevelIsNotShiftedAgain()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { bullet = new[] { "Top" } });

        fixture.Edit(new
        {
            edit_list_level = fixture.ParagraphId("Top"),
            level_formats = new object[]
            {
                new { level = 0, indent = "0.25in" },
                new { level = 1, indent = "1.5in" }
            }
        });

        var numbering = fixture.Read("word/numbering.xml");
        var abstractNumId = fixture.AbstractNumOf("Top");
        Assert.Equal(360, LevelLeft(numbering, abstractNumId, 0));
        Assert.Equal(2160, LevelLeft(numbering, abstractNumId, 1));
        Assert.Equal(2160 + 720, LevelLeft(numbering, abstractNumId, 2));
    }

    // ---- Changing an item's level drops its direct indent ----

    [Fact]
    public void EditListItem_LevelChange_ClearsDirectIndent()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { bullet = new[] { "One", "Two" } });
        var two = fixture.ParagraphId("Two");
        fixture.Rewrite("word/document.xml", document => document.Descendants(W + "p")
            .Single(p => p.Attribute(W14 + "paraId")?.Value == two)
            .Element(W + "pPr")!.Add(new XElement(W + "ind", new XAttribute(W + "left", 2160))));

        var details = fixture.Edit(new { edit_list_item = two, indent_level = 1 });

        Assert.Null(fixture.Paragraph("Two").Element(W + "pPr")!.Element(W + "ind"));
        Assert.Equal((1440, 360), fixture.EffectiveIndent("Two"));
        Assert.Contains("direct indent cleared", details);
    }

    // ---- Numbering button geometry ----

    [Fact]
    public void Numbered_UsesWordNumberingButtonLevels()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { numbered = new[] { "One" } });

        var numbering = fixture.Read("word/numbering.xml");
        var abstractNum = ListHelpers.FindAbstractNum(numbering, fixture.AbstractNumOf("One"))!;
        Assert.Equal("hybridMultilevel", abstractNum.Element(W + "multiLevelType")!.Attribute(W + "val")!.Value);
        var levels = abstractNum.Elements(W + "lvl").Take(3).Select(lvl => (
            Text: lvl.Element(W + "lvlText")!.Attribute(W + "val")!.Value,
            Jc: lvl.Element(W + "lvlJc")!.Attribute(W + "val")!.Value,
            Left: lvl.Descendants(W + "ind").Single().Attribute(W + "left")!.Value,
            Hanging: lvl.Descendants(W + "ind").Single().Attribute(W + "hanging")!.Value)).ToList();
        Assert.Equal(new[]
        {
            ("%1.", "left", "720", "360"),
            ("%2.", "left", "1440", "360"),
            ("%3.", "right", "2160", "180")
        }, levels);
    }

    // ---- fix_all_list_indents agrees with what Word makes ----

    [Fact]
    public void FixAllListIndents_LeavesWordMadeListsAlone_RegardlessOfParagraphOrder()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { bullet = new[] { "Styled" }, style = "ListParagraph" },
            new { p = "Between" },
            new { set_list = "PREV", type = "bullet" });

        var details = fixture.Edit(new { fix_all_list_indents = true, preview = true });

        Assert.Contains("No list indent mismatches", details);
    }

    [Fact]
    public void FixAllListIndents_LeavesLevelsWithConflictingStylesUnchanged()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { create_style = "IndentedBody", based_on = "Normal", indent = new { left = 0.5 } },
            new { bullet = new[] { "Plain" } },
            new { bullet = new[] { "Styled" }, style = "IndentedBody", continue_from = "PREV" });
        var before = fixture.Read("word/numbering.xml").ToString();

        var details = fixture.Edit(new { fix_all_list_indents = true });

        Assert.Contains("expect different indents", details);
        Assert.Equal(before, fixture.Read("word/numbering.xml").ToString());
    }

    // ---- helpers ----

    private static int? LevelLeft(XDocument numbering, int abstractNumId, int level) =>
        ListHelpers.GetListLevel(numbering, abstractNumId, level) is { } lvl ? ListHelpers.ReadLevelLeftIndent(lvl) : null;

    private sealed class DocumentFixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"docupatch-wordlist-{Guid.NewGuid():N}");
        private readonly ServiceProvider _services = Program.BuildDirectServices();
        private readonly string _path;

        public DocumentFixture()
        {
            Directory.CreateDirectory(_directory);
            _path = Path.Combine(_directory, "lists.docx");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), _path);
        }

        public string Edit(params object[] commands)
        {
            var result = _services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(new
            {
                tool = "edit", @params = new { source = _path, commands }
            }));
            Assert.True(result.Ok, result.ErrorInfo?.Message ?? result.Result);
            return result.Result ?? "";
        }

        public XDocument Read(string part)
        {
            using var archive = ZipFile.OpenRead(_path);
            using var stream = archive.GetEntry(part)!.Open();
            return XDocument.Load(stream);
        }

        public void Rewrite(string part, Action<XDocument> edit)
        {
            var xml = Read(part);
            edit(xml);
            using var archive = ZipFile.Open(_path, ZipArchiveMode.Update);
            archive.GetEntry(part)!.Delete();
            using var stream = archive.CreateEntry(part).Open();
            xml.Save(stream);
        }

        public XElement Paragraph(string text) =>
            Read("word/document.xml").Descendants(W + "p").Single(p => p.Value == text);

        public string ParagraphId(string text) => Paragraph(text).Attribute(W14 + "paraId")!.Value;

        public string? StyleOf(string text) =>
            Paragraph(text).Element(W + "pPr")?.Element(W + "pStyle")?.Attribute(W + "val")?.Value;

        public int AbstractNumOf(string text)
        {
            var numId = int.Parse(Paragraph(text).Descendants(W + "numId").Single().Attribute(W + "val")!.Value);
            return ListHelpers.GetNumAbstractNumId(ListHelpers.FindNum(Read("word/numbering.xml"), numId)!)!.Value;
        }

        /// <summary>The left and hanging indent Word renders for the paragraph.</summary>
        public (int Left, int Hanging) EffectiveIndent(string text)
        {
            var document = Read("word/document.xml");
            var structure = new DocumentStructure
            {
                Document = document,
                Styles = Read("word/styles.xml"),
                Numbering = Read("word/numbering.xml"),
                FilePath = _path
            };
            var indent = new IndentResolver(structure)
                .GetEffectiveIndent(document.Descendants(W + "p").Single(p => p.Value == text));
            return (indent.Left, indent.Hanging);
        }

        public void Dispose()
        {
            _services.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
