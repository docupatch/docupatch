using System.Xml.Linq;
using DocuPatch.Engine;

namespace DocuPatch.Tests;

/// <summary>Regression tests for the second text/fields/formatting/import review.</summary>
public class TextReviewRound2Tests
{
    private static readonly XNamespace W = EditFixture.W;
    private static readonly XNamespace W14 = EditFixture.W14;
    private static readonly XNamespace M = Namespaces.M;

    private static XElement P(string id, params object[] content) =>
        new(W + "p", new XAttribute(W14 + "paraId", id), new XAttribute(W14 + "textId", "77777777"), content);

    private static XElement R(string text, params object[] properties) =>
        new(W + "r", properties.Length > 0 ? new XElement(W + "rPr", properties) : null,
            new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), text));

    private static XElement Fld(string type) =>
        new(W + "r", new XElement(W + "fldChar", new XAttribute(W + "fldCharType", type)));

    private static XElement Instr(string text) =>
        new(W + "r", new XElement(W + "instrText", new XAttribute(XNamespace.Xml + "space", "preserve"), text));

    /// <summary>Replaces the body content (before the final sectPr) with the given blocks.</summary>
    private static void SetBody(EditFixture f, params XElement[] blocks) =>
        f.Rewrite("word/document.xml", doc =>
        {
            var body = doc.Root!.Element(W + "body")!;
            body.Elements().Where(e => e.Name != W + "sectPr").Remove();
            body.AddFirst(blocks);
        });

    private static List<string> FieldChars(EditFixture f) =>
        f.Read("word/document.xml").Descendants(W + "fldChar").Select(c => c.Attribute(W + "fldCharType")!.Value).ToList();

    #region 1. Fields spanning paragraphs

    private static EditFixture TocFixture()
    {
        var f = new EditFixture();
        SetBody(f,
            P("10000001", Fld("begin"), Instr(" TOC \\o \"1-3\" \\h \\z \\u "), Fld("separate"), R("Entry one")),
            P("10000002", R("Entry two")),
            P("10000003", R("Entry three"), Fld("end")),
            P("10000004", R("After")));
        return f;
    }

    [Theory]
    [InlineData("10000001")]
    [InlineData("10000003")]
    public void DeletingPartOfASpanningFieldIsRejected(string id)
    {
        using var f = TocFixture();
        f.EditFails("spans several paragraphs", new { delete = id });
    }

    [Fact]
    public void MovingPartOfASpanningFieldIsRejected()
    {
        using var f = TocFixture();
        f.EditFails("spans several paragraphs", new { move = "10000001", after = "10000004" });
    }

    [Fact]
    public void DeletingOrMovingTheWholeSpanIsAllowed()
    {
        using var f = TocFixture();
        f.Edit(new { move = "10000001", after = "10000004" }, new { move = "10000002", after = "10000001" },
            new { move = "10000003", after = "10000002" });
        Assert.Equal(["begin", "separate", "end"], FieldChars(f));
        Assert.Equal("After", f.Read("word/document.xml").Descendants(W + "p").First().Value);

        f.Edit(new { delete = "10000001" }, new { delete = "10000002" }, new { delete = "10000003" });
        Assert.Empty(FieldChars(f));
    }

    [Theory]
    [InlineData("10000001")]
    [InlineData("10000002")]
    [InlineData("10000003")]
    public void FullTextReplacementOfASpanningFieldParagraphIsRejected(string id)
    {
        using var f = TocFixture();
        f.EditFails("spans several paragraphs", new { edit = id, text = "Replaced" });
    }

    [Fact]
    public void TextEditsInsideASpanningFieldResultAreRejected()
    {
        using var f = TocFixture();
        f.EditFails("field", new { edit = "10000002", find = "two", replace_with = "2" });
        f.EditFails("inside a field result", new { edit = "10000002", insert = "x", at = "end" });
        f.EditFails("inside a field result", new { edit = "10000001", insert = "x", at = "end" });
        f.EditFails("field", new { edit = "10000002", insert = "x", at = "3" });
        // Outside the field: before its begin, after its end, and in other paragraphs.
        f.Edit(new { edit = "10000001", insert = "Before ", at = "start" }, new { edit = "10000003", insert = " tail", at = "end" },
            new { edit = "10000004", find = "After", replace_with = "Later" });
        Assert.Equal(["begin", "separate", "end"], FieldChars(f));
    }

    #endregion

    #region 17. PREV after delete

    private static List<string> Texts(EditFixture f) =>
        f.Read("word/document.xml").Descendants(W + "p").Select(p => p.Value).Where(t => t.Length > 0).ToList();

    [Fact]
    public void DeletingAnUnrelatedParagraphLeavesPrevAlone()
    {
        using var f = new EditFixture();
        f.Edit(new { p = "A" }, new { p = "B" }, new { p = "C" });
        f.Edit(new { add_after = f.ParagraphId("A"), p = "X1" }, new { delete = f.ParagraphId("C") },
            new { add_after = "PREV", p = "X2" });
        Assert.Equal(["A", "X1", "X2", "B"], Texts(f));
    }

    [Fact]
    public void DeletingThePrevParagraphMovesPrevToItsPreviousSibling()
    {
        using var f = new EditFixture();
        f.Edit(new { p = "A" }, new { p = "B" });
        f.Edit(new { add_after = f.ParagraphId("A"), p = "X1" }, new { delete = "PREV" }, new { add_after = "PREV", p = "X2" });
        Assert.Equal(["A", "X2", "B"], Texts(f));
    }

    #endregion

    #region 4. Text next to a hyperlink

    private static EditFixture LinkFixture()
    {
        var f = new EditFixture();
        f.Edit(new { p = "See " });
        f.Edit(new { add_hyperlink = f.ParagraphId("See "), url = "https://example.com", text = "the site" });
        return f;
    }

    private static XElement OnlyParagraph(EditFixture f) => f.Read("word/document.xml").Descendants(W + "p").Single(p => p.Value.Length > 0);

    private static bool HasHyperlinkStyle(XElement run) =>
        run.Element(W + "rPr")?.Element(W + "rStyle")?.Attribute(W + "val")?.Value == "Hyperlink";

    [Theory]
    [InlineData("end")]
    [InlineData("12")]
    public void TextInsertedAfterALinkIsPlainAndOutsideIt(string at)
    {
        using var f = LinkFixture();
        var id = f.ParagraphId("See the site");
        f.Edit(new { edit = id, insert = " for details", at });
        var paragraph = OnlyParagraph(f);
        Assert.Equal("the site", paragraph.Element(W + "hyperlink")!.Value);
        var added = paragraph.Elements(W + "r").Single(r => r.Value == " for details");
        Assert.False(HasHyperlinkStyle(added));

        f.Edit(new { edit = id, insert = " and **more**", at = "end" });
        Assert.DoesNotContain(OnlyParagraph(f).Elements(W + "r"), HasHyperlinkStyle);
    }

    [Fact]
    public void TextInsertedAtTheStartOfALinkGoesBeforeIt()
    {
        using var f = new EditFixture();
        f.Edit(new { p = "x" });
        var id = f.ParagraphId("x");
        f.Edit(new { edit = id, text = "[Link](https://example.com) tail" });
        f.Edit(new { edit = id, insert = "Go: ", at = "0" });
        var paragraph = OnlyParagraph(f);
        Assert.Equal("Link", paragraph.Element(W + "hyperlink")!.Value);
        Assert.Equal("Go: ", paragraph.Elements().First(e => e.Name != W + "pPr").Value);
    }

    [Fact]
    public void FullReplacementOfLinkTextDoesNotKeepTheHyperlinkStyle()
    {
        using var f = LinkFixture();
        var id = f.ParagraphId("See the site");
        f.Edit(new { edit = id, find = "See ", replace_with = "" }, new { edit = id, text = "Plain text" });
        var paragraph = OnlyParagraph(f);
        Assert.Null(paragraph.Element(W + "hyperlink"));
        Assert.DoesNotContain(paragraph.Elements(W + "r"), HasHyperlinkStyle);
    }

    #endregion

    #region 8, 11, 16. Hyperlink commands

    [Fact]
    public void DeleteHyperlinkKeepsBookmarksAndContentControlsInsideTheLink()
    {
        using var f = new EditFixture();
        var link = new XElement(W + "hyperlink", new XAttribute(W + "anchor", "Target"),
            new XElement(W + "bookmarkStart", new XAttribute(W + "id", "5"), new XAttribute(W + "name", "Inside")),
            R("click", new XElement(W + "rStyle", new XAttribute(W + "val", "Hyperlink"))),
            new XElement(W + "bookmarkEnd", new XAttribute(W + "id", "5")),
            new XElement(W + "sdt", new XElement(W + "sdtPr", new XElement(W + "id", new XAttribute(W + "val", "77"))),
                new XElement(W + "sdtContent", R(" here", new XElement(W + "rStyle", new XAttribute(W + "val", "Hyperlink"))))));
        SetBody(f, P("20000001", R("Go "), link, R(" now")),
            P("20000002", new XElement(W + "bookmarkStart", new XAttribute(W + "id", "1"), new XAttribute(W + "name", "Target")),
                R("Target"), new XElement(W + "bookmarkEnd", new XAttribute(W + "id", "1"))));

        f.Edit(new { delete_hyperlink = "20000001" });
        var paragraph = f.Read("word/document.xml").Descendants(W + "p").First();
        Assert.Equal("Go click here now", paragraph.Value);
        Assert.Null(paragraph.Element(W + "hyperlink"));
        Assert.Single(paragraph.Elements(W + "bookmarkStart"));
        Assert.Single(paragraph.Elements(W + "bookmarkEnd"));
        Assert.Single(paragraph.Elements(W + "sdt"));
        Assert.Empty(paragraph.Descendants(W + "rStyle"));
    }

    [Fact]
    public void EditHyperlinkTextReplacesAllRunsAndWritesBreaks()
    {
        using var f = new EditFixture();
        SetBody(f, P("20000001", new XElement(W + "hyperlink", new XAttribute(W + "anchor", "Target"),
                new XElement(W + "r", new XElement(W + "rPr", new XElement(W + "rStyle", new XAttribute(W + "val", "Hyperlink")), new XElement(W + "b")),
                    new XElement(W + "t", "one"), new XElement(W + "tab"), new XElement(W + "t", "two")))),
            P("20000002", new XElement(W + "bookmarkStart", new XAttribute(W + "id", "1"), new XAttribute(W + "name", "Target")),
                R("Target"), new XElement(W + "bookmarkEnd", new XAttribute(W + "id", "1"))));

        f.Edit(new { edit_hyperlink = "20000001", text = "new" });
        var link = f.Read("word/document.xml").Descendants(W + "hyperlink").Single();
        Assert.Equal("new", link.Value);
        Assert.Empty(link.Descendants(W + "tab"));
        Assert.NotNull(link.Descendants(W + "b").SingleOrDefault());

        f.Edit(new { edit_hyperlink = "20000001", text = "a\nb" });
        link = f.Read("word/document.xml").Descendants(W + "hyperlink").Single();
        Assert.Single(link.Descendants(W + "br"));
        Assert.DoesNotContain(link.Descendants(W + "t"), t => t.Value.Contains('\n'));
    }

    [Fact]
    public void AddHyperlinkRejectsBothTargetsAndMissingBookmarks()
    {
        using var f = new EditFixture();
        f.Edit(new { p = "Para" });
        var id = f.ParagraphId("Para");
        f.EditFails("Options 'url' and 'bookmark_name'", new { add_hyperlink = id, url = "https://example.com", bookmark_name = "Somewhere" });
        f.EditFails("not found", new { add_hyperlink = id, bookmark_name = "Missing" });
        f.EditFails("not found", new { add_hyperlink = id, url = "https://example.com" }, new { edit_hyperlink = id, bookmark_name = "Missing" });
        f.Edit(new { add_bookmark = id, bookmark_name = "Here" }, new { add_hyperlink = id, bookmark_name = "Here", text = "jump" });
        Assert.Equal("Here", f.Read("word/document.xml").Descendants(W + "hyperlink").Single().Attribute(W + "anchor")?.Value);
    }

    #endregion

    #region 6, 7, 14, 15. Formatting

    [Fact]
    public void FirstLineAndHangingIndentReplaceEachOther()
    {
        using var f = new EditFixture();
        f.Edit(new { p = "Para" });
        var id = f.ParagraphId("Para");
        f.Edit(new { edit = id, indent = new { left = 0.5, hanging = 0.5 } });
        f.Edit(new { edit = id, indent = new { firstLine = 0.25 } });
        var ind = f.Paragraph("Para").Element(W + "pPr")!.Element(W + "ind")!;
        Assert.Equal("360", ind.Attribute(W + "firstLine")?.Value);
        Assert.Null(ind.Attribute(W + "hanging"));
        f.Edit(new { edit = id, indent = new { hanging = 0.25 } });
        ind = f.Paragraph("Para").Element(W + "pPr")!.Element(W + "ind")!;
        Assert.Equal("360", ind.Attribute(W + "hanging")?.Value);
        Assert.Null(ind.Attribute(W + "firstLine"));
        f.EditFails("cannot both", new { edit = id, indent = new { firstLine = 0.25, hanging = 0.25 } });
    }

    [Fact]
    public void IndentAndSpacingAcceptUnitStrings()
    {
        using var f = new EditFixture();
        f.Edit(new { p = "Para" });
        var id = f.ParagraphId("Para");
        f.Edit(new { edit = id, indent = new { left = "1.27cm", right = "36pt" }, spacing = new { before = "12pt", after = "0.25in" } });
        var pPr = f.Paragraph("Para").Element(W + "pPr")!;
        Assert.Equal("720", pPr.Element(W + "ind")!.Attribute(W + "left")?.Value);
        Assert.Equal("720", pPr.Element(W + "ind")!.Attribute(W + "right")?.Value);
        Assert.Equal("240", pPr.Element(W + "spacing")!.Attribute(W + "before")?.Value);
        Assert.Equal("360", pPr.Element(W + "spacing")!.Attribute(W + "after")?.Value);
        f.EditFails("Invalid length", new { edit = id, indent = new { left = "0.5" } });
        f.EditFails("Invalid length", new { edit = id, spacing = new { before = "twelve" } });
        f.EditFails("must be a number", new { edit = id, spacing = new { line = "1.5" } });
    }

    [Fact]
    public void FontReplacesThemeFonts()
    {
        using var f = new EditFixture();
        SetBody(f, P("30000001", R("Themed", new XElement(W + "rFonts", new XAttribute(W + "asciiTheme", "majorHAnsi"),
            new XAttribute(W + "hAnsiTheme", "majorHAnsi"), new XAttribute(W + "eastAsiaTheme", "majorEastAsia")))));
        f.Edit(new { edit = "30000001", font = "Courier New" });
        var fonts = f.Paragraph("Themed").Element(W + "r")!.Element(W + "rPr")!.Element(W + "rFonts")!;
        Assert.Equal("Courier New", fonts.Attribute(W + "ascii")?.Value);
        Assert.Null(fonts.Attribute(W + "asciiTheme"));
        Assert.Null(fonts.Attribute(W + "hAnsiTheme"));
        Assert.Equal("majorEastAsia", fonts.Attribute(W + "eastAsiaTheme")?.Value);
    }

    [Fact]
    public void RunFormattingOnAnEmptyParagraphFormatsItsParagraphMark()
    {
        using var f = new EditFixture();
        f.Edit(new { p = "Before" }, new { p = "" }, new { edit = "PREV", bold = true, font_size = 14 });
        var mark = f.Read("word/document.xml").Descendants(W + "p").Last().Element(W + "pPr")!.Element(W + "rPr")!;
        Assert.NotNull(mark.Element(W + "b"));
        Assert.Equal("28", mark.Element(W + "sz")?.Attribute(W + "val")?.Value);
    }

    [Fact]
    public void SuperscriptFalseKeepsSubscript()
    {
        using var f = new EditFixture();
        SetBody(f, P("30000001", R("Sub", new XElement(W + "vertAlign", new XAttribute(W + "val", "subscript")))),
            P("30000002", R("Sup", new XElement(W + "vertAlign", new XAttribute(W + "val", "superscript")))));
        f.Edit(new { edit = "30000001", superscript = false }, new { edit = "30000002", superscript = false });
        Assert.Equal("subscript", f.Paragraph("Sub").Descendants(W + "vertAlign").Single().Attribute(W + "val")?.Value);
        Assert.Empty(f.Paragraph("Sup").Elements(W + "r").Descendants(W + "vertAlign"));
        f.EditFails("both superscript and subscript", new { edit = "30000001", superscript = true, subscript = true });
    }

    #endregion

    #region 2. OMML validation

    [Theory]
    [InlineData("<m:oMath><m:t>x</m:t></m:oMath>", "m:t")]
    [InlineData("<m:oMath><m:bogus/></m:oMath>", "m:bogus is not allowed")]
    [InlineData("<m:oMath><m:e><m:bogus/></m:e></m:oMath>", "m:e is not allowed")]
    [InlineData("<m:oMath><m:rad><m:deg/></m:rad></m:oMath>", "requires m:e")]
    [InlineData("<m:oMath><m:f><m:num><m:r><m:t>1</m:t></m:r></m:num></m:f></m:oMath>", "requires m:den")]
    [InlineData("<m:oMath><m:f><m:num>1</m:num><m:den>2</m:den></m:f></m:oMath>", "text directly inside")]
    [InlineData("<m:oMath><w:r><w:t>x</w:t></w:r></m:oMath>", "w:r is not allowed")]
    [InlineData("<m:oMath><m:f><m:den><m:r><m:t>2</m:t></m:r></m:den><m:num><m:r><m:t>1</m:t></m:r></m:num></m:f></m:oMath>", "requires m:num")]
    [InlineData("<m:oMath><m:d><m:dPr><m:begChr m:val=\"((\"/></m:dPr><m:e><m:r><m:t>x</m:t></m:r></m:e></m:d></m:oMath>", "single character")]
    [InlineData("<m:oMath/>", "no content")]
    [InlineData("<m:oMathPara><m:oMath><m:r><m:t>a</m:t></m:r></m:oMath><m:oMath><m:r><m:t>b</m:t></m:r></m:oMath></m:oMathPara>", "math_paragraph")]
    public void InvalidOmmlIsRejected(string omml, string message)
    {
        using var f = new EditFixture();
        f.Edit(new { p = "Eq" });
        f.EditFails(message, new { add_math = f.ParagraphId("Eq"), omml });
    }

    [Fact]
    public void ValidOmmlIsInserted()
    {
        using var f = new EditFixture();
        f.Edit(new { p = "Eq" });
        var id = f.ParagraphId("Eq");
        f.Edit(new { add_math = id, omml = "<m:oMath><m:f><m:num><m:r><m:t>1</m:t></m:r></m:num><m:den><m:r><m:t>2</m:t></m:r></m:den></m:f></m:oMath>" },
            new { add_math = id, omml = "<m:r><m:rPr><m:sty m:val=\"p\"/></m:rPr><w:rPr><w:i/><w:rFonts w:ascii=\"Cambria Math\" w:hAnsi=\"Cambria Math\"/></w:rPr><m:t>sin</m:t></m:r>" },
            new { add_math = id, omml = "<m:oMathPara><m:oMath><m:r><m:t>a</m:t></m:r></m:oMath><m:oMath><m:r><m:t>b</m:t></m:r></m:oMath></m:oMathPara>", math_paragraph = true });
        var paragraph = f.Read("word/document.xml").Descendants(W + "p").Single(p => p.Descendants(M + "oMath").Any());
        Assert.Equal(2, paragraph.Elements(M + "oMath").Count());
        Assert.Equal(2, paragraph.Element(M + "oMathPara")!.Elements(M + "oMath").Count());
        // w:rPr children are put in schema order.
        Assert.Equal(["rFonts", "i"], paragraph.Descendants(W + "rPr").Single().Elements().Select(e => e.Name.LocalName).ToList());
    }

    #endregion

    #region 3, 12, 13. TOC

    [Fact]
    public void AddTocDefinesTocStylesAndFormatsTheTitle()
    {
        using var f = new EditFixture();
        f.Edit(new { p = "Intro" });
        f.Edit(new { add_toc = f.ParagraphId("Intro"), toc_title = "**Contents**" });
        var styles = f.Read("word/styles.xml").Root!.Elements(W + "style").ToList();
        var heading = styles.Single(s => s.Attribute(W + "styleId")?.Value == "TOCHeading");
        Assert.Equal("TOC Heading", heading.Element(W + "name")?.Attribute(W + "val")?.Value);
        Assert.Equal("9", heading.Descendants(W + "outlineLvl").Single().Attribute(W + "val")?.Value);
        var toc1 = styles.Single(s => s.Attribute(W + "styleId")?.Value == "TOC1");
        Assert.Equal("toc 1", toc1.Element(W + "name")?.Attribute(W + "val")?.Value);
        var title = f.Paragraph("Contents");
        Assert.NotNull(title.Descendants(W + "b").SingleOrDefault());
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("3-1")]
    [InlineData("0-3")]
    [InlineData("1-2\" \\n \"x")]
    public void InvalidTocLevelsAreRejected(string levels)
    {
        using var f = new EditFixture();
        f.Edit(new { p = "Intro" });
        f.EditFails("toc_levels", new { add_toc = f.ParagraphId("Intro"), toc_levels = levels });
    }

    [Fact]
    public void TocTitleWithAControlCharacterIsAnInvalidCommand()
    {
        using var f = new EditFixture();
        f.Edit(new { p = "Intro" });
        var message = f.EditFails("control character", new { add_toc = f.ParagraphId("Intro"), toc_title = "Bad\u0001" });
        Assert.DoesNotContain("INTERNAL_ERROR", message);
    }

    #endregion

    #region 9, 12. SEQ and other fields

    private static List<string> SeqResults(EditFixture f) =>
        f.Read("word/document.xml").Descendants(W + "fldChar")
            .Where(c => c.Attribute(W + "fldCharType")?.Value == "separate")
            .Select(c => c.Parent!.ElementsAfterSelf(W + "r").First().Value).ToList();

    [Fact]
    public void SeqFieldsCacheTheirNumberAndLaterFieldsAreRenumbered()
    {
        using var f = new EditFixture();
        f.Edit(new { p = "A" }, new { p = "B" }, new { p = "C" });
        var a = f.ParagraphId("A");
        f.Edit(new { add_seq = a, seq_name = "Figure", text = "Figure " },
            new { add_seq = f.ParagraphId("B"), seq_name = "Figure", text = "Figure " },
            new { add_seq = f.ParagraphId("C"), seq_name = "Table", text = "Table " });
        Assert.Equal(["1", "2", "1"], SeqResults(f));

        // Inserting before the existing figures renumbers them, as F9 in Word would.
        f.Edit(new { add_before = a, p = "Z" }, new { add_seq = "PREV", seq_name = "figure" });
        Assert.Equal(["1", "2", "3", "1"], SeqResults(f));
    }

    [Theory]
    [InlineData("My Seq")]
    [InlineData("Fig\"ure")]
    [InlineData("Fig\\ure")]
    [InlineData("1Figure")]
    public void InvalidSequenceNamesAreRejected(string name)
    {
        using var f = new EditFixture();
        f.Edit(new { p = "A" });
        f.EditFails("sequence name", new { add_seq = f.ParagraphId("A"), seq_name = name });
    }

    [Theory]
    [InlineData("{PAGE}", "braces")]
    [InlineData("IF { PAGE } = 1 \"a\" \"b\"", "braces")]
    [InlineData("FOOBAR", "Unknown field type")]
    [InlineData("REF Missing \\h", "not found")]
    [InlineData("SEQ My Seq", "Bookmark 'Seq' not found")]
    [InlineData("SEQ 1st", "sequence name")]
    public void InvalidFieldInstructionsAreRejected(string fieldCode, string message)
    {
        using var f = new EditFixture();
        f.Edit(new { p = "A" });
        f.EditFails(message, new { add_field = f.ParagraphId("A"), field_code = fieldCode });
    }

    [Fact]
    public void RefAndDocumentPropertyFieldsCacheTheirValue()
    {
        using var f = new EditFixture();
        f.Edit(new { p = "Target text" }, new { p = "Refs" }, new { set_metadata = new { title = "My Title", author = "Jane Author" } });
        var refs = f.ParagraphId("Refs");
        f.Edit(new { add_bookmark = f.ParagraphId("Target text"), bookmark_name = "Target" },
            new { add_field = refs, field_code = "REF Target \\h" },
            new { add_field = refs, field_code = "TITLE" },
            new { add_field = refs, field_code = "AUTHOR \\* MERGEFORMAT" });
        Assert.Equal(["Target text", "My Title", "Jane Author"], SeqResults(f));
    }

    #endregion

    #region 10, 19. Markdown

    [Fact]
    public void UnderscoreEmphasisFollowsCommonMark()
    {
        using var f = new EditFixture();
        f.Edit(new { p = "Some _italic_ and __bold__ text, snake_case_name stays" });
        var runs = f.Read("word/document.xml").Descendants(W + "r").ToList();
        Assert.Equal("Some italic and bold text, snake_case_name stays", string.Concat(runs.Select(r => r.Value)));
        Assert.NotNull(runs.Single(r => r.Value == "italic").Descendants(W + "i").SingleOrDefault());
        Assert.NotNull(runs.Single(r => r.Value == "bold").Descendants(W + "b").SingleOrDefault());
    }

    [Fact]
    public void LinkTitlesAndBracketsInLinkTextFollowCommonMark()
    {
        using var f = new EditFixture();
        f.Edit(new { p = "A [titled link](https://example.com \"The Title\") and [a \\] b](https://example.org)" });
        var links = f.Read("word/document.xml").Descendants(W + "hyperlink").ToList();
        Assert.Equal(["titled link", "a ] b"], links.Select(l => l.Value).ToList());
        Assert.Equal("The Title", links[0].Attribute(W + "tooltip")?.Value);
        var targets = f.Read("word/_rels/document.xml.rels").Root!.Elements().Select(r => r.Attribute("Target")?.Value).ToList();
        Assert.Contains("https://example.com", targets);
        Assert.DoesNotContain(targets, t => t != null && t.Contains("Title"));
    }

    [Fact]
    public void ImportMarkdownKeepsBreaksContinuationsQuoteParagraphsAndIndentedCode()
    {
        using var f = new EditFixture();
        var markdown = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(f.Path)!, "in.md");
        File.WriteAllText(markdown, string.Join("\n",
            "Line one with hard break  ", "line two and\\", "line three.", "",
            "- item", "lazy continuation", "",
            "> quote one", ">", "> quote two", "",
            "    indented code", "    more code", ""));
        f.Edit(new { import_markdown = markdown });
        var paragraphs = f.Read("word/document.xml").Descendants(W + "body").Single().Elements(W + "p").ToList();
        var first = paragraphs.First(p => p.Value.StartsWith("Line one"));
        Assert.Equal(2, first.Descendants(W + "br").Count());
        Assert.Equal("Line one with hard breakline two andline three.", first.Value);
        Assert.Contains(paragraphs, p => p.Value == "item lazy continuation");
        Assert.Contains(paragraphs, p => p.Value == "quote one");
        Assert.Contains(paragraphs, p => p.Value == "quote two");
        var code = paragraphs.Where(p => p.Value.Contains("code")).ToList();
        Assert.Contains(code, p => p.Value.StartsWith("indented code"));
        Assert.DoesNotContain(paragraphs, p => p.Value.StartsWith("    "));
    }

    [Fact]
    public void ImportMarkdownRejectsBlocksInsideQuotes()
    {
        using var f = new EditFixture();
        var markdown = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(f.Path)!, "in.md");
        File.WriteAllText(markdown, "> - list in quote\n");
        f.EditFails("Block quotes may contain only paragraphs", new { import_markdown = markdown });
    }

    #endregion

    #region Suspected: remove_content_controls in notes

    [Fact]
    public void RemoveContentControlsAlsoUnwrapsControlsInFootnotes()
    {
        using var f = new EditFixture();
        f.Edit(new { p = "Text" });
        f.Edit(new { add_footnote = f.ParagraphId("Text"), text = "Note text" });
        f.Rewrite("word/footnotes.xml", doc =>
        {
            var run = doc.Descendants(W + "r").Single(r => r.Value.Contains("Note text"));
            run.ReplaceWith(new XElement(W + "sdt", new XElement(W + "sdtPr", new XElement(W + "id", new XAttribute(W + "val", "42"))),
                new XElement(W + "sdtContent", new XElement(run))));
        });
        var result = f.Edit(new { remove_content_controls = true });
        Assert.Contains("Removed 1 content control", result);
        var footnotes = f.Read("word/footnotes.xml");
        Assert.Empty(footnotes.Descendants(W + "sdt"));
        Assert.Contains(footnotes.Descendants(W + "t"), t => t.Value.Contains("Note text"));
    }

    #endregion

    #region Suspected: end after a trailing footnote reference

    [Fact]
    public void InsertAtEndGoesAfterATrailingFootnoteReference()
    {
        using var f = new EditFixture();
        f.Edit(new { p = "Text" });
        var id = f.ParagraphId("Text");
        f.Edit(new { add_footnote = id, text = "Note one" });
        f.Edit(new { edit = id, insert = " more", at = "end" }, new { add_footnote = id, text = "Note two" });
        var children = f.Paragraph("Text more")
            .Elements(W + "r").ToList();
        var references = children.Select((r, i) => (r, i)).Where(x => x.r.Descendants(W + "footnoteReference").Any()).Select(x => x.i).ToList();
        var more = children.FindIndex(r => r.Value == " more");
        Assert.Equal(2, references.Count);
        Assert.True(references[0] < more && more < references[1], "text and notes keep the order they were added in");
    }

    #endregion
}
