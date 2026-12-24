using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace DocuPatch.Tools;

/// <summary>
/// MCP tool wrapper that refuses arguments the tool does not declare. The MCP SDK silently drops
/// unknown arguments, so a misspelled flag such as <c>dry_run</c> (declared as <c>dryRun</c>) would
/// otherwise be ignored and a "dry run" would save the document. A snake_case spelling of a declared
/// camelCase parameter is accepted as that parameter, matching direct mode; anything else is an error.
/// </summary>
public sealed class StrictArgumentsTool : DelegatingMcpServerTool
{
    /// <summary>
    /// JSON schemas for parameters the SDK cannot describe from their CLR type: a raw JsonElement
    /// parameter is published without a "type", so clients would not know it takes an array.
    /// </summary>
    private static readonly IReadOnlyDictionary<(string Tool, string Parameter), string> ParameterSchemas =
        new Dictionary<(string, string), string>
        {
            [("edit", "commands")] = """{"type":"array","items":{"type":"object"}}"""
        };

    private readonly HashSet<string> _declared;
    private readonly Tool _protocolTool;

    public StrictArgumentsTool(McpServerTool inner) : base(inner)
    {
        _protocolTool = WithParameterSchemas(inner.ProtocolTool);
        _declared = _protocolTool.InputSchema.TryGetProperty("properties", out var properties)
            && properties.ValueKind == JsonValueKind.Object
                ? properties.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
    }

    public override Tool ProtocolTool => _protocolTool;

    private static Tool WithParameterSchemas(Tool tool)
    {
        var overrides = ParameterSchemas.Where(entry => entry.Key.Tool == tool.Name).ToList();
        if (overrides.Count == 0)
            return tool;

        var schema = System.Text.Json.Nodes.JsonNode.Parse(tool.InputSchema.GetRawText())!.AsObject();
        if (schema["properties"] is not System.Text.Json.Nodes.JsonObject properties)
            return tool;
        foreach (var ((_, parameter), parameterSchema) in overrides)
        {
            if (properties[parameter] is not System.Text.Json.Nodes.JsonObject property)
                throw new InvalidOperationException($"Tool '{tool.Name}' has no parameter '{parameter}' to describe");
            foreach (var (key, value) in System.Text.Json.Nodes.JsonNode.Parse(parameterSchema)!.AsObject())
                property[key] = value?.DeepClone();
        }

        // Change only the schema; retain the SDK's titles, annotations and other metadata.
        tool.InputSchema = JsonSerializer.SerializeToElement(schema);
        return tool;
    }

