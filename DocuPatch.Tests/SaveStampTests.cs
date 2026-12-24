using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

/// <summary>
/// A save that changes the document records itself in docProps/core.xml as Word and LibreOffice do:
/// dcterms:modified becomes the save time and cp:revision counts up by one.
/// </summary>
public class SaveStampTests
{
    private static readonly XNamespace Cp = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
    private static readonly XNamespace DcTerms = "http://purl.org/dc/terms/";
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    private static XElement Core(EditFixture fixture) => fixture.Read("docProps/core.xml").Root!;

    private static void Backdate(EditFixture fixture, string revision = "7") =>
        fixture.Rewrite("docProps/core.xml", core =>
        {
            var root = core.Root!;
            root.Element(DcTerms + "modified")?.Remove();
            root.Element(Cp + "revision")?.Remove();
            root.Add(new XElement(DcTerms + "modified", new XAttribute(Xsi + "type", "dcterms:W3CDTF"), "2026-11-09T08:00:00Z"));
            root.Add(new XElement(Cp + "revision", revision));
            root.Add(new XElement(Cp + "lastModifiedBy", "Template Author"));
        });

    private static DateTime Modified(XElement core) =>
        DateTime.Parse(core.Element(DcTerms + "modified")!.Value, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    [Fact]
    public void Edit_StampsModifiedAndCountsRevision()
    {
        using var fixture = new EditFixture();
        Backdate(fixture);
        var before = DateTime.UtcNow.AddSeconds(-1);

        fixture.Edit(new { p = "first" });
        var core = Core(fixture);
        Assert.InRange(Modified(core), before, DateTime.UtcNow.AddSeconds(1));
        Assert.Equal("dcterms:W3CDTF", core.Element(DcTerms + "modified")!.Attribute(Xsi + "type")?.Value);
        Assert.Equal("8", core.Element(Cp + "revision")?.Value);
        // DocuPatch does not know the user's Office name, so the last editor's name is left as it was.
        Assert.Equal("Template Author", core.Element(Cp + "lastModifiedBy")?.Value);

        // The cached structure carries the stamp forward: the next save counts from 8, not 7.
        fixture.Edit(new { p = "second" });
        Assert.Equal("9", Core(fixture).Element(Cp + "revision")?.Value);
    }

    [Fact]
    public void Edit_WithMissingOrUnreadableRevision_StartsAtOne()
    {
        using var fixture = new EditFixture();
        Backdate(fixture, revision: "not a number");
        fixture.Edit(new { p = "x" });
        Assert.Equal("1", Core(fixture).Element(Cp + "revision")?.Value);
    }

    [Fact]
    public void SetMetadata_AlsoStampsTheSave()
    {
        using var fixture = new EditFixture();
        Backdate(fixture);
        fixture.Edit(new { set_metadata = new { title = "Report" } });
        var core = Core(fixture);
        Assert.InRange(Modified(core), DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddSeconds(1));
        Assert.Equal("8", core.Element(Cp + "revision")?.Value);
    }

    [Fact]
    public void DryRun_LeavesFileAndPropertiesUnchanged()
    {
        using var fixture = new EditFixture();
        Backdate(fixture);
        var bytes = File.ReadAllBytes(fixture.Path);

        using var services = Program.BuildDirectServices();
        var response = services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(new
        {
            tool = "edit", @params = new { source = fixture.Path, dry_run = true, commands = new object[] { new { p = "x" } } }
        }));
        Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);
        Assert.Equal(bytes, File.ReadAllBytes(fixture.Path));

        // A real save after the dry run counts one save, not two.
        fixture.Edit(new { p = "y" });
        Assert.Equal("8", Core(fixture).Element(Cp + "revision")?.Value);
    }

    [Fact]
    public void FailedBatch_LeavesFileUnchanged()
    {
        using var fixture = new EditFixture();
        Backdate(fixture);
        fixture.EditFails("", new { p = "x" }, new { delete = "NOSUCHID" });
        Assert.Equal("7", Core(fixture).Element(Cp + "revision")?.Value);
    }

    [Fact]
    public void TemplateCreation_FirstSaveIsRevisionOne()
    {
        using var fixture = new EditFixture();
        var output = Path.Combine(Path.GetDirectoryName(fixture.Path)!, "fresh.docx");
        using var services = Program.BuildDirectServices();
        var response = services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(new
        {
            tool = "edit", @params = new { source = output, template = "blank", commands = new object[] { new { p = "x" } } }
        }));
        Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);
        using var archive = System.IO.Compression.ZipFile.OpenRead(output);
        using var stream = archive.GetEntry("docProps/core.xml")!.Open();
        var core = XDocument.Load(stream).Root!;
        Assert.Equal("1", core.Element(Cp + "revision")?.Value);
        Assert.InRange(Modified(core), DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddSeconds(1));
    }
}
