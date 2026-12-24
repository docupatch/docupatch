using System.Text.Json;
using System.Text.Json.Serialization;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using DocuPatch.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Engine;

/// <summary>
/// Direct runner for invoking MCP tools without the MCP protocol.
/// Supports both single-command and session (multi-command) modes.
///
/// Design decisions:
/// - Uses DI-resolved tools directly (no dispatch duplication)
/// - Preserves DocumentCache in session mode for ID stability
/// - Logs to stderr, responses to stdout
/// - Matches MCP tool signatures exactly
/// - Supports --json-output flag for machine-readable edit results (for GUI API)
/// </summary>
public class DirectRunner
{
    private static readonly HashSet<string> RequestKeys = new(StringComparer.Ordinal)
    {
        "tool", "params"
    };

    private static readonly IReadOnlyDictionary<string, HashSet<string>> ToolParameterKeys =
        new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["explore"] = new(StringComparer.Ordinal)
            {
                "source", "view", "target", "targets", "refresh", "include_unused", "includeUnused", "page",
                "rows", "match", "compact"
            },
            ["edit"] = new(StringComparer.Ordinal)
            {
                "source", "commands", "output", "template", "dry_run", "dryRun",
                "preserve_layout", "preserveLayout", "refresh", "overwrite",
                "track_changes", "trackChanges", "author"
            },
            ["help"] = new(StringComparer.Ordinal)
            {
                "command", "topic"
            },
            // Direct-mode alias for template action "fill" (scripted template fill).
            ["fill"] = new(StringComparer.Ordinal)
            {
                "source", "output", "data", "data_file", "dataFile", "overwrite", "dry_run", "dryRun"
            },
            // Same tool as the MCP "template" tool: inspect, validate, fill, export.
            ["template"] = new(StringComparer.Ordinal)
            {
                "action", "source", "output", "data", "data_file", "dataFile", "overwrite", "dry_run", "dryRun"
            }
        };

    private readonly ILogger<DirectRunner> _logger;
    private readonly ExploreTool _exploreTool;
    private readonly EditTool _editTool;
    private readonly HelpTool _helpTool;
    private readonly IServiceProvider _services;

    /// <summary>
    /// When true, edit tool returns structured JSON instead of markdown.
    /// Set via --json-output flag for GUI API integration.
    /// </summary>
    public bool JsonOutputMode { get; set; }

    public DirectRunner(
        ILogger<DirectRunner> logger,
        ExploreTool exploreTool,
        EditTool editTool,
        HelpTool helpTool,
        IServiceProvider services)
    {
        _logger = logger;
        _exploreTool = exploreTool;
        _editTool = editTool;
        _helpTool = helpTool;
        _services = services;
    }

    /// <summary>
    /// Runs a single command from JSON input.
    /// </summary>
    /// <param name="jsonInput">JSON request with tool name and params</param>
    /// <returns>JSON response</returns>
    public DirectResponse Execute(string jsonInput)
    {
        if (string.IsNullOrWhiteSpace(jsonInput))
        {
            return DirectResponse.CreateError("NO_INPUT",
                "No input provided. Pipe JSON to stdin.",
                "Example: echo '{\"tool\":\"explore\",\"params\":{\"source\":\"doc.docx\"}}' | dotnet run");
        }

        JsonElement request;
        try
        {
            using var document = JsonDocument.Parse(jsonInput);
            request = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "[STAGE] DirectRunner.Error: [INVALID_JSON]");
            return DirectResponse.CreateError("INVALID_JSON", $"Invalid JSON: {ex.Message}");
        }

        return ExecuteRequest(request);
    }

    /// <summary>
    /// Executes a parsed JSON request.
    /// </summary>
    private DirectResponse ExecuteRequest(JsonElement request)
    {
        try
        {
            ValidateObject(request, RequestKeys, "request");

            if (!request.TryGetProperty("tool", out var toolEl))
            {
                throw new InvalidCommandException(
                    "Request must have a 'tool' property",
                    "Example: {\"tool\":\"explore\",\"params\":{\"source\":\"doc.docx\"}}");
            }

            if (toolEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(toolEl.GetString()))
            {
                throw new InvalidCommandException("'tool' must be a non-empty string");
            }

            var toolName = toolEl.GetString()!.ToLowerInvariant();
            if (!ToolParameterKeys.TryGetValue(toolName, out var allowedParameterKeys))
            {
                throw new InvalidCommandException($"Unknown tool: '{toolName}'",
                    "Available tools: explore, edit, template, fill, help");
            }

            JsonElement paramsEl = default;
            if (request.TryGetProperty("params", out var p))
            {
                ValidateObject(p, allowedParameterKeys, $"parameters for tool '{toolName}'");
                paramsEl = p;
            }

            _logger.LogInformation("[STAGE] DirectRunner.Execute: tool={Tool}", toolName);

            var startTime = DateTime.UtcNow;
            if (toolName == "fill")
            {
                var fillResult = ExecuteFill(paramsEl);
                var fillElapsed = (DateTime.UtcNow - startTime).TotalMilliseconds;
                _logger.LogInformation("[STAGE] DirectRunner.Complete: tool={Tool}, elapsed={Elapsed}ms", toolName, fillElapsed);
                return JsonOutputMode
                    ? DirectResponse.CreateStructuredSuccess(fillResult, toolName, fillElapsed)
                    : DirectResponse.CreateSuccess(fillResult.ToText(), toolName, fillElapsed);
            }

            if (toolName == "template")
            {
                var templateResult = ExecuteTemplate(paramsEl);
                var templateElapsed = (DateTime.UtcNow - startTime).TotalMilliseconds;
                _logger.LogInformation("[STAGE] DirectRunner.Complete: tool={Tool}, elapsed={Elapsed}ms", toolName, templateElapsed);
                if (templateResult is TemplateFillResult templateFill)
                {
                    return JsonOutputMode
                        ? DirectResponse.CreateStructuredSuccess(templateFill, toolName, templateElapsed)
                        : DirectResponse.CreateSuccess(templateFill.ToText(), toolName, templateElapsed);
                }

                return DirectResponse.CreateSuccess((string)templateResult, toolName, templateElapsed);
            }

            if (toolName == "edit" && JsonOutputMode)
            {
                var editResult = ExecuteEditWithResult(paramsEl);
                var editElapsed = (DateTime.UtcNow - startTime).TotalMilliseconds;
                return DirectResponse.CreateStructuredToolResult(editResult, toolName, editElapsed);
            }

            string result = toolName switch
            {
                "explore" => ExecuteExplore(paramsEl),
                "edit" => ExecuteEdit(paramsEl),
                "help" => ExecuteHelpTool(paramsEl),
                _ => throw new InvalidOperationException($"Unhandled tool: '{toolName}'")
            };
            var elapsed = (DateTime.UtcNow - startTime).TotalMilliseconds;

            // Check if the result is an error formatted by ErrorFormatter
            // (starts with ✗ error marker)
            if (result.TrimStart().StartsWith("✗"))
            {
                return DirectResponse.CreateToolError(result, toolName, elapsed);
            }

            _logger.LogInformation("[STAGE] DirectRunner.Complete: tool={Tool}, elapsed={Elapsed}ms", toolName, elapsed);
            return DirectResponse.CreateSuccess(result, toolName, elapsed);
        }
        catch (DocuPatchException ex)
        {
            _logger.LogError(ex, "[STAGE] DirectRunner.Error: [{ErrorCode}] {Message}", ex.ErrorCode, ex.Message);
            return DirectResponse.FromException(ex);
        }
        catch (Exception ex) when (FileLockedException.From(ex) is { } locked)
        {
            _logger.LogWarning("[STAGE] DirectRunner.Error: [FILE_LOCKED] {Message}", locked.Message);
            return DirectResponse.FromException(locked);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[STAGE] DirectRunner.Error: [INTERNAL_ERROR]");
            return DirectResponse.CreateError("INTERNAL_ERROR", ex.Message);
        }
    }

    private string ExecuteExplore(JsonElement paramsEl)
    {
        var source = GetRequiredString(paramsEl, "source");
        var view = GetOptionalString(paramsEl, "view");
        var target = GetOptionalString(paramsEl, "target");
        var targets = GetOptionalStringArray(paramsEl, "targets");
        var refresh = GetOptionalBool(paramsEl, "refresh") ?? false;
        var includeUnused = GetOptionalBool(paramsEl, "include_unused", "includeUnused") ?? false;

        var page = GetOptionalInt(paramsEl, "page");
        var rows = GetOptionalString(paramsEl, "rows");
        var match = GetOptionalString(paramsEl, "match");
        var compact = GetOptionalBool(paramsEl, "compact") ?? false;

        return _exploreTool.Explore(source, view, target, targets, refresh, includeUnused, page, rows, match, compact);
    }

    private string ExecuteEdit(JsonElement paramsEl)
    {
        var parameters = GetEditParameters(paramsEl);
        return _editTool.Edit(
            parameters.Source,
            parameters.Commands,
            parameters.Output,
            parameters.Template,
            parameters.DryRun,
            parameters.PreserveLayout,
            parameters.Refresh,
            parameters.Overwrite,
            parameters.TrackChanges,
            parameters.Author);
    }

    private EditResult ExecuteEditWithResult(JsonElement paramsEl)
    {
        var parameters = GetEditParameters(paramsEl);
        return _editTool.EditWithResult(
            parameters.Source,
            parameters.Commands,
            parameters.Output,
            parameters.Template,
            parameters.DryRun,
            parameters.PreserveLayout,
            parameters.Refresh,
            parameters.Overwrite,
            parameters.TrackChanges,
            parameters.Author);
    }

    private static (string Source, JsonElement Commands, string? Output, string? Template,
        bool DryRun, bool PreserveLayout, bool Refresh, bool Overwrite, bool TrackChanges, string? Author) GetEditParameters(JsonElement paramsEl)
    {
        return (
            GetRequiredString(paramsEl, "source"),
            GetRequired(paramsEl, "commands"),
            GetOptionalString(paramsEl, "output"),
            GetOptionalString(paramsEl, "template"),
            GetOptionalBool(paramsEl, "dry_run", "dryRun") ?? false,
            GetOptionalBool(paramsEl, "preserve_layout", "preserveLayout") ?? false,
            GetOptionalBool(paramsEl, "refresh") ?? false,
            GetOptionalBool(paramsEl, "overwrite") ?? false,
            GetOptionalBool(paramsEl, "track_changes", "trackChanges") ?? false,
            GetOptionalString(paramsEl, "author"));
    }

    /// <summary>
    /// Template fill: {"tool":"fill","params":{"source":"template.docx","data_file":"data.json","output":"out.docx"}}.
    /// Parameters are checked before the tool is resolved.
    /// </summary>
    private TemplateFillResult ExecuteFill(JsonElement paramsEl)
    {
        var source = GetRequiredString(paramsEl, "source");
        var output = GetRequiredString(paramsEl, "output");
        var data = GetOptionalDataObject(paramsEl);

        var dataFile = GetOptionalString(paramsEl, "data_file", "dataFile");
        if (data.HasValue == (dataFile != null))
        {
            throw new InvalidCommandException(
                "Give exactly one of 'data' (an inline JSON object) or 'data_file' (a path to a JSON file)",
                "Nothing was written.");
        }

        var overwrite = GetOptionalBool(paramsEl, "overwrite") ?? false;
        var dryRun = GetOptionalBool(paramsEl, "dry_run", "dryRun") ?? false;

        var tool = _services.GetRequiredService<FillTool>();
        return tool.Fill(source, output, data, dataFile, overwrite, dryRun);
    }

    /// <summary>
    /// Template tool, same actions as MCP: {"tool":"template","params":{"action":"inspect","source":"t.docx"}}.
    /// Returns a <see cref="TemplateFillResult"/> (fill, validate) or a string (inspect, export).
    /// Parameters are checked here, before any file is touched: unknown action first, then data rules.
    /// inspect may carry inline 'data' as a shape hint only; export takes neither data nor overwrite.
    /// </summary>
    private object ExecuteTemplate(JsonElement paramsEl)
    {
        var action = GetRequiredString(paramsEl, "action");
        var actionName = action.Trim().ToLowerInvariant();
        if (!TemplateTool.Actions.Contains(actionName))
        {
            throw new InvalidCommandException(
                $"Unknown template action '{action}'",
                $"Use one of: {string.Join(", ", TemplateTool.Actions)}. Nothing was changed.");
        }

        var source = GetRequiredString(paramsEl, "source");
        var output = GetOptionalString(paramsEl, "output");
        var data = GetOptionalDataObject(paramsEl);
        var dataFile = GetOptionalString(paramsEl, "data_file", "dataFile");
        var overwrite = GetOptionalBool(paramsEl, "overwrite") ?? false;
        var dryRun = GetOptionalBool(paramsEl, "dry_run", "dryRun") ?? false;

        var needsData = actionName is "fill" or "validate";
        if (needsData && data.HasValue == (dataFile != null))
        {
            throw new InvalidCommandException(
                "Give exactly one of 'data' (an inline JSON object) or 'data_file' (a path to a JSON file)",
                "Nothing was written.");
        }

        var tool = ActivatorUtilities.CreateInstance<TemplateTool>(_services);
        return tool.Run(actionName, source, data, dataFile, output, overwrite, dryRun);
    }

    /// <summary>Optional 'data' parameter; when present it must be a JSON object (null is not accepted).</summary>
    private static JsonElement? GetOptionalDataObject(JsonElement paramsEl)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object || !paramsEl.TryGetProperty("data", out var dataEl))
            return null;

        if (dataEl.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidCommandException("'data' must be a JSON object",
                "Give the values inline as an object, or put them in a JSON file and pass 'data_file'.");
        }

        return dataEl;
    }

    private string ExecuteHelpTool(JsonElement paramsEl)
    {
        var command = GetOptionalString(paramsEl, "command")
                   ?? GetOptionalString(paramsEl, "topic"); // Backwards compat
        return _helpTool.GetHelp(command);
    }

    #region Parameter Helpers

    private static void ValidateObject(JsonElement element, HashSet<string> allowedKeys, string context)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidCommandException($"The {context} must be a JSON object");
        }

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!seenKeys.Add(property.Name))
            {
                throw new InvalidCommandException(
                    $"Duplicate key '{property.Name}' in {context}",
                    "Provide each key exactly once");
            }

            if (!allowedKeys.Contains(property.Name))
            {
                throw new InvalidCommandException(
                    $"Unknown key '{property.Name}' in {context}",
                    property.Name,
                    null,
                    allowedKeys.OrderBy(key => key));
            }
        }
    }

    private static string GetRequiredString(JsonElement paramsEl, string name)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object)
            throw new InvalidCommandException($"'{name}' parameter is required");

        if (!paramsEl.TryGetProperty(name, out var val))
            throw new InvalidCommandException($"'{name}' parameter is required");

        if (val.ValueKind != JsonValueKind.String)
            throw new InvalidCommandException($"'{name}' must be a string");

        return val.GetString()!;
    }

    private static JsonElement GetRequired(JsonElement paramsEl, string name)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object)
            throw new InvalidCommandException($"'{name}' parameter is required");

        if (!paramsEl.TryGetProperty(name, out var val))
            throw new InvalidCommandException($"'{name}' parameter is required");

        return val;
    }

    private static string? GetOptionalString(JsonElement paramsEl, string name)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object) return null;
        if (!paramsEl.TryGetProperty(name, out var val)) return null;
        if (val.ValueKind != JsonValueKind.String)
            throw new InvalidCommandException($"'{name}' must be a string");
        return val.GetString();
    }

    /// <summary>A string that may be spelled <paramref name="name"/> or <paramref name="alias"/>; giving both is rejected.</summary>
    private static string? GetOptionalString(JsonElement paramsEl, string name, string alias)
    {
        var value = GetOptionalString(paramsEl, name);
        var aliasValue = GetOptionalString(paramsEl, alias);
        if (value != null && aliasValue != null)
            throw new InvalidCommandException(
                $"Parameters '{name}' and '{alias}' are the same parameter; pass only one",
                "Nothing was changed.");
        return value ?? aliasValue;
    }

    private static string[]? GetOptionalStringArray(JsonElement paramsEl, string name)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object) return null;
        if (!paramsEl.TryGetProperty(name, out var val)) return null;
        if (val.ValueKind != JsonValueKind.Array)
            throw new InvalidCommandException($"'{name}' must be an array of strings");

        var values = new List<string>();
        foreach (var item in val.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw new InvalidCommandException($"'{name}' must contain only strings");
            values.Add(item.GetString()!);
        }

        return values.ToArray();
    }

    private static bool? GetOptionalBool(JsonElement paramsEl, string name)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object) return null;
        if (!paramsEl.TryGetProperty(name, out var val)) return null;
        if (val.ValueKind == JsonValueKind.True) return true;
        if (val.ValueKind == JsonValueKind.False) return false;
        throw new InvalidCommandException($"'{name}' must be a boolean");
    }

    /// <summary>
    /// Reads a boolean that may be spelled <paramref name="name"/> or <paramref name="alias"/>. Giving
    /// both is rejected, as the MCP tool does: silently preferring one let "dryRun": true with
    /// "dry_run": false save the document.
    /// </summary>
    private static bool? GetOptionalBool(JsonElement paramsEl, string name, string alias)
    {
        var value = GetOptionalBool(paramsEl, name);
        var aliasValue = GetOptionalBool(paramsEl, alias);
        if (value.HasValue && aliasValue.HasValue)
            throw new InvalidCommandException(
                $"Parameters '{name}' and '{alias}' are the same parameter; pass only one",
                "Nothing was changed.");
        return value ?? aliasValue;
    }

    private static int? GetOptionalInt(JsonElement paramsEl, string name)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object) return null;
        if (!paramsEl.TryGetProperty(name, out var val)) return null;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var number)) return number;
        throw new InvalidCommandException($"'{name}' must be an integer");
    }

    #endregion
}

