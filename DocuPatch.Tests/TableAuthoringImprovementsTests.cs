using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

/// <summary>
/// Fixes for problems an agent hit building form-style documents: locked files, formatting new tables like
/// existing ones, scoped style changes, bulk cell properties, table-focused explore output, checkbox
/// content controls, and page breaks after tables.
/// </summary>
public class TableAuthoringImprovementsTests
{
    private static readonly XNamespace W = EditFixture.W;
    private static readonly XNamespace W14 = EditFixture.W14;

    private static DirectResponse Run(string tool, object parameters)
    {
        using var services = Program.BuildDirectServices();
        return services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(new { tool, @params = parameters }));
    }

    private static string Text(DirectResponse response) => (response.ErrorInfo?.Message ?? "") + "\n" + response.Result;

    private static XElement Table(EditFixture fixture, int index = 0) =>
        fixture.Read("word/document.xml").Descendants(W + "tbl").ElementAt(index);

    private static List<XElement> Rows(XElement table) => table.Elements(W + "tr").ToList();

    private static List<XElement> Cells(XElement row) => row.Elements(W + "tc").ToList();

    private static string? Style(XElement cell) =>
        cell.Element(W + "p")?.Element(W + "pPr")?.Element(W + "pStyle")?.Attribute(W + "val")?.Value;

    private static string? CellProperty(XElement cell, string name, string attribute = "val") =>
        cell.Element(W + "tcPr")?.Element(W + name)?.Attribute(W + attribute)?.Value;

    private static List<string> CellParagraphIds(XElement table) =>
        table.Descendants(W + "tc").Select(c => c.Element(W + "p")!.Attribute(W14 + "paraId")!.Value).ToList();

    private static void CreateTableStyles(EditFixture fixture) =>
        fixture.Edit(new { create_style = "TableText", based_on = "Normal" },
            new { create_style = "TableHeader", based_on = "TableText", bold = true });

    // ---------------------------------------------------------------- 1. FILE_LOCKED

    [Fact]
    public void LockedFile_EditAndExploreReportFileLockedNamingWord()
    {
        using var fixture = new EditFixture();
        var lockFile = Path.Combine(Path.GetDirectoryName(fixture.Path)!, "~$ixture.docx");
        File.WriteAllText(lockFile, "owner");
        var before = File.ReadAllBytes(fixture.Path);

        using (new FileStream(fixture.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var edit = Run("edit", new { source = fixture.Path, commands = new object[] { new { p = "x" } } });
            Assert.False(edit.Ok);
            var editText = Text(edit);
            Assert.Contains("[FILE_LOCKED]", editText);
            Assert.Contains("open in Microsoft Word (lock file ~$ixture.docx found)", editText);
            Assert.Contains("Close it in Microsoft Word, then retry.", editText);
            Assert.Contains("Nothing was changed.", editText);
            Assert.DoesNotContain("INTERNAL_ERROR", editText);

            var explore = Run("explore", new { source = fixture.Path });
            Assert.False(explore.Ok);
            var exploreText = Text(explore);
            Assert.Contains("[FILE_LOCKED]", exploreText);
            Assert.Contains("Microsoft Word", exploreText);
            Assert.DoesNotContain("unexpected", exploreText, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(before, File.ReadAllBytes(fixture.Path));
    }

    [Fact]
    public void LockedFile_WithoutWordLockFileNamesAnotherProgram()
    {
        using var fixture = new EditFixture();
        using var _ = new FileStream(fixture.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var text = Text(Run("explore", new { source = fixture.Path }));
        Assert.Contains("[FILE_LOCKED] The document is open in another program", text);
        Assert.Contains("Close it in the program that has it open, then retry", text);
    }

    [Fact]
    public void LockedFile_WhenSavingAfterACachedLoadReportsFileLocked()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "First" });  // the fixture's runner now caches the document
        var before = File.ReadAllBytes(fixture.Path);
        using (new FileStream(fixture.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var result = fixture.TryEdit(new { p = "Second" });
            Assert.False(result.Ok);
            Assert.Contains("[FILE_LOCKED]", Text(result));
        }
        Assert.Equal(before, File.ReadAllBytes(fixture.Path));
    }

    [Fact]
    public void FileLockedException_IgnoresOtherIoErrors()
    {
        Assert.Null(Exceptions.FileLockedException.From(new IOException("disk full", unchecked((int)0x80070070)), "a.docx"));
        Assert.Null(Exceptions.FileLockedException.From(new FileNotFoundException("missing"), "a.docx"));
        Assert.NotNull(Exceptions.FileLockedException.From(new IOException("x", unchecked((int)0x80070020)), "a.docx"));
    }

    // ---------------------------------------------------------------- 7b. edit accepts refresh

    [Fact]
    public void Edit_AcceptsRefresh()
    {
        using var fixture = new EditFixture();
        var result = Run("edit", new { source = fixture.Path, refresh = true, commands = new object[] { new { p = "Fresh" } } });
        Assert.True(result.Ok, Text(result));
        Assert.Equal("Fresh", fixture.Paragraph("Fresh").Value);
    }

    // ---------------------------------------------------------------- 2. table formatting options

    [Fact]
    public void Table_FormattingOptionsApplyToEveryRowAndCell()
    {
        using var fixture = new EditFixture();
        CreateTableStyles(fixture);
        fixture.Edit(new
        {
            table = new[] { new[] { "Item", "Qty" }, new[] { "Widget", "3" }, new[] { "Gadget", "5" } },
            header_style = "TableHeader", cell_style = "TableText", header_shading = "#D9E2F3",
            valign = "center", row_height = "0.3in", column_widths = new[] { "4in", "2in" }
        });

        var table = Table(fixture);
        Assert.Equal(new[] { "5760", "2880" }, table.Element(W + "tblGrid")!.Elements(W + "gridCol").Select(c => c.Attribute(W + "w")!.Value));
        Assert.Equal("8640", table.Element(W + "tblPr")!.Element(W + "tblW")!.Attribute(W + "w")!.Value);
        var rows = Rows(table);
        foreach (var row in rows)
        {
            var height = row.Element(W + "trPr")!.Element(W + "trHeight")!;
            Assert.Equal("432", height.Attribute(W + "val")!.Value);
            Assert.Equal("atLeast", height.Attribute(W + "hRule")!.Value);
            Assert.All(Cells(row), cell => Assert.Equal("center", CellProperty(cell, "vAlign")));
            Assert.Equal(new[] { "5760", "2880" }, Cells(row).Select(c => CellProperty(c, "tcW", "w")));
        }
        Assert.All(Cells(rows[0]), cell => Assert.Equal("TableHeader", Style(cell)));
        Assert.All(Cells(rows[0]), cell => Assert.Equal("D9E2F3", CellProperty(cell, "shd", "fill")));
        Assert.All(rows.Skip(1).SelectMany(Cells), cell => Assert.Equal("TableText", Style(cell)));
        Assert.All(rows.Skip(1).SelectMany(Cells), cell => Assert.Null(CellProperty(cell, "shd", "fill")));
    }

    [Fact]
    public void Table_WithoutNewOptionsIsUnchanged()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "A", "B" }, new[] { "C", "D" } } });
        var table = Table(fixture);
        Assert.All(table.Descendants(W + "tc"), cell =>
        {
            Assert.Null(Style(cell));
            Assert.Equal("auto", CellProperty(cell, "tcW", "type"));
            Assert.Null(CellProperty(cell, "vAlign"));
        });
        Assert.Null(table.Descendants(W + "trHeight").FirstOrDefault());
    }

    [Theory]
    [InlineData("{\"table\":[[\"A\",\"B\"]],\"column_widths\":[\"1in\"]}", "column_widths gives 1 width(s), but the table has 2 column(s)")]
    [InlineData("{\"table\":[[\"A\"]],\"column_widths\":[\"1in\"],\"width\":\"100%\"}", "width")]
    [InlineData("{\"table\":[[\"A\"]],\"cell_style\":\"NoSuchStyle\"}", "NoSuchStyle")]
    [InlineData("{\"table\":[[\"A\"]],\"height_rule\":\"exact\"}", "height_rule needs row_height")]
    [InlineData("{\"table\":[[\"A\"]],\"header_shading\":\"blue\"}", "Invalid shading color")]
    public void Table_InvalidFormattingOptionsAreRejected(string command, string expected)
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Keep" });
        fixture.EditFails(expected, JsonDocument.Parse(command).RootElement);
    }

    [Fact]
    public void Table_LikeCopiesTheLookOfAnExistingTable()
    {
        using var fixture = new EditFixture();
        CreateTableStyles(fixture);
        fixture.Edit(new
        {
            table = new[] { new[] { "H1", "H2" }, new[] { "a", "b" }, new[] { "c", "d" } },
            header_style = "TableHeader", cell_style = "TableText", header_shading = "#1F4E79",
            valign = "center", row_height = "0.25in", borders = "double", column_widths = new[] { "3in", "3in" }
        });
        var sourceRows = fixture.RowIds();
        fixture.Edit(new { edit_cell = $"{sourceRows[1]}[0]", padding = "0.08in" });

        var lastParagraph = fixture.Paragraph("d").Attribute(W14 + "paraId")!.Value;
        fixture.Edit(new { p = "Between" });
        var result = fixture.Edit(new
        {
            table = new[] { new[] { "X", "Y", "Z" }, new[] { "1", "2", "3" }, new[] { "4", "5", "6" } },
            like = lastParagraph
        });
        Assert.Contains($"formatted like table {sourceRows[0]}", result);

        var table = Table(fixture, 1);
        var tblPr = table.Element(W + "tblPr")!;
        Assert.Equal("double", tblPr.Element(W + "tblBorders")!.Element(W + "top")!.Attribute(W + "val")!.Value);
        var rows = Rows(table);
        Assert.NotNull(rows[0].Element(W + "trPr")!.Element(W + "tblHeader"));
        Assert.All(rows.Skip(1), row => Assert.Null(row.Element(W + "trPr")!.Element(W + "tblHeader")));
        Assert.All(rows, row => Assert.Equal("360", row.Element(W + "trPr")!.Element(W + "trHeight")!.Attribute(W + "val")!.Value));
        Assert.All(Cells(rows[0]), cell =>
        {
            Assert.Equal("TableHeader", Style(cell));
            Assert.Equal("1F4E79", CellProperty(cell, "shd", "fill"));
        });
        Assert.All(rows.Skip(1).SelectMany(Cells), cell =>
        {
            Assert.Equal("TableText", Style(cell));
            Assert.Null(CellProperty(cell, "shd", "fill"));
            Assert.Equal("center", CellProperty(cell, "vAlign"));
        });
        // Body rows copy the source's first body row cell by cell; extra columns copy its last cell.
        Assert.NotNull(Cells(rows[1])[0].Element(W + "tcPr")!.Element(W + "tcMar"));
        // Widths are the new table's own: three even columns, not the source's two 3in columns.
        Assert.Equal(3, table.Element(W + "tblGrid")!.Elements(W + "gridCol").Count());
        Assert.All(table.Descendants(W + "tc"), cell => Assert.Equal("auto", CellProperty(cell, "tcW", "type")));
        // The source table is untouched (protected-element checks passed).
        Assert.Equal(sourceRows, fixture.RowIds());
    }

    [Fact]
    public void Table_LikeLetsExplicitOptionsWin()
    {
        using var fixture = new EditFixture();
        CreateTableStyles(fixture);
        fixture.Edit(new { table = new[] { new[] { "H" }, new[] { "a" } }, header_style = "TableHeader", cell_style = "TableText" });
        var source = fixture.RowIds()[0];
        fixture.Edit(new { p = "Between" },
            new { table = new[] { new[] { "X" }, new[] { "1" } }, like = source, header = false, cell_style = "Normal" });

        var rows = Rows(Table(fixture, 1));
        Assert.Null(rows[0].Element(W + "trPr")?.Element(W + "tblHeader"));
        Assert.All(rows.SelectMany(Cells), cell => Assert.Equal("Normal", Style(cell)));
    }

    [Fact]
    public void Table_LikeRejectsAnElementOutsideATable()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Body" });
        fixture.EditFails("not in a table", new { table = new[] { new[] { "A" } }, like = fixture.ParagraphId("Body") });
    }

    // ---------------------------------------------------------------- 3. scoped change_style, bulk convert

    [Fact]
    public void ChangeStyle_InTableChangesOnlyThatTable()
    {
        using var fixture = new EditFixture();
        CreateTableStyles(fixture);
        fixture.Edit(new { p = "Body text" },
            new { table = new[] { new[] { "A", "B" }, new[] { "C", "D" } } },
            new { p = "More body" },
            new { table = new[] { new[] { "Other" } } });
        var firstRow = fixture.RowIds()[1];

        var result = fixture.Edit(new { change_style = "Normal", to = "TableText", in_table = firstRow });
        Assert.Contains("Changed 4 paragraph(s) from 'Normal' to 'TableText' in 1 table", result);

        Assert.All(Table(fixture).Descendants(W + "tc"), cell => Assert.Equal("TableText", Style(cell)));
        Assert.Null(Style(Table(fixture, 1).Descendants(W + "tc").Single()));
        Assert.Null(fixture.Paragraph("Body text").Element(W + "pPr")?.Element(W + "pStyle"));
        Assert.Null(fixture.Paragraph("More body").Element(W + "pPr")?.Element(W + "pStyle"));
    }

    [Fact]
    public void ChangeStyle_InTableAcceptsSeveralTablesAndRejectsNonTableIds()
    {
        using var fixture = new EditFixture();
        CreateTableStyles(fixture);
        fixture.Edit(new { table = new[] { new[] { "A" } } }, new { p = "Body" }, new { table = new[] { new[] { "B" } } });
        var tables = fixture.Read("word/document.xml").Descendants(W + "tbl")
            .Select(t => t.Element(W + "tr")!.Attribute(W14 + "paraId")!.Value).ToArray();

        fixture.EditFails("not in a table",
            new { change_style = "Normal", to = "TableText", in_table = new[] { tables[0], fixture.ParagraphId("Body") } });
        fixture.Edit(new { change_style = "Normal", to = "TableText", in_table = tables });
        Assert.All(fixture.Read("word/document.xml").Descendants(W + "tc"), cell => Assert.Equal("TableText", Style(cell)));
        Assert.Null(fixture.Paragraph("Body").Element(W + "pPr")?.Element(W + "pStyle"));
    }

    [Fact]
    public void Convert_AcceptsAListOfParagraphIds()
    {
        using var fixture = new EditFixture();
        CreateTableStyles(fixture);
        fixture.Edit(new { table = new[] { new[] { "H1", "H2" }, new[] { "a", "b" } } }, new { p = "Body" });
        var ids = CellParagraphIds(Table(fixture));

        var result = fixture.Edit(new { convert = new[] { ids[0], ids[1] }, to = "TableHeader" });
        Assert.Contains("Converted 2 of 2 paragraph(s) to 'TableHeader'", result);
        var cells = Table(fixture).Descendants(W + "tc").ToList();
        Assert.Equal(new string?[] { "TableHeader", "TableHeader", null, null }, cells.Select(Style));
        Assert.Null(fixture.Paragraph("Body").Element(W + "pPr")?.Element(W + "pStyle"));
    }

    [Fact]
    public void Convert_ListWithABadIdChangesNothing()
    {
        using var fixture = new EditFixture();
        CreateTableStyles(fixture);
        fixture.Edit(new { p = "One" }, new { p = "Two" });
        fixture.EditFails("not found", new { convert = new[] { fixture.ParagraphId("One"), "0BADBAD0" }, to = "TableText" });
        fixture.EditFails("at least one ID", new { convert = Array.Empty<string>(), to = "TableText" });
    }

    // ---------------------------------------------------------------- 4. bulk cell properties

    [Fact]
    public void EditRow_SetsValignAndShadingOnEveryCell()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "A", "B", "C" }, new[] { "1", "2", "3" } } });
        var rows = fixture.RowIds();
        var result = fixture.Edit(new { edit_row = rows[0], valign = "bottom", shading = "#EEEEEE" });
        Assert.Contains("set vertical alignment and shading on its 3 cell(s)", result);

        var tableRows = Rows(Table(fixture));
        Assert.All(Cells(tableRows[0]), cell =>
        {
            Assert.Equal("bottom", CellProperty(cell, "vAlign"));
            Assert.Equal("EEEEEE", CellProperty(cell, "shd", "fill"));
        });
        Assert.All(Cells(tableRows[1]), cell => Assert.Null(CellProperty(cell, "vAlign")));
    }

    [Fact]
    public void EditTable_SetsValignAndRowHeightEverywhere()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "A", "B" }, new[] { "1", "2" }, new[] { "3", "4" } } });
        var cellParagraph = CellParagraphIds(Table(fixture))[3];
        var result = fixture.Edit(new { edit_table = cellParagraph, valign = "center", row_height = "0.4in", height_rule = "exact" });
        Assert.Contains("set vertical alignment and row height on all 3 row(s)", result);

        foreach (var row in Rows(Table(fixture)))
        {
            Assert.Equal("576", row.Element(W + "trPr")!.Element(W + "trHeight")!.Attribute(W + "val")!.Value);
            Assert.Equal("exact", row.Element(W + "trPr")!.Element(W + "trHeight")!.Attribute(W + "hRule")!.Value);
            Assert.All(Cells(row), cell => Assert.Equal("center", CellProperty(cell, "vAlign")));
        }
    }

    [Fact]
    public void EditTable_WithoutNewOptionsKeepsItsResult()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "A" } } });
        Assert.Contains("Updated table properties", fixture.Edit(new { edit_table = fixture.RowIds()[0], alignment = "center" }));
        fixture.EditFails("height_rule needs row_height", new { edit_table = fixture.RowIds()[0], height_rule = "exact" });
    }

    // ---------------------------------------------------------------- 5. explore output for tables

    private static string ExploreText(EditFixture fixture, object parameters)
    {
        var response = Run("explore", parameters);
        Assert.True(response.Ok, Text(response));
        return response.Result!;
    }

    [Fact]
    public void SectionView_RowsOfOneTableShowTheTableOnceWithParagraphIds()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "H1", "H2" }, new[] { "a", "b" }, new[] { "c", "d" } } });
        var rows = fixture.RowIds();
        var ids = CellParagraphIds(Table(fixture));

        var output = ExploreText(fixture, new { source = fixture.Path, view = "section", targets = new[] { rows[1], rows[2] } });
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(output, "## Section:"));
        Assert.Contains($"## Section: {rows[1]}, {rows[2]} TableRow (2 rows of one table)", output);
        Assert.Contains($"Cells of row 1 [{rows[1]}]:", output);
        Assert.Contains($"Cells of row 2 [{rows[2]}]:", output);
        Assert.Contains($"[0] {ids[2]} \"a\"", output);
        Assert.Contains($"[1] {ids[5]} \"d\"", output);
        Assert.DoesNotContain($"Cells of row 0", output);
    }

    [Fact]
    public void TablesView_RowsRangeMatchTargetsAndCompact()
    {
        using var fixture = new EditFixture();
        var data = new[] { new[] { "Item", "Answer" } }
            .Concat(Enumerable.Range(1, 20).Select(i => new[] { $"Check {i}", i % 5 == 0 ? "Fire extinguisher" : "" })).ToArray();
        fixture.Edit(new { table = data });
        var rows = fixture.RowIds();
        var ids = CellParagraphIds(Table(fixture));

        var compact = ExploreText(fixture, new { source = fixture.Path, view = "tables", target = rows[0], rows = "3-4", compact = true });
        Assert.Contains("— 2 of 21 rows, rows 3-4", compact);
        Assert.Contains($"Row 3 [{rows[3]}]: [0] {ids[6]} \"Check 3\" | [1] {ids[7]} \"(empty)\"", compact);
        Assert.Contains($"Row 4 [{rows[4]}]:", compact);
        Assert.DoesNotContain("Row 5 [", compact);
        Assert.DoesNotContain("### Properties", compact);

        var matched = ExploreText(fixture, new { source = fixture.Path, view = "tables", match = "extinguisher" });
        Assert.Contains("— 4 of 21 rows, containing \"extinguisher\"", matched);
        Assert.Contains($"**Row 5** `[{rows[5]}]`", matched);
        Assert.Contains($"[{ids[11]}] Fire extinguisher", matched);
        Assert.DoesNotContain("**Row 4**", matched);

        var targeted = ExploreText(fixture, new { source = fixture.Path, view = "tables", targets = new[] { rows[7], ids[19] }, compact = true });
        Assert.Contains($"Row 7 [{rows[7]}]", targeted);
        Assert.Contains($"Row 9 [{rows[9]}]", targeted);
        Assert.Equal(2, targeted.Split('\n').Count(line => line.StartsWith("Row ")));
    }

    [Fact]
    public void TablesView_WithoutFiltersIsUnchangedAndRowsNeedsTarget()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "A" }, new[] { "B" } } });
        Assert.Contains("## Tables Overview", ExploreText(fixture, new { source = fixture.Path, view = "tables" }));
        var response = Run("explore", new { source = fixture.Path, view = "tables", rows = "1-2" });
        Assert.False(response.Ok);
        Assert.Contains("'rows' needs 'target'", Text(response));
        var bad = Run("explore", new { source = fixture.Path, view = "tables", target = fixture.RowIds()[0], rows = "5-2" });
        Assert.Contains("Invalid rows '5-2'", Text(bad));
    }

    // ---------------------------------------------------------------- 6. checkbox content controls

    private static List<XElement> Checkboxes(XElement scope) =>
        scope.Descendants(W + "sdt").Where(sdt => sdt.Element(W + "sdtPr")?.Element(W14 + "checkbox") != null).ToList();

    [Fact]
    public void AddCheckbox_AddsClickableCheckboxesWithLabels()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Agree?" });
        fixture.Edit(new { add_checkbox = fixture.ParagraphId("Agree?"), labels = new[] { "Yes", "No", "N/A" } });

        var paragraph = fixture.Read("word/document.xml").Descendants(W + "p")
            .Single(p => p.Value.StartsWith("Agree?"));
        Assert.Equal("Agree? ☐ Yes   ☐ No   ☐ N/A", paragraph.Value);
        var boxes = Checkboxes(paragraph);
        Assert.Equal(3, boxes.Count);
        foreach (var box in boxes)
        {
            var checkbox = box.Element(W + "sdtPr")!.Element(W14 + "checkbox")!;
            Assert.Equal("0", checkbox.Element(W14 + "checked")!.Attribute(W14 + "val")!.Value);
            Assert.Equal("2612", checkbox.Element(W14 + "checkedState")!.Attribute(W14 + "val")!.Value);
            Assert.Equal("2610", checkbox.Element(W14 + "uncheckedState")!.Attribute(W14 + "val")!.Value);
            Assert.NotNull(box.Element(W + "sdtPr")!.Element(W + "id"));
        }
        Assert.Equal(3, boxes.Select(b => b.Element(W + "sdtPr")!.Element(W + "id")!.Attribute(W + "val")!.Value).Distinct().Count());
        Assert.Contains("☐ Yes", fixture.Explore());
    }

    [Fact]
    public void AddCheckbox_FillsAnswerCellsByCellReference()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "Question", "Answer" }, new[] { "Q1", "" }, new[] { "Q2", "" } } });
        var rows = fixture.RowIds();
        var result = fixture.Edit(new { add_checkbox = new[] { $"{rows[1]}[1]", $"{rows[2]}[1]" }, labels = new[] { "Yes", "No" } });
        Assert.Contains("Added 2 checkboxes to each of 2 paragraphs", result);

        var tableRows = Rows(Table(fixture));
        Assert.Empty(Checkboxes(tableRows[0]));
        Assert.Equal("☐ Yes   ☐ No", Cells(tableRows[1])[1].Value);
        Assert.Equal(2, Checkboxes(Cells(tableRows[2])[1]).Count);
    }

    [Fact]
    public void AddCheckbox_CheckedAndRejections()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Done" }, new { table = new[] { new[] { "A" } } });
        var id = fixture.ParagraphId("Done");
        fixture.Edit(new { add_checkbox = id, @checked = true, at = "start" });
        var paragraph = fixture.Read("word/document.xml").Descendants(W + "p").First(p => p.Value.Contains("Done"));
        Assert.Equal("☒ Done", paragraph.Value);
        Assert.Equal("1", Checkboxes(paragraph).Single().Descendants(W14 + "checked").Single().Attribute(W14 + "val")!.Value);

        fixture.EditFails("not a paragraph", new { add_checkbox = fixture.RowIds()[0] });
        fixture.EditFails("out of range", new { add_checkbox = $"{fixture.RowIds()[0]}[4]" });
        fixture.EditFails("labels already gives each checkbox its label", new { add_checkbox = id, label = "x", labels = new[] { "y" } });
        fixture.EditFails("names paragraph", new { add_checkbox = new[] { id, id } });
    }

    // ---------------------------------------------------------------- 7a. page break after a table

    [Fact]
    public void AddPageBreak_WarnsWhenTheBreakParagraphFollowsATable()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "A" } } }, new { h1 = "Next" }, new { p = "Plain" });
        var next = fixture.ParagraphId("Next");

        var result = fixture.Edit(new { add_page_break = next, position = "before" });
        Assert.Contains("warning: the break is in an otherwise empty paragraph directly after a table", result);
        Assert.Contains($"{{\"edit\": \"{next}\", \"page_break_before\": true}}", result);

        var plain = fixture.Edit(new { add_page_break = fixture.ParagraphId("Plain") });
        Assert.DoesNotContain("warning", plain);
    }

    // ---------------------------------------------------------------- follow-up: cell margins, spacing, twips

    private static XElement? CellMargins(XElement cell) => cell.Element(W + "tcPr")?.Element(W + "tcMar");

    private static string? TableMargin(XElement table, string side) =>
        table.Element(W + "tblPr")?.Element(W + "tblCellMar")?.Element(W + side)?.Attribute(W + "w")?.Value;

    [Fact]
    public void Sizes_AcceptATwipsUnit()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "A", "B" } } });
        var row = fixture.RowIds()[0];

        fixture.Edit(new { edit_cell = $"{row}[0]", padding = "108twips" });
        Assert.All(CellMargins(Cells(Rows(Table(fixture))[0])[0])!.Elements(),
            side => Assert.Equal("108", side.Attribute(W + "w")!.Value));

        fixture.Edit(new { edit_cell = $"{row}[1]", padding = new { left = "72twips", right = "0.1in" } });
        var margins = CellMargins(Cells(Rows(Table(fixture))[0])[1])!;
        Assert.Equal("72", margins.Element(W + "left")!.Attribute(W + "w")!.Value);
        Assert.Equal("144", margins.Element(W + "right")!.Attribute(W + "w")!.Value);

        fixture.EditFails("twips are whole numbers", new { edit_cell = $"{row}[0]", padding = "10.5twips" });
        Assert.Equal(1440, WordUnits.ParseTwips("1440 TWIPS", "size"));
    }

    [Fact]
    public void EditCell_PaddingTableRemovesTheCellsOwnMargins()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "A", "B" } } });
        var row = fixture.RowIds()[0];
        fixture.Edit(new { edit_cell = $"{row}[0]", padding = "0.1in" });
        Assert.NotNull(CellMargins(Cells(Rows(Table(fixture))[0])[0]));

        var result = fixture.Edit(new { edit_cell = $"{row}[0]", padding = "table" });
        Assert.Contains("removed its own cell margins, so it uses the table's", result);
        Assert.Null(CellMargins(Cells(Rows(Table(fixture))[0])[0]));

        Assert.Contains("already uses the table's cell margins", fixture.Edit(new { edit_cell = $"{row}[1]", padding = "table" }));

        var nullPadding = fixture.TryEdit(new Dictionary<string, object?> { ["edit_cell"] = $"{row}[0]", ["padding"] = null });
        Assert.False(nullPadding.Ok);
        Assert.Contains("\"padding\": \"table\"", Text(nullPadding));
    }

    [Fact]
    public void EditTable_PaddingSetsDefaultCellMarginsAndMergesSides()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "A", "B" }, new[] { "1", "2" } } });
        var row = fixture.RowIds()[0];

        var uniform = fixture.Edit(new { edit_table = row, padding = "0.05in" });
        Assert.Contains("default cell margins now top 0.05in, left 0.05in, bottom 0.05in, right 0.05in", uniform);
        Assert.Equal("72", TableMargin(Table(fixture), "top"));

        var sides = fixture.Edit(new { edit_table = row, padding = new { left = "108twips", right = 108 } });
        Assert.Contains("top 0.05in, left 0.075in, bottom 0.05in, right 0.075in", sides);
        var cellMar = Table(fixture).Element(W + "tblPr")!.Element(W + "tblCellMar")!;
        Assert.Equal(["top", "left", "bottom", "right"], cellMar.Elements().Select(e => e.Name.LocalName));
        Assert.Equal("108", TableMargin(Table(fixture), "right"));

        fixture.EditFails("padding \"table\" applies to edit_cell", new { edit_table = row, padding = "table" });
        fixture.EditFails("Unknown padding side 'middle'", new { edit_table = row, padding = new { middle = "0.1in" } });
    }

    [Fact]
    public void EditTable_ClearCellPaddingMakesEveryCellFollowTheTable()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { table = new[] { new[] { "A", "B" }, new[] { "1", "2" } } });
        var rows = fixture.RowIds();
        fixture.Edit(new { edit_cell = $"{rows[0]}[1]", padding = "0.2in" },
            new { edit_cell = $"{rows[1]}[0]", padding = "0.2in" });

        var noted = fixture.Edit(new { edit_table = rows[0], padding = "0.1in" });
        Assert.Contains("2 cell(s) keep margins of their own", noted);
        Assert.Contains("clear_cell_padding", noted);

        var cleared = fixture.Edit(new { edit_table = rows[1], clear_cell_padding = true });
        Assert.Contains("removed the own margins of 2 cell(s), so every cell uses the table's", cleared);
        Assert.All(Table(fixture).Descendants(W + "tc"), cell => Assert.Null(CellMargins(cell)));
        Assert.Equal("144", TableMargin(Table(fixture), "left"));

        Assert.Contains("no cell had margins of its own", fixture.Edit(new { edit_table = rows[0], clear_cell_padding = true }));
    }

    [Fact]
    public void StylesView_ResolvesInheritedSpacingAttributeByAttribute()
    {
        using var fixture = new EditFixture();
        fixture.Rewrite("word/styles.xml", styles =>
        {
            XElement Style(string id, string? basedOn, XElement spacing) => new(W + "style",
                new XAttribute(W + "type", "paragraph"), new XAttribute(W + "styleId", id),
                new XElement(W + "name", new XAttribute(W + "val", id)),
                basedOn != null ? new XElement(W + "basedOn", new XAttribute(W + "val", basedOn)) : null,
                new XElement(W + "pPr", spacing));
            styles.Root!.Element(W + "docDefaults")?.Remove();
            styles.Root!.AddFirst(new XElement(W + "docDefaults", new XElement(W + "pPrDefault", new XElement(W + "pPr",
                new XElement(W + "spacing", new XAttribute(W + "after", "160"), new XAttribute(W + "line", "276"), new XAttribute(W + "lineRule", "auto"))))));
            styles.Root!.Add(
                Style("SpacedBase", null, new XElement(W + "spacing", new XAttribute(W + "before", "120"), new XAttribute(W + "after", "120"))),
                Style("TightLine", "SpacedBase", new XElement(W + "spacing", new XAttribute(W + "line", "240"), new XAttribute(W + "lineRule", "auto"))));
        });

        var view = ExploreText(fixture, new { source = fixture.Path, view = "styles", target = "TightLine" });
        Assert.Contains("- **Spacing:** line:1.0 *(before/after inherited: see Effective Formatting)*", view);
        Assert.Contains("- **Spacing:** before:6pt *(from `SpacedBase`)*, after:6pt *(from `SpacedBase`)*, line:1.0", view);

        // The base sets before and after itself; only its line spacing comes from the document defaults.
        var baseView = ExploreText(fixture, new { source = fixture.Path, view = "styles", target = "SpacedBase" });
        Assert.Contains("- **Spacing:** before:6pt, after:6pt *(line inherited: see Effective Formatting)*", baseView);
        Assert.Contains("- **Spacing:** before:6pt, after:6pt, line:1.1 *(from document defaults)*", baseView);
    }

    [Fact]
    public void Help_DescribesTheNewOptions()
    {
        var help = new Tools.HelpTool(Microsoft.Extensions.Logging.Abstractions.NullLogger<Tools.HelpTool>.Instance);
        Assert.Contains("page_break_before", help.GetHelp("add_page_break"));
        Assert.Contains("`like`", help.GetHelp("table"));
        Assert.Contains("in_table", help.GetHelp("change_style"));
        Assert.Contains("w14:checkbox", help.GetHelp("add_checkbox"));
        Assert.Contains("FILE_LOCKED", help.GetHelp("edit_tool"));
        Assert.Contains("compact", help.GetHelp("explore"));
        Assert.Contains("clear_cell_padding", help.GetHelp("edit_table"));
        Assert.Contains("\"table\"", help.GetHelp("edit_cell"));
    }
}
