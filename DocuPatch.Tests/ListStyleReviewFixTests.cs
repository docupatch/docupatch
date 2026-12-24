using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Commands.List;
using DocuPatch.Commands.Style;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocuPatch.Tests;

/// <summary>Regression tests for the list and style review findings.</summary>
public class ListStyleReviewFixTests
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace W14 = Namespaces.W14;

    // ---- #1 / #7: consolidate_lists saves every part and keeps lists separate ----

    [Fact]
    public void ConsolidateLists_RewritesAndSavesHeaderListReferences()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { numbered = new[] { "Body one", "Body two" } },
            new { set_header = "default", content = "Header item" },
            new { create_abstract_num = "numbered" });

        var numbering = fixture.Read("word/numbering.xml");
        var bodyNumId = NumIds(fixture.Read("word/document.xml")).Distinct().Single();
        var targetAbstract = AbstractOf(numbering, bodyNumId);
        var headerNum = numbering.Root!.Elements(W + "num").Single(n => NumId(n) != bodyNumId);
        var headerNumId = NumId(headerNum);
        var sourceAbstract = AbstractOf(numbering, headerNumId);

        fixture.Rewrite("word/header1.xml", header =>
        {
            var paragraph = header.Descendants(W + "p").First();
            var pPr = paragraph.Element(W + "pPr") ?? new XElement(W + "pPr");
            if (pPr.Parent == null) paragraph.AddFirst(pPr);
            pPr.AddFirst(new XElement(W + "numPr",
                new XElement(W + "ilvl", new XAttribute(W + "val", 0)),
                new XElement(W + "numId", new XAttribute(W + "val", headerNumId))));
        });

        fixture.Edit(new { consolidate_lists = targetAbstract, from_abstract_nums = new[] { sourceAbstract } });

        var after = fixture.Read("word/numbering.xml");
        var headerRef = NumIds(fixture.Read("word/header1.xml")).Single();
        Assert.NotEqual(headerNumId, headerRef);
        Assert.Equal(targetAbstract, AbstractOf(after, headerRef));
        Assert.DoesNotContain(after.Root!.Elements(W + "abstractNum"), a => AbstractId(a) == sourceAbstract);
    }

    [Fact]
    public void ConsolidateLists_RejectsTargetListedAsSource()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { numbered = new[] { "One" } }, new { create_abstract_num = "numbered" });
        var numbering = fixture.Read("word/numbering.xml");
        var ids = numbering.Root!.Elements(W + "abstractNum").Select(AbstractId).ToList();

        fixture.EditFails("also listed in from_abstract_nums",
            new { consolidate_lists = ids[0], from_abstract_nums = ids.ToArray() });
    }

    [Fact]
    public void ConsolidateLists_KeepsSeparateListsAsSeparateSequences()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { numbered = new[] { "A1", "A2" } },
            new { p = "Between" },
            new { numbered = new[] { "B1", "B2" } });
        var numbering = fixture.Read("word/numbering.xml");
        var numIds = NumIds(fixture.Read("word/document.xml")).Distinct().ToList();
        Assert.Equal(2, numIds.Count);
        var target = AbstractOf(numbering, numIds[0]);
        var source = AbstractOf(numbering, numIds[1]);
        Assert.NotEqual(target, source);

        fixture.Edit(new { consolidate_lists = target, from_abstract_nums = new[] { source } });

        Assert.Equal(new[] { "1.", "2.", "1.", "2." }, fixture.Numbers());
    }

    // ---- #3: preview never mutates; prune counts every reference ----

    [Fact]
    public void PruneUnusedLists_PreviewDoesNotDelete()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { numbered = new[] { "Used" } }, new { create_abstract_num = "numbered" });
        var before = fixture.Read("word/numbering.xml").ToString();

        fixture.Edit(new { prune_unused_lists = true, preview = true });
        Assert.Equal(before, fixture.Read("word/numbering.xml").ToString());

        fixture.Edit(new { prune_unused_lists = true });
        Assert.Single(fixture.Read("word/numbering.xml").Root!.Elements(W + "num"));
    }

    [Fact]
    public void EditListsWhereReassign_PreviewDoesNotAddNums()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { numbered = new[] { "One" } }, new { create_abstract_num = "numbered" });
        var numbering = fixture.Read("word/numbering.xml");
        var target = numbering.Root!.Elements(W + "abstractNum").Select(AbstractId).Max();
        // Remove the target's own instance so a reassign would have to create one.
        fixture.Rewrite("word/numbering.xml", xml => xml.Root!.Elements(W + "num")
            .Where(n => n.Element(W + "abstractNumId")!.Attribute(W + "val")!.Value == target.ToString()).Remove());
        var before = fixture.Read("word/numbering.xml").ToString();

        fixture.Edit(new { edit_lists_where = new { }, reassign_to = target, preview = true });

        Assert.Equal(before, fixture.Read("word/numbering.xml").ToString());
    }

    [Fact]
    public void NumIdReferences_IncludeTrackedPreviousPropertiesAndStyles()
    {
        var structure = new DocumentStructure
        {
            Document = XDocument.Parse($"""
                <w:document xmlns:w="{W}"><w:body><w:p><w:pPr>
                  <w:pPrChange w:id="1" w:author="a"><w:pPr><w:numPr><w:numId w:val="7"/></w:numPr></w:pPr></w:pPrChange>
                </w:pPr></w:p></w:body></w:document>
                """),
            Styles = XDocument.Parse($"""
                <w:styles xmlns:w="{W}"><w:style w:styleId="S"><w:pPr><w:numPr><w:numId w:val="8"/></w:numPr></w:pPr></w:style></w:styles>
                """)
        };

        var ids = ListHelpers.EnumerateNumIdReferences(structure)
            .Select(r => r.NumIdElement.Attribute(W + "val")!.Value).ToList();

        Assert.Equal(new[] { "7", "8" }, ids);
    }

    // ---- #4 / #12: independent numbered lists and Word's numbering model ----

    [Fact]
    public void SeparateNumberedLists_EachStartAtOneInWordModel()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { numbered = new[] { "a", "b", "c" } },
            new { p = "Between" },
            new { numbered = new[] { "d", "e", "f" } },
            new { p = "Spacer" },
            new { p = "Converted" });
        var converted = fixture.ParagraphId("Converted");
        // Not adjacent to a numbered item, so set_list starts a new list rather than continuing "d e f".
        fixture.Edit(new { set_list = converted, type = "numbered" });

        Assert.Equal(new[] { "1.", "2.", "3.", "1.", "2.", "3.", "1." }, fixture.Numbers());

        // Without overrides, instances that share a definition would continue one sequence in Word;
        // independent lists therefore must not share an un-restarted definition.
        var numbering = fixture.Read("word/numbering.xml");
        var abstracts = numbering.Root!.Elements(W + "num")
            .Where(n => !n.Elements(W + "lvlOverride").Any())
            .Select(n => n.Element(W + "abstractNumId")!.Attribute(W + "val")!.Value).ToList();
        Assert.Equal(abstracts.Count, abstracts.Distinct().Count());
    }

    [Fact]
    public void NumberCalculator_SharesCountersPerAbstractNumUnlessRestarted()
    {
        var definition = ListHelpers.CreateNumberedAbstractNum(1);
        var structure = new DocumentStructure
        {
            Document = new XDocument(new XElement(W + "document", new XElement(W + "body",
                ListParagraph("P1", 1, 0), ListParagraph("P2", 2, 0), ListParagraph("P3", 3, 0), ListParagraph("P4", 3, 0)))),
            Numbering = new XDocument(new XElement(W + "numbering", definition,
                ListHelpers.CreateNumElement(1, 1),
                ListHelpers.CreateNumElement(2, 1),
                ListHelpers.CreateNumElement(3, 1, new[] { ListHelpers.CreateStartOverride(0, 1) })))
        };

        var numbers = new ListNumberCalculator(structure).GetAllListNumbers();

        Assert.Equal("1.", numbers["P1"].DisplayNumber);
        Assert.Equal("2.", numbers["P2"].DisplayNumber); // continues: same abstractNum, no override
        Assert.Equal("1.", numbers["P3"].DisplayNumber); // restarted by startOverride on first use
        Assert.Equal("2.", numbers["P4"].DisplayNumber);
    }

    [Fact]
    public void NumberCalculator_VisitsContentControlsAndNestedTablesInOrder()
    {
        var structure = new DocumentStructure
        {
            Document = new XDocument(new XElement(W + "document", new XElement(W + "body",
                ListParagraph("P1", 1, 0),
                new XElement(W + "sdt", new XElement(W + "sdtContent", ListParagraph("P2", 1, 0))),
                new XElement(W + "tbl", new XElement(W + "tr", new XElement(W + "tc",
                    new XElement(W + "tbl", new XElement(W + "tr", new XElement(W + "tc", ListParagraph("P3", 1, 0)))),
                    ListParagraph("P4", 1, 0)))),
                ListParagraph("P5", 1, 0)))),
            Numbering = new XDocument(new XElement(W + "numbering",
                ListHelpers.CreateNumberedAbstractNum(1), ListHelpers.CreateNumElement(1, 1)))
        };

        var numbers = new ListNumberCalculator(structure).GetAllListNumbers();

        Assert.Equal(new[] { "1.", "2.", "3.", "4.", "5." },
            new[] { "P1", "P2", "P3", "P4", "P5" }.Select(id => numbers[id].DisplayNumber));
    }

    [Fact]
    public void NumberCalculator_HonorsLvlRestartAndParagraphLevelWithStyleNumbering()
    {
        var definition = ListHelpers.CreateNumberedAbstractNum(1);
        var level1 = definition.Elements(W + "lvl").Single(l => l.Attribute(W + "ilvl")!.Value == "1");
        OoxmlOrder.Set(level1, new XElement(W + "lvlRestart", new XAttribute(W + "val", 0)), OoxmlOrder.NumberingLevel);
        var styled = new XElement(W + "p", new XAttribute(W14 + "paraId", "P4"),
            new XElement(W + "pPr", new XElement(W + "pStyle", new XAttribute(W + "val", "Numbered")),
                new XElement(W + "numPr", new XElement(W + "ilvl", new XAttribute(W + "val", 1)))));
        var structure = new DocumentStructure
        {
            Document = new XDocument(new XElement(W + "document", new XElement(W + "body",
                ListParagraph("P1", 1, 0), ListParagraph("P2", 1, 1), ListParagraph("P3", 1, 0), styled))),
            Styles = XDocument.Parse($"""
                <w:styles xmlns:w="{W}"><w:style w:type="paragraph" w:styleId="Numbered"><w:pPr><w:numPr><w:ilvl w:val="0"/><w:numId w:val="1"/></w:numPr></w:pPr></w:style></w:styles>
                """),
            Numbering = new XDocument(new XElement(W + "numbering", definition, ListHelpers.CreateNumElement(1, 1)))
        };

        var numbers = new ListNumberCalculator(structure).GetAllListNumbers();

        Assert.Equal("a.", numbers["P2"].DisplayNumber);
        // lvlRestart=0: level 1 never restarts, and the paragraph's own ilvl beats the style's.
        Assert.Equal(1, numbers["P4"].Level);
        Assert.Equal("b.", numbers["P4"].DisplayNumber);
    }

    // ---- #5: based_on validation and cycle-safe walks ----

    [Fact]
    public void EditStyle_RejectsBasedOnCyclesSelfAndUnknownStyles()
    {
        using var fixture = new DocumentFixture();
        fixture.EditFails("inheritance loop", new { edit_style = "Normal", based_on = "Heading1" });
        fixture.EditFails("based on itself", new { edit_style = "Heading1", based_on = "heading 1" });
        fixture.EditFails("not found", new { edit_style = "Heading1", based_on = "NoSuchStyle" });
        fixture.EditFails("character style", new { edit_style = "Heading1", based_on = "DefaultParagraphFont" });

        fixture.Edit(new { create_style = "Custom", based_on = "heading 2" });
        var custom = StyleHelpers.FindStyleById(fixture.Read("word/styles.xml"), "Custom")!;
        Assert.Equal("Heading2", custom.Element(W + "basedOn")!.Attribute(W + "val")!.Value);
    }

    [Fact]
    public void ListCommands_SurviveBasedOnCycleInInputDocument()
    {
        using var fixture = new DocumentFixture();
        fixture.Rewrite("word/styles.xml", styles =>
        {
            var normal = StyleHelpers.FindStyleById(styles, "Normal")!;
            OoxmlOrder.Set(normal, new XElement(W + "basedOn", new XAttribute(W + "val", "Heading1")), OoxmlOrder.Style);
        });

        fixture.Edit(new { bullet = new[] { "Item" }, style = "Heading1" },
            new { numbered = new[] { "Numbered" }, style = "Normal" },
            new { fix_all_list_indents = true });
        Assert.Contains("Item", fixture.ExploreFresh());
    }

    // ---- #6: fix_all_list_indents keeps the per-level progression ----

    [Fact]
    public void FixAllListIndents_PreservesNestedLevelProgression()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { create_style = "Indented", based_on = "Normal", indent = new { left = 0.5 } },
            new { numbered = new[] { "Top" }, style = "Indented" },
            new Dictionary<string, object?> { ["numbered"] = new[] { "Nested" }, ["style"] = "Indented", ["indent_level"] = 1, ["continue_from"] = "PREV" },
            new { fix_all_list_indents = true });

        var numbering = fixture.Read("word/numbering.xml");
        var abstractId = AbstractOf(numbering, NumIds(fixture.Read("word/document.xml")).First());
        Assert.Equal("1440", LevelLeft(numbering, abstractId, 0));
        Assert.Equal("2160", LevelLeft(numbering, abstractId, 1));
    }

    // ---- #8: clearing direct formatting keeps structure and revisions ----

    [Fact]
    public void ClearDirectFormatting_KeepsStructuralAndRevisionProperties()
    {
        var paragraph = XElement.Parse($"""
            <w:p xmlns:w="{W}"><w:pPr>
              <w:pStyle w:val="Heading1"/><w:framePr w:w="2000"/><w:bidi/><w:spacing w:after="0"/><w:jc w:val="center"/>
              <w:textDirection w:val="tbRl"/><w:divId w:val="5"/><w:cnfStyle w:val="100000000000"/>
              <w:rPr><w:ins w:id="1" w:author="a"/><w:b/></w:rPr>
              <w:pPrChange w:id="2" w:author="a"><w:pPr/></w:pPrChange>
            </w:pPr></w:p>
            """);
        var commands = new StyleApplicationCommands(NullLogger<StyleApplicationCommands>.Instance);

        Assert.True(commands.ClearParagraphDirectFormatting(paragraph, previewOnly: false));

        Assert.Equal(new[] { "pStyle", "framePr", "bidi", "textDirection", "divId", "cnfStyle", "rPr", "pPrChange" },
            paragraph.Element(W + "pPr")!.Elements().Select(e => e.Name.LocalName));
        Assert.Equal(new[] { "ins" }, paragraph.Descendants(W + "rPr").Single().Elements().Select(e => e.Name.LocalName));
    }

    // ---- #9: schema order ----

    [Fact]
    public void SetList_PlacesNumPrInSchemaOrderAndNumsBeforeCleanupMarker()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { p = "Text", alignment = "center", spacing = new { after = 6 } }, new { numbered = new[] { "Seed" } });
        fixture.Rewrite("word/numbering.xml", xml =>
            xml.Root!.Add(new XElement(W + "numIdMacAtCleanup", new XAttribute(W + "val", 1))));
        var id = fixture.ParagraphId("Text");

        fixture.Edit(new { set_list = id, type = "numbered", style = "Heading1" },
            new Dictionary<string, object?> { ["numbered"] = new[] { "Formatted" }, ["number_format"] = "upperRoman" });

        var pPr = fixture.Paragraph("Text").Element(W + "pPr")!;
        var names = pPr.Elements().Select(e => e.Name.LocalName).ToList();
        Assert.Equal(names.OrderBy(n => OoxmlOrder.IndexOf(W + n, OoxmlOrder.ParagraphProperties)), names);
        Assert.Contains("numPr", names);

        var rootNames = fixture.Read("word/numbering.xml").Root!.Elements().Select(e => e.Name.LocalName).ToList();
        Assert.Equal(rootNames.OrderBy(n => OoxmlOrder.IndexOf(W + n, OoxmlOrder.Numbering)), rootNames);
    }

    [Fact]
    public void StyleBuilders_EmitSchemaOrderedChildren()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new
            {
                create_style = "Ordered", based_on = "Normal", alignment = "center", keep_with_next = true,
                spacing = new { after = 6 }, indent = new { left = 0.5 }, bold = true, color = "FF0000", font = "Arial"
            },
            new { edit_style = "Ordered", ui_priority = 5, hidden = true, qformat = true, italic = true, outline_level = 2 });

        var style = StyleHelpers.FindStyleById(fixture.Read("word/styles.xml"), "Ordered")!;
        AssertOrdered(style, OoxmlOrder.Style);
        AssertOrdered(style.Element(W + "pPr")!, OoxmlOrder.ParagraphProperties);
        AssertOrdered(style.Element(W + "rPr")!, OoxmlOrder.RunProperties);
    }

    [Fact]
    public void LevelValues_AreInsertedInSchemaOrder()
    {
        var lvl = XElement.Parse($"""<w:lvl xmlns:w="{W}" w:ilvl="0"><w:numFmt w:val="decimal"/><w:lvlText w:val="%1."/><w:rPr/></w:lvl>""");

        ListHelpers.ApplyLevelFormatChanges(lvl, new DocuPatch.Commands.List.LevelFormatSpec { Level = 0, Start = 3, Alignment = "right" });

        AssertOrdered(lvl, OoxmlOrder.NumberingLevel);
    }

    // ---- #10: culture-invariant parsing ----

    [Fact]
    public void SizeParsing_IsCultureInvariant()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal(1080, ListHelpers.ParseSizeToTwips("0.75in"));
            Assert.Equal(12, StyleHelpers.ParseSizeToEighthsOfPoint("1.5pt"));
            Assert.Throws<InvalidCommandException>(() => ListHelpers.ParseSizeToTwips("1,5in"));
            Assert.Throws<InvalidCommandException>(() => StyleHelpers.ParseSizeToPoints("wide"));

            using var fixture = new DocumentFixture();
            fixture.Edit(new { numbered = new[] { "Item" }, list_indent = "0.75in" });
            var numbering = fixture.Read("word/numbering.xml");
            Assert.Equal("1080", LevelLeft(numbering, AbstractOf(numbering, NumIds(fixture.Read("word/document.xml")).Single()), 0));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    // ---- #11: indent precedence and reporting ----

    [Fact]
    public void IndentResolver_DirectBeatsNumberingBeatsStylePerAttribute()
    {
        var structure = new DocumentStructure
        {
            Styles = XDocument.Parse($"""
                <w:styles xmlns:w="{W}">
                  <w:docDefaults><w:pPrDefault><w:pPr><w:ind w:right="100"/></w:pPr></w:pPrDefault></w:docDefaults>
                  <w:style w:type="paragraph" w:styleId="Body"><w:pPr><w:ind w:start="200" w:end="300"/></w:pPr></w:style>
                </w:styles>
                """),
            Numbering = new XDocument(new XElement(W + "numbering",
                ListHelpers.CreateNumberedAbstractNum(1), ListHelpers.CreateNumElement(1, 1)))
        };
        XElement Paragraph(XElement? ind) => new(W + "p", new XElement(W + "pPr",
            new XElement(W + "pStyle", new XAttribute(W + "val", "Body")),
            new XElement(W + "numPr", new XElement(W + "ilvl", new XAttribute(W + "val", 0)),
                new XElement(W + "numId", new XAttribute(W + "val", 1))), ind));
        var resolver = new IndentResolver(structure);

        var numbered = resolver.GetEffectiveIndent(Paragraph(null));
        Assert.Equal(("numbering", 720, 360, 300), (numbered.Source, numbered.Left, numbered.Hanging, numbered.Right));

        var direct = resolver.GetEffectiveIndent(Paragraph(new XElement(W + "ind", new XAttribute(W + "start", 50))));
        Assert.Equal(("direct", 50, 360), (direct.Source, direct.Left, direct.Hanging));
    }

    [Fact]
    public void FixAllListIndents_ReportsParagraphsWhoseDirectIndentWins()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { create_style = "Indented", based_on = "Normal", indent = new { left = 0.5 } },
            new { numbered = new[] { "First", "Second" }, style = "Indented", list_indent = "0.25in" });
        fixture.Rewrite("word/document.xml", document =>
        {
            var paragraph = document.Descendants(W + "p").Single(p => p.Value == "Second");
            OoxmlOrder.Set(paragraph.Element(W + "pPr")!, new XElement(W + "ind", new XAttribute(W + "left", 100)),
                OoxmlOrder.ParagraphProperties);
        });
        var second = fixture.ParagraphId("Second");

        var result = fixture.Edit(new { fix_all_list_indents = true });

        Assert.Contains("will not move", result);
        Assert.Contains(second, result);
        Assert.DoesNotContain(fixture.ParagraphId("First"), result.Split("will not move")[1]);
    }

    // ---- #13 ----

    [Fact]
    public void LevelSuffix_ReplacesOnlyAPlainSuffix()
    {
        Assert.Equal("%1)", ListHelpers.ReplaceLevelTextSuffix("%1.", ")", 0));
        Assert.Equal("%1.%2-", ListHelpers.ReplaceLevelTextSuffix("%1.%2.", "-", 1));
        Assert.Equal("Article %1.", ListHelpers.ReplaceLevelTextSuffix("Article %1:", ".", 0));
        Assert.Throws<InvalidCommandException>(() => ListHelpers.ReplaceLevelTextSuffix("(%1)", ".", 0));
    }

    [Fact]
    public void ChangeStyle_MatchesUnstyledParagraphsByTheDocumentDefaultStyle()
    {
        var body = XElement.Parse($"""
            <w:body xmlns:w="{W}"><w:p/><w:p><w:pPr><w:pStyle w:val="Heading2"/></w:pPr></w:p></w:body>
            """);
        var commands = new StyleApplicationCommands(NullLogger<StyleApplicationCommands>.Instance);

        Assert.Equal(0, commands.ChangeStyleInContainer(body, "Normal", "Heading1", new List<string>(), "Standard"));
        Assert.Equal(1, commands.ChangeStyleInContainer(body, "Standard", "Heading1", new List<string>(), "Standard"));
        Assert.Equal("Heading1", body.Elements(W + "p").First().Descendants(W + "pStyle").Single().Attribute(W + "val")!.Value);
    }

    [Fact]
    public void ChangeStyleAndConvert_ValidateTargetsIncludingTheDefaultStyle()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { p = "Plain" }, new { p = "Other" });
        var id = fixture.ParagraphId("Plain");

        fixture.EditFails("not found", new { convert = id, to = "NoSuchStyle" });
        fixture.Rewrite("word/styles.xml", styles => StyleHelpers.FindStyleById(styles, "Heading2")!.Remove());
        fixture.EditFails("not found", new { convert = id, to = "Heading2" });

        // A display name resolves to the canonical style ID.
        fixture.Edit(new { change_style = "Normal", to = "heading 1" });
        Assert.Equal("Heading1", fixture.Paragraph("Plain").Element(W + "pPr")!.Element(W + "pStyle")!.Attribute(W + "val")!.Value);

        // The default style is resolved like any other target: in a localized template whose default style ID
        // is "Standard" (display name "Normal"), converting to "Normal" writes the real ID, not a dangling one.
        fixture.Rewrite("word/styles.xml", styles => StyleHelpers.FindStyleById(styles, "Normal")!.SetAttributeValue(W + "styleId", "Standard"));
        fixture.Edit(new { convert = fixture.ParagraphId("Other"), to = "Normal" });
        Assert.Equal("Standard", fixture.Paragraph("Other").Element(W + "pPr")!.Element(W + "pStyle")!.Attribute(W + "val")!.Value);
    }

    [Fact]
    public void DeleteStyle_RefusesWhileParagraphsUseItAndRebasesDependents()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { create_style = "Doomed", based_on = "Heading1" },
            new { create_style = "Child", based_on = "Doomed", next_style = "Doomed" },
            new { p = "Uses doomed", style = "Doomed" },
            new { set_header = "default", content = "Header" });
        fixture.Rewrite("word/header1.xml", header =>
        {
            var paragraph = header.Descendants(W + "p").First();
            var pPr = paragraph.Element(W + "pPr") ?? new XElement(W + "pPr");
            if (pPr.Parent == null) paragraph.AddFirst(pPr);
            OoxmlOrder.Set(pPr, new XElement(W + "pStyle", new XAttribute(W + "val", "Doomed")), OoxmlOrder.ParagraphProperties);
        });
        var headerParagraph = fixture.Read("word/header1.xml").Descendants(W + "p").First().Attribute(W14 + "paraId")!.Value;

        fixture.EditFails(headerParagraph, new { delete_style = "Doomed" });
        fixture.EditFails("still use it", new { delete_style = "Doomed" });

        fixture.Edit(new { change_style = "Doomed", to = "Normal" }, new { delete_style = "Doomed" });

        var styles = fixture.Read("word/styles.xml");
        Assert.Null(StyleHelpers.FindStyleById(styles, "Doomed"));
        var child = StyleHelpers.FindStyleById(styles, "Child")!;
        Assert.Equal("Heading1", child.Element(W + "basedOn")!.Attribute(W + "val")!.Value);
        Assert.Null(child.Element(W + "next"));
        Assert.DoesNotContain(styles.Descendants().Attributes(W + "val"), a => a.Value == "Doomed");
    }

    // ---- coordinator item: canonical enumeration spellings ----

    [Fact]
    public void StyleBuilders_WriteCanonicalUnderlineAndLineRule()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { create_style = "Canon", underline = "dottedheavy", spacing = new { line = 12, line_rule = "atleast" } },
            new { edit_style = "Canon", underline = "WAVYDOUBLE" },
            new { p = "Added", spacing = new { line = 1.5, line_rule = "Auto" } });

        var style = StyleHelpers.FindStyleById(fixture.Read("word/styles.xml"), "Canon")!;
        Assert.Equal("wavyDouble", style.Descendants(W + "u").Single().Attribute(W + "val")!.Value);
        Assert.Equal("atLeast", style.Descendants(W + "spacing").Single().Attribute(W + "lineRule")!.Value);
        Assert.Equal("240", style.Descendants(W + "spacing").Single().Attribute(W + "line")!.Value);
        var added = fixture.Paragraph("Added");
        Assert.Equal("auto", added.Descendants(W + "spacing").Single().Attribute(W + "lineRule")!.Value);
        Assert.Equal("360", added.Descendants(W + "spacing").Single().Attribute(W + "line")!.Value);

        fixture.EditFails("line_rule", new { create_style = "Bad", spacing = new { line = 12, line_rule = "sometimes" } });
    }

    // ---- helpers ----

    private static void AssertOrdered(XElement parent, IReadOnlyList<string> order)
    {
        var indexes = parent.Elements().Select(e => OoxmlOrder.IndexOf(e.Name, order)).Where(i => i >= 0).ToList();
        Assert.Equal(indexes.OrderBy(i => i), indexes);
    }

    private static XElement ListParagraph(string paraId, int numId, int level) =>
        new(W + "p", new XAttribute(W14 + "paraId", paraId),
            new XElement(W + "pPr", new XElement(W + "numPr",
                new XElement(W + "ilvl", new XAttribute(W + "val", level)),
                new XElement(W + "numId", new XAttribute(W + "val", numId)))));

    private static List<int> NumIds(XDocument part) => part.Descendants(W + "numPr").Elements(W + "numId")
        .Select(e => int.Parse(e.Attribute(W + "val")!.Value)).ToList();

    private static int NumId(XElement num) => int.Parse(num.Attribute(W + "numId")!.Value);

    private static int AbstractId(XElement abstractNum) => int.Parse(abstractNum.Attribute(W + "abstractNumId")!.Value);

    private static int AbstractOf(XDocument numbering, int numId) => int.Parse(numbering.Root!.Elements(W + "num")
        .Single(n => NumId(n) == numId).Element(W + "abstractNumId")!.Attribute(W + "val")!.Value);

    private static string? LevelLeft(XDocument numbering, int abstractNumId, int level) =>
        ListHelpers.GetListLevel(numbering, abstractNumId, level)?.Element(W + "pPr")?.Element(W + "ind")?
            .Attribute(W + "left")?.Value;

    private sealed class DocumentFixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"docupatch-liststyle-{Guid.NewGuid():N}");
        private readonly ServiceProvider _services = Program.BuildDirectServices();
        private readonly string _path;

        public DocumentFixture()
        {
            Directory.CreateDirectory(_directory);
            _path = Path.Combine(_directory, "review.docx");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), _path);
        }

        public string Edit(params object[] commands)
        {
            var result = TryEdit(commands);
            Assert.True(result.Ok, result.ErrorInfo?.Message ?? result.Result);
            return result.Result ?? "";
        }

        public void EditFails(string expectedMessage, params object[] commands)
        {
            var before = File.ReadAllBytes(_path);
            var result = TryEdit(commands);
            Assert.False(result.Ok, result.Result);
            Assert.Contains(expectedMessage, result.ErrorInfo?.Message ?? result.Result, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before, File.ReadAllBytes(_path));
        }

        private DirectResponse TryEdit(object[] commands) =>
            _services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(new
            {
                tool = "edit", @params = new { source = _path, commands }
            }));

        public string ExploreFresh()
        {
            using var services = Program.BuildDirectServices();
            var response = services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(new
            {
                tool = "explore", @params = new { source = _path, view = "full" }
            }));
            Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);
            return response.Result!;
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

        /// <summary>Calculated display numbers of the body's list items, in document order.</summary>
        public List<string> Numbers()
        {
            var document = Read("word/document.xml");
            var numbers = new ListNumberCalculator(new DocumentStructure
            {
                Document = document,
                Styles = Read("word/styles.xml"),
                Numbering = Read("word/numbering.xml"),
                FilePath = _path
            }).GetAllListNumbers();
            return document.Descendants(W + "p")
                .Select(p => p.Attribute(W14 + "paraId")?.Value)
                .Where(id => id != null && numbers.ContainsKey(id))
                .Select(id => numbers[id!].DisplayNumber)
                .ToList();
        }

        public void Dispose()
        {
            _services.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
