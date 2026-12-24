using DocuPatch.Engine;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocuPatch.Tests;

public class DirectRunnerValidationTests
{
    private readonly DirectRunner _runner = new(
        NullLogger<DirectRunner>.Instance,
        null!,
        null!,
        null!,
        null!);

    [Theory]
    [InlineData("[]", "request must be a JSON object")]
    [InlineData("{\"tool\":\"help\",\"extra\":true}", "Unknown key 'extra'")]
    [InlineData("{\"tool\":\"help\",\"params\":[]}", "parameters for tool 'help' must be a JSON object")]
    [InlineData("{\"tool\":\"help\",\"params\":{\"command\":42}}", "'command' must be a string")]
    [InlineData("{\"tool\":\"explore\",\"params\":{\"source\":\"ignored.docx\",\"view\":42}}", "'view' must be a string")]
    [InlineData("{\"tool\":\"explore\",\"params\":{\"source\":\"ignored.docx\",\"bogus\":true}}", "Unknown key 'bogus'")]
    [InlineData("{\"tool\":\"explore\",\"params\":{\"source\":\"ignored.docx\",\"targets\":[\"A\",42]}}", "'targets' must contain only strings")]
    [InlineData("{\"tool\":\"explore\",\"params\":{\"source\":\"ignored.docx\",\"page\":\"2\"}}", "'page' must be an integer")]
    [InlineData("{\"tool\":\"repair\",\"params\":{\"source\":\"ignored.docx\"}}", "Unknown tool")]
    public void Execute_RejectsMalformedOrAmbiguousRequests(string request, string expectedMessage)
    {
        var response = _runner.Execute(request);

        Assert.False(response.Ok);
        Assert.Equal("INVALID_COMMAND", response.ErrorInfo?.Code);
        Assert.Contains(expectedMessage, response.ErrorInfo?.Message, StringComparison.OrdinalIgnoreCase);
    }
}
