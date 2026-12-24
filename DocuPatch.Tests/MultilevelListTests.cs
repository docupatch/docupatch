using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Commands.List;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using DocuPatch.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocuPatch.Tests;

public class MultilevelListTests
{
    private static void AssertLevelIndent(XElement level, int left, int hanging)
    {
        var indent = level.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "ind");
        Assert.Equal(left.ToString(), indent?.Attribute(Namespaces.W + "left")?.Value);
        Assert.Equal(hanging.ToString(), indent?.Attribute(Namespaces.W + "hanging")?.Value);
    }

    private static void AssertLevelFollow(XElement level, string follow, int? tabPosition)
    {
        Assert.Equal(follow, level.Element(Namespaces.W + "suff")?
            .Attribute(Namespaces.W + "val")?.Value);
        var numberingTab = level.Element(Namespaces.W + "pPr")?
            .Element(Namespaces.W + "tabs")?
            .Elements(Namespaces.W + "tab")
            .SingleOrDefault(tab => tab.Attribute(Namespaces.W + "val")?.Value == "num");
        Assert.Equal(tabPosition?.ToString(), numberingTab?.Attribute(Namespaces.W + "pos")?.Value);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(9)]
    public void Validator_RejectsIndentLevelsOutsideWordRange(int level)
    {
        using var document = JsonDocument.Parse($$"""{"numbered":["Item"],"indent_level":{{level}}}""");
        var validator = new CommandValidator(NullLogger<CommandValidator>.Instance);

        var exception = Assert.Throws<InvalidCommandException>(() =>
            validator.ValidateCommand(document.RootElement, 0));

        Assert.Contains("0-8", exception.Message);
    }

    [Theory]
    [InlineData("""{"numbered":["Item"],"level_formats":{"level":0}}""", "must be an array")]
    [InlineData("""{"numbered":["Item"],"level_formats":[{"format":"decimal"}]}""", "requires an integer level")]
    [InlineData("""{"numbered":["Item"],"level_formats":[{"level":1},{"level":1}]}""", "Duplicate")]
    [InlineData("""{"numbered":["Item"],"level_formats":[{"level":1,"format":"madeUp"}]}""", "Invalid level_formats format")]
    [InlineData("""{"numbered":["Item"],"level_formats":[{"level":1,"alignment":"sideways"}]}""", "Invalid level_formats alignment")]
    [InlineData("""{"numbered":["Item"],"level_formats":[{"level":1,"follow":"gap"}]}""", "Invalid level_formats follow")]
    [InlineData("""{"numbered":["Item"],"level_formats":[{"level":1,"suffix":"space"}]}""", "use follow 'space'")]
    [InlineData("""{"numbered":["Item"],"level_formats":[{"level":1,"text":"%1.%2.","suffix":"."}]}""", "text and suffix cannot be combined")]
    public void Validator_RejectsMalformedLevelFormats(string json, string expectedMessage)
    {
        using var document = JsonDocument.Parse(json);
        var validator = new CommandValidator(NullLogger<CommandValidator>.Instance);

        var exception = Assert.Throws<InvalidCommandException>(() =>
            validator.ValidateCommand(document.RootElement, 0));

        Assert.Contains(expectedMessage, exception.Message);
    }

    [Fact]
    public void DefaultNumberingReuse_RequiresACompleteCompatibleDefinition()
    {
        var definition = ListHelpers.CreateNumberedAbstractNum(1);

        Assert.True(ListHelpers.IsReusableDefaultNumberedAbstractNum(definition));

        definition.Elements(Namespaces.W + "lvl")
            .Single(level => level.Attribute(Namespaces.W + "ilvl")?.Value == "1")
            .Remove();

        Assert.False(ListHelpers.IsReusableDefaultNumberedAbstractNum(definition));
    }

    [Fact]
    public void NumberedList_StartOverrideTargetsTheCreatedNestedLevel()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"docupatch-list-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var documentPath = Path.Combine(tempDirectory, "nested-start.docx");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), documentPath);

            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();
            var request = JsonSerializer.Serialize(new
            {
                tool = "edit",
                @params = new
                {
                    source = documentPath,
                    commands = new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["numbered"] = new[] { "Nested item" },
                            ["indent_level"] = 2,
                            ["start"] = 5
                        }
                    }
                }
            });

            var response = runner.Execute(request);

            Assert.True(response.Ok, response.ErrorInfo?.Message);

            using var archive = ZipFile.OpenRead(documentPath);
            var document = LoadXml(archive, "word/document.xml");
            var numbering = LoadXml(archive, "word/numbering.xml");
            var paragraphNumId = document.Descendants(Namespaces.W + "numId")
                .Single()
                .Attribute(Namespaces.W + "val")!.Value;
            var num = numbering.Root!.Elements(Namespaces.W + "num")
                .Single(element => element.Attribute(Namespaces.W + "numId")?.Value == paragraphNumId);
            var levelOverride = num.Element(Namespaces.W + "lvlOverride");

            Assert.Equal("2", levelOverride?.Attribute(Namespaces.W + "ilvl")?.Value);
            Assert.Equal("5", levelOverride?.Element(Namespaces.W + "startOverride")?
                .Attribute(Namespaces.W + "val")?.Value);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void NumberedList_UsesPerLevelStartWhenCommandHasNoStartOverride()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"docupatch-list-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var documentPath = Path.Combine(tempDirectory, "level-format-start.docx");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), documentPath);

            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();
            var request = JsonSerializer.Serialize(new
            {
                tool = "edit",
                @params = new
                {
                    source = documentPath,
                    commands = new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["numbered"] = new[] { "Nested item" },
                            ["indent_level"] = 2,
                            ["level_formats"] = new[] { new { level = 2, start = 7 } }
                        }
                    }
                }
            });

            var response = runner.Execute(request);

            Assert.True(response.Ok, response.ErrorInfo?.Message);

            using var archive = ZipFile.OpenRead(documentPath);
            var numbering = LoadXml(archive, "word/numbering.xml");
            var num = numbering.Root!.Elements(Namespaces.W + "num").Single();
            var abstractNumId = num.Element(Namespaces.W + "abstractNumId")?
                .Attribute(Namespaces.W + "val")?.Value;
            var definition = numbering.Root.Elements(Namespaces.W + "abstractNum")
                .Single(element => element.Attribute(Namespaces.W + "abstractNumId")?.Value == abstractNumId);
            var level = definition.Elements(Namespaces.W + "lvl")
                .Single(element => element.Attribute(Namespaces.W + "ilvl")?.Value == "2");

            Assert.Null(num.Element(Namespaces.W + "lvlOverride"));
            Assert.Equal("7", level.Element(Namespaces.W + "start")?.Attribute(Namespaces.W + "val")?.Value);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void CreateAbstractNum_WithLevelStyles_WritesBothSidesOfWordLinkAndNumbersStyledParagraphs()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"docupatch-style-list-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var documentPath = Path.Combine(tempDirectory, "style-linked-outline.docx");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), documentPath);

            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();
            var request = JsonSerializer.Serialize(new
            {
                tool = "edit",
                @params = new
                {
                    source = documentPath,
                    commands = new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["create_style"] = "Outline One",
                            ["based_on"] = "Normal",
                            ["outline_level"] = 1
                        },
                        new Dictionary<string, object?>
                        {
                            ["create_style"] = "Outline Two",
                            ["based_on"] = "Normal",
                            ["outline_level"] = 2
                        },
                        new Dictionary<string, object?>
                        {
                            ["create_abstract_num"] = "numbered",
                            ["legal"] = true,
                            ["level_formats"] = new object[]
                            {
                                new { level = 0, style = "OutlineOne", text = "%1." },
                                new { level = 1, style = "OutlineTwo", text = "%1.%2." }
                            }
                        },
                        new Dictionary<string, object?>
                        {
                            ["p"] = "Chapter",
                            ["style"] = "OutlineOne"
                        },
                        new Dictionary<string, object?>
                        {
                            ["p"] = "Section",
                            ["style"] = "OutlineTwo"
                        }
                    }
                }
            });

            var response = runner.Execute(request);

            Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);

            using var archive = ZipFile.OpenRead(documentPath);
            var document = LoadXml(archive, "word/document.xml");
            var styles = LoadXml(archive, "word/styles.xml");
            var numbering = LoadXml(archive, "word/numbering.xml");
            var abstractNum = numbering.Root!.Elements(Namespaces.W + "abstractNum")
                .Single(element => element.Elements(Namespaces.W + "lvl")
                    .Any(level => level.Element(Namespaces.W + "pStyle")?
                        .Attribute(Namespaces.W + "val")?.Value == "OutlineOne"));
            var abstractNumId = abstractNum.Attribute(Namespaces.W + "abstractNumId")!.Value;
            var num = numbering.Root.Elements(Namespaces.W + "num")
                .Single(element => element.Element(Namespaces.W + "abstractNumId")?
                    .Attribute(Namespaces.W + "val")?.Value == abstractNumId);
            var numId = num.Attribute(Namespaces.W + "numId")!.Value;

            Assert.Equal("multilevel", abstractNum.Element(Namespaces.W + "multiLevelType")?
                .Attribute(Namespaces.W + "val")?.Value);
            var firstLevel = abstractNum.Elements(Namespaces.W + "lvl").Single(level =>
                level.Attribute(Namespaces.W + "ilvl")?.Value == "0");
            Assert.Equal("OutlineOne", firstLevel.Element(Namespaces.W + "pStyle")?
                .Attribute(Namespaces.W + "val")?.Value);
            var secondLevel = abstractNum.Elements(Namespaces.W + "lvl").Single(level =>
                level.Attribute(Namespaces.W + "ilvl")?.Value == "1");
            Assert.Equal("OutlineTwo", secondLevel.Element(Namespaces.W + "pStyle")?
                .Attribute(Namespaces.W + "val")?.Value);
            Assert.NotNull(secondLevel.Element(Namespaces.W + "isLgl"));
            AssertLevelIndent(firstLevel, left: 720, hanging: 720);
            AssertLevelIndent(secondLevel, left: 1440, hanging: 720);
            AssertLevelFollow(firstLevel, follow: "tab", tabPosition: 720);
            AssertLevelFollow(secondLevel, follow: "tab", tabPosition: 1440);

            AssertStyleNumbering(styles, "OutlineOne", numId, 0);
            AssertStyleNumbering(styles, "OutlineTwo", numId, 1);

            var chapter = document.Descendants(Namespaces.W + "p")
                .Single(paragraph => paragraph.Descendants(Namespaces.W + "t").Any(text => text.Value == "Chapter"));
            var section = document.Descendants(Namespaces.W + "p")
                .Single(paragraph => paragraph.Descendants(Namespaces.W + "t").Any(text => text.Value == "Section"));
            Assert.Null(chapter.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "numPr"));
            Assert.Null(section.Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "numPr"));

            var structure = new DocumentStructure
            {
                Document = document,
                Styles = styles,
                Numbering = numbering,
                FilePath = documentPath
            };
            var calculated = new ListNumberCalculator(structure).GetAllListNumbers();
            var chapterId = chapter.Attribute(Namespaces.W14 + "paraId")!.Value;
            var sectionId = section.Attribute(Namespaces.W14 + "paraId")!.Value;
            Assert.Equal("1.", calculated[chapterId].DisplayNumber);
            Assert.Equal("1.1.", calculated[sectionId].DisplayNumber);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void CustomMultilevelNumbering_KeepsListDefaultsForUnlinkedLevelsAndHonorsExplicitGeometry()
    {
        var definition = ListHelpers.CreateCustomMultiLevelAbstractNum(
            1,
            new List<DocuPatch.Commands.List.LevelFormatSpec>
            {
                new() { Level = 0, Text = "%1." },
                new() { Level = 1, Text = "%1.%2.", Style = "Heading2", Indent = "0.8in", Hanging = "0.2in" }
            },
            legal: true);

        var firstLevel = definition.Elements(Namespaces.W + "lvl").Single(level =>
            level.Attribute(Namespaces.W + "ilvl")?.Value == "0");
        var secondLevel = definition.Elements(Namespaces.W + "lvl").Single(level =>
            level.Attribute(Namespaces.W + "ilvl")?.Value == "1");

        AssertLevelIndent(firstLevel, left: 720, hanging: 360);
        AssertLevelIndent(secondLevel, left: 1152, hanging: 288);
        Assert.Null(firstLevel.Element(Namespaces.W + "suff"));
        AssertLevelFollow(secondLevel, follow: "tab", tabPosition: 1152);
    }

    [Fact]
    public void LevelFollow_EmitsWordSuffixAndKeepsNumberingTabCoordinatedWithIndent()
    {
        var definition = ListHelpers.CreateCustomMultiLevelAbstractNum(
            1,
            new List<DocuPatch.Commands.List.LevelFormatSpec>
            {
                new() { Level = 0, Text = "%1.", Follow = "tab", Indent = "0.5in", Hanging = "0.5in" },
                new() { Level = 1, Text = "%1.%2.", Follow = "space", Indent = "1in", Hanging = "0.5in" }
            },
            legal: true);

        var firstLevel = definition.Elements(Namespaces.W + "lvl").Single(level =>
            level.Attribute(Namespaces.W + "ilvl")?.Value == "0");
        var secondLevel = definition.Elements(Namespaces.W + "lvl").Single(level =>
            level.Attribute(Namespaces.W + "ilvl")?.Value == "1");

        AssertLevelFollow(firstLevel, follow: "tab", tabPosition: 720);
        AssertLevelFollow(secondLevel, follow: "space", tabPosition: null);

        ListHelpers.ApplyLevelFormatChanges(firstLevel, new DocuPatch.Commands.List.LevelFormatSpec
        {
            Level = 0,
            Indent = "0.75in"
        });
        AssertLevelFollow(firstLevel, follow: "tab", tabPosition: 1080);

        ListHelpers.ApplyLevelFormatChanges(firstLevel, new DocuPatch.Commands.List.LevelFormatSpec
        {
            Level = 0,
            Follow = "nothing"
        });
        AssertLevelFollow(firstLevel, follow: "nothing", tabPosition: null);
    }

    [Fact]
    public void EditStyle_NumberingCanLinkAndDisableAnExistingStyle()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"docupatch-style-edit-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var documentPath = Path.Combine(tempDirectory, "edit-style-numbering.docx");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), documentPath);

            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();
            AssertEditSucceeds(runner, documentPath, new object[]
            {
                new Dictionary<string, object?> { ["create_style"] = "Numbered Heading", ["based_on"] = "Normal" },
                new Dictionary<string, object?> { ["create_abstract_num"] = "numbered", ["legal"] = true }
            });

            int abstractNumId;
            using (var archive = ZipFile.OpenRead(documentPath))
            {
                var numbering = LoadXml(archive, "word/numbering.xml");
                abstractNumId = numbering.Root!.Elements(Namespaces.W + "abstractNum")
                    .Select(element => int.Parse(element.Attribute(Namespaces.W + "abstractNumId")!.Value))
                    .Max();
            }

            AssertEditSucceeds(runner, documentPath, new object[]
            {
                new Dictionary<string, object?>
                {
                    ["edit_style"] = "NumberedHeading",
                    ["numbering"] = new { abstract_num_id = abstractNumId, level = 2 }
                }
            });

            using (var archive = ZipFile.OpenRead(documentPath))
            {
                var styles = LoadXml(archive, "word/styles.xml");
                var numbering = LoadXml(archive, "word/numbering.xml");
                var numId = numbering.Root!.Elements(Namespaces.W + "num")
                    .Single(element => element.Element(Namespaces.W + "abstractNumId")?
                        .Attribute(Namespaces.W + "val")?.Value == abstractNumId.ToString())
                    .Attribute(Namespaces.W + "numId")!.Value;
                AssertStyleNumbering(styles, "NumberedHeading", numId, 2);
                Assert.Equal("NumberedHeading", ListHelpers.GetListLevel(numbering, abstractNumId, 2)?
                    .Element(Namespaces.W + "pStyle")?.Attribute(Namespaces.W + "val")?.Value);
            }

            AssertEditSucceeds(runner, documentPath, new object[]
            {
                new Dictionary<string, object?>
                {
                    ["edit_style"] = "NumberedHeading",
                    ["numbering"] = false
                }
            });

            using (var archive = ZipFile.OpenRead(documentPath))
            {
                var styles = LoadXml(archive, "word/styles.xml");
                var numbering = LoadXml(archive, "word/numbering.xml");
                AssertStyleNumbering(styles, "NumberedHeading", "0", null);
                Assert.Null(ListHelpers.GetListLevel(numbering, abstractNumId, 2)?
                    .Element(Namespaces.W + "pStyle"));
            }
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void EditAbstractNum_CanEditSeveralLevelsAndSynchronizeStyleLinks()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"docupatch-list-definition-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var documentPath = Path.Combine(tempDirectory, "edit-outline.docx");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), documentPath);
            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();

            AssertEditSucceeds(runner, documentPath, new object[]
            {
                new Dictionary<string, object?> { ["create_style"] = "Edit One", ["based_on"] = "Normal" },
                new Dictionary<string, object?> { ["create_style"] = "Edit Two", ["based_on"] = "Normal" },
                new Dictionary<string, object?> { ["create_abstract_num"] = "numbered" }
            });

            int abstractNumId;
            using (var archive = ZipFile.OpenRead(documentPath))
            {
                var numbering = LoadXml(archive, "word/numbering.xml");
                abstractNumId = numbering.Root!.Elements(Namespaces.W + "abstractNum")
                    .Select(element => int.Parse(element.Attribute(Namespaces.W + "abstractNumId")!.Value))
                    .Max();
            }

            AssertEditSucceeds(runner, documentPath, new object[]
            {
                new Dictionary<string, object?>
                {
                    ["edit_abstract_num"] = abstractNumId,
                    ["level_formats"] = new object[]
                    {
                        new
                        {
                            level = 0,
                            format = "upperRoman",
                            text = "Article %1",
                            alignment = "right",
                            indent = "0.75in",
                            style = "EditOne"
                        },
                        new { level = 1, format = "decimal", text = "%1.%2)", style = "EditTwo" }
                    }
                }
            });

            using (var archive = ZipFile.OpenRead(documentPath))
            {
                var styles = LoadXml(archive, "word/styles.xml");
                var numbering = LoadXml(archive, "word/numbering.xml");
                var level0 = ListHelpers.GetListLevel(numbering, abstractNumId, 0)!;
                var level1 = ListHelpers.GetListLevel(numbering, abstractNumId, 1)!;
                Assert.Equal("upperRoman", level0.Element(Namespaces.W + "numFmt")?
                    .Attribute(Namespaces.W + "val")?.Value);
                Assert.Equal("Article %1", level0.Element(Namespaces.W + "lvlText")?
                    .Attribute(Namespaces.W + "val")?.Value);
                Assert.Equal("right", level0.Element(Namespaces.W + "lvlJc")?
                    .Attribute(Namespaces.W + "val")?.Value);
                Assert.Equal("1080", level0.Element(Namespaces.W + "pPr")?
                    .Element(Namespaces.W + "ind")?.Attribute(Namespaces.W + "left")?.Value);
                Assert.Equal("EditOne", level0.Element(Namespaces.W + "pStyle")?
                    .Attribute(Namespaces.W + "val")?.Value);
                Assert.Equal("EditTwo", level1.Element(Namespaces.W + "pStyle")?
                    .Attribute(Namespaces.W + "val")?.Value);

                var numId = numbering.Root!.Elements(Namespaces.W + "num")
                    .Single(element => element.Element(Namespaces.W + "abstractNumId")?
                        .Attribute(Namespaces.W + "val")?.Value == abstractNumId.ToString())
                    .Attribute(Namespaces.W + "numId")!.Value;
                AssertStyleNumbering(styles, "EditOne", numId, 0);
                AssertStyleNumbering(styles, "EditTwo", numId, 1);
            }

            AssertEditSucceeds(runner, documentPath, new object[]
            {
                new Dictionary<string, object?>
                {
                    ["edit_abstract_num"] = abstractNumId,
                    ["indent_level"] = 1,
                    ["level_style"] = false
                }
            });

            using (var archive = ZipFile.OpenRead(documentPath))
            {
                var styles = LoadXml(archive, "word/styles.xml");
                var numbering = LoadXml(archive, "word/numbering.xml");
                Assert.Null(ListHelpers.GetListLevel(numbering, abstractNumId, 1)?
                    .Element(Namespaces.W + "pStyle"));
                AssertStyleNumbering(styles, "EditTwo", "0", null);
            }
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void FullView_RendersCompositeLegalNumbersForDirectListItems()
    {
        var definition = ListHelpers.CreateCustomMultiLevelAbstractNum(
            1,
            new List<DocuPatch.Commands.List.LevelFormatSpec>(),
            legal: true);
        var numbering = new XDocument(
            new XElement(Namespaces.W + "numbering",
                definition,
                new XElement(Namespaces.W + "num",
                    new XAttribute(Namespaces.W + "numId", 1),
                    new XElement(Namespaces.W + "abstractNumId",
                        new XAttribute(Namespaces.W + "val", 1)))));
        var document = new XDocument(
            new XElement(Namespaces.W + "document",
                new XElement(Namespaces.W + "body",
                    CreateListParagraph("AAA00001", "Chapter", 0),
                    CreateListParagraph("AAA00002", "Section", 1),
                    CreateListParagraph("AAA00003", "Next section", 1))));
        var structure = new DocumentStructure
        {
            Document = document,
            Numbering = numbering,
            FilePath = "legal.docx"
        };

        var output = new FullView().Render(structure);

        Assert.Contains("1. [AAA00001|Normal|n1] Chapter", output);
        Assert.Contains("  1.1. [AAA00002|Normal|n1] Section", output);
        Assert.Contains("  1.2. [AAA00003|Normal|n1] Next section", output);
    }

    [Fact]
    public void NumberCalculator_ResetsNestedStandardNumbersAfterParentAdvances()
    {
        var structure = CreateStructure(
            ListHelpers.CreateNumberedAbstractNum(1),
            CreateListParagraph("AAA00001", "First", 0),
            CreateListParagraph("AAA00002", "Nested", 1),
            CreateListParagraph("AAA00003", "Second", 0),
            CreateListParagraph("AAA00004", "Nested again", 1));

        var numbers = new ListNumberCalculator(structure).GetAllListNumbers();

        Assert.Equal("1.", numbers["AAA00001"].DisplayNumber);
        Assert.Equal("a.", numbers["AAA00002"].DisplayNumber);
        Assert.Equal("2.", numbers["AAA00003"].DisplayNumber);
        Assert.Equal("a.", numbers["AAA00004"].DisplayNumber);
    }

    [Fact]
    public void NumberCalculator_HonorsNestedLevelRestartOverride()
    {
        var definition = ListHelpers.CreateNumberedAbstractNum(1);
        var structure = CreateStructure(
            definition,
            new[] { CreateListParagraph("AAA00001", "Restarted nested item", 1, numId: 2) },
            new XElement(Namespaces.W + "num",
                new XAttribute(Namespaces.W + "numId", 2),
                new XElement(Namespaces.W + "abstractNumId", new XAttribute(Namespaces.W + "val", 1)),
                new XElement(Namespaces.W + "lvlOverride",
                    new XAttribute(Namespaces.W + "ilvl", 1),
                    new XElement(Namespaces.W + "startOverride", new XAttribute(Namespaces.W + "val", 5)))));

        var number = new ListNumberCalculator(structure).GetListNumber("AAA00001");

        Assert.NotNull(number);
        Assert.Equal(5, number.RawNumber);
        Assert.Equal("e.", number.DisplayNumber);
    }

    [Fact]
    public void NumberCalculator_ResolvesStyleLinkedOutlineLevelsThroughInheritance()
    {
        var definition = ListHelpers.CreateCustomMultiLevelAbstractNum(
            1,
            new List<DocuPatch.Commands.List.LevelFormatSpec>(),
            legal: true);
        var structure = CreateStructure(
            definition,
            CreateStyledParagraph("AAA00001", "Heading1", "Chapter"),
            CreateStyledParagraph("AAA00002", "Heading2", "Section"));
        structure.Styles = new XDocument(
            new XElement(Namespaces.W + "styles",
                new XElement(Namespaces.W + "style",
                    new XAttribute(Namespaces.W + "type", "paragraph"),
                    new XAttribute(Namespaces.W + "styleId", "Heading1"),
                    new XElement(Namespaces.W + "pPr",
                        new XElement(Namespaces.W + "numPr",
                            new XElement(Namespaces.W + "ilvl", new XAttribute(Namespaces.W + "val", 0)),
                            new XElement(Namespaces.W + "numId", new XAttribute(Namespaces.W + "val", 1))))),
                new XElement(Namespaces.W + "style",
                    new XAttribute(Namespaces.W + "type", "paragraph"),
                    new XAttribute(Namespaces.W + "styleId", "Heading2"),
                    new XElement(Namespaces.W + "basedOn", new XAttribute(Namespaces.W + "val", "Heading1")),
                    new XElement(Namespaces.W + "pPr",
                        new XElement(Namespaces.W + "numPr",
                            new XElement(Namespaces.W + "ilvl", new XAttribute(Namespaces.W + "val", 1)))))));

        var numbers = new ListNumberCalculator(structure).GetAllListNumbers();

        Assert.Equal("1.", numbers["AAA00001"].DisplayNumber);
        Assert.Equal("1.1.", numbers["AAA00002"].DisplayNumber);
    }

    [Fact]
    public void WordDefaultBulletPreset_UsesNativeGlyphFontPairing()
    {
        var definition = ListHelpers.CreateCustomBulletAbstractNum(
            1,
            customBullet: null,
            new List<DocuPatch.Commands.List.LevelFormatSpec> { new() { Level = 0, Style = "ExampleBullet" } },
            defaultIndent: null,
            defaultHanging: null);
        var level = definition.Elements(Namespaces.W + "lvl").Single(item =>
            item.Attribute(Namespaces.W + "ilvl")?.Value == "0");

        Assert.Equal("\uF0B7", level.Element(Namespaces.W + "lvlText")?
            .Attribute(Namespaces.W + "val")?.Value);
        Assert.Equal("Symbol", level.Element(Namespaces.W + "rPr")?
            .Element(Namespaces.W + "rFonts")?
            .Attribute(Namespaces.W + "ascii")?.Value);
    }

    [Fact]
    public void NextStyle_WritesWordNextElementForCanonicalKey()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"docupatch-next-style-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var documentPath = Path.Combine(tempDirectory, "next-style.docx");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), documentPath);
            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();

            AssertEditSucceeds(runner, documentPath, new object[]
            {
                new Dictionary<string, object?> { ["create_style"] = "Example Body", ["based_on"] = "Normal" },
                new Dictionary<string, object?>
                {
                    ["create_style"] = "Example Heading",
                    ["based_on"] = "Heading1",
                    ["next_style"] = "ExampleBody"
                }
            });

            using var archive = ZipFile.OpenRead(documentPath);
            var styles = LoadXml(archive, "word/styles.xml");
            var heading = styles.Root!.Elements(Namespaces.W + "style").Single(style =>
                style.Attribute(Namespaces.W + "styleId")?.Value == "ExampleHeading");
            Assert.Equal("ExampleBody", heading.Element(Namespaces.W + "next")?
                .Attribute(Namespaces.W + "val")?.Value);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void RestartNumbering_OnStyleLinkedItem_OnlyThatItemGetsTheNewInstance()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"docupatch-style-restart-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            var documentPath = Path.Combine(tempDirectory, "style-restart.docx");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), documentPath);
            using var services = Program.BuildDirectServices();
            var runner = services.GetRequiredService<DirectRunner>();

            AssertEditSucceeds(runner, documentPath, new object[]
            {
                new Dictionary<string, object?> { ["create_style"] = "Example Number", ["based_on"] = "Normal" },
                new Dictionary<string, object?>
                {
                    ["create_abstract_num"] = "numbered",
                    ["level_formats"] = new object[] { new { level = 0, style = "ExampleNumber" } }
                },
                new Dictionary<string, object?> { ["p"] = "First", ["style"] = "ExampleNumber" },
                new Dictionary<string, object?> { ["p"] = "Intervening body", ["style"] = "Normal" },
                new Dictionary<string, object?> { ["p"] = "Second", ["style"] = "ExampleNumber" },
                new Dictionary<string, object?> { ["p"] = "Third", ["style"] = "ExampleNumber" }
            });

            string secondId;
            using (var archive = ZipFile.OpenRead(documentPath))
            {
                var document = LoadXml(archive, "word/document.xml");
                secondId = document.Descendants(Namespaces.W + "p").Single(paragraph =>
                    paragraph.Descendants(Namespaces.W + "t").Any(text => text.Value == "Second"))
                    .Attribute(Namespaces.W14 + "paraId")!.Value;
            }

            AssertEditSucceeds(runner, documentPath, new object[]
            {
                new Dictionary<string, object?>
                {
                    ["edit_list_item"] = secondId,
                    ["restart_numbering"] = true,
                    ["start"] = 1
                }
            });

            using var restartedArchive = ZipFile.OpenRead(documentPath);
            var restartedDocument = LoadXml(restartedArchive, "word/document.xml");
            var styles = LoadXml(restartedArchive, "word/styles.xml");
            var numbering = LoadXml(restartedArchive, "word/numbering.xml");
            var oldNumId = styles.Root!.Elements(Namespaces.W + "style").Single(style =>
                    style.Attribute(Namespaces.W + "styleId")?.Value == "ExampleNumber")
                .Element(Namespaces.W + "pPr")!.Element(Namespaces.W + "numPr")!
                .Element(Namespaces.W + "numId")!.Attribute(Namespaces.W + "val")!.Value;

            var paragraphs = restartedDocument.Descendants(Namespaces.W + "p").ToDictionary(
                paragraph => paragraph.Descendants(Namespaces.W + "t").FirstOrDefault()?.Value ?? "");
            Assert.Null(paragraphs["First"].Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "numPr"));
            Assert.Null(paragraphs["Intervening body"].Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "numPr"));

            var secondNumId = paragraphs["Second"].Element(Namespaces.W + "pPr")!
                .Element(Namespaces.W + "numPr")!.Element(Namespaces.W + "numId")!
                .Attribute(Namespaces.W + "val")!.Value;
            // Like Word's Restart Numbering (measured in Word 16 on the second of three style-numbered Heading 1s:
            // only it gets a direct numPr with a new num carrying startOverride), later style-numbered items keep
            // their style numbering and continue from the restarted number through the shared counter.
            Assert.NotEqual(oldNumId, secondNumId);
            Assert.Null(paragraphs["Third"].Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "numPr"));

            var restartedNum = numbering.Root!.Elements(Namespaces.W + "num").Single(num =>
                num.Attribute(Namespaces.W + "numId")?.Value == secondNumId);
            Assert.Equal("1", restartedNum.Element(Namespaces.W + "lvlOverride")?
                .Element(Namespaces.W + "startOverride")?
                .Attribute(Namespaces.W + "val")?.Value);

            var calculated = new ListNumberCalculator(new DocumentStructure
            {
                Document = restartedDocument,
                Styles = styles,
                Numbering = numbering,
                FilePath = documentPath
            }).GetAllListNumbers();
            Assert.Equal("1.", calculated[paragraphs["Second"].Attribute(Namespaces.W14 + "paraId")!.Value].DisplayNumber);
            Assert.Equal("2.", calculated[paragraphs["Third"].Attribute(Namespaces.W14 + "paraId")!.Value].DisplayNumber);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    private static XDocument LoadXml(ZipArchive archive, string path)
    {
        using var stream = archive.GetEntry(path)!.Open();
        return XDocument.Load(stream);
    }

    private static void AssertEditSucceeds(DirectRunner runner, string documentPath, object[] commands)
    {
        var response = runner.Execute(JsonSerializer.Serialize(new
        {
            tool = "edit",
            @params = new { source = documentPath, commands }
        }));
        Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);
    }

    private static void AssertStyleNumbering(
        XDocument styles,
        string styleId,
        string numId,
        int? level)
    {
        var numPr = styles.Root!.Elements(Namespaces.W + "style")
            .Single(style => style.Attribute(Namespaces.W + "styleId")?.Value == styleId)
            .Element(Namespaces.W + "pPr")?.Element(Namespaces.W + "numPr");
        Assert.NotNull(numPr);
        Assert.Equal(numId, numPr!.Element(Namespaces.W + "numId")?
            .Attribute(Namespaces.W + "val")?.Value);
        if (level.HasValue)
        {
            Assert.Equal(level.Value.ToString(), numPr.Element(Namespaces.W + "ilvl")?
                .Attribute(Namespaces.W + "val")?.Value);
        }
        else
        {
            Assert.Null(numPr.Element(Namespaces.W + "ilvl"));
        }
    }

    private static DocumentStructure CreateStructure(XElement definition, params XElement[] paragraphs)
    {
        return CreateStructure(
            definition,
            paragraphs,
            new XElement(Namespaces.W + "num",
                new XAttribute(Namespaces.W + "numId", 1),
                new XElement(Namespaces.W + "abstractNumId", new XAttribute(Namespaces.W + "val", 1))));
    }

    private static DocumentStructure CreateStructure(
        XElement definition,
        IEnumerable<XElement> paragraphs,
        XElement num)
    {
        return new DocumentStructure
        {
            Document = new XDocument(
                new XElement(Namespaces.W + "document",
                    new XElement(Namespaces.W + "body", paragraphs))),
            Numbering = new XDocument(
                new XElement(Namespaces.W + "numbering", definition, num)),
            FilePath = "numbering.docx"
        };
    }

    private static XElement CreateListParagraph(string paraId, string text, int level, int numId = 1)
    {
        return new XElement(Namespaces.W + "p",
            new XAttribute(Namespaces.W14 + "paraId", paraId),
            new XElement(Namespaces.W + "pPr",
                new XElement(Namespaces.W + "numPr",
                    new XElement(Namespaces.W + "ilvl", new XAttribute(Namespaces.W + "val", level)),
                    new XElement(Namespaces.W + "numId", new XAttribute(Namespaces.W + "val", numId)))),
            new XElement(Namespaces.W + "r",
                new XElement(Namespaces.W + "t", text)));
    }

    private static XElement CreateStyledParagraph(string paraId, string styleId, string text)
    {
        return new XElement(Namespaces.W + "p",
            new XAttribute(Namespaces.W14 + "paraId", paraId),
            new XElement(Namespaces.W + "pPr",
                new XElement(Namespaces.W + "pStyle", new XAttribute(Namespaces.W + "val", styleId))),
            new XElement(Namespaces.W + "r",
                new XElement(Namespaces.W + "t", text)));
    }
}
