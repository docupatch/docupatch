using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace DocuPatch.Tests;

/// <summary>
/// Regressions from the November 2026 review: equation validation and the direct-mode protocol.
/// </summary>
public class MathAndDirectModeReviewRound3Tests
{
    private static readonly XNamespace M = "http://schemas.openxmlformats.org/officeDocument/2006/math";

    private static string Delimiter(string endChr) =>
        "<m:oMath><m:d><m:dPr><m:begChr m:val=\"{\"/><m:endChr m:val=\"" + endChr + "\"/></m:dPr>" +
        "<m:e><m:r><m:t>x</m:t></m:r></m:e></m:d></m:oMath>";

    [Fact]
    public void AddMath_AcceptsAnEmptyDelimiterCharacter()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Piecewise" });

        fixture.Edit(new { add_math = fixture.ParagraphId("Piecewise"), omml = Delimiter("") });

        var endChr = fixture.Read("word/document.xml").Descendants(M + "endChr").Single();
        Assert.Equal("", endChr.Attribute(M + "val")!.Value);
    }

    [Fact]
    public void AddMath_StillRejectsADelimiterOfSeveralCharacters()
    {
        using var fixture = new EditFixture();
        fixture.Edit(new { p = "Piecewise" });

        fixture.EditFails("is not valid for m:endChr", new { add_math = fixture.ParagraphId("Piecewise"), omml = Delimiter("))") });
    }

    [Theory]
    [InlineData("dryRun", "dry_run")]
    [InlineData("preserveLayout", "preserve_layout")]
    public void DirectMode_RejectsBothSpellingsOfOneParameter(string camel, string snake)
    {
        using var fixture = new EditFixture();
        var before = File.ReadAllBytes(fixture.Path);
        using var services = Program.BuildDirectServices();
        var request = new Dictionary<string, object>
        {
            ["tool"] = "edit",
            ["params"] = new Dictionary<string, object>
            {
                ["source"] = fixture.Path,
                ["commands"] = new[] { new { p = "SHOULD NOT BE SAVED" } },
                [camel] = true,
                [snake] = false
            }
        };

        var response = services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(request));

        Assert.False(response.Ok);
        Assert.Contains("are the same parameter", response.ErrorInfo?.Message + response.Result);
        Assert.Equal(before, File.ReadAllBytes(fixture.Path));
    }

    [Fact]
    public void DirectMode_DryRunInEitherSpelling_DoesNotSave()
    {
        foreach (var name in new[] { "dryRun", "dry_run" })
        {
            using var fixture = new EditFixture();
            var before = File.ReadAllBytes(fixture.Path);
            using var services = Program.BuildDirectServices();
            var request = new Dictionary<string, object>
            {
                ["tool"] = "edit",
                ["params"] = new Dictionary<string, object>
                {
                    ["source"] = fixture.Path,
                    ["commands"] = new[] { new { p = "not saved" } },
                    [name] = true
                }
            };

            var response = services.GetRequiredService<DirectRunner>().Execute(JsonSerializer.Serialize(request));

            Assert.True(response.Ok, response.ErrorInfo?.Message);
            Assert.Equal(before, File.ReadAllBytes(fixture.Path));
        }
    }

    [Fact]
    public async Task DirectMode_WritesResponsesAsUtf8()
    {
        // The process is launched through its own host so stdout is a real redirected pipe.
        var host = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "DocuPatch.exe" : "DocuPatch");
        if (!File.Exists(host)) return;

        const string text = "café → 日本語 “quoted” ✓";
        var start = new ProcessStartInfo(host, "--direct")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var process = Process.Start(start)!;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();

        // A missing document is reported with its path, so the response carries the text back.
        var request = JsonSerializer.Serialize(new { tool = "explore", @params = new { source = $"missing {text}.docx" } },
            new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        var requestBytes = new UTF8Encoding(false).GetBytes(request + "\n");
        await process.StandardInput.BaseStream.WriteAsync(requestBytes);
        process.StandardInput.Close();

        using var captured = new MemoryStream();
        var read = process.StandardOutput.BaseStream.CopyToAsync(captured);
        Assert.Same(read, await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(60))));
        await process.WaitForExitAsync();

        // Strict decoding fails on any byte sequence that is not UTF-8.
        var response = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(captured.ToArray());
        Assert.Contains(text, response);
        using var json = JsonDocument.Parse(response);
        Assert.False(json.RootElement.GetProperty("ok").GetBoolean());
    }
}