/// <summary>
/// Response structure for direct mode commands.
/// Designed for JSON serialization.
/// </summary>
public class DirectResponse
{
    public bool Ok { get; init; }
    [JsonIgnore]
    public string? Result { get; init; }
    [JsonIgnore]
    public JsonElement? StructuredResult { get; init; }
    [JsonPropertyName("result")]
    public object? SerializableResult => StructuredResult.HasValue ? StructuredResult.Value : Result;
    public DirectResponseMetadata? Metadata { get; init; }
    public DirectResponseError? ErrorInfo { get; init; }

    public static DirectResponse CreateSuccess(string result, string tool, double executionTimeMs)
    {
        return new DirectResponse
        {
            Ok = true,
            Result = result,
            Metadata = new DirectResponseMetadata
            {
                Tool = tool,
                ExecutionTimeMs = executionTimeMs
            }
        };
    }

    /// <summary>
    /// Creates a response for when the tool executed but returned an error message.
    /// </summary>
    public static DirectResponse CreateToolError(string errorResult, string tool, double executionTimeMs)
    {
        return new DirectResponse
        {
            Ok = false,
            Result = errorResult,
            ErrorInfo = ParseToolError(errorResult),
            Metadata = new DirectResponseMetadata
            {
                Tool = tool,
                ExecutionTimeMs = executionTimeMs
            }
        };
    }

