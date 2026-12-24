using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DocuPatch.Engine;
using DocuPatch.Models;
using DocuPatch.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocuPatch.Tests;

/// <summary>
/// Regression tests for the second view/help review: help examples that cannot rot, the edit_cell nowrap key,
/// ruby and equation rendering, section-ending paragraphs, labeled header/footer targets, rejected explore
/// parameters, section-view table context, and help for previously undocumented commands.
/// </summary>
public class ViewHelpReviewRound2Tests
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace M = Namespaces.M;
    private readonly HelpTool _help = new(NullLogger<HelpTool>.Instance);

    #region Help examples

    /// <summary>Every help page: each supported operation plus every additional topic.</summary>
    private IEnumerable<(string Topic, string Text)> HelpPages()
    {
        var listing = _help.GetHelp();
        var topics = Regex.Match(listing, "Additional help topics: (.*)").Groups[1].Value
            .Split(", ", StringSplitOptions.RemoveEmptyEntries);
        return CommandValidator.SupportedOperations.Concat(topics).Distinct()
            .Select(topic => (topic, _help.GetHelp(topic)));
    }

    private List<(string Topic, string Line)> HelpExamples() =>
        HelpPages()
            .SelectMany(page => Regex.Matches(page.Text, "```json\\r?\\n(.*?)```", RegexOptions.Singleline)
                .SelectMany(block => block.Groups[1].Value.Split('\n'))
                .Select(line => line.Trim())
                .Where(line => line.StartsWith('{'))
                .Select(line => (page.Topic, line)))
            .DistinctBy(example => example.line)
            .ToList();

    [Fact]
    public void HelpExamples_AreValidJsonCommandsAcceptedByTheValidator()
    {
        var validator = new CommandValidator(NullLogger<CommandValidator>.Instance);
        var examples = HelpExamples();
        Assert.True(examples.Count > 150, $"expected the help pages to carry many examples, found {examples.Count}");

        var failures = new List<string>();
        foreach (var (topic, line) in examples)
        {
            try
            {
                using var json = JsonDocument.Parse(line);
                var root = json.RootElement;
                if (root.TryGetProperty("tool", out _)) continue; // tool-call examples are run below

                validator.ValidateCommand(root, 0);
                var command = Command.FromJson(root);
                if (command.GetCommandType() == CommandType.Unknown)
                    failures.Add($"[{topic}] {line}: no operation recognized");
            }
            catch (Exception exception)
            {
                failures.Add($"[{topic}] {line}: {exception.Message}");
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public void HelpToolCallExamples_RunInDirectMode()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Body paragraph" }, new { table = new[] { new[] { "A", "B" } } });
        var paragraphId = fixture.ParagraphId("Body paragraph");
        var rowId = fixture.RowIds()[0];
        var directory = Path.GetDirectoryName(fixture.Path)!;

        var toolExamples = HelpExamples().Where(example => example.Line.Contains("\"tool\"")).ToList();
        Assert.Contains(toolExamples, example => example.Line.Contains("\"explore\""));
        Assert.Contains(toolExamples, example => example.Line.Contains("\"edit\""));

        using var services = Program.BuildDirectServices();
        var runner = services.GetRequiredService<DirectRunner>();
        var failures = new List<string>();
        var index = 0;
        foreach (var (topic, line) in toolExamples)
        {
            index++;
            string Escape(string path) => JsonEncodedText.Encode(path).ToString();
            var request = line
                .Replace("\"doc.docx\"", $"\"{Escape(fixture.Path)}\"")
                .Replace("\"document.docx\"", $"\"{Escape(fixture.Path)}\"")
                .Replace("\"template.docx\"", $"\"{Escape(fixture.Path)}\"")
                .Replace("\"new.docx\"", $"\"{Escape(Path.Combine(directory, $"new{index}.docx"))}\"")
                .Replace("\"repaired.docx\"", $"\"{Escape(Path.Combine(directory, $"repaired{index}.docx"))}\"")
                .Replace("\"filled.docx\"", $"\"{Escape(Path.Combine(directory, $"filled{index}.docx"))}\"")
                .Replace("\"reviewed.docx\"", $"\"{Escape(Path.Combine(directory, $"reviewed{index}.docx"))}\"")
                .Replace("PARA_ID", paragraphId)
                .Replace("ROW_ID", rowId)
                .Replace("\"page\":2", "\"page\":1"); // the fixture's full view has a single page
            var response = runner.Execute(request);
            if (!response.Ok) failures.Add($"[{topic}] {line}: {response.ErrorInfo?.Message ?? response.Result}");
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public void HelpDocumentsMcpParameterSpellings()
    {
        var editTool = _help.GetHelp("edit_tool");
        Assert.Contains("`dryRun`", editTool);
        Assert.Contains("`preserveLayout`", editTool);
        Assert.Contains("`dry_run`", editTool); // documented as an accepted alternative

        var explore = _help.GetHelp("explore");
        Assert.Contains("`includeUnused`", explore);

        foreach (var (topic, text) in HelpPages().Where(page => page.Topic != "edit_tool"))
        {
            Assert.False(text.Contains("dry_run", StringComparison.Ordinal), $"{topic} uses dry_run");
            Assert.False(text.Contains("preserve_layout", StringComparison.Ordinal), $"{topic} uses preserve_layout");
        }
    }

    [Theory]
    [InlineData("add_toc", "toc_levels")]
    [InlineData("add_toc", "toc_title")]
    [InlineData("split_cell", "`count`")]
    [InlineData("clear_cell_merge", "split_cell")]
    [InlineData("fix_orphaned_merges", "merge start")]
    [InlineData("normalize_list_hierarchy", "`base_indent`")]
    [InlineData("normalize_list_hierarchy", "`increment`")]
    [InlineData("renumber_abstract_nums", "numIds")]
    [InlineData("delete_abstract_num", "prune_unused_lists")]
    public void PreviouslyUndocumentedCommands_HaveDedicatedHelp(string command, string expected)
    {
        var help = _help.GetHelp(command);
        Assert.DoesNotContain("Dedicated option-level help has not yet been added", help);
        Assert.Contains($"### Command: {command}", help);
        Assert.Contains(expected, help);
    }

    [Fact]
    public void NoSupportedOperationFallsBackToGenericHelp()
    {
        foreach (var operation in CommandValidator.SupportedOperations)
            Assert.DoesNotContain("Dedicated option-level help has not yet been added", _help.GetHelp(operation));
    }

    [Fact]
    public void DeleteBookmarkHelp_TakesTheNameAsTheOperationValue()
    {
        var help = _help.GetHelp("delete_bookmark");
        Assert.DoesNotContain("Required:", help);
        Assert.Contains("bookmark's name", help);
    }

    [Fact]
    public void AddToc_RejectsMalformedLevels()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { h1 = "Title" });
        fixture.EditFails("Invalid toc_levels", new { add_toc = "first", toc_levels = "abc" });
        fixture.EditFails("Invalid toc_levels", new { add_toc = "first", toc_levels = "3-1" });
        fixture.Edit(new { add_toc = "first", toc_levels = "1-2", toc_title = "Contents" });
        Assert.Contains("{TOC:", View(fixture));
    }

    #endregion

    #region nowrap

    [Fact]
    public void EditCell_AcceptsDocumentedNowrapKeyOnly()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "A", "B" } } });
        var row = fixture.RowIds()[0];

        fixture.Edit(JsonDocument.Parse($"{{\"edit_cell\":\"{row}[0]\",\"nowrap\":true}}").RootElement);
        var cell = fixture.Read("word/document.xml").Descendants(W + "tc").First();
        Assert.NotNull(cell.Element(W + "tcPr")!.Element(W + "noWrap"));

        fixture.EditFails("Unknown key 'no_wrap'", JsonDocument.Parse($"{{\"edit_cell\":\"{row}[0]\",\"no_wrap\":true}}").RootElement);
        fixture.EditFails("Option 'nowrap' is not", JsonDocument.Parse("{\"p\":\"x\",\"nowrap\":true}").RootElement);
    }

    #endregion

    #region Ruby, equations, pgNum

    private static XElement Run(string text) =>
        new(W + "r", new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), text));

    private static XElement MathRun(string text) => new(M + "r", new XElement(M + "t", text));

    private static XElement Superscript(string baseText, string sup) =>
        new(M + "sSup", new XElement(M + "e", MathRun(baseText)), new XElement(M + "sup", MathRun(sup)));

    /// <summary>A fixture with a ruby paragraph, an equation paragraph (a²+b²=c²), and a legacy pgNum paragraph.</summary>
    private static (EditFixture Fixture, string Ruby, string Math, string PageNumber) InlineObjectsFixture()
    {
        var fixture = new EditFixture();
        fixture.Edit(new { p = "RUBY" }, new { p = "MATH" }, new { p = "PGNUM" });
        var ids = (fixture.ParagraphId("RUBY"), fixture.ParagraphId("MATH"), fixture.ParagraphId("PGNUM"));
        fixture.Rewrite("word/document.xml", document =>
        {
            XElement Paragraph(string text) => document.Descendants(W + "p").Single(p => p.Value == text);

            var ruby = Paragraph("RUBY");
            ruby.Elements(W + "r").Remove();
            ruby.Add(Run("Read "),
                new XElement(W + "r", new XElement(W + "ruby",
                    new XElement(W + "rubyPr"),
                    new XElement(W + "rt", Run("kan")),
                    new XElement(W + "rubyBase", Run("BASE")))),
                Run(" end"));

            var math = Paragraph("MATH");
            math.Elements(W + "r").Remove();
            math.Add(Run("Equation: "),
                new XElement(M + "oMath", Superscript("a", "2"), MathRun("+"), Superscript("b", "2"), MathRun("="), Superscript("c", "2")),
                Run(" after."));

            var page = Paragraph("PGNUM");
            page.Elements(W + "r").Remove();
            page.Add(Run("Page "), new XElement(W + "r", new XElement(W + "pgNum")));
        });
        return (fixture, ids.Item1, ids.Item2, ids.Item3);
    }

    [Fact]
    public void RubyText_IsShownWithItsGuideInEveryView()
    {
        var (fixture, ruby, _, _) = InlineObjectsFixture();
        using (fixture)
        {
            Assert.Contains($"[{ruby}|Normal] Read BASE[ruby:kan] end", View(fixture, "full"));
            Assert.Contains("Read BASE[ruby:kan] end", View(fixture, "outline"));
            Assert.Contains("\"BASE[ruby:kan]\"", View(fixture, "section", ruby));
            var detailed = View(fixture, "full", ruby);
            Assert.Contains("BASE[ruby:kan]", detailed);
            Assert.DoesNotContain("**Text**: \"kan\"", detailed); // guide/base runs are not listed twice
        }
    }

    [Fact]
    public void Equations_ShowAsMarkersInEveryView()
    {
        var (fixture, _, math, _) = InlineObjectsFixture();
        using (fixture)
        {
            const string marker = "[EQUATION: a^2+b^2=c^2]";
            Assert.Contains($"[{math}|Normal] Equation: {marker} after.", View(fixture, "full"));
            Assert.Contains("Equation: [EQUATION: a^2+b^2", View(fixture, "outline"));
            Assert.Contains($"    {marker}", View(fixture, "section", math));
            Assert.Contains($"- {marker}", View(fixture, "full", math));
        }
    }

    [Fact]
    public void FindReplace_ExplainsEquationText()
    {
        var (fixture, _, math, _) = InlineObjectsFixture();
        using (fixture)
        {
            fixture.EditFails("inside or crosses an equation", new { edit = math, find = "a2+b2", replace_with = "x" });
            fixture.EditFails("inside or crosses an equation", new { edit = math, find = "a^2+b^2", replace_with = "x" });
            fixture.EditFails("boundary", new { edit = math, find = "Equation:  after", replace_with = "x" });
            fixture.EditFails("TEXT_NOT_FOUND", new { edit = math, find = "missing", replace_with = "x" });
            fixture.Edit(new { edit = math, find = "after", replace_with = "before" });
            Assert.Contains("[EQUATION: a^2+b^2=c^2] before.", View(fixture, "full"));
        }
    }

    [Fact]
    public void LegacyPageNumber_RendersLikeAPageField()
    {
        var (fixture, _, _, page) = InlineObjectsFixture();
        using (fixture)
        {
            Assert.Contains($"[{page}|Normal] Page [FIELD:PAGE]", View(fixture, "full"));
            Assert.Contains("\"[FIELD:PAGE]\"", View(fixture, "section", page));
        }
    }

    [Fact]
    public void MathText_LinearizesCommonStructures()
    {
        XElement Fraction(string numerator, string denominator) =>
            new(M + "f", new XElement(M + "num", MathRun(numerator)), new XElement(M + "den", MathRun(denominator)));

        var math = new XElement(M + "oMath",
            Fraction("x+1", "2"), MathRun("+"),
            new XElement(M + "sSub", new XElement(M + "e", MathRun("y")), new XElement(M + "sub", MathRun("i"))), MathRun("+"),
            new XElement(M + "rad", new XElement(M + "deg"), new XElement(M + "e", MathRun("z"))));

        Assert.Equal("(x+1)/2+y_i+√(z)", MathText.Linearize(math));
        Assert.Equal("x+12+yi+z", MathText.RawText(math));
    }

    #endregion

    #region Section-ending and empty paragraphs

    [Fact]
    public void SectionEndingParagraph_IsShownWithItsIdInEveryView()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "First" }, new { p = "" }, new { p = "Second" });
        var document = fixture.Read("word/document.xml");
        var empty = document.Descendants(W + "p")
            .First(p => p.Value.Length == 0 && p.ElementsAfterSelf(W + "p").Any(next => next.Value == "Second"))
            .Attribute(EditFixture.W14 + "paraId")!.Value;
        fixture.Edit(new { add_section_break = empty, type = "continuous" });

        Assert.Contains($"[{empty}|Normal] [SECTION BREAK (continuous)]", View(fixture, "full"));
        Assert.Contains($"- [{empty}] [SECTION BREAK (continuous)]", View(fixture, "outline"));
        Assert.Contains($"Section break paragraph: {empty}", View(fixture, "targets"));
        var section = View(fixture, "section", empty);
        Assert.Contains($"{{\"edit_section\": \"{empty}\"}}", section);
        Assert.Contains("ends section 1", section);

        fixture.Edit(new { edit_section = empty, orientation = "landscape" });
    }

    [Fact]
    public void FullView_ShowsEveryParagraphIdExactlyOnce()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { h1 = "Title" }, new { p = "" }, new { p = "   " }, new { p = "Text" },
            new { table = new[] { new[] { "A", "" } } }, new { p = "" });
        fixture.Edit(new { set_header = "default", content = "Header text" });

        var full = View(fixture, "full");
        Assert.Contains("*(empty)*", full);
        Assert.Contains("*(whitespace only)*", full);

        var ids = fixture.Read("word/document.xml").Descendants(W + "p")
            .Select(p => p.Attribute(EditFixture.W14 + "paraId")?.Value).OfType<string>().ToList();
        Assert.NotEmpty(ids);
        foreach (var id in ids)
            Assert.Single(Regex.Matches(full, $@"\[{id}\|"));
    }

    #endregion

    #region Targets, explore parameters, section context

    [Fact]
    public void TargetsView_LabelsHeaderAndFooterIds()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { numbered = new[] { "One", "Two" } });
        fixture.Edit(new { set_header = "default", content = "Header text" });
        var header = View(fixture, "targets");

        var match = Regex.Match(header, @"Headers/footers:\r?\n  Paragraphs: ([0-9A-F]{8}) \(header\)");
        Assert.True(match.Success, header);
        Assert.DoesNotContain("\n  Paragraphs:", header[..match.Index]);
    }

    /// <summary>Explore output for a view (and optional target); asserts success.</summary>
    private static string View(EditFixture fixture, string view = "full", string? target = null)
    {
        var response = target == null
            ? Explore(fixture.Path, new { view })
            : Explore(fixture.Path, new { view, target });
        Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);
        return response.Result!;
    }

    private static DirectResponse Explore(string source, object parameters)
    {
        using var services = Program.BuildDirectServices();
        var json = JsonSerializer.SerializeToElement(parameters);
        var merged = new Dictionary<string, object?> { ["source"] = source };
        foreach (var property in json.EnumerateObject()) merged[property.Name] = property.Value;
        return services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(new { tool = "explore", @params = merged }));
    }

    [Theory]
    [InlineData("{\"view\":\"outline\",\"page\":2}", "'page' applies only to view=\"full\"")]
    [InlineData("{\"view\":\"targets\",\"target\":\"00000001\"}", "'target' is not used by the targets view")]
    [InlineData("{\"view\":\"lists\",\"targets\":[\"00000001\"]}", "'targets' applies only to view=\"section\" and view=\"tables\"")]
    [InlineData("{\"view\":\"outline\",\"compact\":true}", "'compact' applies only to view=\"tables\"")]
    [InlineData("{\"view\":\"section\",\"target\":\"00000001\",\"rows\":\"1-2\"}", "'rows' applies only to view=\"tables\"")]
    [InlineData("{\"view\":\"styles\",\"includeUnused\":true}", "'includeUnused' applies only to view=\"lists\"")]
    [InlineData("{\"view\":\"full\",\"target\":\"00000001\",\"page\":1}", "'page' cannot be combined with 'target'")]
    [InlineData("{\"view\":\"section\",\"target\":\"00000001\",\"targets\":[\"00000002\"]}", "either 'target' or 'targets'")]
    public void Explore_RejectsParametersTheViewDoesNotUse(string parameters, string expected)
    {
        using var fixture = new EditFixture();
        var response = Explore(fixture.Path, JsonDocument.Parse(parameters).RootElement);
        Assert.False(response.Ok, response.Result);
        Assert.Contains(expected, (response.ErrorInfo?.Message ?? "") + response.Result);
    }

    [Fact]
    public void Explore_AcceptsParametersTheViewUses()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { bullet = new[] { "One" } });
        Assert.True(Explore(fixture.Path, new { view = "lists", includeUnused = true }).Ok);
        Assert.True(Explore(fixture.Path, new { view = "full", page = 1 }).Ok);
    }

    [Fact]
    public void SectionView_TableRowContextNamesTheTableAndItsNeighbours()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Before" }, new { table = new[] { new[] { "A" }, new[] { "B" } } }, new { p = "After" });
        var rows = fixture.RowIds();

        var section = View(fixture, "section", rows[1]);
        Assert.Contains($"→ Row 1 of 2 in table [{rows[0]}]", section);
        Assert.Contains($"↑ [{fixture.ParagraphId("Before")}] Paragraph: \"Before\"", section);
        Assert.Contains($"↓ [{fixture.ParagraphId("After")}] Paragraph: \"After\"", section);
        Assert.DoesNotContain("tblGrid", section);
        Assert.DoesNotContain("[no-id]", section);

        var paragraph = View(fixture, "section", fixture.ParagraphId("After"));
        Assert.Contains($"↑ [{rows[0]}] Table: \"2×1\"", paragraph);
        Assert.DoesNotContain("sectPr", paragraph);
    }

    #endregion
}
