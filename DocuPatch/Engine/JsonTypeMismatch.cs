namespace DocuPatch.Engine;

/// <summary>
/// System.Text.Json throws InvalidOperationException when a value is read as the wrong kind
/// ("start": "3" read as a number). Reaching a command with such a value is a mistake in the
/// request, so it is reported as an invalid command rather than as an internal error.
/// </summary>
public static class JsonTypeMismatch
{
    private const string Prefix = "The requested operation requires an element of type '";

    public const string Suggestion =
        "Check the option types in help for this command: numbers and true/false are written without quotes. Nothing was saved.";

    /// <summary>The message to report, or null when <paramref name="exception"/> is not a JSON type mismatch.</summary>
    public static string? Describe(Exception exception)
    {
        // A lone surrogate such as "\ud800" is valid JSON syntax but not text.
        if (exception is InvalidOperationException && exception.Message.StartsWith("Cannot read incomplete UTF-16", StringComparison.Ordinal))
            return "A text value contains an unpaired surrogate, which is not valid text";
        if (exception is not InvalidOperationException || !exception.Message.StartsWith(Prefix, StringComparison.Ordinal))
            return null;
        var rest = exception.Message[Prefix.Length..];
        var expected = rest[..rest.IndexOf('\'')];
        var actualStart = rest.IndexOf("type '", StringComparison.Ordinal);
        var actual = actualStart >= 0 ? rest[(actualStart + 6)..].TrimEnd('.', '\'') : null;
        return $"An option has the wrong JSON type: expected {Name(expected)}" +
               (actual != null ? $", got {Name(actual)}" : "");
    }

    private static string Name(string kind) => kind switch
    {
        "Number" => "a number",
        "String" => "text",
        "True" or "False" or "Boolean" => "true or false",
        "Array" => "an array",
        "Object" => "an object",
        "Null" => "null",
        _ => kind
    };
}
