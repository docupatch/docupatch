using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

/// <summary>update_fields: refreshes the stored results of fields DocuPatch can compute, leaves layout fields for Word.</summary>
public class UpdateFieldsTests
{
    private static readonly XNamespace W = Namespaces.W;
    private static readonly XNamespace W14 = Namespaces.W14;
    private static readonly XNamespace Cp = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace DcTerms = "http://purl.org/dc/terms/";
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    private static string Id(int index) => (0x10000000 + index).ToString("X8");

    private static XElement FieldParagraph(int index, string code, string cached = "STALE") =>
        new(W + "p", new XAttribute(W14 + "paraId", Id(index)), new XAttribute(W14 + "textId", "77777777"),
            new XElement(W + "r", new XElement(W + "fldChar", new XAttribute(W + "fldCharType", "begin"))),
            new XElement(W + "r", new XElement(W + "instrText", new XAttribute(XNamespace.Xml + "space", "preserve"), $" {code} ")),
            new XElement(W + "r", new XElement(W + "fldChar", new XAttribute(W + "fldCharType", "separate"))),
            new XElement(W + "r", new XElement(W + "rPr", new XElement(W + "b")), new XElement(W + "t", cached)),
            new XElement(W + "r", new XElement(W + "fldChar", new XAttribute(W + "fldCharType", "end"))));

    /// <summary>A fixture whose body is a bookmarked paragraph ("Marked text") followed by one stale field per code.</summary>
    private static EditFixture WithFields(params string[] codes)
    {
        var fixture = new EditFixture();
        fixture.Rewrite("word/document.xml", document =>
        {
            var body = document.Root!.Element(W + "body")!;
            body.Elements().Where(e => e.Name != W + "sectPr").Remove();
            var paragraphs = new List<XElement>
            {
                new(W + "p", new XAttribute(W14 + "paraId", Id(0)), new XAttribute(W14 + "textId", "77777777"),
                    new XElement(W + "bookmarkStart", new XAttribute(W + "id", "1"), new XAttribute(W + "name", "Mark")),
                    new XElement(W + "r", new XElement(W + "t", "Marked text")),
                    new XElement(W + "bookmarkEnd", new XAttribute(W + "id", "1")))
            };
            paragraphs.AddRange(codes.Select((code, i) => FieldParagraph(i + 1, code)));
            body.AddFirst(paragraphs);
        });
        fixture.Rewrite("docProps/core.xml", core =>
        {
            var root = core.Root!;
            foreach (var name in new[] { Dc + "title", Dc + "creator", Cp + "revision", Cp + "lastPrinted", DcTerms + "created", DcTerms + "modified" })
                root.Elements(name).Remove();
            root.Add(new XElement(Dc + "title", "Real Title"), new XElement(Dc + "creator", "Real Author"),
                new XElement(Cp + "revision", "5"), new XElement(Cp + "lastPrinted", "2026-10-01T09:30:00Z"),
                new XElement(DcTerms + "created", new XAttribute(Xsi + "type", "dcterms:W3CDTF"), "2026-09-01T10:00:00Z"),
                new XElement(DcTerms + "modified", new XAttribute(Xsi + "type", "dcterms:W3CDTF"), "2026-11-09T08:00:00Z"));
        });
        return fixture;
    }

    private static XElement P(EditFixture fixture, int index) =>
        fixture.Read("word/document.xml").Descendants(W + "p").Single(p => p.Attribute(W14 + "paraId")?.Value == Id(index));

    private static string Result(EditFixture fixture, int index) => string.Concat(P(fixture, index).Descendants(W + "t").Select(t => t.Value));

    private static string Local(string utc, string picture) => FieldDateFormatter.ApplyPicture(picture,
        DateTime.Parse(utc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal).ToLocalTime(),
        CultureInfo.GetCultureInfo("en-US"));

    [Fact]
    public void All_RefreshesComputableFieldsAndKeepsFormatting()
    {
        using var fixture = WithFields("TITLE", "AUTHOR \\* Upper", "DOCPROPERTY Title \\* MERGEFORMAT", "REF Mark \\h",
            "Mark", "CREATEDATE", "PRINTDATE \\@ \"yyyy-MM-dd\"", "DATE \\@ \"yyyy\"", "REVNUM");
        var details = fixture.Edit(new { update_fields = "all" });

        Assert.Equal("Real Title", Result(fixture, 1));
        Assert.Equal("REAL AUTHOR", Result(fixture, 2));
        Assert.Equal("Real Title", Result(fixture, 3));
        Assert.Equal("Marked text", Result(fixture, 4));
        Assert.Equal("Marked text", Result(fixture, 5));
        Assert.Equal(Local("2026-09-01T10:00:00Z", "M/d/yyyy h:mm:ss AM/PM"), Result(fixture, 6));
        Assert.Equal(Local("2026-10-01T09:30:00Z", "yyyy-MM-dd"), Result(fixture, 7));
        Assert.Equal(DateTime.Now.Year.ToString(CultureInfo.InvariantCulture), Result(fixture, 8));
        // REVNUM shows the revision the file is saved with, which the save stamp wrote.
        Assert.Equal("6", Result(fixture, 9));
        Assert.Equal("6", fixture.Read("docProps/core.xml").Root!.Element(Cp + "revision")!.Value);
        // The result keeps its run formatting and the field code is untouched.
        Assert.NotNull(P(fixture, 1).Descendants(W + "t").Single().Parent!.Element(W + "rPr")?.Element(W + "b"));
        Assert.Contains(" TITLE ", P(fixture, 1).Descendants(W + "instrText").Single().Value);
        Assert.Contains("Updated 9 field(s)", details);
    }

