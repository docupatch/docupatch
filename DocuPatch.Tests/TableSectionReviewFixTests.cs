using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Commands;
using DocuPatch.Engine;
using DocuPatch.Models;
using DocuPatch.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

/// <summary>
/// Regression tests for the table, section, header/footer, image, field, and annotation review fixes.
/// </summary>
public class TableSectionReviewFixTests
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace W14 = Namespaces.W14;
    private static readonly XNamespace Wp = Namespaces.Wp;
    private static readonly XNamespace R = Namespaces.R;
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";

    #region Tables

    [Fact]
    public void DeleteColumn_OnlyColumn_RemovesTableLikeDeletingLastRow()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "A" }, new[] { "B" } } }, new { p = "After" });
        f.Apply(new { delete_column = Id(Rows(f.Read())[0]), index = 0 });
        var doc = f.Read();
        Assert.Empty(doc.Descendants(W + "tbl"));
        Assert.Empty(doc.Descendants(W + "tr"));
        Assert.Contains("After", Text(doc.Root!));
    }

    [Fact]
    public void DeleteColumn_HonorsGridBeforeAndRejectsLeavingRowWithoutCells()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "A", "B" }, new[] { "C", "D" } } });
        f.Rewrite("word/document.xml", doc =>
        {
            var row = Rows(doc)[1];
            row.Elements(W + "tc").First().Remove();
            row.AddFirst(new XElement(W + "trPr", new XElement(W + "gridBefore", new XAttribute(W + "val", 1))));
        });

        var before = File.ReadAllBytes(f.FilePath);
        var rejected = f.Edit(new { delete_column = Id(Rows(f.Read())[0]), index = 1 });
        Assert.False(rejected.Saved);
        Assert.Contains("without any cells", rejected.Failed.Single().Error);
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));

        f.Apply(new { delete_column = Id(Rows(f.Read())[0]), index = 0 });
        var rows = Rows(f.Read());
        Assert.Single(f.Read().Descendants(W + "gridCol"));
        Assert.Equal("B", Text(rows[0].Elements(W + "tc").Single()));
        Assert.Equal("D", Text(rows[1].Elements(W + "tc").Single()));
        Assert.Null(rows[1].Descendants(W + "gridBefore").FirstOrDefault());
    }

    [Fact]
    public void FixTableGrid_TreatsGridBeforeAsCoveredAndReportsUnfixableRows()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "A", "B", "C" }, new[] { "D", "E", "F" } } });
        f.Rewrite("word/document.xml", doc =>
        {
            var row = Rows(doc)[1];
            row.Elements(W + "tc").First().Remove();
            row.AddFirst(new XElement(W + "trPr", new XElement(W + "gridBefore", new XAttribute(W + "val", 1))));
        });
        var rowId = Id(Rows(f.Read())[0]);

        var result = f.Edit(new { fix_table_grid = rowId });
        Assert.True(result.Saved, result.ToMarkdown());
        Assert.Equal("No grid/span mismatches found", result.Succeeded.Single().Details);
        Assert.Empty(f.Read().Descendants(W + "gridSpan"));
        Assert.Equal(3, f.Read().Descendants(W + "gridCol").Count());

        // Column operations work on rows that omit leading grid columns
        f.Apply(new { add_column = rowId, cells = new[] { "G", "H" } });
        var rows = Rows(f.Read());
        Assert.Equal("G", Text(rows[0].Elements(W + "tc").Last()));
        Assert.Equal("H", Text(rows[1].Elements(W + "tc").Last()));

        // A row with more cells than grid columns cannot be fixed by span reduction and is reported
        f.Rewrite("word/document.xml", doc => Rows(doc)[0].Add(new XElement(W + "tc", P("2C000001", "Extra"))));
        var excess = f.Edit(new { fix_table_grid = rowId });
        Assert.Contains("still do not match", excess.Succeeded.Single().Details);
    }

    [Fact]
    public void MergeRows_MovesContinuationContentAndKeepsAnnotationsAndNestedTables()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "A" }, new[] { "B" } } });
        var bId = Id(Rows(f.Read())[1].Descendants(W + "p").First());
        f.Apply(new { add_comment = bId, text = "Note on B" });
        f.Rewrite("word/document.xml", doc =>
            Rows(doc)[1].Element(W + "tc")!.Add(NestedTable("2A000002", "2A000003", "Nested"), P("2A000001", "Tail")));

        f.Apply(new { merge_rows = Id(Rows(f.Read())[0]), count = 2 });

        var doc = f.Read();
        var rows = Rows(doc);
        var restart = rows[0].Element(W + "tc")!;
        var continuation = rows[1].Element(W + "tc")!;
        Assert.Equal("restart", restart.Descendants(W + "vMerge").Single().Attribute(W + "val")?.Value);
        Assert.Equal("ABNestedTail", Text(restart));
        Assert.Single(restart.Elements(W + "tbl"));
        Assert.Single(restart.Descendants(W + "commentReference"));
        Assert.Single(restart.Descendants(W + "commentRangeStart"));
        Assert.Null(continuation.Element(W + "tcPr")!.Element(W + "vMerge")!.Attribute(W + "val"));
        Assert.Single(continuation.Elements(W + "p"));
        Assert.Equal("", Text(continuation));
        AssertCellsEndWithParagraph(doc);
        AssertUniqueParaIds(doc);
        Assert.Contains("Note on B", f.Read("word/comments.xml").ToString());
    }

    [Fact]
    public void MergeRows_UsesGridColumnsAndRejectsRowsWithoutThatColumn()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "A", "B", "C" }, new[] { "D", "E", "F" } } });
        var rowId = Id(Rows(f.Read())[0]);
        f.Apply(new { merge_cells = rowId, start = 0, count = 2 });
        f.Apply(new { merge_rows = rowId, column = 2, count = 2 });

        var rows = Rows(f.Read());
        var restart = rows[0].Elements(W + "tc").ElementAt(1);
        Assert.Equal("restart", restart.Descendants(W + "vMerge").Single().Attribute(W + "val")?.Value);
        Assert.Equal("CF", Text(restart));
        Assert.NotNull(rows[1].Elements(W + "tc").ElementAt(2).Descendants(W + "vMerge").SingleOrDefault());
        Assert.Empty(rows[1].Elements(W + "tc").Take(2).Descendants(W + "vMerge"));

        using var g = new Fixture();
        g.Apply(new { table = new[] { new[] { "A", "B" }, new[] { "C", "D" }, new[] { "E", "F" } } });
        g.Rewrite("word/document.xml", doc =>
        {
            var row = Rows(doc)[1];
            row.Elements(W + "tc").Last().Remove();
            row.AddFirst(new XElement(W + "trPr", new XElement(W + "gridAfter", new XAttribute(W + "val", 1))));
        });
        var before = File.ReadAllBytes(g.FilePath);
        var rejected = g.Edit(new { merge_rows = Id(Rows(g.Read())[0]), column = 1, count = 3 });
        Assert.False(rejected.Saved);
        Assert.Contains("no cell at grid column 1", rejected.Failed.Single().Error);
        Assert.Equal(before, File.ReadAllBytes(g.FilePath));
    }

    [Fact]
    public void DeleteRow_RestartWithExplicitContinue_MovesAllContentToNextRow()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "Top", "x" }, new[] { "", "y" }, new[] { "", "z" } } });
        f.Rewrite("word/document.xml", doc =>
        {
            var rows = Rows(doc);
            SetVMerge(rows[0], "restart");
            SetVMerge(rows[1], "continue");
            SetVMerge(rows[2], "continue");
            rows[0].Element(W + "tc")!.Add(NestedTable("2B000002", "2B000003", "Nested"), P("2B000001", "After nested"));
        });
        var topParagraphId = Id(Rows(f.Read())[0].Descendants(W + "p").First());

        f.Apply(new { delete_row = Id(Rows(f.Read())[0]) });

        var doc = f.Read();
        var remaining = Rows(doc);
        Assert.Equal(2, remaining.Count);
        var newRestart = remaining[0].Element(W + "tc")!;
        Assert.Equal("restart", newRestart.Descendants(W + "vMerge").First().Attribute(W + "val")?.Value);
        Assert.Equal("TopNestedAfter nested", Text(newRestart));
        Assert.Contains(newRestart.Elements(W + "p"), p => Id(p) == topParagraphId);
        Assert.Equal("continue", remaining[1].Element(W + "tc")!.Descendants(W + "vMerge").Single().Attribute(W + "val")?.Value);
        AssertCellsEndWithParagraph(doc);
        AssertUniqueParaIds(doc);
    }

    [Fact]
    public void DeleteRow_OnlyExplicitContinuation_RemovesMergeFromRestart()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "Top" }, new[] { "" } } });
        f.Rewrite("word/document.xml", doc =>
        {
            var rows = Rows(doc);
            SetVMerge(rows[0], "restart");
            SetVMerge(rows[1], "continue");
        });
        f.Apply(new { delete_row = Id(Rows(f.Read())[1]) });
        Assert.Empty(f.Read().Descendants(W + "vMerge"));
    }

    [Fact]
    public void AddRow_InsideVerticalMerge_ContinuesMergeAndMoveRowRejectsSplittingIt()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "A", "1" }, new[] { "", "2" }, new[] { "", "3" }, new[] { "Z", "9" } } });
        var rows = Rows(f.Read());
        f.Apply(new { merge_rows = Id(rows[0]), count = 3 });

        var before = File.ReadAllBytes(f.FilePath);
        Assert.False(f.Edit(new { add_row = Id(rows[0]), cells = new[] { "Hidden", "4" } }).Saved);
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));

        f.Apply(new { add_row = Id(rows[0]), cells = new[] { "", "4" } });
        var updated = Rows(f.Read());
        Assert.Equal(5, updated.Count);
        var inserted = updated[1].Elements(W + "tc").ToList();
        Assert.Null(inserted[0].Descendants(W + "vMerge").Single().Attribute(W + "val"));
        Assert.Empty(inserted[1].Descendants(W + "vMerge"));
        Assert.Equal("4", Text(inserted[1]));

        // Moving a merged row, or moving a row into the merged region, would break the chain
        Assert.False(f.Edit(new { move_row = Id(updated[1]), after = Id(updated[4]) }).Saved);
        Assert.False(f.Edit(new { move_row = Id(updated[4]), before = Id(updated[2]) }).Saved);
        f.Apply(new { move_row = Id(updated[4]), before = Id(updated[0]) });
        Assert.Equal("Z9", Text(Rows(f.Read())[0]));
    }

    [Fact]
    public void TableAddedAtEndOfHeader_IsFollowedByParagraph()
    {
        using var f = new Fixture();
        f.Apply(new { set_header = "default", content = "Header" });
        var headerParagraph = Id(f.Read("word/header1.xml").Descendants(W + "p").Single());
        f.Apply(new { table = new[] { new[] { "Cell" } }, after = headerParagraph });
        var root = f.Read("word/header1.xml").Root!;
        Assert.Equal(W + "p", root.Elements().Last().Name);
        Assert.Single(root.Elements(W + "tbl"));
    }

    #endregion

    #region Sections and headers

    [Fact]
    public void SectionBreakType_IsWrittenToTheFollowingSection()
    {
        using var f = new Fixture();
        f.Apply(new { add_section_break = f.FirstId, type = "continuous" });
        var sections = f.Read().Descendants(W + "sectPr").ToList();
        Assert.Equal(2, sections.Count);
        Assert.Null(sections[0].Element(W + "type")); // the first section still starts like the original
        Assert.Equal("continuous", sections[1].Element(W + "type")?.Attribute(W + "val")?.Value);
        AssertSchemaOrder(sections[1], OoxmlOrder.SectionProperties);
    }

    [Fact]
    public void SectionBreakType_InsideEarlierSection_UpdatesThatSectionsSuccessor()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Two" }, new { p = "Three" });
        var paragraphs = f.Read().Descendants(W + "p").ToList();
        f.Apply(new { add_section_break = Id(paragraphs[1]), type = "oddPage" });
        f.Apply(new { add_section_break = Id(paragraphs[0]), type = "continuous" });

        var types = f.Read().Descendants(W + "sectPr")
            .Select(s => s.Element(W + "type")?.Attribute(W + "val")?.Value).ToList();
        Assert.Equal(new string?[] { null, "continuous", "oddPage" }, types);
    }

    [Fact]
    public void SetHeader_SharedPartIsCopiedOnWriteAndRemoveDoesNotFallBackToInheritance()
    {
        using var f = new Fixture();
        f.Apply(new { set_header = "default", content = "Shared" });
        f.Apply(new { add_section_break = f.FirstId });
        var shared = HeaderIds(f);
        Assert.Equal(shared[0], shared[1]);

        f.Apply(new { set_header = "default", section = 2, content = "Second" });
        var ids = HeaderIds(f);
        Assert.NotEqual(ids[0], ids[1]);
        Assert.Equal("Shared", Text(HeaderPart(f, ids[0]!).Root!));
        Assert.Equal("Second", Text(HeaderPart(f, ids[1]!).Root!));

        // Section 2 would inherit section 1's header, so removal blanks it instead of dropping the reference
        f.Apply(new { remove_header = "default", section = 2 });
        ids = HeaderIds(f);
        Assert.NotNull(ids[1]);
        Assert.Equal("", Text(HeaderPart(f, ids[1]!).Root!));
        Assert.Single(HeaderPart(f, ids[1]!).Root!.Elements(W + "p"));
        Assert.Equal("Shared", Text(HeaderPart(f, ids[0]!).Root!));

        // Section 1 inherits nothing, so its reference is removed
        f.Apply(new { remove_header = "default", section = 1 });
        ids = HeaderIds(f);
        Assert.Null(ids[0]);
        Assert.NotNull(ids[1]);
    }

    [Fact]
    public void RemoveHeader_OnSectionThatOnlyInherits_PointsItAtEmptyHeader()
    {
        using var f = new Fixture();
        f.Apply(new { add_section_break = f.FirstId }, new { set_header = "default", section = 1, content = "First" });
        Assert.Null(HeaderIds(f)[1]);
        f.Apply(new { remove_header = "default", section = 2 });
        var ids = HeaderIds(f);
        Assert.NotNull(ids[1]);
        Assert.NotEqual(ids[0], ids[1]);
        Assert.Equal("First", Text(HeaderPart(f, ids[0]!).Root!));
        Assert.Equal("", Text(HeaderPart(f, ids[1]!).Root!));
    }

    [Fact]
    public void SectionAndHeaderProperties_AreWrittenInSchemaOrder()
    {
        using var f = new Fixture();
        f.Apply(new
        {
            edit_section = "document", margins = new { top = "1in" }, columns = 2,
            page_numbers = new { start = 1, format = "lowerRoman" }, line_numbers = new { count_by = 1 },
            page_borders = new { style = "single" }
        });
        f.Apply(new { set_header = "first", content = "First" }, new { set_footer = "even", content = "Even" });
        var sectPr = f.Read().Descendants(W + "sectPr").Single();
        AssertSchemaOrder(sectPr, OoxmlOrder.SectionProperties);
        Assert.NotNull(sectPr.Element(W + "titlePg"));
        var settings = f.Read("word/settings.xml").Root!;
        Assert.NotNull(settings.Element(W + "evenAndOddHeaders"));
        AssertSchemaOrder(settings, OoxmlOrder.Settings);

        var bad = f.Edit(new { edit_section = "document", page_numbers = new { format = "klingon" } });
        Assert.False(bad.Saved);
    }

    [Fact]
    public void HeaderContent_TablesGetGridAndEmptyContentKeepsAParagraph()
    {
        using var f = new Fixture();
        f.Apply(new
        {
            set_header = "default",
            content = new object[] { new { table = new[] { new[] { "a", "b" }, new[] { "c" } } } }
        });
        var header = f.Read("word/header1.xml").Root!;
        Assert.Equal(2, header.Descendants(W + "gridCol").Count());
        Assert.All(header.Descendants(W + "tr"), row => Assert.Equal(2, row.Elements(W + "tc").Count()));
        Assert.Equal(W + "p", header.Elements().Last().Name);

        f.Apply(new { set_footer = "default", content = Array.Empty<object>() });
        Assert.Single(f.Read("word/footer1.xml").Root!.Elements(W + "p"));
    }

    #endregion

    #region Ordering and parsing

    [Fact]
    public void TableProperties_AreWrittenInSchemaOrder()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "A", "B" }, new[] { "C", "D" } }, alignment = "center" });
        var rowIds = Rows(f.Read()).Select(Id).ToList();
        f.Apply(new { edit_cell = $"{rowIds[1]}[0]", shading = "#FF0000", valign = "center" },
            new { edit_cell = $"{rowIds[1]}[0]", width = "1in" },
            new { edit_table = rowIds[0], style = "Normal Table", width = "50%", indent = "0.25in" },
            new { merge_rows = rowIds[0], column = 1, count = 2 });
        f.Rewrite("word/document.xml", doc => Rows(doc)[1].AddFirst(new XElement(W + "tblPrEx",
            new XElement(W + "tblBorders"))));
        f.Apply(new { edit_row = rowIds[1], height = "0.5in", cant_split = true });

        var doc = f.Read();
        var tblPr = doc.Descendants(W + "tblPr").Single();
        AssertSchemaOrder(tblPr, OoxmlOrder.TableProperties);
        Assert.Equal("tblStyle", tblPr.Elements().First().Name.LocalName);
        foreach (var tcPr in doc.Descendants(W + "tcPr")) AssertSchemaOrder(tcPr, OoxmlOrder.CellProperties);
        var row = Rows(doc)[1];
        Assert.Equal(new[] { "tblPrEx", "trPr" }, row.Elements().Take(2).Select(e => e.Name.LocalName));
        AssertSchemaOrder(row.Element(W + "trPr")!, OoxmlOrder.RowProperties);
    }

    [Fact]
    public void SizeParsing_IsCultureInvariantAndRejectsInvalidValues()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            using var f = new Fixture();
            f.Apply(new { table = new[] { new[] { "A" }, new[] { "B" } }, width = "1.5in" });
            var rowId = Id(Rows(f.Read())[1]);
            f.Apply(new { edit_section = "document", margins = new { top = "1.5in", left = "2.5cm" } },
                new { edit_cell = $"{rowId}[0]", width = "50%", padding = "0.1in" },
                new { edit_row = rowId, height = "0.25in" });

            var doc = f.Read();
            var pgMar = doc.Descendants(W + "pgMar").Single();
            Assert.Equal("2160", pgMar.Attribute(W + "top")?.Value);
            Assert.Equal("1417", pgMar.Attribute(W + "left")?.Value);
            Assert.Equal("2160", doc.Descendants(W + "tblW").Single().Attribute(W + "w")?.Value);
            var tcW = Rows(doc)[1].Descendants(W + "tcW").Single();
            Assert.Equal(("2500", "pct"), (tcW.Attribute(W + "w")?.Value, tcW.Attribute(W + "type")?.Value));
            Assert.Equal("144", Rows(doc)[1].Descendants(W + "tcMar").Elements().First().Attribute(W + "w")?.Value);
            Assert.Equal("360", doc.Descendants(W + "trHeight").Single().Attribute(W + "val")?.Value);

            var before = File.ReadAllBytes(f.FilePath);
            foreach (var command in new object[]
            {
                new { edit_cell = $"{rowId}[0]", width = "abc" },
                new { edit_cell = $"{rowId}[0]", width = "150%" },
                new { edit_row = rowId, height = "tall" },
                new { edit_section = "document", margins = new { top = "1,5in" } },
                new { edit_grid_column = rowId, grid_column = 0, grid_width = "wide" }
            })
            {
                var result = f.Edit(command);
                Assert.False(result.Saved);
                Assert.Equal("INVALID_COMMAND", result.Failed.Single().ErrorCode);
            }
            Assert.Equal(before, File.ReadAllBytes(f.FilePath));
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    [Fact]
    public void EditSection_SetsHeaderFooterAndGutterMargins()
    {
        using var f = new Fixture();
        f.Apply(new { edit_section = "document", margins = new { top = "1in" } });
        f.Apply(new { edit_section = "document", margins = new { header = "0.25in", footer = "0.3in", gutter = "0.1in" } });

        var pgMar = f.Read().Descendants(W + "pgMar").Single();
        Assert.Equal("360", pgMar.Attribute(W + "header")?.Value);
        Assert.Equal("432", pgMar.Attribute(W + "footer")?.Value);
        Assert.Equal("144", pgMar.Attribute(W + "gutter")?.Value);
        Assert.Equal("1440", pgMar.Attribute(W + "top")?.Value);
    }

    [Fact]
    public void EditSection_AppliesEveryDocumentedPageOption()
    {
        using var f = new Fixture();
        f.Apply(new
        {
            edit_section = "document",
            page_numbers = new { start = 3, format = "lowerRoman" },
            line_numbers = new { count_by = 2, start = 1, restart = "newPage", distance = "0.25in" },
            page_borders = new
            {
                style = "double", color = "#FF0000", width = "1pt", offset = "12pt",
                sides = new { top = new { style = "single", color = "#00FF00", width = "2pt", offset = "6pt" } }
            }
        });

        var sectPr = f.Read().Descendants(W + "sectPr").Single();
        Assert.Equal("3", sectPr.Element(W + "pgNumType")?.Attribute(W + "start")?.Value);
        Assert.Equal("lowerRoman", sectPr.Element(W + "pgNumType")?.Attribute(W + "fmt")?.Value);
        var lnNumType = sectPr.Element(W + "lnNumType")!;
        Assert.Equal(("2", "1", "newPage", "360"), (lnNumType.Attribute(W + "countBy")?.Value, lnNumType.Attribute(W + "start")?.Value,
            lnNumType.Attribute(W + "restart")?.Value, lnNumType.Attribute(W + "distance")?.Value));
        var borders = sectPr.Element(W + "pgBorders")!;
        var top = borders.Element(W + "top")!;
        Assert.Equal(("single", "00FF00", "16", "6"), (top.Attribute(W + "val")?.Value, top.Attribute(W + "color")?.Value,
            top.Attribute(W + "sz")?.Value, top.Attribute(W + "space")?.Value));
        var left = borders.Element(W + "left")!;
        Assert.Equal(("double", "FF0000", "8", "12"), (left.Attribute(W + "val")?.Value, left.Attribute(W + "color")?.Value,
            left.Attribute(W + "sz")?.Value, left.Attribute(W + "space")?.Value));

        f.Apply(new { edit_section = "document", page_numbers = false, line_numbers = false, page_borders = false });
        sectPr = f.Read().Descendants(W + "sectPr").Single();
        Assert.Null(sectPr.Element(W + "pgNumType"));
        Assert.Null(sectPr.Element(W + "lnNumType"));
        Assert.Null(sectPr.Element(W + "pgBorders"));
    }

    [Theory]
    [InlineData("margins", "5")]
    [InlineData("page_numbers", """{"fmt":"decimal"}""")]
    [InlineData("page_numbers", """{"Start":1}""")]
    [InlineData("page_numbers", "5")]
    [InlineData("line_numbers", """{"countBy":2}""")]
    [InlineData("line_numbers", "true")]
    [InlineData("page_borders", """{"colour":"#FF0000"}""")]
    [InlineData("page_borders", """{"sides":{"inside":{"style":"single"}}}""")]
    [InlineData("page_borders", """{"sides":{"top":{"colour":"#FF0000"}}}""")]
    [InlineData("page_borders", """{"sides":{"top":false}}""")]
    [InlineData("page_borders", """{"sides":"top"}""")]
    [InlineData("page_borders", """{"style":"fancy"}""")]
    [InlineData("page_borders", """{"style":5}""")]
    [InlineData("page_borders", """{"style":null}""")]
    [InlineData("page_borders", """{"color":"red"}""")]
    [InlineData("page_borders", """{"color":"#FFF"}""")]
    [InlineData("page_borders", """{"color":"#GGGGGG"}""")]
    [InlineData("page_borders", """{"color":5}""")]
    [InlineData("page_borders", """{"sides":{"top":{"style":"fancy"}}}""")]
    [InlineData("page_borders", """{"sides":{"left":{"color":"red"}}}""")]
    public void EditSection_RejectsPageOptionsItCannotApply(string option, string json)
    {
        using var f = new Fixture();
        var before = File.ReadAllBytes(f.FilePath);
        var command = new Dictionary<string, object>
        {
            ["edit_section"] = "document",
            [option] = JsonSerializer.Deserialize<JsonElement>(json)
        };

        foreach (var result in new[] { f.Edit(command), f.DryRun(command) })
        {
            Assert.False(result.Saved);
            Assert.Equal("INVALID_COMMAND", result.Failed.Single().ErrorCode);
        }
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
    }

    [Theory]
    [InlineData("DOUBLE", "double", "00ff00", "00FF00")]
    [InlineData("thinthicksmallgap", "thinThickSmallGap", "#abcdef", "ABCDEF")]
    [InlineData("none", "none", "AUTO", "auto")]
    public void EditSection_WritesPageBorderValuesInWordSpelling(string style, string expectedStyle, string color, string expectedColor)
    {
        using var f = new Fixture();
        f.Apply(new
        {
            edit_section = "document",
            page_borders = new { style, color, sides = new { top = new { style, color } } }
        });

        var borders = f.Read().Descendants(W + "pgBorders").Single();
        Assert.All(borders.Elements(), border =>
        {
            Assert.Equal(expectedStyle, border.Attribute(W + "val")?.Value);
            Assert.Equal(expectedColor, border.Attribute(W + "color")?.Value);
        });
    }

    [Theory]
    [InlineData("""{"color":"red"}""")]
    [InlineData("""{"sides":{"right":{"style":"fancy"}}}""")]
    public void EditSection_InvalidPageBordersKeepExistingBorders(string json)
    {
        using var f = new Fixture();
        f.Apply(new { edit_section = "document", page_borders = new { style = "double" } });
        var before = File.ReadAllBytes(f.FilePath);

        var result = f.Edit(new Dictionary<string, object>
        {
            ["edit_section"] = "document",
            ["page_borders"] = JsonSerializer.Deserialize<JsonElement>(json)
        });

        Assert.False(result.Saved);
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
        Assert.Equal(4, f.Read().Descendants(W + "pgBorders").Single().Elements().Count());
    }

    [Theory]
    [InlineData("""{"bottom":"fancy"}""")]
    [InlineData("""{"bottom":5}""")]
    [InlineData("""{"bottom":false}""")]
    [InlineData("""{"left":{"style":"fancy"}}""")]
    [InlineData("""{"left":{"color":"red"}}""")]
    [InlineData("""{"left":{"color":"#FFF"}}""")]
    [InlineData("""{"left":{"color":5}}""")]
    [InlineData("""{"left":{"style":"none","color":"red"}}""")]
    public void Borders_RejectParagraphAndStyleValuesWordCannotStore(string json)
    {
        using var f = new Fixture();
        var before = File.ReadAllBytes(f.FilePath);
        var borders = JsonSerializer.Deserialize<JsonElement>(json);

        foreach (var (key, target) in new[] { ("edit", f.FirstId), ("edit_style", "Normal") })
        {
            var result = f.Edit(new Dictionary<string, object> { [key] = target, ["borders"] = borders });
            Assert.False(result.Saved);
            Assert.Equal("INVALID_COMMAND", result.Failed.Single().ErrorCode);
        }
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
    }

    [Theory]
    [InlineData("DOUBLE", "double", "00ff00", "00FF00")]
    [InlineData("thinthicksmallgap", "thinThickSmallGap", "#abcdef", "ABCDEF")]
    [InlineData("single", "single", "AUTO", "auto")]
    public void Borders_WriteParagraphAndStyleValuesInWordSpelling(string style, string expectedStyle, string color, string expectedColor)
    {
        using var f = new Fixture();
        var borders = new { top = style, left = new { style, color }, right = "NONE" };
        f.Apply(new { edit = f.FirstId, borders }, new { edit_style = "Normal", borders });

        var normal = f.Read("word/styles.xml").Descendants(W + "style").Single(s => s.Attribute(W + "styleId")?.Value == "Normal");
        foreach (var pBdr in new[] { f.Read().Descendants(W + "pBdr").Single(), normal.Descendants(W + "pBdr").Single() })
        {
            Assert.Equal(expectedStyle, pBdr.Element(W + "top")?.Attribute(W + "val")?.Value);
            Assert.Equal("auto", pBdr.Element(W + "top")?.Attribute(W + "color")?.Value);
            Assert.Equal(expectedStyle, pBdr.Element(W + "left")?.Attribute(W + "val")?.Value);
            Assert.Equal(expectedColor, pBdr.Element(W + "left")?.Attribute(W + "color")?.Value);
            Assert.Null(pBdr.Element(W + "right"));
        }
    }

    [Fact]
    public void EditCell_AppliesDocumentedBorderObjects()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "A", "B" }, new[] { "C", "D" } } });
        var rowId = Id(Rows(f.Read())[1]);

        f.Apply(new { edit_cell = $"{rowId}[0]", borders = new { top = "DOUBLE", left = "none" } },
            new { edit_cell = $"{rowId}[1]", borders = new { style = "dashed", color = "#ff0000", width = "2pt" } });

        var cells = Rows(f.Read())[1].Elements(W + "tc").ToList();
        var perSide = cells[0].Descendants(W + "tcBorders").Single();
        Assert.Equal("double", perSide.Element(W + "top")?.Attribute(W + "val")?.Value);
        Assert.Equal("none", perSide.Element(W + "left")?.Attribute(W + "val")?.Value);
        Assert.Null(perSide.Element(W + "bottom"));
        var common = cells[1].Descendants(W + "tcBorders").Single();
        Assert.Equal(4, common.Elements().Count());
        Assert.All(common.Elements(), border =>
        {
            Assert.Equal("dashed", border.Attribute(W + "val")?.Value);
            Assert.Equal("FF0000", border.Attribute(W + "color")?.Value);
            Assert.Equal("16", border.Attribute(W + "sz")?.Value);
        });
    }

    [Theory]
    [InlineData("\"fancy\"")]
    [InlineData("5")]
    [InlineData("false")]
    [InlineData("""{"top":"fancy"}""")]
    [InlineData("""{"top":5}""")]
    [InlineData("""{"top":{"style":"double"}}""")]
    [InlineData("""{"inside":"single"}""")]
    [InlineData("""{"top":"single","color":"#FF0000"}""")]
    [InlineData("""{"style":"fancy"}""")]
    [InlineData("""{"style":5}""")]
    [InlineData("""{"color":"red"}""")]
    [InlineData("""{"color":5}""")]
    [InlineData("""{"colour":"#FF0000"}""")]
    [InlineData("""{"width":"wide"}""")]
    public void EditCell_RejectsBordersItCannotApply(string json)
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "A" }, new[] { "B" } } });
        var rowId = Id(Rows(f.Read())[1]);
        f.Apply(new { edit_cell = $"{rowId}[0]", borders = "double" });
        var before = File.ReadAllBytes(f.FilePath);

        var result = f.Edit(new Dictionary<string, object>
        {
            ["edit_cell"] = $"{rowId}[0]",
            ["borders"] = JsonSerializer.Deserialize<JsonElement>(json)
        });

        Assert.False(result.Saved);
        Assert.Equal("INVALID_COMMAND", result.Failed.Single().ErrorCode);
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
    }

    [Fact]
    public void TableBorders_ValidateStyleAndWriteWordSpelling()
    {
        using var f = new Fixture();
        f.Apply(new { table = new[] { new[] { "A" }, new[] { "B" } }, borders = "DOUBLE" });
        Assert.All(f.Read().Descendants(W + "tblBorders").Single().Elements(),
            border => Assert.Equal("double", border.Attribute(W + "val")?.Value));

        var rowId = Id(Rows(f.Read())[1]);
        f.Apply(new { edit_table = rowId, borders = "NONE" }, new { edit_cell = $"{rowId}[0]", borders = "Thick" });
        var doc = f.Read();
        Assert.All(doc.Descendants(W + "tblBorders").Single().Elements(),
            border => Assert.Equal("none", border.Attribute(W + "val")?.Value));
        Assert.All(doc.Descendants(W + "tcBorders").Single().Elements(),
            border => Assert.Equal("thick", border.Attribute(W + "val")?.Value));

        var before = File.ReadAllBytes(f.FilePath);
        foreach (var command in new object[]
        {
            new { table = new[] { new[] { "A" } }, borders = "fancy" },
            new { edit_table = rowId, borders = "fancy" },
            new { edit_cell = $"{rowId}[0]", borders = "fancy" }
        })
        {
            var result = f.Edit(command);
            Assert.False(result.Saved);
            Assert.Equal("INVALID_COMMAND", result.Failed.Single().ErrorCode);
        }
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
    }

    [Theory]
    [InlineData("""{"bottomm":"single"}""")]
    [InlineData("""{"left":{"colour":"#FF0000"}}""")]
    [InlineData("""{"left":{"offset":"1pt"}}""")]
    public void Borders_RejectUnknownParagraphAndStyleKeys(string json)
    {
        using var f = new Fixture();
        var before = File.ReadAllBytes(f.FilePath);
        var borders = JsonSerializer.Deserialize<JsonElement>(json);

        foreach (var (key, target) in new[] { ("edit", f.FirstId), ("edit_style", "Normal") })
        {
            var result = f.Edit(new Dictionary<string, object> { [key] = target, ["borders"] = borders });
            Assert.False(result.Saved);
            Assert.Equal("INVALID_COMMAND", result.Failed.Single().ErrorCode);
        }
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
    }

    [Theory]
    [InlineData("bullet")]
    [InlineData("numbered")]
    public void ContinueFrom_CopiesStyleOfNamedItem(string kind)
    {
        using var f = new Fixture();
        f.Apply(new Dictionary<string, object> { [kind] = new[] { "One" } });
        f.Rewrite("word/document.xml", doc => doc.Descendants(W + "numPr").Single().Parent!
            .AddFirst(new XElement(W + "pStyle", new XAttribute(W + "val", "ListParagraph"))));
        var id = Id(f.Read().Descendants(W + "numPr").Single().Ancestors(W + "p").Single())!;

        f.Apply(new Dictionary<string, object> { [kind] = new[] { "Two", "Three" }, ["add_after"] = id, ["continue_from"] = id });

        var items = f.Read().Descendants(W + "numPr").ToList();
        Assert.Equal(3, items.Count);
        Assert.All(items, numPr => Assert.Equal("ListParagraph",
            numPr.Parent!.Element(W + "pStyle")?.Attribute(W + "val")?.Value));
        Assert.Single(items.Select(numPr => numPr.Element(W + "numId")?.Attribute(W + "val")?.Value).Distinct());
    }

    [Fact]
    public void ContinueFrom_PrevCopiesStyleAndExplicitStyleWins()
    {
        using var f = new Fixture();
        f.Apply(new { bullet = new[] { "One" }, style = "Normal" },
            new { bullet = new[] { "Two" }, continue_from = "PREV" });
        f.Rewrite("word/document.xml", doc => doc.Descendants(W + "numPr").Last().Parent!
            .Element(W + "pStyle")!.SetAttributeValue(W + "val", "ListParagraph"));
        var id = Id(f.Read().Descendants(W + "numPr").Last().Ancestors(W + "p").Single())!;

        f.Apply(new { bullet = new[] { "Three" }, add_after = id, continue_from = id, style = "Normal" });

        var styles = f.Read().Descendants(W + "numPr")
            .Select(numPr => numPr.Parent!.Element(W + "pStyle")?.Attribute(W + "val")?.Value).ToList();
        Assert.Equal(["Normal", "ListParagraph", "Normal"], styles);
    }

    [Theory]
    [InlineData("""{"position":"start"}""")]
    [InlineData("""{"position":"start","floating":false}""")]
    [InlineData("""{"position":{"x":"1in","y":"0in"}}""")]
    [InlineData("""{"wrap":"tight"}""")]
    [InlineData("""{"position":"start","floating":true}""")]
    [InlineData("""{"position":5,"floating":true}""")]
    [InlineData("""{"position":{"left":"1in"},"floating":true}""")]
    [InlineData("""{"position":{"x":"wide"},"floating":true}""")]
    public void AddImage_RejectsPlacementItCannotApply(string json)
    {
        using var f = new Fixture();
        var before = File.ReadAllBytes(f.FilePath);
        var command = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!
            .ToDictionary(option => option.Key, option => (object)option.Value);
        command["add_image"] = f.FirstId;
        command["file"] = f.ImagePath;

        foreach (var result in new[] { f.Edit(command), f.DryRun(command) })
        {
            Assert.False(result.Saved);
            Assert.Equal("INVALID_COMMAND", result.Failed.Single().ErrorCode);
        }
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
    }

    [Fact]
    public void AddImage_AppliesPositionOnFloatingImages()
    {
        using var f = new Fixture();
        f.Apply(new { add_image = f.FirstId, file = f.ImagePath, floating = true, wrap = "tight", position = new { x = "1in", y = "96px" } });

        var anchor = f.Read().Descendants(Wp + "anchor").Single();
        Assert.Equal("914400", anchor.Element(Wp + "positionH")?.Element(Wp + "posOffset")?.Value);
        Assert.Equal("914400", anchor.Element(Wp + "positionV")?.Element(Wp + "posOffset")?.Value);
    }

    [Fact]
    public void DeleteImage_ReportsThePictureNotTheParagraph()
    {
        using var f = new Fixture();
        var id = f.FirstId;
        f.Apply(new { add_image = id, file = f.ImagePath });

        var result = f.Edit(new { delete_image = id });

        Assert.True(result.Saved);
        Assert.Contains($"deleted [picture in {id}]", result.ToMarkdown());
        Assert.Contains(f.Read().Descendants(W + "p"), p => Id(p) == id);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Table_HeaderOptionControlsRepeatingFirstRow(bool? header, bool expected)
    {
        using var f = new Fixture();
        var command = new Dictionary<string, object> { ["table"] = new[] { new[] { "A" }, new[] { "B" } } };
        if (header.HasValue) command["header"] = header.Value;

        f.Apply(command);

        var rows = Rows(f.Read());
        Assert.Equal(expected, rows[0].Descendants(W + "tblHeader").Any());
        Assert.Empty(rows[1].Descendants(W + "tblHeader"));
    }

    [Fact]
    public void EditSection_OverwritesExistingHeaderDistance()
    {
        using var f = new Fixture();
        f.Apply(new { edit_section = "document", margins = new { top = "1in" } });
        f.Rewrite("word/document.xml", doc =>
            doc.Descendants(W + "pgMar").Single().SetAttributeValue(W + "header", "1584"));

        f.Apply(new { edit_section = "document", margins = new { header = "0.5in" } });
        Assert.Equal("720", f.Read().Descendants(W + "pgMar").Single().Attribute(W + "header")?.Value);

        f.Apply(new { edit_section = "document", margins = new { header = 360 } });
        Assert.Equal("360", f.Read().Descendants(W + "pgMar").Single().Attribute(W + "header")?.Value);
    }

    [Theory]
    [InlineData("headerDistance", "0.25in")]
    [InlineData("header_distance", "0.25in")]
    [InlineData("Header", "0.25in")]
    [InlineData("header", "-0.25in")]
    [InlineData("header", 0.5)]
    [InlineData("footer", "0.5")]
    public void EditSection_RejectsMarginsItCannotApply(string key, object value)
    {
        using var f = new Fixture();
        var before = File.ReadAllBytes(f.FilePath);

        var command = new Dictionary<string, object>
        {
            ["edit_section"] = "document",
            ["margins"] = new Dictionary<string, object> { [key] = value }
        };

        foreach (var result in new[] { f.Edit(command), f.DryRun(command) })
        {
            Assert.False(result.Saved);
            Assert.Equal("INVALID_COMMAND", result.Failed.Single().ErrorCode);
        }
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
    }

    #endregion

    #region Annotations, images, and fields

    [Fact]
    public void AddComment_RangeEndStaysOutOfTextBoxesAndCommentsCannotNest()
    {
        using var f = new Fixture();
        f.Rewrite("word/document.xml", doc => doc.Descendants(W + "p").First().Add(
            new XElement(W + "r", new XElement(W + "t", "Body")),
            new XElement(W + "r", TextBoxDrawing("2D000001", "Box"))));
        f.Apply(new { add_comment = f.FirstId, text = "Comment" });

        var doc = f.Read();
        var paragraph = doc.Descendants(W + "p").First();
        foreach (var name in new[] { "commentRangeStart", "commentRangeEnd", "commentReference" })
        {
            var marker = doc.Descendants(W + name).Single();
            Assert.Empty(marker.Ancestors(W + "txbxContent"));
            Assert.Equal(paragraph, marker.Ancestors(W + "p").First());
        }

        var commentParagraph = Id(f.Read("word/comments.xml").Descendants(W + "p").Single());
        var nested = f.Edit(new { add_comment = commentParagraph, text = "Nested" });
        Assert.False(nested.Saved);
        Assert.Contains("inside another comment", nested.Failed.Single().Error);
    }

    [Fact]
    public void DeleteImage_RemovesOnlyPicturesAndRequiresSelectorWhenAmbiguous()
    {
        using var f = new Fixture();
        f.Apply(new { add_image = f.FirstId, file = f.ImagePath });
        f.Rewrite("word/document.xml", doc => doc.Descendants(W + "p").First().Add(new XElement(W + "r", ShapeDrawing())));
        f.Apply(new { delete_image = f.FirstId });
        var doc = f.Read();
        Assert.Empty(doc.Descendants(Namespaces.Pic + "pic"));
        Assert.Single(doc.Descendants(W + "drawing")); // the shape survives
        Assert.DoesNotContain("media/", f.Read("word/_rels/document.xml.rels").ToString());

        f.Apply(new { add_image = f.FirstId, file = f.ImagePath, alt = "one" },
            new { add_image = f.FirstId, file = f.ImagePath, alt = "two" });
        var ambiguous = f.Edit(new { delete_image = f.FirstId });
        Assert.False(ambiguous.Saved);
        Assert.Contains("index", ambiguous.Failed.Single().Error);
        f.Apply(new { delete_image = f.FirstId, index = 1 });
        var remaining = f.Read().Descendants(Namespaces.Wp + "docPr").Select(d => d.Attribute("descr")?.Value).ToList();
        Assert.Contains("one", remaining);
        Assert.DoesNotContain("two", remaining);
    }

    [Theory]
    [InlineData("BehindText", "1")]
    [InlineData("behind", "1")]
    [InlineData("Square", "0")]
    public void AddImage_WrapIsCaseInsensitive(string wrap, string behindDoc)
    {
        using var f = new Fixture();
        f.Apply(new { add_image = f.FirstId, file = f.ImagePath, floating = true, wrap });
        Assert.Equal(behindDoc, f.Read().Descendants(Namespaces.Wp + "anchor").Single().Attribute("behindDoc")?.Value);
    }

    [Fact]
    public void AddImage_RejectsUnknownWrap()
    {
        using var f = new Fixture();
        var result = f.Edit(new { add_image = f.FirstId, file = f.ImagePath, floating = true, wrap = "sideways" });
        Assert.Equal("INVALID_COMMAND", result.Failed.Single().ErrorCode);
    }

    [Theory]
    [InlineData(@"\\server\share\image.png")]
    [InlineData("//server/share/image.png")]
    [InlineData(@"\\?\C:\image.png")]
    [InlineData(@"\\.\C:\image.png")]
    [InlineData("file://server/share/image.png")]
    [InlineData("http://example.com/image.png")]
    public void AddImage_RejectsNetworkAndDeviceFilePaths(string file)
    {
        using var f = new Fixture();
        var before = File.ReadAllBytes(f.FilePath);
        var result = f.Edit(new { add_image = f.FirstId, file });
        Assert.False(result.Saved);
        Assert.Equal("INVALID_COMMAND", result.Failed.Single().ErrorCode);
        // Rejected up front, never probed as "file not found" (which would already contact the host)
        Assert.Matches("not allowed|Unsupported", result.Failed.Single().Error);
        Assert.Equal(before, File.ReadAllBytes(f.FilePath));
    }

    [Fact]
    public void AddImage_RejectsOversizedFiles()
    {
        using var f = new Fixture();
        var large = Path.Combine(Path.GetDirectoryName(f.ImagePath)!, "large.png");
        using (var stream = File.Create(large)) stream.SetLength(ImageCommands.MaxImageBytes + 1);
        var result = f.Edit(new { add_image = f.FirstId, file = large });
        Assert.Contains("too large", result.Failed.Single().Error);
    }

    [Theory]
    [InlineData("http://127.0.0.1/image.png")]
    [InlineData("http://localhost/image.png")]
    [InlineData("http://[::1]/image.png")]
    [InlineData("http://[::ffff:127.0.0.1]/image.png")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://10.1.2.3/image.png")]
    [InlineData("http://192.168.1.10/image.png")]
    [InlineData("http://[fd00:ec2::254]/image.png")]
    [InlineData("ftp://example.com/image.png")]
    [InlineData("file:///C:/image.png")]
    public void AddImage_RejectsUrlsToNonPublicHostsAndOtherSchemes(string url)
    {
        using var f = new Fixture();
        var result = f.Edit(new { add_image = f.FirstId, url });
        Assert.False(result.Saved);
        Assert.Equal("INVALID_COMMAND", result.Failed.Single().ErrorCode);
        // Rejected before any connection attempt
        Assert.Matches("local, private, or reserved|Unsupported image URL", result.Failed.Single().Error);
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("2606:4700:4700::1111", true)]
    [InlineData("100.64.0.1", false)]
    [InlineData("172.20.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("::", false)]
    [InlineData("2002:0a00:0001::1", false)]
    [InlineData("64:ff9b::7f00:1", false)]
    public void PublicAddressCheck_CoversReservedRanges(string address, bool expected) =>
        Assert.Equal(expected, ImageCommands.IsPublicAddress(System.Net.IPAddress.Parse(address)));

    [Theory]
    [InlineData("DDEAUTO c:\\\\windows\\\\system32\\\\cmd.exe \"/k calc\"")]
    [InlineData("DDE Excel \"Sheet1\" \"R1C1\"")]
    [InlineData("INCLUDETEXT \"\\\\\\\\server\\\\share\\\\a.docx\"")]
    [InlineData("INCLUDEPICTURE \"http://example.com/x.png\" \\d")]
    [InlineData("LINK Excel.Sheet.8 \"report.xls\" \"Sheet1\" \\a")]
    [InlineData("IMPORT \"picture.png\"")]
    [InlineData("QUOTE { INCLUDETEXT \"a.docx\" }")]
    [InlineData("HYPERLINK \"file://server/share/a.docx\"")]
    [InlineData("HYPERLINK \"\\\\\\\\server\\\\share\\\\a.docx\"")]
    [InlineData("QUOTE \"http://example.com\"")]
    public void AddField_RejectsExternalContentFields(string fieldCode)
    {
        using var f = new Fixture();
        var result = f.Edit(new { add_field = f.FirstId, field_code = fieldCode });
        Assert.False(result.Saved);
        Assert.Equal("INVALID_COMMAND", result.Failed.Single().ErrorCode);
    }

    [Theory]
    [InlineData("PAGE")]
    [InlineData("NUMPAGES \\* MERGEFORMAT")]
    [InlineData("DATE \\@ \"dd/MM/yyyy\"")]
    [InlineData("REF Bookmark1 \\h")]
    [InlineData("SEQ Figure \\* ARABIC")]
    [InlineData("TOC \\o \"1-3\" \\h \\z \\u")]
    [InlineData("HYPERLINK \"https://example.com/page\"")]
    [InlineData("HYPERLINK \\l \"Bookmark1\"")]
    [InlineData("= 4/2")]
    public void AddField_AllowsOrdinaryFields(string fieldCode)
    {
        using var f = new Fixture();
        f.Apply(new { add_bookmark = f.FirstId, bookmark_name = "Bookmark1" }, new { add_field = f.FirstId, field_code = fieldCode });
        Assert.Contains(fieldCode, f.Read().Descendants(W + "instrText").Single().Value);
    }

    [Fact]
    public void AddToc_LastWithoutSectionPropertiesAppendsAndRegistersForPrev()
    {
        using var f = new Fixture();
        f.Apply(new { p = "Intro" });
        f.Rewrite("word/document.xml", doc => doc.Descendants(W + "sectPr").Remove());
        f.Apply(new { add_toc = "last", toc_title = "Contents" }, new { p = "After TOC", after = "PREV" });
        var texts = f.Read().Root!.Element(W + "body")!.Elements(W + "p").Select(Text).ToList();
        Assert.Equal("Intro", texts[1]);
        Assert.Equal("Contents", texts[2]);
        Assert.StartsWith("Update this field", texts[3]);
        Assert.Equal("After TOC", texts[4]);
    }

    [Fact]
    public void EditHyperlink_PreservesSpaces()
    {
        using var f = new Fixture();
        f.Apply(new { add_hyperlink = f.FirstId, url = "https://example.com", text = "Link" });
        f.Rewrite("word/document.xml", doc => doc.Descendants(W + "hyperlink").Descendants(W + "t").Single()
            .Attribute(XNamespace.Xml + "space")?.Remove());
        f.Apply(new { edit_hyperlink = f.FirstId, text = " spaced " });
        var t = f.Read().Descendants(W + "hyperlink").Descendants(W + "t").Single();
        Assert.Equal("preserve", t.Attribute(XNamespace.Xml + "space")?.Value);
    }

    #endregion

    #region Helpers

    private static string Id(XElement element) => element.Attribute(W14 + "paraId")!.Value;

    private static string Text(XElement element) => string.Concat(element.Descendants(W + "t").Select(t => t.Value));

    private static List<XElement> Rows(XDocument doc) => doc.Descendants(W + "tbl").First().Elements(W + "tr").ToList();

    private static XElement P(string id, string text) =>
        new(W + "p", new XAttribute(W14 + "paraId", id), new XElement(W + "r", new XElement(W + "t", text)));

    private static XElement NestedTable(string rowId, string paragraphId, string text) =>
        new(W + "tbl",
            new XElement(W + "tblPr"),
            new XElement(W + "tblGrid", new XElement(W + "gridCol", new XAttribute(W + "w", 1000))),
            new XElement(W + "tr", new XAttribute(W14 + "paraId", rowId),
                new XElement(W + "tc", P(paragraphId, text))));

    private static void SetVMerge(XElement row, string val)
    {
        var cell = row.Element(W + "tc")!;
        var tcPr = cell.Element(W + "tcPr")!;
        tcPr.Add(new XElement(W + "vMerge", new XAttribute(W + "val", val)));
    }

    private static XElement TextBoxDrawing(string paragraphId, string text) =>
        new(W + "drawing",
            new XElement(Namespaces.Wp + "inline",
                new XElement(Namespaces.Wp + "extent", new XAttribute("cx", 914400), new XAttribute("cy", 457200)),
                new XElement(Namespaces.Wp + "docPr", new XAttribute("id", 901), new XAttribute("name", "Text Box")),
                new XElement(Namespaces.A + "graphic",
                    new XElement(Namespaces.A + "graphicData",
                        new XAttribute("uri", "http://schemas.microsoft.com/office/word/2010/wordprocessingShape"),
                        new XElement(Namespaces.Wps + "wsp",
                            new XElement(Namespaces.Wps + "txbx",
                                new XElement(W + "txbxContent", P(paragraphId, text))),
                            new XElement(Namespaces.Wps + "bodyPr"))))));

    private static XElement ShapeDrawing() =>
        new(W + "drawing",
            new XElement(Namespaces.Wp + "inline",
                new XElement(Namespaces.Wp + "extent", new XAttribute("cx", 914400), new XAttribute("cy", 457200)),
                new XElement(Namespaces.Wp + "docPr", new XAttribute("id", 902), new XAttribute("name", "Shape")),
                new XElement(Namespaces.A + "graphic",
                    new XElement(Namespaces.A + "graphicData",
                        new XAttribute("uri", "http://schemas.microsoft.com/office/word/2010/wordprocessingShape"),
                        new XElement(Namespaces.Wps + "wsp",
                            new XElement(Namespaces.Wps + "spPr"),
                            new XElement(Namespaces.Wps + "bodyPr"))))));

    private static void AssertCellsEndWithParagraph(XDocument doc) =>
        Assert.All(doc.Descendants(W + "tc"), cell => Assert.Equal(W + "p", cell.Elements().Last().Name));

    private static void AssertUniqueParaIds(XDocument doc)
    {
        var ids = doc.Descendants().Select(e => e.Attribute(W14 + "paraId")?.Value).Where(id => id != null).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    private static void AssertSchemaOrder(XElement parent, IReadOnlyList<string> order)
    {
        var positions = parent.Elements().Select(e => OoxmlOrder.IndexOf(e.Name, order)).Where(i => i >= 0).ToList();
        Assert.Equal(positions.OrderBy(i => i), positions);
    }

    /// <summary>Default header r:id of each section, in section order (null when the section has none).</summary>
    private static List<string?> HeaderIds(Fixture f) =>
        f.Read().Descendants(W + "sectPr")
            .Select(s => s.Elements(W + "headerReference")
                .FirstOrDefault(r => r.Attribute(W + "type")?.Value == "default")?.Attribute(R + "id")?.Value)
            .ToList();

    private static XDocument HeaderPart(Fixture f, string rId)
    {
        var target = f.Read("word/_rels/document.xml.rels").Root!.Elements(Rel + "Relationship")
            .Single(r => r.Attribute("Id")?.Value == rId).Attribute("Target")!.Value;
        return f.Read("word/" + target.TrimStart('/').Replace("word/", ""));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "docupatch-tables-" + Guid.NewGuid().ToString("N"));
        private readonly ServiceProvider services = Program.BuildDirectServices();
        public string FilePath { get; }
        public string ImagePath { get; }
        public string FirstId => Read().Descendants(W + "p").First().Attribute(W14 + "paraId")!.Value;
        public Fixture()
        {
            Directory.CreateDirectory(directory);
            FilePath = Path.Combine(directory, "test.docx");
            ImagePath = Path.Combine(directory, "pixel.png");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "blank.docx"), FilePath);
            File.WriteAllBytes(ImagePath, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j3ioAAAAASUVORK5CYII="));
        }
        public EditResult Edit(params object[] commands) => services.GetRequiredService<EditTool>()
            .EditWithResult(FilePath, JsonSerializer.SerializeToElement(commands));
        public EditResult DryRun(params object[] commands) => services.GetRequiredService<EditTool>()
            .EditWithResult(FilePath, JsonSerializer.SerializeToElement(commands), dryRun: true);
        public void Apply(params object[] commands)
        {
            var result = Edit(commands);
            Assert.True(result.Saved, result.ToMarkdown());
        }
        public XDocument Read(string part = "word/document.xml")
        {
            using var archive = ZipFile.OpenRead(FilePath);
            using var stream = archive.GetEntry(part)!.Open();
            return XDocument.Load(stream);
        }
        public void Rewrite(string part, Action<XDocument> change)
        {
            var doc = Read(part); change(doc);
            using var archive = ZipFile.Open(FilePath, ZipArchiveMode.Update);
            archive.GetEntry(part)!.Delete();
            using var stream = archive.CreateEntry(part).Open();
            doc.Save(stream, SaveOptions.DisableFormatting);
        }
        public void Dispose() { services.Dispose(); Directory.Delete(directory, true); }
    }

    #endregion
}