    /// <summary>Creates strict tools for every [McpServerTool] method on [McpServerToolType] classes in the assembly.</summary>
    public static IEnumerable<McpServerTool> FromAssembly(Assembly assembly) =>
        assembly.GetTypes()
            .Where(type => type.GetCustomAttribute<McpServerToolTypeAttribute>() != null)
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
                .Where(method => method.GetCustomAttribute<McpServerToolAttribute>() != null)
                .Select(method => (McpServerTool)new StrictArgumentsTool(method.IsStatic
                    ? McpServerTool.Create(method, (object?)null)
                    : McpServerTool.Create(method, request => ActivatorUtilities.CreateInstance(request.Services!, type)))));

    public override async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken = default)
    {
        var response = await InvokeStrictAsync(request, cancellationToken);
        return MarkFailure(response);
    }

    /// <summary>
    /// DocuPatch tools report failure as text that starts with "✗" (a failed or rolled-back edit, a
    /// missing document, an invalid request). MCP clients decide success from isError, so such
    /// results are flagged; otherwise a failed edit would look like a successful call.
    /// </summary>
    internal static CallToolResult MarkFailure(CallToolResult response)
    {
        if (response.IsError != true && response.Content.Count > 0 &&
            response.Content[0] is TextContentBlock text && text.Text.TrimStart().StartsWith('✗'))
            response.IsError = true;
        return response;
    }

    private ValueTask<CallToolResult> InvokeStrictAsync(RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken)
    {
        IDictionary<string, JsonElement> arguments = request.Params?.Arguments ?? new Dictionary<string, JsonElement>();

        Dictionary<string, JsonElement>? normalized = null;
        var unknown = new List<string>();
        foreach (var (key, value) in arguments)
        {
            if (_declared.Contains(key))
                continue;
            var camel = SnakeToCamel(key);
            if (camel != key && _declared.Contains(camel))
            {
                if (arguments.ContainsKey(camel))
                    return Error($"Arguments '{key}' and '{camel}' are the same parameter; pass only '{camel}'.");
                normalized ??= new Dictionary<string, JsonElement>(arguments, StringComparer.Ordinal);
                normalized.Remove(key);
                normalized[camel] = value;
                continue;
            }
            unknown.Add(key);
        }

        if (unknown.Count > 0)
        {
            return Error($"Unknown argument{(unknown.Count == 1 ? "" : "s")} for tool '{ProtocolTool.Name}': " +
                $"{string.Join(", ", unknown.Select(k => $"'{k}'"))}. Valid arguments: {string.Join(", ", _declared.Order())}. " +
                "Nothing was changed.");
        }

        // The SDK reports a missing or mistyped argument only as "An error occurred", which a client cannot act on.
        if (DescribeInvalidArguments(normalized ?? arguments, _protocolTool.InputSchema) is { } problem)
            return Error($"{problem} Nothing was changed.");

        if (normalized != null)
            request.Params!.Arguments = normalized;
        return base.InvokeAsync(request, cancellationToken);
    }

    /// <summary>What is wrong with required, boolean, string, and array arguments, or null when they fit the schema.</summary>
    internal static string? DescribeInvalidArguments(IDictionary<string, JsonElement> arguments, JsonElement schema)
    {
        if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
        {
            var missing = required.EnumerateArray().Select(name => name.GetString()!).Where(name => !arguments.ContainsKey(name)).ToList();
            if (missing.Count > 0)
                return $"Missing required argument{(missing.Count == 1 ? "" : "s")}: {string.Join(", ", missing.Select(name => $"'{name}'"))}.";
        }
        if (!schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object) return null;
        foreach (var (name, value) in arguments)
        {
            if (!properties.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Object ||
                !property.TryGetProperty("type", out var type)) continue;
            var allowed = type.ValueKind == JsonValueKind.Array
                ? type.EnumerateArray().Select(t => t.GetString()).ToList() : [type.GetString()];
            var actual = value.ValueKind switch
            {
                JsonValueKind.True or JsonValueKind.False => "boolean",
                JsonValueKind.String => "string",
                JsonValueKind.Array => "array",
                JsonValueKind.Object => "object",
                JsonValueKind.Null => "null",
                _ => "number"
            };
            // Only types JSON cannot confuse are judged here; numbers are left to the SDK.
            if (allowed.Contains(actual) || !allowed.All(t => t is "boolean" or "string" or "array" or "object" or "null")) continue;
            var expected = string.Join(" or ", allowed.Where(t => t != "null").Select(t => t == "boolean" ? "true or false" : $"a JSON {t}"));
            return $"Argument '{name}' must be {expected}, not {(actual == "null" ? "null (leave it out instead)" : $"a JSON {actual}")}.";
        }
        return null;
    }

    private static ValueTask<CallToolResult> Error(string message) =>
        ValueTask.FromResult(new CallToolResult
        {
            IsError = true,
            Content = [new TextContentBlock { Text = message }]
        });

    internal static string SnakeToCamel(string key)
    {
        if (!key.Contains('_'))
            return key;
        var builder = new StringBuilder(key.Length);
        var upper = false;
        foreach (var c in key)
        {
            if (c == '_') { upper = builder.Length > 0; continue; }
            builder.Append(upper ? char.ToUpperInvariant(c) : c);
            upper = false;
        }
        return builder.ToString();
    }
}
