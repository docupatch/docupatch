using System.Globalization;
using DocuPatch.Engine;

namespace DocuPatch.Tests;

/// <summary>
/// Date field results match what Word 16 (en-US) showed for the same field codes, measured via COM on
/// 2026-11-09 15:12:26.
/// </summary>
public class FieldDateFormatterTests
{
    private static readonly DateTime Now = new(2026, 11, 9, 15, 12, 26);

    [Theory]
    [InlineData("DATE", "11/9/2026")]
    [InlineData("TIME", "3:12 PM")]
    [InlineData("CREATEDATE", "11/9/2026 3:12:00 PM")]
    [InlineData("DATE \\@ \"MMMM d, yyyy\"", "November 9, 2026")]
    [InlineData("DATE \\@ \"dddd, d MMMM yyyy\"", "Monday, 9 November 2026")]
    [InlineData("DATE \\@ \"MMM. d, yy\"", "Nov. 9, 26")]
    [InlineData("DATE \\@ \"M/d/yyyy h:mm am/pm\"", "11/9/2026 3:12 PM")]
    [InlineData("DATE \\@ \"HH:mm:ss\"", "15:12:26")]
    [InlineData("DATE \\@ \"yyyy-MM-dd 'at' h:mm AM/PM\"", "2026-11-09 at 3:12 PM")]
    [InlineData("DATE \\@ \"d MMMM yyyy\" \\* MERGEFORMAT", "9 November 2026")]
    [InlineData("DATE \\@ MMMM", "November")]
    [InlineData("TIME \\@ \"h:mm\"", "3:12")]
    public void Format_MatchesWord(string fieldCode, string expected)
    {
        Assert.Equal(expected, FieldDateFormatter.Format(fieldCode, Now));
    }

    [Fact]
    public void Format_IgnoresTheMachineCulture()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal("11/9/2026", FieldDateFormatter.Format("DATE", Now));
            Assert.Equal("November 9, 2026", FieldDateFormatter.Format("DATE \\@ \"MMMM d, yyyy\"", Now));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void Format_UsesTheDocumentLanguageForNames_AndCreatedDateForCreateDate()
    {
        Assert.Equal("9. November 2026", FieldDateFormatter.Format("DATE \\@ \"d. MMMM yyyy\"", Now,
            culture: FieldDateFormatter.CultureFor("de-DE")));
        Assert.Equal("1/2/2020 4:05:00 AM", FieldDateFormatter.Format("CREATEDATE", Now,
            created: new DateTime(2020, 1, 2, 4, 5, 59)));
    }

    [Fact]
    public void Format_ReturnsNullForOtherFields()
    {
        Assert.Null(FieldDateFormatter.Format("PAGE", Now));
        Assert.Null(FieldDateFormatter.Format("AUTHOR", Now));
    }

    [Fact]
    public void AddField_StoresTheFormattedDate()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Dated " });
        fixture.Edit(new { add_field = fixture.ParagraphId("Dated "), field_code = "DATE \\@ \"MMMM d, yyyy\"" });

        var expected = FieldDateFormatter.ApplyPicture("MMMM d, yyyy", DateTime.Now, CultureInfo.GetCultureInfo("en-US"));
        Assert.Contains(expected, fixture.Read("word/document.xml").Descendants(EditFixture.W + "t").Select(t => t.Value));
    }
}
