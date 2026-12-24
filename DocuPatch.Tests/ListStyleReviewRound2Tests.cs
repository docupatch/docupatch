using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DocuPatch.Commands.List;
using DocuPatch.Engine;
using DocuPatch.Models;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

/// <summary>
/// Regression tests for the second list/style review. Expected values are what Word 16 renders or writes,
/// measured through COM (ListFormat.ListString, LeftIndent/FirstLineIndent, and the flat XML Word saves
/// after its Bullets, Numbering, RemoveNumbers and Restart Numbering commands).
/// </summary>
public class ListStyleReviewRound2Tests
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace W14 = Namespaces.W14;
    private const string Ns = "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" xmlns:w14=\"http://schemas.microsoft.com/office/word/2010/wordml\"";

    // ---- helpers ----

    private static string Explore(EditFixture fixture, string view, string? target = null)
    {
        using var services = Program.BuildDirectServices();
        var parameters = new Dictionary<string, object> { ["source"] = fixture.Path, ["view"] = view };
        if (target != null) parameters["target"] = target;
        var response = services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(new
        {
            tool = "explore", @params = parameters
        }));
        Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);
        return response.Result!;
    }

    /// <summary>Level of the abstractNum behind the num a paragraph style links to.</summary>
    private static XElement StyleLevel(EditFixture fixture, string styleId, int level)
    {
        var numId = int.Parse(Val(fixture.Read("word/styles.xml").Descendants(W + "style")
            .Single(s => s.Attribute(W + "styleId")?.Value == styleId).Descendants(W + "numId").Single())!);
        var numbering = fixture.Read("word/numbering.xml");
        return ListHelpers.GetListLevel(numbering, ListHelpers.GetNumAbstractNumId(ListHelpers.FindNum(numbering, numId)!)!.Value, level)!;
    }

    private static DocumentStructure Structure(EditFixture fixture) => new()
    {
        Document = fixture.Read("word/document.xml"),
        Styles = fixture.Read("word/styles.xml"),
        Numbering = fixture.HasPart("word/numbering.xml") ? fixture.Read("word/numbering.xml") : null,
        FilePath = fixture.Path
    };

    private static (int Left, int Hanging) Indent(EditFixture fixture, string text)
    {
        var structure = Structure(fixture);
        var indent = new IndentResolver(structure)
            .GetEffectiveIndent(structure.Document.Descendants(W + "p").Single(p => p.Value == text));
        return (indent.Left, indent.Hanging);
    }

    private static string? Number(EditFixture fixture, string text) =>
        new ListNumberCalculator(Structure(fixture)).GetListNumber(fixture.ParagraphId(text))?.DisplayNumber;

    private static int NumIdOf(EditFixture fixture, string text) =>
        int.Parse(fixture.Paragraph(text).Descendants(W + "numId").Single().Attribute(W + "val")!.Value);

    private static int AbstractNumOf(EditFixture fixture, string text) =>
        ListHelpers.GetNumAbstractNumId(ListHelpers.FindNum(fixture.Read("word/numbering.xml"), NumIdOf(fixture, text))!)!.Value;

    private static XElement Level(EditFixture fixture, string text, int level) =>
        ListHelpers.GetListLevel(fixture.Read("word/numbering.xml"), AbstractNumOf(fixture, text), level)!;

    private static int LevelLeft(EditFixture fixture, string text, int level) =>
        ListHelpers.ReadLevelLeftIndent(Level(fixture, text, level))!.Value;

    private static string? Val(XElement? element) => element?.Attribute(W + "val")?.Value;

    private static string P(string text, string ppr = "", int id = 0) =>
        $"<w:p w14:paraId=\"{0x10000000 + id:X8}\"><w:pPr>{ppr}</w:pPr><w:r><w:t>{text}</w:t></w:r></w:p>";

    private static string NumPr(int? numId, int? ilvl) =>
        "<w:numPr>" + (ilvl is { } l ? $"<w:ilvl w:val=\"{l}\"/>" : "") + (numId is { } n ? $"<w:numId w:val=\"{n}\"/>" : "") + "</w:numPr>";

    private static string Lvl(int ilvl, string fmt, string text, int start = 1, string extra = "", int? left = null, int hanging = 360) =>
        $"<w:lvl w:ilvl=\"{ilvl}\"><w:start w:val=\"{start}\"/><w:numFmt w:val=\"{fmt}\"/>{extra}<w:lvlText w:val=\"{text}\"/><w:lvlJc w:val=\"left\"/>" +
        $"<w:pPr><w:ind w:left=\"{left ?? 720 * (ilvl + 1)}\" w:hanging=\"{hanging}\"/></w:pPr></w:lvl>";

    private static DocumentStructure Crafted(string body, string numbering, string styles = "") => new()
    {
        Document = XDocument.Parse($"<w:document {Ns}><w:body>{body}</w:body></w:document>"),
        Numbering = XDocument.Parse($"<w:numbering {Ns}>{numbering}</w:numbering>"),
        Styles = XDocument.Parse($"<w:styles {Ns}><w:style w:type=\"paragraph\" w:default=\"1\" w:styleId=\"Normal\"><w:name w:val=\"Normal\"/></w:style>{styles}</w:styles>"),
        FilePath = "crafted.docx"
    };

    private static string Style(string id, string ppr, string basedOn = "Normal") =>
        $"<w:style w:type=\"paragraph\" w:styleId=\"{id}\"><w:name w:val=\"{id}\"/><w:basedOn w:val=\"{basedOn}\"/><w:pPr>{ppr}</w:pPr></w:style>";

    // ---- Finding 1: edit_lists_where set_indent sets level 0 and shifts deeper levels ----

    [Fact]
    public void EditListsWhere_SetIndent_MovesLevelZeroAndKeepsTheHierarchy()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { bullet = new[] { "b0" } },
            new Dictionary<string, object?> { ["bullet"] = new[] { "b1" }, ["indent_level"] = 1, ["continue_from"] = "PREV" },
            new { p = "gap" },
            new { numbered = new[] { "n0" } });

        var details = fixture.Edit(new { edit_lists_where = new { type = "bullet" }, set_indent = "1in" });

        // Word's Increase Indent on a whole list moves every level by the same amount; the list is not flattened.
        Assert.Equal((1440, 360), Indent(fixture, "b0"));
        Assert.Equal((2160, 360), Indent(fixture, "b1"));
        Assert.Equal((720, 360), Indent(fixture, "n0"));
        Assert.Contains("Modified 1 list level(s)", details);
    }

    [Fact]
    public void EditListsWhere_LevelFilter_EditsThatLevel_AndUnknownFilterKeysAreRejected()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { numbered = new[] { "n0" } },
            new Dictionary<string, object?> { ["numbered"] = new[] { "n1" }, ["indent_level"] = 1, ["continue_from"] = "PREV" });

        fixture.Edit(new { edit_lists_where = new { type = "numbered", level = 1 }, set_indent = "1.25in" });

        Assert.Equal(720, LevelLeft(fixture, "n0", 0));
        Assert.Equal(1800, LevelLeft(fixture, "n0", 1));
        Assert.Equal(2160 + 360, LevelLeft(fixture, "n0", 2));
        fixture.EditFails("Unknown edit_lists_where filter key 'levels'",
            new { edit_lists_where = new { levels = 1 }, set_indent = "1in" });
        fixture.EditFails("cannot be combined with reassign_to",
            new { edit_lists_where = new { level = 1 }, reassign_to = 0 });
    }

    // ---- Finding 2: indent precedence for style-numbered paragraphs ----

    [Fact]
    public void IndentResolver_StyleNumbering_StyleCarryingNumPrOutranksTheLevel()
    {
        // ind3.docx, measured in Word 16 (left/hanging in twips):
        // W1 NB(numPr) based on BaseInd(3000/600): 720/360 (level beats the numPr style's base)
        // W2 NOwn(numPr + 2000/500): 2000/500; W3 NDerived(based on NOwn): 2000/500
        // W4 IndOverNum(4000/700) based on NumBase(numPr): 4000/700 (a derived style beats the level)
        // W5 direct numPr on PlainInd(2500/250): 720/360 (with direct numPr the level beats every style)
        // W6 NOwn + direct left 5000: 5000/500
        var lvls = string.Concat(Enumerable.Range(0, 4).Select(i =>
            $"<w:abstractNum w:abstractNumId=\"{i}\">{Lvl(0, "decimal", "%1.")}</w:abstractNum>"));
        var nums = string.Concat(Enumerable.Range(1, 4).Select(i => $"<w:num w:numId=\"{i}\"><w:abstractNumId w:val=\"{i - 1}\"/></w:num>"));
        var structure = Crafted(
            P("W1", "<w:pStyle w:val=\"NB\"/>", 1) + P("W2", "<w:pStyle w:val=\"NOwn\"/>", 2) +
            P("W3", "<w:pStyle w:val=\"NDerived\"/>", 3) + P("W4", "<w:pStyle w:val=\"IndOverNum\"/>", 4) +
            P("W5", "<w:pStyle w:val=\"PlainInd\"/>" + NumPr(4, 0), 5) +
            P("W6", "<w:pStyle w:val=\"NOwn\"/><w:ind w:left=\"5000\"/>", 6),
            lvls + nums,
            Style("BaseInd", "<w:ind w:left=\"3000\" w:hanging=\"600\"/>") +
            Style("NB", NumPr(1, 0), "BaseInd") +
            Style("NOwn", NumPr(2, 0) + "<w:ind w:left=\"2000\" w:hanging=\"500\"/>") +
            Style("NDerived", "", "NOwn") +
            Style("NumBase", NumPr(3, 0)) +
            Style("IndOverNum", "<w:ind w:left=\"4000\" w:hanging=\"700\"/>", "NumBase") +
            Style("PlainInd", "<w:ind w:left=\"2500\" w:hanging=\"250\"/>"));

        var resolver = new IndentResolver(structure);
        (int, int) Of(string text)
        {
            var indent = resolver.GetEffectiveIndent(structure.Document.Descendants(W + "p").Single(p => p.Value == text));
            return (indent.Left, indent.Hanging);
        }

        Assert.Equal((720, 360), Of("W1"));
        Assert.Equal((2000, 500), Of("W2"));
        Assert.Equal((2000, 500), Of("W3"));
        Assert.Equal((4000, 700), Of("W4"));
        Assert.Equal((720, 360), Of("W5"));
        Assert.Equal((5000, 500), Of("W6"));
    }

    [Fact]
    public void StylesView_NumberedHeadingWithOwnIndent_ShowsTheStyleIndentAsEffective()
    {
        // head1.docx in Word 16: Heading 1 carries numPr and ind left=0 hanging=0; Word renders it at 0/0,
        // not at the level's 0.5in.
        using var fixture = new EditFixture();
        fixture.Edit(new
        {
            create_abstract_num = "numbered",
            level_formats = new object[] { new { level = 0, text = "%1.", style = "Heading1" } }
        }, new { edit_style = "Heading1", indent = new { left = 0.0, hanging = 0.0 } }, new { h1 = "Intro" });

        Assert.Equal((0, 0), Indent(fixture, "Intro"));
        var detail = Explore(fixture, "styles", "Heading1");
        Assert.Contains("Effective Indentation:** left:0.00\"", detail);
        Assert.Contains("overrides the numbering level", detail);
    }

    // ---- Finding 3 and 15: list numbers ----

    [Fact]
    public void ListNumbers_UnusedShallowerLevelsCountFromTheirStart()
    {
        // calc1.docx section C in Word 16: "1.1." "2." "2.2." "3." and, with lvlRestart 0, "3.3.".
        var structure = Crafted(
            P("C deep", NumPr(3, 1), 1) + P("C1", NumPr(3, 0), 2) + P("C1.1", NumPr(3, 1), 3) +
            P("C2", NumPr(3, 0), 4) + P("C2.x", NumPr(3, 1), 5),
            "<w:abstractNum w:abstractNumId=\"1\">" + Lvl(0, "decimal", "%1.") +
            Lvl(1, "decimal", "%1.%2.", extra: "<w:lvlRestart w:val=\"0\"/>") + "</w:abstractNum>" +
            "<w:num w:numId=\"3\"><w:abstractNumId w:val=\"1\"/></w:num>");

        var numbers = new ListNumberCalculator(structure).GetAllListNumbers().Values
            .OrderBy(n => n.ParaId).Select(n => n.DisplayNumber).ToList();
        Assert.Equal(new[] { "1.1.", "2.", "2.2.", "3.", "3.3." }, numbers);
    }

    [Fact]
    public void ListNumbers_ListStartingOnLevelOne_ContinuesAtTwo()
    {
        // Word 16 numbers a list whose first item is on level 1 "a." "2." "3.".
        using var fixture = new EditFixture();
        fixture.Edit(new Dictionary<string, object?> { ["numbered"] = new[] { "sub first" }, ["indent_level"] = 1 },
            new Dictionary<string, object?> { ["numbered"] = new[] { "top", "top2" }, ["continue_from"] = "PREV" });

        Assert.Equal("a.", Number(fixture, "sub first"));
        Assert.Equal("2.", Number(fixture, "top"));
        Assert.Equal("3.", Number(fixture, "top2"));
    }

    [Fact]
    public void ListNumbers_LevelOverrideWithItsOwnStart_WinsOverStartOverride()
    {
        // calc1.docx section G in Word 16: lvlOverride with startOverride 3 and a w:lvl with start 9 gives "I)" "J)".
        var structure = Crafted(
            P("G1", NumPr(7, 0), 1) + P("G2", NumPr(7, 0), 2),
            "<w:abstractNum w:abstractNumId=\"0\">" + Lvl(0, "decimal", "%1.") + "</w:abstractNum>" +
            "<w:num w:numId=\"7\"><w:abstractNumId w:val=\"0\"/><w:lvlOverride w:ilvl=\"0\"><w:startOverride w:val=\"3\"/>" +
            Lvl(0, "upperLetter", "%1)", start: 9) + "</w:lvlOverride></w:num>");

        var numbers = new ListNumberCalculator(structure).GetAllListNumbers().Values
            .OrderBy(n => n.ParaId).Select(n => n.DisplayNumber).ToList();
        Assert.Equal(new[] { "I)", "J)" }, numbers);
    }

    // ---- Finding 4: remove_list on style-numbered paragraphs ----

    [Fact]
    public void RemoveList_OnStyleNumberedHeading_WritesNumIdZeroLikeWord()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new
        {
            create_abstract_num = "numbered",
            legal = true,
            level_formats = new object[] { new { level = 0, text = "%1.", style = "Heading1" }, new { level = 1, text = "%1.%2.", style = "Heading2" } }
        }, new { h1 = "Intro" }, new { h2 = "Sub a" }, new { h2 = "Sub b" }, new { h1 = "Second" });

        var details = fixture.Edit(new { remove_list = fixture.ParagraphId("Intro") },
            new { remove_list = fixture.ParagraphId("Sub b") });

        // Word 16's Numbering toggle / RemoveNumbers on a style-numbered Heading 1 and Heading 2 both write
        // <w:numPr><w:ilvl w:val="0"/><w:numId w:val="0"/></w:numPr>.
        foreach (var text in new[] { "Intro", "Sub b" })
        {
            var numPr = fixture.Paragraph(text).Element(W + "pPr")!.Element(W + "numPr")!;
            Assert.Equal("0", Val(numPr.Element(W + "numId")));
            Assert.Equal("0", Val(numPr.Element(W + "ilvl")));
            Assert.Null(Number(fixture, text));
        }
        Assert.Contains("numId 0 switches that off", details);
        // Word 16 then shows "1.1." for Sub a and "2." for Second (the unused level 0 counts from its start).
        Assert.Equal("1.1.", Number(fixture, "Sub a"));
        Assert.Equal("2.", Number(fixture, "Second"));
    }

    // ---- Finding 5: number_format / bullet_char crossing bullet <-> number ----

    [Fact]
    public void EditListLevel_ChangingBetweenBulletAndNumber_RewritesTextAndFont()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { bullet = new[] { "b0" } }, new { p = "gap" }, new { numbered = new[] { "n0" } });

        fixture.Edit(new { edit_list_level = fixture.ParagraphId("b0"), indent_level = 0, number_format = "decimal" },
            new { edit_list_level = fixture.ParagraphId("n0"), indent_level = 0, bullet_char = "-" });

        var wasBullet = Level(fixture, "b0", 0);
        Assert.Equal("decimal", Val(wasBullet.Element(W + "numFmt")));
        Assert.Equal("%1.", Val(wasBullet.Element(W + "lvlText")));
        Assert.Null(wasBullet.Descendants(W + "rFonts").SingleOrDefault());
        var wasNumber = Level(fixture, "n0", 0);
        Assert.Equal("bullet", Val(wasNumber.Element(W + "numFmt")));
        Assert.Equal("-", Val(wasNumber.Element(W + "lvlText")));
        Assert.NotNull(wasNumber.Descendants(W + "rFonts").SingleOrDefault());
        // Word 16 renders them as "1." and "-".
        Assert.Equal("1.", Number(fixture, "b0"));
        Assert.Equal("-", Number(fixture, "n0"));

        fixture.EditFails("cannot be combined",
            new { edit_list_level = fixture.ParagraphId("n0"), indent_level = 0, number_format = "decimal", bullet_char = "*" });
    }

    [Fact]
    public void EditListsWhere_NumberFormatOnBulletList_MakesItNumbered()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { bullet = new[] { "b0" } });

        fixture.Edit(new { edit_lists_where = new { type = "bullet" }, number_format = "upperRoman" });

        Assert.Equal("I.", Number(fixture, "b0"));
    }

    // ---- Finding 6: set_list on a List Paragraph paragraph ----

    [Fact]
    public void SetList_OnListParagraph_PlacesLevelZeroAtOneInch_AndFixAllAcceptsIt()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "lp para", style = "ListParagraph" }, new { p = "plain" });

        fixture.Edit(new { set_list = fixture.ParagraphId("lp para"), type = "bullet" });

        // Word 16 (m2_word.docx): Bullets on a paragraph already in List Paragraph → level 0 at 1440.
        Assert.Equal((1440, 360), Indent(fixture, "lp para"));
        Assert.Contains("No list indent mismatches", fixture.Edit(new { fix_all_list_indents = true, preview = true }));
        var numbering = fixture.Read("word/numbering.xml").ToString();
        fixture.Edit(new { match_list_indent = fixture.ParagraphId("lp para") });
        Assert.Equal(numbering, fixture.Read("word/numbering.xml").ToString());
        Assert.Contains("No Issues Detected", Explore(fixture, "lists"));
    }

    // ---- Finding 7: joining an adjacent list ----

    [Fact]
    public void SetList_JoinsAnAdjacentListOfTheSameKind_BeforeOrAfter()
    {
        // Word 16 matrix: Bullets after or before a bullet list and Numbering after or before a numbered list
        // join it; a list of the other kind is never joined.
        using var fixture = new EditFixture();
        fixture.Edit(new { bullet = new[] { "b1", "b2" } }, new { p = "after bullets" }, new { p = "before numbers" },
            new { numbered = new[] { "n1", "n2" } }, new { p = "between" }, new { p = "before bullets" },
            new { bullet = new[] { "c1" } }, new { p = "after c" });

        fixture.Edit(new { set_list = fixture.ParagraphId("after bullets"), type = "bullet" },
            new { set_list = fixture.ParagraphId("before numbers"), type = "numbered" },
            new { set_list = fixture.ParagraphId("before bullets"), type = "bullet" },
            new { set_list = fixture.ParagraphId("after c"), type = "numbered" });

        Assert.Equal(NumIdOf(fixture, "b1"), NumIdOf(fixture, "after bullets"));
        Assert.Equal(NumIdOf(fixture, "n1"), NumIdOf(fixture, "before numbers"));
        Assert.Equal(new[] { "1.", "2.", "3." },
            new[] { "before numbers", "n1", "n2" }.Select(text => Number(fixture, text)));
        Assert.Equal(NumIdOf(fixture, "c1"), NumIdOf(fixture, "before bullets"));
        Assert.NotEqual(NumIdOf(fixture, "c1"), NumIdOf(fixture, "after c"));
        Assert.Equal("1.", Number(fixture, "after c"));
    }

    // ---- Finding 8 and the style-validation task ----

    [Fact]
    public void StyleOption_ResolvesDisplayNames_AndRejectsUnknownOrNonParagraphStyles()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "named", style = "heading 1" },
            new { bullet = new[] { "quoted" }, style = "Quote" },
            new { p = "plain" });
        fixture.Edit(new { edit = fixture.ParagraphId("plain"), style = "heading 2" });

        Assert.Equal("Heading1", Val(fixture.Paragraph("named").Descendants(W + "pStyle").Single()));
        Assert.Equal("Heading2", Val(fixture.Paragraph("plain").Descendants(W + "pStyle").Single()));
        Assert.Equal("Quote", Val(fixture.Paragraph("quoted").Descendants(W + "pStyle").Single()));

        fixture.EditFails("[STYLE_NOT_FOUND] Style 'NoSuchStyle' not found", new { p = "bad", style = "NoSuchStyle" });
        fixture.EditFails("STYLE_NOT_FOUND", new { numbered = new[] { "bad" }, style = "NoSuchStyle" });
        fixture.EditFails("STYLE_NOT_FOUND", new { set_list = fixture.ParagraphId("plain"), style = "NoSuchStyle" });
        fixture.EditFails("STYLE_NOT_FOUND", new { edit = fixture.ParagraphId("plain"), style = "NoSuchStyle" });
        fixture.EditFails("is a character style", new { p = "bad", style = "Heading1Char" });
        fixture.EditFails("STYLE_NOT_FOUND", new { add_after = fixture.ParagraphId("plain"), p = "bad", style = "BodyText" });
    }

    [Fact]
    public void StyleOption_AcceptsBuiltInStylesDocuPatchAddsOnSave()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "A caption", style = "Caption" });

        Assert.Contains(fixture.Read("word/styles.xml").Descendants(W + "style"),
            s => s.Attribute(W + "styleId")?.Value == "Caption");
    }

    [Fact]
    public void ListStyle_IndentComesFromTheResolvedStyle()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "IndentedBody", based_on = "Normal", indent = new { left = 0.5 } });
        fixture.Edit(new { bullet = new[] { "by name" }, style = "indentedbody" });

        Assert.Equal("IndentedBody", Val(fixture.Paragraph("by name").Descendants(W + "pStyle").Single()));
        Assert.Equal((1440, 360), Indent(fixture, "by name"));
    }

    // ---- Finding 9: lists view diagnostics ----

    [Fact]
    public void ListsView_DocuPatchMadeLists_ShowNoIssues()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { numbered = new[] { "a", "b" } }, new { p = "mid" }, new { numbered = new[] { "x" } },
            new { bullet = new[] { "b1" } },
            new Dictionary<string, object?> { ["numbered"] = new[] { "n1" }, ["indent_level"] = 1 });

        var lists = Explore(fixture, "lists");
        Assert.Contains("No Issues Detected", lists);
        Assert.DoesNotContain("2.125in", Explore(fixture, "lists", fixture.ParagraphId("a")));
    }

    [Fact]
    public void ListsView_MisplacedLevel_SuggestsCommandsThatRun()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "Body2", based_on = "Normal", indent = new { left = 0.5 } },
            new { bullet = new[] { "item" }, style = "Body2", list_indent = "0.75in" });

        var lists = Explore(fixture, "lists");
        Assert.Contains("Potential Issues", lists);
        var commands = Regex.Matches(lists, @"^\s*(\{""(?:edit_list_level|edit_style)"".*\})\s*$", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(2, commands.Count);
        foreach (var command in commands)
            fixture.Edit(JsonSerializer.Deserialize<JsonElement>(command));
    }

    // ---- Finding 11: start with a startOverride ----

    [Fact]
    public void EditListLevel_Start_UpdatesTheListsStartOverride()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { numbered = new[] { "a", "b" }, start = 5 });

        fixture.Edit(new { edit_list_level = fixture.ParagraphId("a"), indent_level = 0, start = 10 });

        Assert.Equal("10.", Number(fixture, "a"));
        Assert.Equal("11.", Number(fixture, "b"));
    }

    // ---- Finding 12: indented style keeps Word's roman hanging ----

    [Fact]
    public void Numbered_OnIndentedStyle_KeepsRomanLevelHanging()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "IndentedBody", based_on = "Normal", indent = new { left = 0.5 } },
            new { numbered = new[] { "a" }, style = "IndentedBody" });

        // Word 16: level 0 at 1440/360, level 2 (lowerRoman) at 2880 with a 180 hanging.
        Assert.Equal((1440, 360), Indent(fixture, "a"));
        var level2 = Level(fixture, "a", 2).Descendants(W + "ind").Single();
        Assert.Equal("2880", level2.Attribute(W + "left")!.Value);
        Assert.Equal("180", level2.Attribute(W + "hanging")!.Value);
    }

    // ---- Finding 13: numbering tab stops follow indent changes; normalize keeps hangings ----

    [Fact]
    public void IndentChanges_MoveTheNumberingTabStop_AndNormalizeKeepsLevelHanging()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new
        {
            create_abstract_num = "numbered",
            legal = true,
            level_formats = new object[]
            {
                new { level = 0, text = "%1.", follow = "tab", style = "Heading1" },
                new { level = 1, text = "%1.%2.", follow = "tab", style = "Heading2" }
            }
        }, new { h1 = "Intro" }, new { h2 = "Sub" });
        var abstractNumId = int.Parse(StyleLevel(fixture, "Heading1", 0).Parent!.Attribute(W + "abstractNumId")!.Value);

        fixture.Edit(new { edit_abstract_num = abstractNumId, indent_level = 1, list_indent = "1.5in" });
        Assert.Equal("2160", StyleLevel(fixture, "Heading1", 1).Descendants(W + "tab").Single().Attribute(W + "pos")!.Value);

        fixture.Edit(new { normalize_list_hierarchy = abstractNumId, base_indent = "0.75in" });
        foreach (var (level, left) in new[] { (0, 1080), (1, 1800) })
        {
            var lvl = StyleLevel(fixture, "Heading1", level);
            Assert.Equal(left.ToString(), lvl.Descendants(W + "tab").Single().Attribute(W + "pos")!.Value);
            Assert.Equal("720", lvl.Descendants(W + "ind").Single().Attribute(W + "hanging")!.Value);
        }
    }

    // ---- Finding 14: continue_from rejects options that would shape a new list ----

    [Fact]
    public void ContinueFrom_RejectsNewListOptions()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { numbered = new[] { "a" } });
        var a = fixture.ParagraphId("a");

        fixture.EditFails("cannot be combined with start",
            new { numbered = new[] { "b" }, continue_from = a, start = 5 });
        fixture.EditFails("list_indent",
            new { bullet = new[] { "b" }, continue_from = a, list_indent = "1in" });
        fixture.EditFails("level_formats",
            new { numbered = new[] { "b" }, continue_from = a, level_formats = new object[] { new { level = 0, format = "upperRoman" } } });
        fixture.EditFails("legal",
            new { numbered = new[] { "x" } }, new { numbered = new[] { "b" }, continue_from = "PREV", legal = true });
        // PREV with nothing added earlier in the batch has no list to continue.
        fixture.EditFails("has no list item to continue", new { numbered = new[] { "b" }, continue_from = "PREV" });
    }

    // ---- Views: list items from style numbering, numId 0, bullet glyphs ----

    [Fact]
    public void Views_ShowStyleNumberedItems_AndTreatNumIdZeroAsNoList()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "MyNumber", based_on = "Normal" },
            new { create_abstract_num = "numbered", level_formats = new object[] { new { level = 0, text = "%1.", style = "MyNumber" } } },
            new { p = "styled one", style = "MyNumber" }, new { p = "styled two", style = "MyNumber" },
            new { bullet = new[] { "glyph" } }, new { p = "zero" });
        var zero = fixture.ParagraphId("zero");
        fixture.Rewrite("word/document.xml", document => document.Descendants(W + "p")
            .Single(p => p.Attribute(W14 + "paraId")?.Value == zero)
            .AddFirst(XElement.Parse($"<w:pPr {Ns}><w:numPr><w:ilvl w:val=\"0\"/><w:numId w:val=\"0\"/></w:numPr></w:pPr>")));

        var full = Explore(fixture, "full");
        Assert.Matches(@"1\. \[[0-9A-F]{8}\|MyNumber\|n\d+\] styled one", full);
        Assert.Matches(@"2\. \[[0-9A-F]{8}\|MyNumber\|n\d+\] styled two", full);
        Assert.DoesNotContain("|n0]", full);

        var outline = Explore(fixture, "outline");
        Assert.Matches(@"1\. \[[0-9A-F]{8}\] ""styled one""", outline);
        Assert.DoesNotContain("", outline);
        Assert.Matches(@"- \[[0-9A-F]{8}\] ""glyph""", outline);
        Assert.Matches($@"- \[{zero}\] ""zero""\s*$", outline.Split('\n').Single(line => line.Contains(zero)));
    }

    // ---- Styles view and style command errors ----

    [Fact]
    public void StylesView_ListsUndefinedStyleReferences()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "ghost" });
        var ghost = fixture.ParagraphId("ghost");
        fixture.Rewrite("word/document.xml", document => document.Descendants(W + "p")
            .Single(p => p.Attribute(W14 + "paraId")?.Value == ghost)
            .AddFirst(XElement.Parse($"<w:pPr {Ns}><w:pStyle w:val=\"GhostStyle\"/></w:pPr>")));

        var styles = Explore(fixture, "styles");
        Assert.Contains("## Undefined Styles Referenced", styles);
        Assert.Contains($"`GhostStyle` (paragraph style) — used 1x, e.g. `{ghost}`", styles);

        // change_style can move references to an undefined style onto a real one.
        fixture.Edit(new { change_style = "GhostStyle", to = "Normal" });
        Assert.DoesNotContain("Undefined Styles Referenced", Explore(fixture, "styles"));
    }

    [Fact]
    public void StyleCommands_ReportMissingStylesClearly_AndResolveNames()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "one", style = "Heading1" });

        var message = fixture.EditFails("[STYLE_NOT_FOUND] Style 'BodyText' not found in document",
            new { edit_style = "BodyText", bold = true });
        Assert.DoesNotContain("Element '", message);
        fixture.EditFails("Target style 'BodyText' not found", new { change_style = "Heading1", to = "BodyText" });
        fixture.EditFails("Source style 'NoSuch' not found", new { change_style = "NoSuch", to = "Normal" });
        fixture.EditFails("Base style 'NoSuch' not found", new { create_style = "X1", based_on = "NoSuch" });

        Assert.Contains("Changed 1 paragraph(s) from 'Heading1'", fixture.Edit(new { change_style = "heading 1", to = "Normal" }));
        fixture.Edit(new { normalize_style = "heading 2", preview = true });
    }

    [Fact]
    public void DeleteStyle_RemovesItsUnusedLinkedCharacterStyle()
    {
        using var fixture = new EditFixture();

        var details = fixture.Edit(new { delete_style = "Heading9" });

        var ids = fixture.Read("word/styles.xml").Descendants(W + "style")
            .Select(s => s.Attribute(W + "styleId")?.Value).ToList();
        Assert.DoesNotContain("Heading9", ids);
        Assert.DoesNotContain("Heading9Char", ids);
        Assert.Contains("linked character style 'Heading9Char' deleted", details);
    }
}