    public static DirectResponse CreateStructuredToolResult(
        EditResult editResult,
        string tool,
        double executionTimeMs)
    {
        var serializerOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        var structuredResult = JsonSerializer.SerializeToElement(editResult.ToJsonObject(), serializerOptions);

        return new DirectResponse
        {
            Ok = editResult.Error == null && editResult.Failed.Count == 0,
            Result = structuredResult.GetRawText(),
            StructuredResult = structuredResult,
            ErrorInfo = editResult.Error != null
                ? new DirectResponseError { Code = editResult.ErrorCode ?? "EDIT_FAILED", Message = editResult.Error, Suggestion = editResult.ErrorSuggestion }
                : editResult.Failed.FirstOrDefault() is { } failed
                    ? new DirectResponseError { Code = failed.ErrorCode ?? "EDIT_FAILED", Message = failed.Error ?? "The command failed", Suggestion = failed.Suggestion }
                    : null,
            Metadata = new DirectResponseMetadata
            {
                Tool = tool,
                ExecutionTimeMs = executionTimeMs
            }
        };
    }

    /// <summary>The first "✗ [CODE] message" in a tool's error text, with the suggestion on a following line if there is one.</summary>
    internal static DirectResponseError ParseToolError(string errorResult)
    {
        var lines = errorResult.Split('\n').Select(line => line.Trim()).ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            var match = System.Text.RegularExpressions.Regex.Match(lines[i], @"✗ \[([A-Z0-9_]+)\]\s*(.+)$");
            if (!match.Success) continue;
            var next = i + 1 < lines.Count ? lines[i + 1] : "";
            var suggestion = next.StartsWith("Suggestion: ") ? next["Suggestion: ".Length..] : next.StartsWith("→ ") ? next[2..] : null;
            return new DirectResponseError { Code = match.Groups[1].Value, Message = match.Groups[2].Value, Suggestion = suggestion };
        }
        return new DirectResponseError { Code = "TOOL_ERROR", Message = lines.FirstOrDefault(line => line.Length > 0)?.TrimStart('✗', ' ') ?? "The tool reported an error" };
    }

    /// <summary>A successful result serialized as structured JSON (snake_case), for --json-output.</summary>
    public static DirectResponse CreateStructuredSuccess(object result, string tool, double executionTimeMs)
    {
        var serializerOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        var structuredResult = JsonSerializer.SerializeToElement(result, result.GetType(), serializerOptions);

        return new DirectResponse
        {
            Ok = true,
            Result = structuredResult.GetRawText(),
            StructuredResult = structuredResult,
            Metadata = new DirectResponseMetadata
            {
                Tool = tool,
                ExecutionTimeMs = executionTimeMs
            }
        };
    }

    public static DirectResponse CreateError(string code, string message, string? suggestion = null)
    {
        return new DirectResponse
        {
            Ok = false,
            ErrorInfo = new DirectResponseError
            {
                Code = code,
                Message = message,
                Suggestion = suggestion
            }
        };
    }

    public static DirectResponse FromException(DocuPatchException ex)
    {
        return new DirectResponse
        {
            Ok = false,
            ErrorInfo = new DirectResponseError
            {
                Code = ex.ErrorCode,
                Message = ex.Message,
                Suggestion = ex.Suggestion,
                Problems = ex.Context?.GetValueOrDefault("problems") as List<string>
            }
        };
    }
}

public class DirectResponseMetadata
{
    public required string Tool { get; init; }
    public double ExecutionTimeMs { get; init; }
}

public class DirectResponseError
{
    public required string Code { get; init; }
    public required string Message { get; init; }
    public string? Suggestion { get; init; }

    /// <summary>Every problem a template fill or inspection found, one line each ("missing: {{name}} needs ...").</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Problems { get; init; }
}
