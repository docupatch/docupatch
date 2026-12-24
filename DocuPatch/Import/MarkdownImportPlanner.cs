using System.Text.Json;
using System.Xml.Linq;
using DocuPatch.Commands.Style;
using DocuPatch.Engine;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Import;

/// <summary>
/// Compiles import_markdown into existing DocuPatch commands. It deliberately
/// delegates all DOCX mutation to the proven command handlers and safety pipeline.
/// </summary>
public sealed class MarkdownImportPlanner
{
    private static readonly HashSet<string> SupportedStyleKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "paragraph", "heading.1", "heading.2", "heading.3", "heading.4", "heading.5", "heading.6",
        "blockquote", "code_block", "list.bullet", "list.numbered", "table"
    };

    private readonly ILogger<MarkdownImportPlanner> _logger;

    public MarkdownImportPlanner(ILogger<MarkdownImportPlanner> logger)
    {
        _logger = logger;
    }

    public List<Command> ExpandImports(IList<Command> commands, DocumentStructure structure)
    {
        var expanded = new List<Command>();
        foreach (var command in commands)
        {
            if (command.GetCommandType() != CommandType.ImportMarkdown)
            {
                expanded.Add(command);
                continue;
            }

            expanded.AddRange(ExpandImport(command, structure));
        }

        return expanded;
    }

    private static string ReadUtf8(string path)
    {
        try { return Utf8Text.Read(path); }
        catch (System.Text.DecoderFallbackException)
        {
            throw new InvalidCommandException($"File is not UTF-8 text: {path}", "Save the file as UTF-8 and retry.");
        }
    }

    private IReadOnlyList<Command> ExpandImport(Command command, DocumentStructure structure)
    {
        var markdownPath = Path.GetFullPath(command.ImportMarkdown!);
        if (!File.Exists(markdownPath))
        {
            throw new InvalidCommandException(
                $"Markdown input not found: {markdownPath}",
                "Verify the import_markdown path is correct.");
        }

        var profile = LoadProfile(command.Profile);
        var blocks = MarkdownBlockParser.Parse(ReadUtf8(markdownPath));
        if (blocks.Count == 0)
            throw new InvalidCommandException("Markdown input contains no importable content");

        var placement = ResolvePlacement(command, profile, structure);
        ValidateStyleMap(profile.Styles);

        var planned = new List<Command>();
        foreach (var block in blocks)
            planned.AddRange(BuildCommands(block, profile.Styles));

        ValidateMappedStyles(planned, structure);
        ApplyPlacement(planned, placement);

        if (placement.Kind == ImportPlacementKind.Replace)
            planned.Add(new Command { Delete = placement.Target });

        _logger.LogInformation(
            "[STAGE] MarkdownImport.Expanded: source={Source}, blocks={Blocks}, commands={Commands}, placement={Placement}:{Target}",
            markdownPath,
            blocks.Count,
            planned.Count,
            placement.Kind,
            placement.Target);

        return planned;
    }

    private static IEnumerable<Command> BuildCommands(
        MarkdownBlock block,
        IReadOnlyDictionary<string, string> styles)
    {
        switch (block.Kind)
        {
            case MarkdownBlockKind.Heading:
                yield return new Command
                {
                    P = block.Text,
                    Style = ResolveStyle(styles, $"heading.{block.Level}", $"Heading{block.Level}")
                };
                break;

            case MarkdownBlockKind.Paragraph:
                yield return new Command
                {
                    P = block.Text,
                    Style = ResolveStyle(styles, "paragraph")
                };
                break;

            case MarkdownBlockKind.BlockQuote:
                yield return new Command
                {
                    P = block.Text,
                    Style = ResolveStyle(styles, "blockquote") ?? ResolveStyle(styles, "paragraph")
                };
                break;

            case MarkdownBlockKind.CodeBlock:
                var codeStyle = ResolveStyle(styles, "code_block") ?? ResolveStyle(styles, "paragraph");
                var codeLines = block.Text.Split('\n');
                foreach (var line in codeLines)
                    yield return new Command { P = line, Style = codeStyle, InternalLiteralText = true };
                break;

            case MarkdownBlockKind.BulletList:
            case MarkdownBlockKind.NumberedList:
                foreach (var command in BuildListCommands(block, styles))
                    yield return command;
                break;

            case MarkdownBlockKind.Table:
                yield return new Command
                {
                    Table = JsonSerializer.SerializeToElement(block.Rows),
                    Style = ResolveStyle(styles, "table")
                };
                break;

            default:
                throw new InvalidCommandException($"Unsupported Markdown block kind: {block.Kind}");
        }
    }

    private static IEnumerable<Command> BuildListCommands(
        MarkdownBlock block,
        IReadOnlyDictionary<string, string> styles)
    {
        var ordered = block.Kind == MarkdownBlockKind.NumberedList;
        var styleKey = ordered ? "list.numbered" : "list.bullet";
        var style = ResolveStyle(styles, styleKey);
        var levels = block.Items.Select(item => item.Level).Distinct().ToList();

        if (levels.Count == 1)
        {
            yield return new Command
            {
                Bullet = ordered ? null : block.Items.Select(item => item.Text).ToArray(),
                Numbered = ordered ? block.Items.Select(item => item.Text).ToArray() : null,
                IndentLevel = levels[0],
                Start = ordered ? block.Start : null,
                Style = style
            };
            yield break;
        }

        for (var index = 0; index < block.Items.Count; index++)
        {
            var item = block.Items[index];
            yield return new Command
            {
                Bullet = ordered ? null : new[] { item.Text },
                Numbered = ordered ? new[] { item.Text } : null,
                IndentLevel = item.Level,
                Start = ordered && index == 0 ? block.Start : null,
                ContinueFrom = index == 0 ? null : "PREV",
                Style = style
            };
        }
    }

    private static void ApplyPlacement(List<Command> commands, ImportPlacement placement)
    {
        for (var index = 0; index < commands.Count; index++)
        {
            var command = commands[index];
            if (index > 0)
            {
                command.After = "PREV";
                continue;
            }

            if (placement.Kind is ImportPlacementKind.Before or ImportPlacementKind.Replace)
                command.Before = placement.Target;
            else
                command.After = placement.Target;
        }
    }

    private static ImportPlacement ResolvePlacement(
        Command command,
        MarkdownImportProfile profile,
        DocumentStructure structure)
    {
        var directPlacements = new[]
        {
            (Kind: ImportPlacementKind.After, Target: command.After),
            (Kind: ImportPlacementKind.Before, Target: command.Before),
            (Kind: ImportPlacementKind.Replace, Target: command.ReplaceTarget)
        }.Where(item => !string.IsNullOrWhiteSpace(item.Target)).ToList();

        var profilePlacements = new[]
        {
            (Kind: ImportPlacementKind.After, Target: profile.After),
            (Kind: ImportPlacementKind.Before, Target: profile.Before),
            (Kind: ImportPlacementKind.Replace, Target: profile.ReplaceTarget)
        }.Where(item => !string.IsNullOrWhiteSpace(item.Target)).ToList();

        if (directPlacements.Count > 1)
            throw new InvalidCommandException("import_markdown accepts only one of after, before, or replace_target");
        if (profilePlacements.Count > 1)
            throw new InvalidCommandException("Markdown import profile accepts only one of after, before, or replace_target");

        var selected = directPlacements.FirstOrDefault();
        if (selected.Target == null)
            selected = profilePlacements.FirstOrDefault();
        if (selected.Target == null)
            selected = (ImportPlacementKind.After, "last");

        var target = ResolveAnchor(selected.Target!, structure);
        if (selected.Kind == ImportPlacementKind.Replace && (target == "first" || target == "last"))
            throw new InvalidCommandException("replace_target must identify a paragraph or bookmark, not first or last");

        if (target != "first" && target != "last")
        {
            if (!structure.AllElements.TryGetValue(target, out var targetElement))
                throw new ElementNotFoundException(target, structure.AllElements.Keys);
            if (!targetElement.Part.Equals("document", StringComparison.OrdinalIgnoreCase))
                throw new InvalidCommandException("import_markdown targets must be in the main document body");
            if (selected.Kind == ImportPlacementKind.Replace && targetElement.Element.Name != Namespaces.W + "p")
                throw new InvalidCommandException("replace_target must identify a paragraph or a bookmark inside a paragraph");
        }

        return new ImportPlacement(selected.Kind, target);
    }

    private static string ResolveAnchor(string target, DocumentStructure structure)
    {
        const string prefix = "bookmark:";
        if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return target;

        var bookmarkName = target[prefix.Length..];
        if (string.IsNullOrWhiteSpace(bookmarkName))
            throw new InvalidCommandException("Bookmark target must include a name, for example bookmark:ReportBody");

        var bookmark = structure.Document.Descendants(Namespaces.W + "bookmarkStart")
            .FirstOrDefault(element => string.Equals(
                element.Attribute(Namespaces.W + "name")?.Value,
                bookmarkName,
                StringComparison.OrdinalIgnoreCase));
        var paragraph = bookmark?.Ancestors(Namespaces.W + "p").FirstOrDefault();
        var paragraphId = paragraph?.Attribute(Namespaces.W14 + "paraId")?.Value;
        if (paragraphId == null)
        {
            throw new ElementNotFoundException(
                target,
                structure.Document.Descendants(Namespaces.W + "bookmarkStart")
                    .Select(element => "bookmark:" + element.Attribute(Namespaces.W + "name")?.Value)
                    .Where(name => !name.EndsWith(':')));
        }

        return paragraphId;
    }

    private static void ValidateMappedStyles(IReadOnlyList<Command> commands, DocumentStructure structure)
    {
        var styles = structure.Styles;
        var requested = commands
            .Where(command => !string.IsNullOrWhiteSpace(command.Style))
            .Select(command => (Style: command.Style!, IsTable: command.Table != null))
            .Distinct()
            .ToList();

        if (requested.Count == 0)
            return;
        if (styles == null)
            throw new StyleNotFoundException(requested[0].Style);

        foreach (var request in requested)
        {
            var style = StyleHelpers.FindStyleById(styles, request.Style);
            var styleType = style?.Attribute(Namespaces.W + "type")?.Value ?? "paragraph";
            var validType = request.IsTable ? styleType == "table" : styleType == "paragraph";
            if (style == null || !validType)
            {
                var available = styles.Descendants(Namespaces.W + "style")
                    .Where(element => (element.Attribute(Namespaces.W + "type")?.Value ?? "paragraph") ==
                        (request.IsTable ? "table" : "paragraph"))
                    .Select(element => element.Attribute(Namespaces.W + "styleId")?.Value)
                    .Where(value => value != null)
                    .Cast<string>();
                throw new StyleNotFoundException(request.Style, available);
            }
        }
    }

    private static string? ResolveStyle(
        IReadOnlyDictionary<string, string> styles,
        string key,
        string? defaultStyle = null)
    {
        return styles.TryGetValue(key, out var style) ? style : defaultStyle;
    }

    private static void ValidateStyleMap(IReadOnlyDictionary<string, string> styles)
    {
        foreach (var (key, value) in styles)
        {
            if (!SupportedStyleKeys.Contains(key))
            {
                throw new InvalidCommandException(
                    $"Unknown Markdown style mapping '{key}'",
                    $"Supported mappings: {string.Join(", ", SupportedStyleKeys.OrderBy(item => item))}");
            }
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidCommandException($"Markdown style mapping '{key}' must name a DOCX style ID");
        }
    }

    private static MarkdownImportProfile LoadProfile(object? profileValue)
    {
        if (profileValue == null)
            return new MarkdownImportProfile();

        JsonElement element;
        if (profileValue is JsonElement jsonElement)
        {
            if (jsonElement.ValueKind == JsonValueKind.String)
            {
                var profilePath = Path.GetFullPath(jsonElement.GetString()!);
                if (!File.Exists(profilePath))
                    throw new InvalidCommandException($"Markdown import profile not found: {profilePath}");
                try
                {
                    using var document = JsonDocument.Parse(ReadUtf8(profilePath));
                    element = document.RootElement.Clone();
                }
                catch (JsonException exception)
                {
                    throw new InvalidCommandException($"Invalid Markdown import profile JSON: {exception.Message}");
                }
            }
            else
            {
                element = jsonElement;
            }
        }
        else if (profileValue is string profilePathValue)
        {
            var profilePath = Path.GetFullPath(profilePathValue);
            if (!File.Exists(profilePath))
                throw new InvalidCommandException($"Markdown import profile not found: {profilePath}");
            using var document = JsonDocument.Parse(ReadUtf8(profilePath));
            element = document.RootElement.Clone();
        }
        else
        {
            element = JsonSerializer.SerializeToElement(profileValue);
        }

        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidCommandException("Markdown import profile must be a JSON object or a path to one");

        var result = new MarkdownImportProfile();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject())
        {
            if (!seen.Add(property.Name))
                throw new InvalidCommandException($"Duplicate Markdown import profile key '{property.Name}'");

            switch (property.Name.ToLowerInvariant())
            {
                case "version":
                    if (!property.Value.TryGetInt32(out var version) || version != 1)
                        throw new InvalidCommandException("Markdown import profile version must be 1");
                    result.Version = version;
                    break;
                case "after":
                    result.After = RequireString(property.Value, "after");
                    break;
                case "before":
                    result.Before = RequireString(property.Value, "before");
                    break;
                case "replace_target":
                    result.ReplaceTarget = RequireString(property.Value, "replace_target");
                    break;
                case "styles":
                    if (property.Value.ValueKind != JsonValueKind.Object)
                        throw new InvalidCommandException("Markdown import profile styles must be an object");
                    foreach (var style in property.Value.EnumerateObject())
                    {
                        if (result.Styles.ContainsKey(style.Name))
                            throw new InvalidCommandException($"Duplicate Markdown style mapping '{style.Name}'");
                        result.Styles.Add(style.Name, RequireString(style.Value, $"styles.{style.Name}"));
                    }
                    break;
                default:
                    throw new InvalidCommandException(
                        $"Unknown Markdown import profile key '{property.Name}'",
                        "Supported profile keys are version, after, before, replace_target, and styles.");
            }
        }

        return result;
    }

    private static string RequireString(JsonElement value, string propertyName)
    {
        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new InvalidCommandException($"Markdown import profile '{propertyName}' must be a non-empty string");
        return value.GetString()!;
    }

    private sealed class MarkdownImportProfile
    {
        public int Version { get; set; } = 1;
        public string? After { get; set; }
        public string? Before { get; set; }
        public string? ReplaceTarget { get; set; }
        public Dictionary<string, string> Styles { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private enum ImportPlacementKind
    {
        After,
        Before,
        Replace
    }

    private sealed record ImportPlacement(ImportPlacementKind Kind, string Target);
}
