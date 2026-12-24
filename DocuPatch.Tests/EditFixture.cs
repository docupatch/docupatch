using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

/// <summary>
/// Shared test fixture: a disposable copy of the blank template driven through the direct runner,
/// with helpers to read and rewrite package parts.
/// </summary>
internal sealed class EditFixture : IDisposable
{
    public static readonly XNamespace W = Namespaces.W;
    public static readonly XNamespace W14 = Namespaces.W14;

    private readonly string _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"docupatch-fixture-{Guid.NewGuid():N}");
    private readonly ServiceProvider _services = Program.BuildDirectServices();

    public string Path { get; }

    public EditFixture()
    {
        Directory.CreateDirectory(_directory);
        Path = System.IO.Path.Combine(_directory, "fixture.docx");
        File.Copy(System.IO.Path.Combine(AppContext.BaseDirectory, "blank.docx"), Path);
    }

    public DirectResponse TryEdit(params object[] commands) =>
        _services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(new
        {
            tool = "edit", @params = new { source = Path, commands }
        }));

    /// <summary>Edits another document with this fixture's services.</summary>
    public DirectResponse TryEditAt(string source, params object[] commands) =>
        _services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(new
        {
            tool = "edit", @params = new { source, commands }
        }));

    /// <summary>Edits this document with extra edit parameters (for example output and overwrite).</summary>
    public DirectResponse TryEditWith(object parameters, params object[] commands)
    {
        var merged = JsonSerializer.SerializeToNode(parameters)!.AsObject();
        merged["source"] = Path;
        merged["commands"] = JsonSerializer.SerializeToNode(commands);
        return _services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(new { tool = "edit", @params = merged }));
    }

    public string Edit(params object[] commands)
    {
        var result = TryEdit(commands);
        Assert.True(result.Ok, result.ErrorInfo?.Message ?? result.Result);
        return result.Result ?? "";
    }

    /// <summary>Asserts the batch fails with a message containing <paramref name="expectedMessage"/> and leaves the file unchanged.</summary>
    public string EditFails(string expectedMessage, params object[] commands)
    {
        var before = File.ReadAllBytes(Path);
        var result = TryEdit(commands);
        Assert.False(result.Ok, result.Result);
        var message = (result.ErrorInfo?.Message ?? "") + "\n" + result.Result;
        Assert.Contains(expectedMessage, message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, File.ReadAllBytes(Path));
        return message;
    }

    public string Explore(string view = "full", string? target = null)
    {
        using var services = Program.BuildDirectServices();
        var parameters = new Dictionary<string, object> { ["source"] = Path, ["view"] = view };
        if (target != null)
            parameters["target"] = target;
        var response = services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(new
        {
            tool = "explore", @params = parameters
        }));
        Assert.True(response.Ok, response.ErrorInfo?.Message ?? response.Result);
        return response.Result!;
    }

    /// <summary>Explore's text whether or not it succeeded.</summary>
    public string ExploreRaw()
    {
        var response = _services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(new
        {
            tool = "explore", @params = new { source = Path, refresh = true }
        }));
        return (response.ErrorInfo?.Message ?? "") + "\n" + response.Result;
    }

    public XDocument Read(string part)
    {
        using var archive = ZipFile.OpenRead(Path);
        using var stream = archive.GetEntry(part)!.Open();
        return XDocument.Load(stream);
    }

    public bool HasPart(string part)
    {
        using var archive = ZipFile.OpenRead(Path);
        return archive.GetEntry(part) != null;
    }

    public void Rewrite(string part, Action<XDocument> edit)
    {
        var xml = Read(part);
        edit(xml);
        using var archive = ZipFile.Open(Path, ZipArchiveMode.Update);
        archive.GetEntry(part)!.Delete();
        using var stream = archive.CreateEntry(part).Open();
        xml.Save(stream);
    }

    public XElement Paragraph(string text) =>
        Read("word/document.xml").Descendants(W + "p").Single(p => p.Value == text);

    public string ParagraphId(string text) => Paragraph(text).Attribute(W14 + "paraId")!.Value;

    /// <summary>Row IDs of the first table in the body.</summary>
    public List<string> RowIds() =>
        Read("word/document.xml").Descendants(W + "tbl").First().Elements(W + "tr")
            .Select(r => r.Attribute(W14 + "paraId")!.Value).ToList();

    public void Dispose()
    {
        _services.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
    }
}

