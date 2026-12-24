using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using DocuPatch.Commands.List;
using DocuPatch.Exceptions;
using DocuPatch.Models;
using Microsoft.Extensions.Logging;

namespace DocuPatch.Engine;

/// <summary>
/// Validates commands for unknown keys and invalid values.
/// Implements strict validation per REWRITE_PLAN.md section 1.6:
/// "Unknown command keys: Error, not ignored"
/// </summary>
public class CommandValidator
{
    private readonly ILogger<CommandValidator> _logger;

    /// <summary>
    /// Keys that select a command operation. Option keys such as text, style, cells,
    /// width, etc. are intentionally excluded. add_after/add_before are special:
    /// they are position modifiers when paired with p/h*/table/list shortcuts, but
    /// they are the operation for generic text insertion when no other operation key
    /// is present.
    /// </summary>
    private static readonly HashSet<string> PrimaryOperationKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "repair_missing_ids", "import_markdown", "edit", "delete", "move", "copy",
        "h1", "h2", "h3", "h4", "h5", "h6", "p", "bullet", "numbered", "table",
        "add_row", "add_row_before", "delete_row", "delete_table", "edit_cell",
        "add_column", "delete_column", "merge_cells", "merge_rows", "split_cell",
        "edit_table", "edit_row", "move_row", "add_caption",
        "fix_table_grid", "fix_orphaned_merges", "redistribute_columns", "clear_cell_merge", "edit_grid_column",
        "remove_list", "set_list", "edit_list_item", "edit_list_level", "match_list_indent",
        "fix_all_list_indents", "edit_abstract_num", "edit_lists_where", "normalize_list_hierarchy",
        "reassign_list", "delete_abstract_num", "prune_unused_lists", "consolidate_lists",
        "renumber_abstract_nums", "create_abstract_num",
        "set_header", "set_footer", "remove_header", "remove_footer",
        "add_image", "delete_image", "replace_image", "move_image",
        "add_comment", "add_footnote", "add_endnote", "delete_comment", "delete_footnote", "delete_endnote",
        "reply_comment", "resolve_comment", "accept_changes", "reject_changes",
        "add_page_break", "add_section_break", "section_break", "edit_section",
        "add_bookmark", "delete_bookmark", "add_hyperlink", "edit_hyperlink", "delete_hyperlink",
        "add_math", "add_field", "add_toc", "add_seq", "update_fields", "add_placeholder", "add_checkbox",
        "set_metadata", "set_theme_fonts", "set_theme_colors", "set_background", "set_watermark", "remove_watermark", "remove_content_controls",
        "create_style", "edit_style", "delete_style", "change_style", "match_style", "convert",
        "clear_direct_formatting", "normalize_style"
    };

    private static readonly HashSet<string> GenericAddKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "add_after", "add_before"
    };

    private static readonly HashSet<string> ContentShortcutKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "h1", "h2", "h3", "h4", "h5", "h6", "p", "bullet", "numbered", "table"
    };

    private static readonly HashSet<string> ExplicitLayoutOperations = new(StringComparer.OrdinalIgnoreCase)
    {
        "import_markdown", "copy",
        "table", "add_row", "add_row_before", "delete_row", "delete_table", "edit_cell",
        "add_column", "delete_column", "merge_cells", "merge_rows", "split_cell",
        "edit_table", "edit_row", "move_row", "add_caption",
        "fix_table_grid", "fix_orphaned_merges", "redistribute_columns", "clear_cell_merge", "edit_grid_column",
        "remove_list", "set_list", "edit_list_item", "edit_list_level", "match_list_indent",
        "fix_all_list_indents", "edit_abstract_num", "edit_lists_where", "normalize_list_hierarchy",
        "reassign_list", "delete_abstract_num", "prune_unused_lists", "consolidate_lists",
        "renumber_abstract_nums", "create_abstract_num",
        "set_header", "set_footer", "remove_header", "remove_footer",
        "add_image", "delete_image", "replace_image", "move_image",
        "add_page_break", "add_section_break", "section_break", "edit_section",
        "add_placeholder",
        "set_theme_fonts", "set_theme_colors", "set_background", "set_watermark", "remove_watermark",
        "create_style", "edit_style", "delete_style", "change_style", "match_style", "convert",
        "clear_direct_formatting", "normalize_style"
    };

    private static readonly HashSet<string> ExplicitFormattingOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "style", "bold", "italic", "underline", "strike", "double_strike",
        "font", "font_size", "color", "highlight", "text_shading",
        "subscript", "superscript", "small_caps", "all_caps", "hidden",
        "alignment", "spacing", "indent", "tabs", "borders", "shading", "outline_level",
        "keep_with_next", "keep_lines_together", "widow_control", "page_break_before", "contextual_spacing",
        // List geometry and numbering appearance on new bullet/numbered lists
        "list_indent", "list_hanging", "number_format", "bullet_char", "level_formats", "legal"
    };

    private static readonly Lazy<string[]> SupportedOperationsLazy = new(() =>
        PrimaryOperationKeys
            .Concat(GenericAddKeys)
            .OrderBy(operation => operation, StringComparer.Ordinal)
            .ToArray());

    /// <summary>
    /// Exact JSON operation keys accepted by edit commands.
    /// Help and tests use this as the authoritative discovery surface.
    /// </summary>
    public static IReadOnlyList<string> SupportedOperations => SupportedOperationsLazy.Value;

    // ---------------------------------------------------------------------------------------------
    // Per-operation option allowlist. THE single place that says which keys each operation accepts.
    // Every entry lists exactly what that operation's handler reads (see the handler named in the
    // comment); any other key is rejected, so an option is never silently ignored. To add an option:
    // make the handler read it, then add its JSON key to the operation's list (or to a shared group
    // below). A type initializer check (ValidateOperationOptionsTable) fails fast if an operation has
    // no entry or an entry names a key the Command model does not define.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Where new content goes (at most one per command).</summary>
    private static readonly string[] InsertPositionOptions = ["add_after", "add_before", "after", "before"];

    /// <summary>Paragraph properties built for new paragraphs and styles (StyleHelpers.BuildParagraphProperties).</summary>
    private static readonly string[] NewParagraphFormattingOptions =
    [
        "style", "alignment", "indent", "spacing", "tabs", "borders", "shading", "outline_level",
        "keep_with_next", "keep_lines_together", "page_break_before", "widow_control", "contextual_spacing"
    ];

    /// <summary>Run properties applied to the runs of new paragraphs, list items, and header text (CommandHelpers.BuildRun).</summary>
    private static readonly string[] NewRunFormattingOptions =
    [
        "bold", "italic", "underline", "strike", "color", "highlight", "font", "font_size", "subscript", "superscript"
    ];

    /// <summary>Formatting `edit` applies to an existing paragraph (FormattingCommands.ApplyFormattingProperties).</summary>
    private static readonly string[] EditFormattingOptions =
    [
        "style", "alignment", "indent", "spacing", "tabs", "borders", "shading",
        "keep_with_next", "keep_lines_together", "page_break_before", "widow_control", "contextual_spacing",
        "bold", "italic", "underline", "strike", "double_strike", "color", "highlight", "text_shading",
        "font", "font_size", "subscript", "superscript", "all_caps", "small_caps"
    ];

    /// <summary>Style definition properties (StyleHelpers paragraph/run builders and UpdateStyleVisibility).</summary>
    private static readonly string[] StyleDefinitionOptions =
    [
        "based_on", "next_style", "next_style_name", "numbering", "hidden", "semi_hidden", "unhide_when_used",
        "qformat", "q_format", "ui_priority",
        "alignment", "indent", "spacing", "tabs", "borders", "shading", "outline_level",
        "keep_with_next", "keep_lines_together", "page_break_before", "widow_control", "contextual_spacing",
        "bold", "italic", "underline", "strike", "color", "font", "font_size", "all_caps", "small_caps"
    ];

    private static readonly string[] ImageSourceOptions = ["file", "base64", "url", "format"];
    private static readonly string[] ImagePlacementOptions = ["width", "height", "floating", "wrap", "position", "alt"];

    private static readonly IReadOnlyDictionary<string, string[]> OperationOptions =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            // EditTool / DocumentIdRepairer
            ["repair_missing_ids"] = [],
            // MarkdownImportPlanner
            ["import_markdown"] = ["after", "before", "replace_target", "profile"],

            // ParagraphCommands + FormattingCommands
            ["edit"] = ["text", "content", "insert", "at", "find", "replace_with", "replace", "with", .. EditFormattingOptions],
            ["delete"] = [],
            ["move"] = ["to", "after", "before"],
            // CopyCommands
            ["copy"] = ["through", "after", "before", "count", "replacements", "continue_lists"],
            ["add_after"] = ["text", "content", .. NewParagraphFormattingOptions, .. NewRunFormattingOptions],
            ["add_before"] = ["text", "content", .. NewParagraphFormattingOptions, .. NewRunFormattingOptions],
            ["p"] = [.. InsertPositionOptions, .. NewParagraphFormattingOptions, .. NewRunFormattingOptions],
            ["h1"] = [.. InsertPositionOptions, .. NewParagraphFormattingOptions, .. NewRunFormattingOptions],
            ["h2"] = [.. InsertPositionOptions, .. NewParagraphFormattingOptions, .. NewRunFormattingOptions],
            ["h3"] = [.. InsertPositionOptions, .. NewParagraphFormattingOptions, .. NewRunFormattingOptions],
            ["h4"] = [.. InsertPositionOptions, .. NewParagraphFormattingOptions, .. NewRunFormattingOptions],
            ["h5"] = [.. InsertPositionOptions, .. NewParagraphFormattingOptions, .. NewRunFormattingOptions],
            ["h6"] = [.. InsertPositionOptions, .. NewParagraphFormattingOptions, .. NewRunFormattingOptions],
            ["add_placeholder"] = ["text", "content"],
            ["add_checkbox"] = ["label", "labels", "checked", "at"],

            // ListCreationCommands
            ["bullet"] =
            [
                .. InsertPositionOptions, "style", "continue_from", "indent_level", "bullet_char", "bullet_preset",
                "level_formats", "list_indent", "list_hanging", .. NewRunFormattingOptions
            ],
            ["numbered"] =
            [
                .. InsertPositionOptions, "style", "continue_from", "indent_level", "start", "number_format", "legal",
                "level_formats", "list_indent", "list_hanging", .. NewRunFormattingOptions
            ],
            // ListModificationCommands
            ["remove_list"] = [],
            ["set_list"] = ["type", "style", "indent_level", "start", "number_format", "bullet_char", "bullet_preset"],
            ["edit_list_item"] = ["indent_level", "restart_numbering", "start"],
            ["edit_list_level"] =
            [
                "indent_level", "level_formats", "level_style", "list_indent", "list_hanging", "bullet_char",
                "number_format", "start"
            ],
            ["match_list_indent"] = ["match_from"],
            ["fix_all_list_indents"] = ["preview"],
            // ListDefinitionCommands
            ["edit_abstract_num"] =
            [
                "indent_level", "level_formats", "level_style", "list_indent", "list_hanging", "bullet_char",
                "number_format", "start"
            ],
            ["edit_lists_where"] = ["set_indent", "list_hanging", "bullet_char", "number_format", "reassign_to", "preview"],
            // ListCleanupCommands
            ["normalize_list_hierarchy"] = ["base_indent", "increment"],
            ["reassign_list"] = ["to_abstract_num", "to_num_id"],
            ["delete_abstract_num"] = [],
            ["prune_unused_lists"] = ["preview"],
            ["consolidate_lists"] = ["from_abstract_nums"],
            ["renumber_abstract_nums"] = [],
            ["create_abstract_num"] =
            [
                "bullet_char", "bullet_preset", "number_format", "legal", "level_formats", "list_indent", "list_hanging"
            ],

            // TableCreationCommands (cell text takes the run formatting, TableHelpers.CreateTableCell)
            ["table"] =
            [
                .. InsertPositionOptions, "style", "width", "alignment", "borders", "indent", "header", "look",
                "like", "column_widths", "header_style", "cell_style", "header_shading", "valign", "v_align",
                "row_height", "height_rule", .. NewRunFormattingOptions
            ],
            // TableRowCommands
            ["add_row"] = ["cells", .. NewRunFormattingOptions],
            ["add_row_before"] = ["cells", .. NewRunFormattingOptions],
            ["delete_row"] = [],
            ["delete_table"] = [],
            ["move_row"] = ["after", "before"],
            ["edit_row"] = ["height", "height_rule", "header", "cant_split", "valign", "v_align", "shading"],
            // TableColumnCommands
            ["add_column"] = ["index", "cells", "text", .. NewRunFormattingOptions],
            ["delete_column"] = ["index"],
            // TableCellCommands
            ["edit_cell"] = ["text", "content", "borders", "shading", "width", "valign", "v_align", "padding", "nowrap"],
            // TableMergeCommands
            ["merge_cells"] = ["start", "count"],
            ["merge_rows"] = ["column", "count"],
            ["split_cell"] = ["count"],
            // TablePropertyCommands
            ["edit_table"] = ["style", "width", "alignment", "borders", "indent", "layout", "look", "valign", "v_align", "row_height", "height_rule", "padding", "clear_cell_padding"],
            // TableCaptionCommands
            ["add_caption"] = ["text", "label", "position", "caption_style", .. NewRunFormattingOptions],
            // TableRepairCommands
            ["fix_table_grid"] = [],
            ["fix_orphaned_merges"] = [],
            ["redistribute_columns"] = ["method", "width"],
            ["clear_cell_merge"] = [],
            ["edit_grid_column"] = ["grid_column", "grid_width"],

            // HeaderFooterCommands (formatting applies when content is plain text)
            ["set_header"] = ["content", "header_content", "section", .. NewParagraphFormattingOptions, .. NewRunFormattingOptions],
            ["set_footer"] = ["content", "header_content", "section", .. NewParagraphFormattingOptions, .. NewRunFormattingOptions],
            ["remove_header"] = ["section"],
            ["remove_footer"] = ["section"],

            // ImageCommands
            ["add_image"] = [.. ImageSourceOptions, .. ImagePlacementOptions, "at"],
            ["replace_image"] = [.. ImageSourceOptions, .. ImagePlacementOptions, "index"],
            ["delete_image"] = ["index"],
            ["move_image"] = ["at", "to", "index"],

            // AnnotationCommands
            ["add_comment"] = ["text", "author"],
            ["reply_comment"] = ["text", "author"],
            ["resolve_comment"] = ["resolved"],
            ["accept_changes"] = ["author"], // RevisionResolution
            ["reject_changes"] = ["author"],
            ["add_footnote"] = ["text", "at", "position"],
            ["add_endnote"] = ["text", "at", "position"],
            ["delete_comment"] = ["annotation_id"],
            ["delete_footnote"] = ["annotation_id"],
            ["delete_endnote"] = ["annotation_id"],

            // BreakCommands / SectionCommands
            ["add_page_break"] = ["position"],
            ["add_section_break"] = ["type", "break_type"],
            ["section_break"] = ["type", "break_type"],
            ["edit_section"] = ["margins", "orientation", "columns", "width", "height", "page_numbers", "line_numbers", "page_borders"],

            // FieldCommands
            ["add_bookmark"] = ["bookmark_name"],
            ["delete_bookmark"] = [],
            ["add_hyperlink"] = ["url", "bookmark_name", "text", "at"],
            ["edit_hyperlink"] = ["url", "bookmark_name", "text", "hyperlink_index"],
            ["delete_hyperlink"] = ["hyperlink_index"],
            ["add_math"] = ["omml", "math_paragraph", "at"],
            ["add_field"] = ["field_code", "at"],
            ["add_toc"] = ["toc_levels", "toc_title"],
            ["add_seq"] = ["seq_name", "text", "at"],
            ["update_fields"] = [],

            // DocumentCommands
            ["set_metadata"] = [],
            ["set_theme_fonts"] = [],
            ["set_theme_colors"] = [],
            ["set_background"] = [],
            ["set_watermark"] = ["font", "color", "diagonal", "opacity", "alt", "width", "height"],
            ["remove_watermark"] = [],
            ["remove_content_controls"] = [],

            // StyleDefinitionCommands / StyleApplicationCommands
            ["create_style"] = [.. StyleDefinitionOptions],
            ["edit_style"] = [.. StyleDefinitionOptions, "clear"],
            ["delete_style"] = [],
            ["change_style"] = ["to", "in_table"],
            ["convert"] = ["to"],
            ["match_style"] = ["from"],
            ["clear_direct_formatting"] = ["style", "preview"],
            ["normalize_style"] = ["preview"]
        };

    /// <summary>Keys that can never appear together because each would pick a different behavior.</summary>
    private static readonly (string Operation, string[] Keys, string Reason)[] ExclusiveOptions =
    [
        ("add_section_break", ["type", "break_type"], "they are the same option"),
        ("section_break", ["type", "break_type"], "they are the same option"),
        ("add_hyperlink", ["url", "bookmark_name"], "a link goes either to a URL or to a bookmark"),
        ("edit_hyperlink", ["url", "bookmark_name"], "a link goes either to a URL or to a bookmark"),
        ("set_header", ["content", "header_content"], "they are the same option"),
        ("set_footer", ["content", "header_content"], "they are the same option"),
        ("edit", ["text", "content"], "they are the same option"),
        ("add_image", ["file", "url"], "an image comes either from a file or from a URL"),
        ("replace_image", ["file", "url"], "an image comes either from a file or from a URL"),
        ("add_after", ["text", "content"], "they are the same option"),
        ("add_before", ["text", "content"], "they are the same option"),
       ("add_placeholder", ["text", "content"], "they are the same option"),
        ("add_checkbox", ["label", "labels"], "labels already gives each checkbox its label"),
        ("table", ["width", "column_widths"], "the column widths add up to the table width"),
        ("copy", ["count", "replacements"], "replacements makes one copy per entry")
    ];

    /// <summary>The options an operation accepts (empty when it takes none). For help text and tests.</summary>
    public static IReadOnlyList<string> GetOperationOptions(string operation) =>
        OperationOptions.TryGetValue(operation, out var options)
            ? options
            : throw new ArgumentException($"Unknown operation '{operation}'", nameof(operation));

    private static readonly Lazy<bool> OperationOptionsTableChecked = new(ValidateOperationOptionsTable);

    /// <summary>Fails fast on a table entry that is missing or names a key the Command model lacks.</summary>
    private static bool ValidateOperationOptionsTable()
    {
        var missing = SupportedOperations.Where(operation => !OperationOptions.ContainsKey(operation)).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException($"CommandValidator.OperationOptions has no entry for: {string.Join(", ", missing)}");
        var unknown = OperationOptions
            .SelectMany(entry => entry.Value.Where(option => !KnownKeys.Contains(option)).Select(option => $"{entry.Key}.{option}"))
            .ToList();
        if (unknown.Count > 0)
            throw new InvalidOperationException($"CommandValidator.OperationOptions names unknown keys: {string.Join(", ", unknown)}");
        return true;
    }

    /// <summary>
    /// All known command keys, derived from Command.cs via reflection.
    /// This ensures the validator stays in sync with the model.
    /// </summary>
    private static readonly Lazy<HashSet<string>> KnownKeysLazy = new(() =>
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        
        // Get all public properties from Command class
        var commandType = typeof(Command);
        var properties = commandType.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        
        foreach (var property in properties)
        {
            if (property.GetCustomAttribute<JsonIgnoreAttribute>() != null)
                continue;

            // Use JsonPropertyName attribute if present, otherwise use property name
            var jsonAttr = property.GetCustomAttribute<JsonPropertyNameAttribute>();
            var jsonName = jsonAttr?.Name ?? ToSnakeCase(property.Name);
            keys.Add(jsonName);
        }
        
        return keys;
    });

    private static HashSet<string> KnownKeys => KnownKeysLazy.Value;

    /// <summary>
    /// Converts PascalCase or camelCase to snake_case.
    /// </summary>
    private static string ToSnakeCase(string name)
    {
        if (string.IsNullOrEmpty(name))
            return name;

        var result = new System.Text.StringBuilder();
        for (int i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                // Add underscore before uppercase (except at start)
                if (i > 0 && !char.IsUpper(name[i - 1]))
                    result.Append('_');
                // Also handle consecutive uppercase followed by lowercase (e.g., XMLParser -> xml_parser)
                if (i > 0 && i < name.Length - 1 && char.IsUpper(name[i - 1]) && char.IsLower(name[i + 1]))
                    result.Append('_');
                result.Append(char.ToLowerInvariant(c));
            }
            else
            {
                result.Append(c);
            }
        }
        return result.ToString();
    }

    public CommandValidator(ILogger<CommandValidator> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Validates a JSON command element for unknown keys.
    /// Throws InvalidCommandException if unknown keys are found.
    /// </summary>
    public void ValidateCommand(JsonElement element, int commandIndex)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidCommandException(
                $"Command at index {commandIndex} must be a JSON object",
                "Provide command as {{\"key\": \"value\"}} format");
        }

        var unknownKeys = new List<string>();
        var primaryKeys = new List<string>();
        var genericAddKeys = new List<string>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        
        foreach (var property in element.EnumerateObject())
        {
            var key = property.Name;
            if (!seenKeys.Add(key))
            {
                throw new InvalidCommandException(
                    $"Duplicate key '{key}' in command at index {commandIndex}",
                    "Provide each key exactly once");
            }

            if (!KnownKeys.Contains(key))
            {
                unknownKeys.Add(key);
            }

            if (PrimaryOperationKeys.Contains(key))
            {
                primaryKeys.Add(key);
            }
            else if (GenericAddKeys.Contains(key))
            {
                genericAddKeys.Add(key);
            }
        }

        if (unknownKeys.Count > 0)
        {
            var firstUnknown = unknownKeys[0];
            var suggestion = FindSimilarKey(firstUnknown);
            
            _logger.LogWarning("[STAGE] CommandValidator.UnknownKey: index={Index}, keys={Keys}", 
                commandIndex, string.Join(", ", unknownKeys));

            throw new InvalidCommandException(
                $"Unknown key '{firstUnknown}' in command at index {commandIndex}",
                firstUnknown,
                suggestion);
        }

        if (genericAddKeys.Count > 1)
        {
            var keys = string.Join(", ", genericAddKeys);
            _logger.LogWarning("[STAGE] CommandValidator.AmbiguousCommand: index={Index}, operations={Operations}",
                commandIndex, keys);

            throw new InvalidCommandException(
                $"Command at index {commandIndex} contains multiple operations: {keys}",
                "Use exactly one positioning operation per add command.");
        }
        else if (genericAddKeys.Count == 1 && primaryKeys.Count == 0)
        {
            primaryKeys.Add(genericAddKeys[0]);
        }
        else if (genericAddKeys.Count == 1 && primaryKeys.Any(k => !ContentShortcutKeys.Contains(k)))
        {
            primaryKeys.Add(genericAddKeys[0]);
        }

        if (primaryKeys.Count > 1)
        {
            var keys = string.Join(", ", primaryKeys);
            _logger.LogWarning("[STAGE] CommandValidator.AmbiguousCommand: index={Index}, operations={Operations}",
                commandIndex, keys);

            throw new InvalidCommandException(
                $"Command at index {commandIndex} contains multiple operations: {keys}",
                "Use exactly one operation per command. Put separate operations in separate command objects.");
        }

        if (primaryKeys.Count == 1)
            ValidateOptionsForOperation(element, primaryKeys[0], commandIndex);
        ValidateVAlignAlias(element);
        ValidateListOptions(element);
        ValidateMarkdownImportOptions(element);
    }

    private static void ValidateMarkdownImportOptions(JsonElement element)
    {
        if (!TryGetProperty(element, "import_markdown", out var importProperty))
            return;

        if (importProperty.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(importProperty.GetString()))
            throw new InvalidCommandException("import_markdown must be a non-empty Markdown file path");

        var placementCount = new[] { "after", "before", "replace_target" }
            .Count(key => HasProperty(element, key));
        if (placementCount > 1)
            throw new InvalidCommandException("import_markdown accepts only one of after, before, or replace_target");

        if (TryGetProperty(element, "profile", out var profileProperty)
            && profileProperty.ValueKind != JsonValueKind.String
            && profileProperty.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidCommandException("profile must be a JSON object or a path to a reusable JSON profile");
        }
    }

    private static void ValidateListOptions(JsonElement element)
    {
        if (TryGetProperty(element, "indent_level", out var indentLevelProperty))
        {
            if (indentLevelProperty.ValueKind != JsonValueKind.Number || !indentLevelProperty.TryGetInt32(out var indentLevel))
                throw new InvalidCommandException("indent_level must be an integer from 0-8",
                    "Write the number without quotes, for example \"indent_level\": 1.");

            ListHelpers.ValidateIndentLevel(indentLevel);
        }

        if (TryGetProperty(element, "number_format", out var numberFormatProperty))
        {
            if (numberFormatProperty.ValueKind != JsonValueKind.String)
                throw new InvalidCommandException("number_format must be a string");

            ListHelpers.ValidateNumberFormat(numberFormatProperty.GetString());
        }

        if (TryGetProperty(element, "level_formats", out var levelFormatsProperty))
            ListHelpers.ParseLevelFormats(levelFormatsProperty);

        if (TryGetProperty(element, "numbering", out var numberingProperty))
            ListHelpers.ParseStyleNumbering(numberingProperty);

        if (TryGetProperty(element, "level_style", out var levelStyleProperty))
            ListHelpers.ValidateLevelStyle(levelStyleProperty);

        ValidateBulletPreset(element);
        ValidateNextStyleAlias(element);
        ValidateQFormatAlias(element);
    }

    private static void ValidateBulletPreset(JsonElement element)
    {
        if (!TryGetProperty(element, "bullet_preset", out var presetProperty))
            return;

        if (presetProperty.ValueKind != JsonValueKind.String
            || !string.Equals(presetProperty.GetString(), "word_default", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidCommandException("bullet_preset must be 'word_default'");
        }

        if (HasProperty(element, "bullet_char"))
        {
            throw new InvalidCommandException(
                "bullet_preset cannot be combined with bullet_char",
                "Use bullet_preset for the native Word glyph/font pairing, or bullet_char for a custom glyph.");
        }

        if (TryGetProperty(element, "level_formats", out var levelFormatsProperty)
            && levelFormatsProperty.ValueKind == JsonValueKind.Array
            && levelFormatsProperty.EnumerateArray().Any(level =>
                level.ValueKind == JsonValueKind.Object
                && (HasProperty(level, "text") || HasProperty(level, "font"))))
        {
            throw new InvalidCommandException(
                "bullet_preset cannot be combined with level_formats text or font",
                "Keep style, indent, hanging, follow, and alignment overrides, but omit text and font to preserve the preset glyph pairing.");
        }

        if (TryGetProperty(element, "create_abstract_num", out var createProperty)
            && (createProperty.ValueKind != JsonValueKind.String
                || !string.Equals(createProperty.GetString(), "bullet", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidCommandException("bullet_preset is only valid for bullet numbering definitions");
        }

        if (TryGetProperty(element, "set_list", out _)
            && TryGetProperty(element, "type", out var typeProperty)
            && (typeProperty.ValueKind != JsonValueKind.String
                || !string.Equals(typeProperty.GetString(), "bullet", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidCommandException("bullet_preset is only valid when set_list type is 'bullet'");
        }
    }

    private static void ValidateNextStyleAlias(JsonElement element)
    {
        if (HasProperty(element, "next_style") && HasProperty(element, "next_style_name"))
        {
            throw new InvalidCommandException(
                "Use either next_style or next_style_name, not both",
                "Prefer next_style; next_style_name is retained for backward compatibility.");
        }
    }

    private static void ValidateQFormatAlias(JsonElement element)
    {
        if (HasProperty(element, "qformat") && HasProperty(element, "q_format"))
        {
            throw new InvalidCommandException(
                "Use either qformat or q_format, not both",
                "Prefer qformat; q_format is retained for backward compatibility.");
        }
    }

    private static void ValidateVAlignAlias(JsonElement element)
    {
        if (HasProperty(element, "valign") && HasProperty(element, "v_align"))
        {
            throw new InvalidCommandException(
                "Use either valign or v_align, not both",
                "Prefer valign; v_align is retained for backward compatibility.");
        }
    }

    /// <summary>
    /// Rejects every key the operation does not read (see <see cref="OperationOptions"/>), more than
    /// one position, and options that contradict each other, so nothing is silently ignored.
    /// </summary>
    private static void ValidateOptionsForOperation(JsonElement element, string operationKey, int commandIndex)
    {
        _ = OperationOptionsTableChecked.Value;
        var operation = operationKey.ToLowerInvariant();
        var allowed = OperationOptions[operation];

        // Position: at most one of after/before (and add_after/add_before for new content, to for move).
        var positionKeys = operation == "move"
            ? new[] { "to", "after", "before" }
            : InsertPositionOptions;
        var positions = positionKeys.Where(key => HasProperty(element, key) && !key.Equals(operation, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var countsOperation = operation is "add_after" or "add_before";
        var takesPosition = countsOperation || allowed.Intersect(positionKeys, StringComparer.OrdinalIgnoreCase).Any();
        if (takesPosition && positions.Count + (countsOperation ? 1 : 0) > 1)
        {
            var given = countsOperation ? positions.Prepend(operation) : positions;
            throw new InvalidCommandException(
                $"Command at index {commandIndex} gives more than one position: {string.Join(", ", given)}",
                "Use exactly one of " + string.Join(", ", positionKeys) + ".");
        }

        foreach (var property in element.EnumerateObject())
        {
            var key = property.Name;
            if (key.Equals(operation, StringComparison.OrdinalIgnoreCase) ||
                allowed.Contains(key, StringComparer.OrdinalIgnoreCase))
                continue;

            var owners = OperationOptions.Where(entry => entry.Value.Contains(key, StringComparer.OrdinalIgnoreCase))
                .Select(entry => entry.Key).Take(6).ToList();
            throw new InvalidCommandException(
                $"Option '{key}' is not valid for '{operation}' (command index {commandIndex})",
                (allowed.Length == 0
                    ? $"'{operation}' takes no options."
                    : $"Options for '{operation}': {string.Join(", ", allowed)}.") +
                (owners.Count > 0 ? $" '{key}' belongs to: {string.Join(", ", owners)}." : "") +
                $" See help(command=\"{operation}\").");
        }

        foreach (var (exclusiveOperation, keys, reason) in ExclusiveOptions)
        {
            if (exclusiveOperation != operation) continue;
            var present = keys.Where(key => HasProperty(element, key)).ToList();
            if (present.Count > 1)
                throw new InvalidCommandException(
                    $"Options {string.Join(" and ", present.Select(key => $"'{key}'"))} cannot be combined in '{operation}' " +
                    $"(command index {commandIndex}): {reason}",
                    $"Use only one of {string.Join(", ", keys)}.");
        }
    }

    private static bool HasProperty(JsonElement element, string propertyName) =>
        element.EnumerateObject().Any(property =>
            property.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase));

    private static bool TryGetProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Validates a batch of commands.
    /// </summary>
    public void ValidateCommands(JsonElement commandsArray)
    {
        if (commandsArray.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidCommandException(
                "Commands must be an array",
                "Provide commands as a JSON array: [{...}, {...}]");
        }

        int index = 0;
        foreach (var element in commandsArray.EnumerateArray())
        {
            ValidateCommand(element, index);
            index++;
        }

        _logger.LogDebug("[STAGE] CommandValidator.Complete: validated {Count} commands", index);
    }

    /// <summary>
    /// Rejects commands that explicitly change document layout or formatting.
    /// Content edits can still change pagination; this guard only prevents explicit
    /// page setup, header/footer, image, table/list-definition, style, and direct-formatting changes.
    /// </summary>
    public void ValidatePreserveLayout(JsonElement commandsArray)
    {
        if (commandsArray.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidCommandException(
                "Commands must be an array",
                "Provide commands as a JSON array: [{...}, {...}]");
        }

        var index = 0;
        foreach (var element in commandsArray.EnumerateArray())
        {
            // Check every operation key, not just the first: add_after/add_before are positioning
            // modifiers, so {"add_after":"ID","table":[...]} is really a table insertion.
            var operation = element.EnumerateObject()
                .Select(property => property.Name)
                .Where(key => PrimaryOperationKeys.Contains(key) || GenericAddKeys.Contains(key))
                .FirstOrDefault(ExplicitLayoutOperations.Contains);

            // Belt and braces: judge the command type the executor will actually run.
            if (operation == null && ResolveCommandType(element) is { } resolvedType &&
                ExplicitLayoutCommandTypes.Contains(resolvedType))
            {
                operation = resolvedType.ToString();
            }

            if (operation != null)
            {
                throw new InvalidCommandException(
                    $"Operation '{operation}' is not allowed when preserve_layout is true at command index {index}",
                    "Remove the layout-changing command or run a separate explicitly authorized edit with preserve_layout disabled.");
            }

            var formattingOption = element.EnumerateObject()
                .Select(property => property.Name)
                .FirstOrDefault(ExplicitFormattingOptions.Contains);

            if (formattingOption != null)
            {
                throw new InvalidCommandException(
                    $"Formatting option '{formattingOption}' is not allowed when preserve_layout is true at command index {index}",
                    "Omit explicit formatting and let text edits inherit the existing document formatting.");
            }

            index++;
        }

        _logger.LogDebug("[STAGE] CommandValidator.PreserveLayout: validated {Count} commands", index);
    }

    /// <summary>Command types that explicitly change layout or formatting (see ExplicitLayoutOperations).</summary>
    private static readonly HashSet<CommandType> ExplicitLayoutCommandTypes =
    [
        CommandType.ImportMarkdown, CommandType.Copy,
        CommandType.AddTable, CommandType.AddRow, CommandType.DeleteRow, CommandType.DeleteTable, CommandType.EditCell,
        CommandType.AddColumn, CommandType.DeleteColumn, CommandType.MergeCells, CommandType.MergeRows,
        CommandType.SplitCell, CommandType.EditTable, CommandType.EditRow, CommandType.MoveRow, CommandType.AddCaption,
        CommandType.FixTableGrid, CommandType.FixOrphanedMerges, CommandType.RedistributeColumns,
        CommandType.ClearCellMerge, CommandType.EditGridColumn,
        CommandType.RemoveList, CommandType.SetList, CommandType.EditListItem, CommandType.EditListLevel,
        CommandType.MatchListIndent, CommandType.FixAllListIndents, CommandType.EditAbstractNum,
        CommandType.EditListsWhere, CommandType.NormalizeListHierarchy, CommandType.ReassignList,
        CommandType.DeleteAbstractNum, CommandType.PruneUnusedLists, CommandType.ConsolidateLists,
        CommandType.RenumberAbstractNums, CommandType.CreateAbstractNum,
        CommandType.SetHeader, CommandType.SetFooter, CommandType.RemoveHeader, CommandType.RemoveFooter,
        CommandType.AddImage, CommandType.DeleteImage, CommandType.ReplaceImage, CommandType.MoveImage,
        CommandType.AddPageBreak, CommandType.AddSectionBreak, CommandType.EditSection,
        CommandType.AddPlaceholder,
        CommandType.SetBackground, CommandType.SetWatermark, CommandType.RemoveWatermark,
        CommandType.CreateStyle, CommandType.EditStyle, CommandType.DeleteStyle, CommandType.ChangeStyle,
        CommandType.MatchStyle, CommandType.ConvertStyle, CommandType.ClearDirectFormatting, CommandType.NormalizeStyle
    ];

    private static CommandType? ResolveCommandType(JsonElement element)
    {
        try
        {
            return Command.FromJson(element).GetCommandType();
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or DocuPatchException)
        {
            return null; // Parsing reports malformed commands with a precise error later.
        }
    }

    /// <summary>
    /// Finds a similar known key using Levenshtein distance.
    /// Returns null if no close match found.
    /// </summary>
    private static string? FindSimilarKey(string unknownKey)
    {
        const int maxDistance = 3; // Allow up to 3 character differences
        
        string? bestMatch = null;
        int bestDistance = int.MaxValue;

        foreach (var knownKey in KnownKeys)
        {
            var distance = LevenshteinDistance(unknownKey.ToLowerInvariant(), knownKey.ToLowerInvariant());
            if (distance < bestDistance && distance <= maxDistance)
            {
                bestDistance = distance;
                bestMatch = knownKey;
            }
        }

        return bestMatch;
    }

    /// <summary>
    /// Computes Levenshtein distance between two strings.
    /// </summary>
    private static int LevenshteinDistance(string a, string b)
    {
        if (string.IsNullOrEmpty(a)) return b?.Length ?? 0;
        if (string.IsNullOrEmpty(b)) return a.Length;

        var matrix = new int[a.Length + 1, b.Length + 1];

        for (int i = 0; i <= a.Length; i++)
            matrix[i, 0] = i;
        for (int j = 0; j <= b.Length; j++)
            matrix[0, j] = j;

        for (int i = 1; i <= a.Length; i++)
        {
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                matrix[i, j] = Math.Min(
                    Math.Min(matrix[i - 1, j] + 1, matrix[i, j - 1] + 1),
                    matrix[i - 1, j - 1] + cost);
            }
        }

        return matrix[a.Length, b.Length];
    }
}
