using System.Xml.Linq;
using DocuPatch.Parsing;

namespace DocuPatch.Tests;

/// <summary>
/// Regressions from the November 2026 review: inline markdown and run formatting.
/// </summary>
public class TextReviewRound3Tests
{
    private static readonly XNamespace W = EditFixture.W;

    private static string PlainText(string markdown) =>
        string.Concat(MarkdownParser.Parse(markdown).Select(run => run.Text));

    [Theory]
    [InlineData("Card number ****1234")]
    [InlineData("Name: ________")]
    [InlineData("Signature: ____________________ Date: __________")]
    [InlineData("PIN: ****")]
    [InlineData("Fill in ____ here and 2 **** 3")]
    [InlineData("x****y")]
    [InlineData("a~~~~b")]
    [InlineData("****")]
    public void DelimiterRunsWithNothingBetweenThem_StayLiteral(string text)
    {
        var runs = MarkdownParser.Parse(text);

        Assert.Equal(text, string.Concat(runs.Select(run => run.Text)));
        Assert.All(runs, run => Assert.False(run.Bold || run.Italic || run.Strike));
    }

    [Fact]
    public void Emphasis_StillPairsAcrossDelimiterRuns()
    {
        var runs = MarkdownParser.Parse("***both*** then **bold** and *italic* and __b__ _i_ ~~s~~");

        Assert.Equal("both then bold and italic and b i s", string.Concat(runs.Select(run => run.Text)));
        Assert.True(runs.Single(run => run.Text == "both") is { Bold: true, Italic: true });
        Assert.True(runs.Single(run => run.Text == "bold") is { Bold: true, Italic: false });
        Assert.True(runs.Single(run => run.Text == "italic") is { Bold: false, Italic: true });
        Assert.True(runs.Single(run => run.Text == "b").Bold);
        Assert.True(runs.Single(run => run.Text == "i").Italic);
        Assert.True(runs.Single(run => run.Text == "s").Strike);
    }

    [Fact]
    public void BoldTextFollowedByALongerRun_ClosesAndKeepsTheRest()
    {
        Assert.Equal("a**", PlainText("**a****"));
        Assert.True(MarkdownParser.Parse("**a****").First().Bold);
    }

    [Fact]
    public void ParagraphWithMaskedDigitsAndBlanks_KeepsEveryCharacter()
    {
        using var fixture = new EditFixture();

        fixture.Edit(new { p = "Card number ****1234" }, new { p = "Name: ________" });
        var name = fixture.ParagraphId("Name: ________");
        fixture.Edit(new { edit = name, find = "Name", replace_with = "****" });

        var texts = fixture.Read("word/document.xml").Descendants(W + "p").Select(p => p.Value).ToList();
        Assert.Contains("Card number ****1234", texts);
        Assert.Contains("****: ________", texts);
    }

    // ---- turning formatting off when the style supplies it ----

    private static XElement? RunProperty(EditFixture fixture, string text, string name) =>
        fixture.Paragraph(text).Elements(W + "r").First().Element(W + "rPr")?.Element(W + name);

    private static string? Val(XElement? element) => element?.Attribute(W + "val")?.Value;

    [Fact]
    public void Edit_UnderlineNoneAndBoldFalse_OverrideTheParagraphStyle()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "Underlined", based_on = "Normal", underline = "single", bold = true },
            new { p = "styled", style = "Underlined" });

        fixture.Edit(new { edit = fixture.ParagraphId("styled"), underline = "none", bold = false });

        Assert.Equal("none", Val(RunProperty(fixture, "styled", "u")));
        Assert.Equal("0", Val(RunProperty(fixture, "styled", "b")));
    }

    [Fact]
    public void Edit_UnderlineNone_OnTextNoStyleUnderlines_JustRemovesTheUnderline()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "plain", underline = "single" });
        Assert.Equal("single", Val(RunProperty(fixture, "plain", "u")));

        fixture.Edit(new { edit = fixture.ParagraphId("plain"), underline = "none" });

        Assert.Null(RunProperty(fixture, "plain", "u"));
    }

    [Fact]
    public void NewParagraph_UnderlineNoneAndBoldFalse_OverrideTheParagraphStyle()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "Underlined", based_on = "Normal", underline = "single", bold = true });

        fixture.Edit(new { p = "new styled", style = "Underlined", underline = "none", bold = false });

        Assert.Equal("none", Val(RunProperty(fixture, "new styled", "u")));
        Assert.Equal("0", Val(RunProperty(fixture, "new styled", "b")));
    }

    [Fact]
    public void NewParagraph_WithoutFormattingOptions_GetsNoRunProperties()
    {
        using var fixture = new EditFixture();

        fixture.Edit(new { p = "plain" });

        Assert.Null(fixture.Paragraph("plain").Elements(W + "r").First().Element(W + "rPr"));
    }

    [Fact]
    public void NewHeading_KeepWithNextFalse_OverridesTheHeadingStyle()
    {
        using var fixture = new EditFixture();

        fixture.Edit(new { h1 = "Head", keep_with_next = false }, new { p = "Body", keep_with_next = false });

        Assert.Equal("0", Val(fixture.Paragraph("Head").Element(W + "pPr")!.Element(W + "keepNext")));
        // Normal does not keep with next, so nothing needs overriding there.
        Assert.Null(fixture.Paragraph("Body").Element(W + "pPr")?.Element(W + "keepNext"));
    }

    [Fact]
    public void EditStyle_UnderlineNone_OverridesTheBaseStyle()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { create_style = "Underlined", based_on = "Normal", underline = "single" },
            new { create_style = "Derived", based_on = "Underlined" });

        fixture.Edit(new { edit_style = "Derived", underline = "none" });

        var derived = fixture.Read("word/styles.xml").Root!.Elements(W + "style")
            .Single(style => style.Attribute(W + "styleId")!.Value == "Derived");
        Assert.Equal("none", Val(derived.Element(W + "rPr")!.Element(W + "u")));
    }

    // ---- indent and spacing follow one set of rules in every command ----

    [Fact]
    public void NewContentAndStyles_RejectTheIndentAndSpacingValuesEditRejects()
    {
        using var fixture = new EditFixture();

        fixture.EditFails("must not be negative", new { p = "x", indent = new { left = 0.5, firstLine = -0.25 } });
        fixture.EditFails("cannot both be set", new { p = "x", indent = new { firstLine = 0.25, hanging = 0.25 } });
        fixture.EditFails("must be greater than 0", new { p = "x", spacing = new { line = 0 } });
        fixture.EditFails("from 0 to 1584", new { p = "x", spacing = new { after = 2000 } });
        fixture.EditFails("must not be negative",
            new { create_style = "Neg", based_on = "Normal", indent = new { left = 0.5, firstLine = -0.25 } });
        fixture.EditFails("from 0 to 1584", new { create_style = "Neg", based_on = "Normal", spacing = new { before = -6 } });
    }

    [Fact]
    public void NewParagraph_IndentAndLineSpacing_AreRoundedNotTruncated()
    {
        using var fixture = new EditFixture();

        fixture.Edit(new { p = "rounded", indent = new { left = 0.7, hanging = 0.25 }, spacing = new { line = 2.05 } });

        var pPr = fixture.Paragraph("rounded").Element(W + "pPr")!;
        Assert.Equal("1008", pPr.Element(W + "ind")!.Attribute(W + "left")!.Value);
        Assert.Equal("360", pPr.Element(W + "ind")!.Attribute(W + "hanging")!.Value);
        Assert.Equal("492", pPr.Element(W + "spacing")!.Attribute(W + "line")!.Value);
    }
}
