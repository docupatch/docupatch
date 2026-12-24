using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Commands.Style;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using DocuPatch.Views;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

public partial class StyleOutlineFooterRegressionTests
{
    private static readonly XNamespace W = Namespaces.W;

    [Fact]
    public void StyleNameLookup_PrefersIdsAndRejectsAmbiguousNames()
    {
        var styles = XDocument.Parse($"""
            <w:styles xmlns:w="{W}">
              <w:style w:styleId="First"><w:name w:val="Shared"/></w:style>
              <w:style w:styleId="Second"><w:name w:val="Shared"/></w:style>
              <w:style w:styleId="Shared"><w:name w:val="Unique"/></w:style>
            </w:styles>
            """);
        Assert.Equal("Shared", StyleHelpers.FindStyleByIdOrName(styles, "shared")?.Attribute(W + "styleId")?.Value);
        Assert.Equal("Shared", StyleHelpers.FindStyleByIdOrName(styles, "unique")?.Attribute(W + "styleId")?.Value);
        styles.Root!.Elements().Last().Remove();
        Assert.Throws<InvalidCommandException>(() => StyleHelpers.FindStyleByIdOrName(styles, "Shared"));
    }

    [Theory]
    [InlineData("edit_style")]
    [InlineData("level_style")]
    [InlineData("level_formats")]
    public void CustomStyleNames_LinkAndDisableNumberingUsingCanonicalIds(string route)
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { create_style = "Example Appendix Heading 1", based_on = "Normal", outline_level = 1 },
            new { create_abstract_num = "numbered" });
        var abstractId = fixture.Read("word/numbering.xml").Root!.Elements(W + "abstractNum")
            .Max(e => int.Parse(e.Attribute(W + "abstractNumId")!.Value));
        object command = route switch
        {
            "edit_style" => new { edit_style = "example appendix heading 1", numbering = new { abstract_num_id = abstractId, level = 0 } },
            "level_style" => new { edit_abstract_num = abstractId, indent_level = 0, level_style = "Example Appendix Heading 1" },
            _ => new { edit_abstract_num = abstractId, level_formats = new[] { new { level = 0, style = "Example Appendix Heading 1" } } }
        };
        fixture.Edit(command);
        var numbering = fixture.Read("word/numbering.xml");
        Assert.Equal("ExampleAppendixHeading1", numbering.Descendants(W + "pStyle").Single().Attribute(W + "val")?.Value);
        var styles = fixture.Read("word/styles.xml");
        var custom = StyleHelpers.FindStyleById(styles, "ExampleAppendixHeading1")!;
        Assert.NotEqual("0", custom.Descendants(W + "numId").Single().Attribute(W + "val")?.Value);
        fixture.Edit(new { edit_style = "Example Appendix Heading 1", numbering = false });
        Assert.Empty(fixture.Read("word/numbering.xml").Descendants(W + "pStyle"));
        Assert.Equal("0", StyleHelpers.FindStyleById(fixture.Read("word/styles.xml"), "ExampleAppendixHeading1")!
            .Descendants(W + "numId").Single().Attribute(W + "val")?.Value);
    }

    [Fact]
    public void Views_RecognizeCustomInheritedAndDirectOutlineLevels()
    {
        using var fixture = new DocumentFixture();
        fixture.Edit(new { create_style = "Example Appendix Heading 1", based_on = "Normal", outline_level = 1 },
            new { create_style = "References", based_on = "ExampleAppendixHeading1" },
            new { p = "Appendix", style = "ExampleAppendixHeading1" },
            new { p = "References", style = "References" },
            new { p = "Direct heading" });
        var structure = fixture.Structure();
        var headings = structure.Document.Descendants(W + "p")
            .Where(p => p.Descendants(W + "t").Any()).ToList();
        // Model a direct outline override saved by Word, independent of style naming.
        headings.Last().AddFirst(new XElement(W + "pPr",
            new XElement(W + "outlineLvl", new XAttribute(W + "val", 2))));
        Assert.Equal(new int?[] { 1, 1, 3 }, headings.Select(p => OutlineLevelResolver.GetHeadingLevel(p, structure.Styles)));
        var outline = new OutlineView().Render(structure);
        Assert.Contains("3 headings", outline);
        Assert.Contains("ExampleAppendixHeading1: \"Appendix\"", outline);
        Assert.Contains("References: \"References\"", outline);
        var full = new FullView().Render(structure);
        Assert.Contains("|References] References", full);
        Assert.Contains("##### [", full);
        var targets = new TargetsView().Render(structure);
        var headingLine = targets.Split('\n').Single(line => line.StartsWith("Headings:"));
        foreach (var p in headings)
        {
            var id = p.Attribute(Namespaces.W14 + "paraId")!.Value;
            Assert.Contains(id, headingLine);
            Assert.DoesNotContain($"{id} Paragraph", new SectionView().Render(structure, id));
        }
    }

    [Fact]
    public void OutlineLevels_RespectBodyTextOverridesAndHandleCycles()
    {
        var styles = XDocument.Parse($"""
            <w:styles xmlns:w="{W}">
              <w:style w:styleId="Heading1"><w:pPr><w:outlineLvl w:val="0"/></w:pPr></w:style>
              <w:style w:styleId="References"><w:basedOn w:val="Heading1"/><w:pPr><w:outlineLvl w:val="9"/></w:pPr></w:style>
              <w:style w:styleId="CycleA"><w:basedOn w:val="CycleB"/></w:style>
              <w:style w:styleId="CycleB"><w:basedOn w:val="CycleA"/></w:style>
            </w:styles>
            """);
        XElement Paragraph(string style, XElement? direct = null) => new(W + "p",
            new XElement(W + "pPr", new XElement(W + "pStyle", new XAttribute(W + "val", style)), direct));
        Assert.Null(OutlineLevelResolver.GetHeadingLevel(Paragraph("References"), styles));
        Assert.Null(OutlineLevelResolver.GetHeadingLevel(Paragraph("Heading1",
            new XElement(W + "outlineLvl", new XAttribute(W + "val", 9))), styles));
        Assert.Null(OutlineLevelResolver.GetHeadingLevel(Paragraph("CycleA"), styles));
        Assert.Null(OutlineLevelResolver.GetHeadingLevel(Paragraph("HeadingLikeBody"), styles));
        Assert.Equal(2, OutlineLevelResolver.GetHeadingLevel(Paragraph("Heading2"), styles));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DisabledNumbering_DoesNotReportInheritedNumberingIndent(bool disableOnParagraph)
    {
        var structure = new DocumentStructure
        {
            Styles = XDocument.Parse($"""
                <w:styles xmlns:w="{W}">
                  <w:style w:styleId="Numbered"><w:pPr><w:numPr><w:numId w:val="1"/></w:numPr><w:ind w:left="120"/></w:pPr></w:style>
                  <w:style w:styleId="TOCHeading"><w:basedOn w:val="Numbered"/><w:pPr/></w:style>
                </w:styles>
                """),
            Numbering = XDocument.Parse($"""
                <w:numbering xmlns:w="{W}">
                  <w:abstractNum w:abstractNumId="1"><w:lvl w:ilvl="0"><w:pPr><w:ind w:left="720" w:hanging="360"/></w:pPr></w:lvl></w:abstractNum>
                  <w:num w:numId="1"><w:abstractNumId w:val="1"/></w:num>
                </w:numbering>
                """)
        };
        var paragraph = new XElement(W + "p", new XElement(W + "pPr",
            new XElement(W + "pStyle", new XAttribute(W + "val", "TOCHeading"))));
        var resolver = new IndentResolver(structure);
        // Numbering inherited from "Numbered": that style's own indent outranks the level's (Word 16 renders a
        // style-numbered paragraph at the numPr-carrying style's left indent), the level still supplies the hanging.
        var numbered = resolver.GetEffectiveIndent(paragraph);
        Assert.Equal("style", numbered.Source);
        Assert.Equal(120, numbered.Left);
        Assert.Equal(360, numbered.Hanging);
        var target = disableOnParagraph ? paragraph.Element(W + "pPr")!
            : StyleHelpers.FindStyleById(structure.Styles, "TOCHeading")!.Element(W + "pPr")!;
        target.Add(new XElement(W + "numPr", new XElement(W + "numId", new XAttribute(W + "val", 0))));
        var indent = resolver.GetEffectiveIndent(paragraph);
        Assert.Equal("style", indent.Source);
        Assert.Equal(120, indent.Left);
        Assert.Equal(0, indent.Hanging);
    }

    [Theory]
    [InlineData("set_footer", false)]
    [InlineData("set_footer", true)]
    [InlineData("set_header", false)]
    [InlineData("set_header", true)]
    public void HeaderFooter_PreservesThreeColumnTabsFieldsAndFormatting(string operation, bool structured)
    {
        using var fixture = new DocumentFixture();
        const string text = "**Company**[TAB:center]Report[TAB:right]Page **{PAGE}** of {NUMPAGES}[TAB][Site](https://example.com)";
        var paragraph = new { p = text, tabs = new[] { new { pos = "6in", type = "right" } }, spacing = new { after = 0 } };
        fixture.Edit(new Dictionary<string, object?>
        {
            [operation] = "default", ["content"] = structured ? new object[] { paragraph } : text,
            ["tabs"] = paragraph.tabs, ["spacing"] = paragraph.spacing
        });
        var partName = operation == "set_footer" ? "footer1" : "header1";
        var part = fixture.Read($"word/{partName}.xml");
        Assert.Equal(new[] { "center", "right" }, part.Descendants(W + "ptab").Select(t => t.Attribute(W + "alignment")?.Value));
        Assert.All(part.Descendants(W + "ptab"), t => Assert.Equal("margin", t.Attribute(W + "relativeTo")?.Value));
        Assert.Single(part.Descendants(W + "r").Elements(W + "tab"));
        Assert.Equal("8640", part.Descendants(W + "tabs").Single().Element(W + "tab")?.Attribute(W + "pos")?.Value);
        Assert.Equal("0", part.Descendants(W + "spacing").Single().Attribute(W + "after")?.Value);
        Assert.Equal(new[] { "tabs", "spacing" }, part.Root!.Element(W + "p")!.Element(W + "pPr")!
            .Elements().Select(e => e.Name.LocalName));
        Assert.Equal(new[] { "PAGE", "NUMPAGES" }, part.Descendants(W + "instrText").Select(e => e.Value.Trim()));
        Assert.NotNull(part.Descendants(W + "instrText").First().Parent!.Element(W + "rPr")?.Element(W + "b"));
        Assert.DoesNotContain("[TAB", string.Concat(part.Descendants(W + "t").Select(e => e.Value)));
        Assert.Single(part.Descendants(W + "hyperlink"));
        Assert.Contains("https://example.com", fixture.Read($"word/_rels/{partName}.xml.rels").ToString());

        // A subsequent content edit must retain the paragraph's stops and field/tab sequence.
        var id = part.Root!.Element(W + "p")!.Attribute(Namespaces.W14 + "paraId")!.Value;
        fixture.Edit(new { edit = id, text = text.Replace("Report", "Revised report") });
        var updated = fixture.Read($"word/{partName}.xml");
        Assert.Equal(new[] { "center", "right" }, updated.Descendants(W + "ptab").Select(t => t.Attribute(W + "alignment")?.Value));
        Assert.Equal(new[] { "PAGE", "NUMPAGES" }, updated.Descendants(W + "instrText").Select(e => e.Value.Trim()));
        Assert.True(XNode.DeepEquals(part.Descendants(W + "tabs").Single(), updated.Descendants(W + "tabs").Single()));
    }

    private sealed class DocumentFixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"docupatch-regression-{Guid.NewGuid():N}");
        private readonly ServiceProvider _services = Program.BuildDirectServices();
        private readonly string _path;
        public DocumentFixture()
        {
            Directory.CreateDirectory(_directory);
            _path = Path.Combine(_directory, "regression.docx");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), _path);
        }
        public void Edit(params object[] commands)
        {
            var result = TryEdit(commands);
            Assert.True(result.Ok, result.ErrorInfo?.Message ?? result.Result);
        }
        private DirectResponse TryEdit(object[] commands) =>
            _services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(new
            {
                tool = "edit", @params = new { source = _path, commands }
            }));
        public void EditFails(string expectedMessage, params object[] commands)
        {
            var before = File.ReadAllBytes(_path);
            var result = TryEdit(commands);
            Assert.False(result.Ok);
            Assert.Contains(expectedMessage, result.ErrorInfo?.Message ?? result.Result, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before, File.ReadAllBytes(_path));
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
        public DocumentStructure Structure()
        {
            var structure = new DocumentStructure { Document = Read("word/document.xml"), Styles = Read("word/styles.xml"), FilePath = _path };
            var section = new WordSection { Index = 1 };
            foreach (var p in structure.Document.Descendants(W + "p"))
            {
                var id = p.Attribute(Namespaces.W14 + "paraId")!.Value;
                section.ElementIds.Add(id);
                structure.AllElements[id] = ("document", p);
            }
            structure.Sections.Add(section);
            return structure;
        }
        public void Dispose()
        {
            _services.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