    [Fact]
    public void SaveDate_MatchesTheSavedModifiedDate()
    {
        using var fixture = WithFields("SAVEDATE \\@ \"yyyy-MM-dd HH:mm:ss\"");
        fixture.Edit(new { update_fields = "all" });
        var modified = fixture.Read("docProps/core.xml").Root!.Element(DcTerms + "modified")!.Value;
        Assert.NotEqual("2026-11-09T08:00:00Z", modified);
        Assert.Equal(Local(modified, "yyyy-MM-dd HH:mm:ss"), Result(fixture, 1));
    }

    [Fact]
    public void LayoutAndUnknownFields_AreReportedAndLeftAsIs()
    {
        using var fixture = WithFields("TOC \\o \"1-3\" \\h", "PAGE", "NUMPAGES", "IF 1 = 1 \"a\" \"b\"", "= 2 + 2",
            "DATE \\h", "PRINTDATE", "TITLE");
        var details = fixture.Edit(new { update_fields = "all" });
        foreach (var index in Enumerable.Range(1, 6))
            Assert.Equal("STALE", Result(fixture, index));
        Assert.Contains("Left for Word: TOC, PAGE, NUMPAGES", details);
        Assert.Contains("IF", details);
        Assert.Contains("DocuPatch does not compute this field type", details);
        Assert.Contains("switch DocuPatch does not reproduce", details);
        Assert.Contains("Updated 2 field(s): PRINTDATE, TITLE", details);
        Assert.Equal("Real Title", Result(fixture, 8));
    }

    [Fact]
    public void NeverPrintedDocument_LeavesPrintDate()
    {
        using var fixture = WithFields("PRINTDATE");
        fixture.Rewrite("docProps/core.xml", core => core.Root!.Elements(Cp + "lastPrinted").Remove());
        var details = fixture.Edit(new { update_fields = "all" });
        Assert.Equal("STALE", Result(fixture, 1));
        Assert.Contains("the document has no print date", details);
    }

    [Fact]
    public void Target_UpdatesOnlyThatParagraph()
    {
        using var fixture = WithFields("TITLE", "TITLE");
        fixture.Edit(new { update_fields = Id(2) });
        Assert.Equal("STALE", Result(fixture, 1));
        Assert.Equal("Real Title", Result(fixture, 2));
    }

    [Fact]
    public void SetMetadataEarlierInTheBatch_IsShown()
    {
        using var fixture = WithFields("TITLE");
        fixture.Edit(new { set_metadata = new { title = "Renamed" } }, new { update_fields = "all" });
        Assert.Equal("Renamed", Result(fixture, 1));
    }

    [Fact]
    public void Seq_IsRenumbered()
    {
        using var fixture = WithFields("SEQ Figure", "SEQ Figure", "SEQ Figure \\h");
        fixture.Edit(new { update_fields = "all" });
        Assert.Equal("1", Result(fixture, 1));
        Assert.Equal("2", Result(fixture, 2));
        Assert.Equal("STALE", Result(fixture, 3));
    }

    [Fact]
    public void ResultWithMoreThanText_IsNotRewritten()
    {
        using var fixture = WithFields("TITLE");
        fixture.Rewrite("word/document.xml", document =>
        {
            var paragraph = document.Descendants(W + "p").Single(p => p.Attribute(W14 + "paraId")?.Value == Id(1));
            paragraph.Descendants(W + "t").Single().AddAfterSelf(new XElement(W + "tab"));
        });
        var details = fixture.Edit(new { update_fields = "all" });
        Assert.Equal("STALE", Result(fixture, 1));
        Assert.Contains("more than plain text", details);
    }

    [Fact]
    public void FieldsInHeaders_AreUpdated()
    {
        using var fixture = WithFields();
        fixture.Edit(new { set_header = "default", content = "Printed {DATE}" });
        string headerPart;
        using (var archive = System.IO.Compression.ZipFile.OpenRead(fixture.Path))
            headerPart = archive.Entries.Select(e => e.FullName)
                .Single(n => n.StartsWith("word/header", StringComparison.Ordinal) && n.EndsWith(".xml", StringComparison.Ordinal));
        string ResultText() => string.Concat(fixture.Read(headerPart).Descendants(W + "t").Select(t => t.Value));
        var today = ResultText();
        fixture.Rewrite(headerPart, header => header.Descendants(W + "t").Last().Value = "STALE");
        Assert.EndsWith("STALE", ResultText());

        fixture.Edit(new { update_fields = "all" });
        Assert.Equal(today, ResultText());
    }

    [Fact]
    public void DryRun_ChangesNothing()
    {
        using var fixture = WithFields("TITLE");
        var bytes = File.ReadAllBytes(fixture.Path);
        using var services = Program.BuildDirectServices();
        var response = services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(new
        {
            tool = "edit", @params = new { source = fixture.Path, dry_run = true, commands = new object[] { new { update_fields = "all" } } }
        }));
        Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);
        Assert.Equal(bytes, File.ReadAllBytes(fixture.Path));
    }

    [Fact]
    public void UnknownOption_IsRejected()
    {
        using var fixture = WithFields("TITLE");
        fixture.EditFails("", new { update_fields = "all", levels = "1-3" });
    }
}
