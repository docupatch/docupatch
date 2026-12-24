using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DocuPatch.Models;

/// <summary>
/// JSON converter that accepts both boolean true and string values for underline.
/// Boolean true is converted to "single" style.
/// </summary>
public class BoolOrStringConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.True)
        {
            return "single";
        }
        else if (reader.TokenType == JsonTokenType.False)
        {
            return "none";
        }
        else if (reader.TokenType == JsonTokenType.String)
        {
            return reader.GetString();
        }
        else if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }
        throw new JsonException($"Unexpected token type: {reader.TokenType}. Expected boolean or string.");
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (value == null)
            writer.WriteNullValue();
        else
            writer.WriteStringValue(value);
    }
}

/// <summary>
/// JSON converter that accepts a position given as either a string or a number.
/// </summary>
public class NumberOrStringConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            return reader.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        else if (reader.TokenType == JsonTokenType.String)
        {
            return reader.GetString();
        }
        else if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }
        throw new JsonException($"Unexpected token type: {reader.TokenType}. Expected number or string.");
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (value == null)
            writer.WriteNullValue();
        else
            writer.WriteStringValue(value);
    }
}

/// <summary>
/// Represents a single command in the edit operation.
/// Commands are flat JSON objects with operation-specific keys.
/// </summary>
public class Command
{
    // Core identifiers
    public string? Edit { get; set; }           // Target ID for editing
    public string? AddAfter { get; set; }       // Add element after this ID
    public string? AddBefore { get; set; }      // Add element before this ID
    public string? Delete { get; set; }         // Delete element with this ID
    public string? Move { get; set; }           // Move element with this ID
    public string? Copy { get; set; }           // Copy the element (or block starting) with this ID
    public string? Through { get; set; }        // copy: last element of the block
    public List<Dictionary<string, string>>? Replacements { get; set; } // copy: one find/replace map per copy
    public bool? ContinueLists { get; set; }    // copy: copied lists continue instead of restarting

    // Content specification
    public object? Text { get; set; }           // String or run array
    public object? Content { get; set; }        // Explicit run array
    public string? Style { get; set; }          // Style name

    // Position modifiers
    public string? After { get; set; }          // Position after (for move)
    public string? Before { get; set; }         // Position before (for move)
    public string? To { get; set; }             // Position "first", "last"

    // Shortcut commands
    public string? H1 { get; set; }
    public string? H2 { get; set; }
    public string? H3 { get; set; }
    public string? H4 { get; set; }
    public string? H5 { get; set; }
    public string? H6 { get; set; }
    public string? P { get; set; }
    public string[]? Bullet { get; set; }
    public string[]? Numbered { get; set; }
    public object? Table { get; set; }          // 2D array of cell contents

    // Markdown import planning. The planner expands this operation into the
    // existing paragraph/list/table/delete commands before execution.
    public string? ImportMarkdown { get; set; } // Path to Markdown input
    public object? Profile { get; set; }        // Profile object or path to reusable JSON profile
    public string? ReplaceTarget { get; set; }  // Replace a template placeholder paragraph
    [JsonIgnore]
    public bool InternalLiteralText { get; set; } // Planner-only: bypass inline Markdown parsing

    // Table operations
    public string? AddRow { get; set; }         // Add row after this ID
    public string? AddRowBefore { get; set; }   // Add row before this ID
    public string? DeleteRow { get; set; }      // Delete row with this ID
    public string? DeleteTable { get; set; }     // Delete entire table (any row ID in table)
    public string[]? Cells { get; set; }        // Cell contents for new row
    public string? EditCell { get; set; }       // Cell reference "ROW_ID[N]"
    public string? AddColumn { get; set; }      // Add column (row ID reference)
    public string? DeleteColumn { get; set; }   // Delete column (row ID reference)
    public int? Index { get; set; }             // Column index
    public string? MergeCells { get; set; }     // Merge horizontal cells
    public string? MergeRows { get; set; }      // Merge vertical cells
    public int? Start { get; set; }             // Start index for merge/numbered list
    public int? Count { get; set; }             // Count for merge operations
    public int? Column { get; set; }            // Column for vertical merge
    public string? SplitCell { get; set; }      // Split cell reference
    public string? EditTable { get; set; }      // Edit table properties

    // Table repair commands
    public string? FixTableGrid { get; set; }   // Fix grid/span mismatches (table row ID)
    public string? FixOrphanedMerges { get; set; } // Fix vMerge without restart (table row ID)
    public string? RedistributeColumns { get; set; } // Redistribute column widths (table row ID)
    public string? Method { get; set; }         // Column redistribution: equal or proportional
    public string? ClearCellMerge { get; set; } // Clear merge from cell (ROW_ID[N])
    public string? EditGridColumn { get; set; } // Edit grid column directly (table row ID)
    public int? GridColumn { get; set; }        // Grid column index for edit_grid_column
    public string? GridWidth { get; set; }      // Width for edit_grid_column

    // Extended table row operations
    public string? EditRow { get; set; }        // Edit row properties
    public string? HeightRule { get; set; }     // Row height rule: "auto", "atLeast", "exact"
    public bool? Header { get; set; }           // Repeat as header row
    public bool? CantSplit { get; set; }        // Prevent row splitting across pages

    // Extended table cell properties
    [JsonPropertyName("valign")]
    public string? VAlign { get; set; }         // Vertical alignment: "top", "center", "bottom"
    [JsonPropertyName("v_align")]
    public string? LegacyVAlign { get; set; }   // Legacy alias retained for compatibility
    [JsonIgnore]
    public string? EffectiveVAlign => VAlign ?? LegacyVAlign;
    public string? Padding { get; set; }        // Uniform cell padding
    [JsonIgnore]
    public object? PaddingObject { get; set; }  // Internal parsed form for per-side padding

    /// <summary>edit_table: remove every cell's own margins (tcMar), so all cells use the table's.</summary>
    [JsonPropertyName("clear_cell_padding")]
    public bool? ClearCellPadding { get; set; }
    [JsonIgnore]
    public object? BordersObject { get; set; }  // Internal parsed form for complex cell borders
    [JsonPropertyName("nowrap")]
    public bool? NoWrap { get; set; }           // Prevent text wrapping (edit_cell only)

    // New-table formatting (table) and bulk row/cell formatting (edit_table)
    public string? Like { get; set; }           // Copy the look of the table containing this row/paragraph ID
    public string[]? ColumnWidths { get; set; } // Absolute width of each new column
    public string? HeaderStyle { get; set; }    // Paragraph style for the first row's cells
    public string? CellStyle { get; set; }      // Paragraph style for the other rows' cells
    public string? HeaderShading { get; set; }  // Cell fill for the first row
    public string? RowHeight { get; set; }      // Height of every row (table, edit_table)

    // Extended table properties
    [JsonIgnore]
    public string? TableIndent { get; set; }    // Internal parsed form for table left indent
    public string? Layout { get; set; }         // Table layout: "auto", "fixed"
    public object? Look { get; set; }           // Table look options

    // Table caption
    public string? AddCaption { get; set; }     // Add caption to table (table row ID)
    public string? Label { get; set; }          // Auto-numbered label: "Table", "Figure"
    [JsonIgnore]
    public string? CaptionPosition { get; set; } // Internal parsed form for caption position
    public string? CaptionStyle { get; set; }   // Caption paragraph style

    // Table properties
    public string? Width { get; set; }
    public string? Alignment { get; set; }
    public string? Borders { get; set; }
    public string? Shading { get; set; }

    // List operations
    public string? ContinueFrom { get; set; }   // Continue list from this para ID
    public IndentSpec? Indent { get; set; }     // Indent specification
    public int? IndentLevel { get; set; }       // Indent level (0-8) for lists
    public string? RemoveList { get; set; }     // Remove numbering from para
    public string? SetList { get; set; }        // Convert to list type
    public string? Type { get; set; }           // List type: "bullet" or "numbered"
    public int? Level { get; set; }             // Heading level (1-9)
    public string? EditListItem { get; set; }   // Edit existing list item properties
    public bool? RestartNumbering { get; set; } // Restart numbering at Start value
    public string? NumberFormat { get; set; }   // Number format: "decimal", "lowerLetter", "upperLetter", "lowerRoman", "upperRoman"
    public string? BulletChar { get; set; }     // Custom bullet character
    public string? BulletPreset { get; set; }   // Named bullet glyph/font pairing (currently: "word_default")
    public object? LevelFormats { get; set; }   // Per-level format definitions (array of LevelFormat objects)
    public bool? Legal { get; set; }            // Use legal numbering style (1.1, 1.2, 1.1.1)
    public string? ListIndent { get; set; }     // Left indent for list items: "0.5in", "720" (twips)
    public string? ListHanging { get; set; }    // Hanging indent for list items: "0.25in", "360" (twips)
    public string? EditListLevel { get; set; }  // Edit list level definition (para ID in list)
    public string? MatchListIndent { get; set; } // Match list indent from another paragraph
    public string? MatchFrom { get; set; }      // Source paragraph ID to match indent from
    public bool? FixAllListIndents { get; set; } // Auto-fix all misaligned list indents
    public bool? Preview { get; set; }          // Preview mode - show changes without applying
    
    // Direct abstractNum editing (advanced)
    public int? EditAbstractNum { get; set; }   // Edit abstractNum by ID directly (from explore view=lists)
    public object? LevelStyle { get; set; }     // Paragraph style linked to the selected numbering level, or false to unlink
    
    // Bulk list operations with filters
    public object? EditListsWhere { get; set; } // Filter object: {style, current_indent, type, abstract_num_id}
    public string? SetIndent { get; set; }      // New indent value for bulk operations
    public int? ReassignTo { get; set; }        // Target abstractNumId for bulk reassignment
    
    // List cleanup commands
    public object? NormalizeListHierarchy { get; set; }  // Para ID, abstractNumId (int), or filter object
    public string? BaseIndent { get; set; }              // Starting indent for level 0 (e.g., "0.5in")
    public string? Increment { get; set; }               // Indent increment per level (e.g., "0.5in")
    public string? ReassignList { get; set; }            // Para ID to reassign to different list
    public int? ToAbstractNum { get; set; }              // Target abstractNumId for reassignment
    public int? ToNumId { get; set; }                    // Target numId for reassignment
    public int? DeleteAbstractNum { get; set; }          // Delete specific abstractNum by ID
    public bool? PruneUnusedLists { get; set; }          // Delete all unused abstractNums
    public int? ConsolidateLists { get; set; }           // Target abstractNumId to merge into
    public int[]? FromAbstractNums { get; set; }         // Source abstractNumIds to merge from
    public bool? RenumberAbstractNums { get; set; }      // Renumber all abstractNums sequentially
    public string? CreateAbstractNum { get; set; }        // Create new abstractNum: "bullet" or "numbered"

    // Edit operations
    public string? Insert { get; set; }         // Text to insert
    [JsonConverter(typeof(NumberOrStringConverter))]
    public string? At { get; set; }             // Position: "start", "end", or index
    public string? Replace { get; set; }        // Text to find and replace
    public string? With { get; set; }           // Replacement text
    public string? Find { get; set; }           // Text to find (alternative syntax)
    public string? ReplaceWith { get; set; }    // Replacement (alternative syntax)
    public SpacingSpec? Spacing { get; set; }   // Paragraph spacing

    // Header/Footer operations
    public string? SetHeader { get; set; }      // "default", "first", "even"
    public string? SetFooter { get; set; }      // "default", "first", "even"
    public string? RemoveHeader { get; set; }
    public string? RemoveFooter { get; set; }
    public object? HeaderContent { get; set; }  // Commands for header content
    public int? Section { get; set; }           // Target section index (1-based), null = final section

    // Image operations
    public string? AddImage { get; set; }       // Paragraph ID to add image
    public string? DeleteImage { get; set; }    // Paragraph ID to delete image
    public string? ReplaceImage { get; set; }   // Paragraph ID to replace image
    public string? MoveImage { get; set; }      // Paragraph ID holding the image to move
    public string? File { get; set; }           // File path for image
    public string? Base64 { get; set; }         // Base64-encoded image data
    public string? Url { get; set; }            // URL to download image
    public string? Format { get; set; }         // Image format (png, jpg, etc.)
    public string? Height { get; set; }         // Image height
    public bool? Floating { get; set; }         // Floating image
    public string? Wrap { get; set; }           // Text wrap type
    public string? Alt { get; set; }            // Alt text for accessibility
    public object? Position { get; set; }       // Position for floating image

    // Move row operation
    public string? MoveRow { get; set; }        // Row ID to move

    // Comment/Footnote/Endnote
    public string? AddComment { get; set; }     // Paragraph ID
    public string? AddFootnote { get; set; }    // Paragraph ID
    public string? AddEndnote { get; set; }     // Paragraph ID
    public string? DeleteComment { get; set; }
    public string? DeleteFootnote { get; set; }
    public string? DeleteEndnote { get; set; }
    public string? Author { get; set; }
    public object? ReplyComment { get; set; }   // Comment ID (3 or "comment-3")
    public object? ResolveComment { get; set; } // Comment ID
    public bool? Resolved { get; set; }         // resolve_comment: false reopens the thread

    // Tracked changes: "all", a change ID, a paragraph/row ID, or a list of IDs
    public object? AcceptChanges { get; set; }
    public object? RejectChanges { get; set; }

    // Section/Page breaks
    public string? AddPageBreak { get; set; }
    public string? AddSectionBreak { get; set; }
    public string? SectionBreak { get; set; }   // Shortcut: {"section_break": "PREV", "break_type": "nextPage"}
    public string? BreakType { get; set; }       // Alias for Type when used with section breaks
    public string? EditSection { get; set; }
    public object? Margins { get; set; }
    public string? Orientation { get; set; }
    public int? Columns { get; set; }

    // Extended section properties
    public object? PageNumbers { get; set; }    // Page numbering: {start, format}
    public object? LineNumbers { get; set; }    // Line numbering: {count_by, start, restart, distance} or false
    public object? PageBorders { get; set; }    // Page borders: {style, color, width, offset, sides} or false

    // Document-level properties
    public bool? RepairMissingIds { get; set; } // Explicitly add missing Word paragraph/row IDs
    public object? SetMetadata { get; set; }    // {title, author, subject, keywords, description, category}
    public object? SetThemeFonts { get; set; }  // {heading, body}: the theme's major and minor Latin fonts
    public object? SetThemeColors { get; set; } // {accent1: "1F4E79", ...}: the theme's color scheme
    [JsonIgnore]
    public DocuPatch.Engine.ThemeColors.ThemeColorSpec? ThemeColorSpec { get; set; } // color named a theme color (set when the command runs)
    public object? SetBackground { get; set; }  // Color "#RRGGBB" or false to remove
    public object? SetWatermark { get; set; }   // Text string or {image: "path"} with options
    public bool? RemoveWatermark { get; set; }  // Remove existing watermark
    public bool? RemoveContentControls { get; set; } // Remove content controls (keep text)
    public string? AddPlaceholder { get; set; } // Paragraph ID to wrap in a placeholder content control
    public string? AddCheckbox { get; set; }    // Paragraph ID or ROW_ID[N] cell reference (the first when given a list)
    [JsonIgnore]
    public string[]? CheckboxTargets { get; set; } // Every target of add_checkbox
    public string[]? Labels { get; set; }       // add_checkbox: one checkbox per label
    public bool? Checked { get; set; }          // add_checkbox: initial state
    public bool? Diagonal { get; set; }         // Watermark diagonal orientation
    public double? Opacity { get; set; }        // Watermark opacity 0.0-1.0

    // Bookmarks and hyperlinks
    public string? AddBookmark { get; set; }    // Paragraph ID to add bookmark
    public string? DeleteBookmark { get; set; } // Bookmark name to delete
    public string? BookmarkName { get; set; }   // Name for new bookmark
    public int? AnnotationId { get; set; }     // Native w:id for selecting a comment, footnote, or endnote
    public string? AddHyperlink { get; set; }   // Paragraph ID to add hyperlink
    public string? EditHyperlink { get; set; }  // Paragraph ID containing hyperlink to edit
    public string? DeleteHyperlink { get; set; } // Paragraph ID containing hyperlink to delete
    public int? HyperlinkIndex { get; set; }    // Index of hyperlink in paragraph (0-based, default 0)

    // Field commands
    public string? AddField { get; set; }       // Paragraph ID to add field
    public string? FieldCode { get; set; }      // Field instruction code (e.g., "DATE \\@ \"MMMM d, yyyy\"")
    public string? AddToc { get; set; }         // Position or paragraph ID for TOC
    public string? TocLevels { get; set; }      // TOC heading levels, e.g., "1-3"
    public string? TocTitle { get; set; }       // Optional title for TOC
    public string? AddSeq { get; set; }         // Paragraph ID to add SEQ field
    public string? SeqName { get; set; }        // SEQ field identifier (e.g., "Figure", "Table")
    public string? UpdateFields { get; set; }   // "all" or an element ID: recompute the results of computable fields

    // Run-level (character) formatting for direct application
    public bool? Bold { get; set; }             // Apply bold
    public bool? Italic { get; set; }           // Apply italic
    [JsonConverter(typeof(BoolOrStringConverter))]
    public string? Underline { get; set; }      // Underline style: "single", "double", "wave", "none", etc. (also accepts true/false)
    public bool? Strike { get; set; }           // Apply strikethrough
    public bool? DoubleStrike { get; set; }     // Apply double strikethrough
    public string? Color { get; set; }          // Text color: "#RRGGBB"
    public string? Highlight { get; set; }      // Highlight color: Word named colors ("yellow", "green", etc.)
    public string? TextShading { get; set; }    // Text background color: "#RRGGBB" (any hex color)
    public double? FontSize { get; set; }       // Font size in points
    public string? Font { get; set; }           // Font family name
    public bool? Subscript { get; set; }        // Apply subscript
    public bool? Superscript { get; set; }      // Apply superscript

    // Style definition operations (paragraph styles only, no character styles)
    public string? CreateStyle { get; set; }    // Create new paragraph style (style name)
    public string? EditStyle { get; set; }      // Edit existing paragraph style (style name)
    public string? DeleteStyle { get; set; }    // Delete paragraph style (style name)
    public string[]? Clear { get; set; }        // Clear specific properties from a style
    public string? ChangeStyle { get; set; }    // Batch change: source style to replace
    // Note: change_style uses command.To for target style (JSON "to" key)
    public string? Convert { get; set; }        // Convert paragraph to different style (para ID; the first when given a list)
    [JsonIgnore]
    public string[]? ConvertIds { get; set; }   // Every paragraph ID when convert is given a list
    public string[]? InTable { get; set; }      // change_style: limit to the tables containing these row/paragraph IDs
    public string? MatchStyle { get; set; }     // Match style from another paragraph (target ID)
    public string? From { get; set; }           // Source ID for match_style
    public string? ClearDirectFormatting { get; set; } // Clear direct formatting from paragraph(s) - para ID or "all"
    public string? NormalizeStyle { get; set; } // Normalize all paragraphs with this style (remove direct formatting)
    public string? BasedOn { get; set; }        // Base style for inheritance
    public string? NextStyle { get; set; }      // Style to apply to following paragraph
    public string? NextStyleName { get; set; }  // Legacy alias for next_style
    [JsonIgnore]
    public string? EffectiveNextStyle => NextStyle ?? NextStyleName;
    public int? OutlineLevel { get; set; }      // Outline level for headings (1-9)
    public object? Numbering { get; set; }       // Style numbering link: {num_id|abstract_num_id, level}, or false to disable

    // Style visibility properties
    public bool? SemiHidden { get; set; }       // Hide from Word style gallery (semiHidden)
    public bool? UnhideWhenUsed { get; set; }   // Show in gallery once applied (unhideWhenUsed)
    public bool? Hidden { get; set; }           // Fully hide style (hidden)
    [JsonPropertyName("qformat")]
    public bool? QFormat { get; set; }          // Show in Quick Styles gallery (qFormat)
    [JsonPropertyName("q_format")]
    public bool? LegacyQFormat { get; set; }    // Legacy snake_case alias for qformat
    [JsonIgnore]
    public bool? EffectiveQFormat => QFormat ?? LegacyQFormat;
    public int? UiPriority { get; set; }        // Gallery sort order (uiPriority)
    public bool? KeepWithNext { get; set; }     // Keep with next paragraph
    public bool? KeepLinesTogether { get; set; } // Keep all lines on same page
    public bool? ContextualSpacing { get; set; } // Ignore space before/after between paragraphs of the same style
    public bool? PageBreakBefore { get; set; }  // Page break before paragraph
    public bool? AllCaps { get; set; }          // All caps formatting
    public bool? SmallCaps { get; set; }         // Small caps formatting

    // Paragraph flow control
    public bool? WidowControl { get; set; }      // Prevent widow/orphan lines

    // Tab stops
    public object? Tabs { get; set; }            // Tab stop array or empty array to clear

    // Paragraph borders and shading (not just table cells)
    [JsonIgnore]
    public object? ParagraphBorders { get; set; } // Internal parsed form for paragraph borders
    [JsonIgnore]
    public object? ParagraphShading { get; set; } // Internal parsed form for paragraph shading

    // Math equations (OMML - Office Math Markup Language)
    public string? AddMath { get; set; }          // Paragraph ID to add inline math
    public string? Omml { get; set; }             // Raw OMML XML (m:oMath or m:oMathPara content)
    public bool? MathParagraph { get; set; }      // If true, creates display math (m:oMathPara), else inline

    /// <summary>
    /// Parses a JSON element into a Command object.
    /// </summary>
    public static Command FromJson(JsonElement element)
    {
        var jsonObject = JsonNode.Parse(element.GetRawText()) as JsonObject
            ?? throw new JsonException("Command must be a JSON object");

        var borders = RemoveProperty(jsonObject, "borders");
        var shading = RemoveProperty(jsonObject, "shading");
        var padding = RemoveProperty(jsonObject, "padding");
        var position = RemoveProperty(jsonObject, "position");
        var indent = RemoveProperty(jsonObject, "indent");
        var convertIds = NormalizeIdList(jsonObject, "convert", keepFirst: true);
        var checkboxTargets = NormalizeIdList(jsonObject, "add_checkbox", keepFirst: true);
        NormalizeIdList(jsonObject, "in_table", keepFirst: false);

        var command = JsonSerializer.Deserialize<Command>(jsonObject.ToJsonString(), JsonOptions)
            ?? throw new JsonException("Failed to parse command");

        if (borders is JsonElement bordersValue)
        {
            if (HasOperation(element, "edit_cell"))
            {
                if (bordersValue.ValueKind == JsonValueKind.String)
                    command.Borders = bordersValue.GetString();
                else
                    command.BordersObject = bordersValue.Clone();
            }
            else if (HasAnyOperation(element, "table", "edit_table"))
            {
                command.Borders = RequireString(bordersValue, "borders");
            }
            else
            {
                command.ParagraphBorders = bordersValue.Clone();
            }
        }

        if (convertIds is { Length: > 1 })
            command.ConvertIds = convertIds;
        command.CheckboxTargets = checkboxTargets;

        if (shading is JsonElement shadingValue)
        {
            if (HasAnyOperation(element, "edit_cell", "edit_row"))
                command.Shading = RequireString(shadingValue, "shading");
            else
                command.ParagraphShading = shadingValue.Clone();
        }

        if (padding is JsonElement paddingValue)
        {
            if (paddingValue.ValueKind == JsonValueKind.String)
                command.Padding = paddingValue.GetString();
            else if (paddingValue.ValueKind == JsonValueKind.Object)
                command.PaddingObject = paddingValue.Clone();
            else if (paddingValue.ValueKind == JsonValueKind.Null)
                throw new JsonException(HasOperation(element, "edit_cell")
                    ? "'padding' cannot be null. To remove the cell's own margins so it uses the table's, use \"padding\": \"table\""
                    : "'padding' cannot be null: give a size string or an object with side values");
            else
                throw new JsonException("'padding' must be a size string or an object with side values");
        }

        if (position is JsonElement positionValue)
        {
            if (HasOperation(element, "add_caption"))
                command.CaptionPosition = RequireString(positionValue, "position");
            else
                command.Position = positionValue.Clone();
        }

        if (indent is JsonElement indentValue)
        {
            if (HasOperation(element, "edit_table") || HasOperation(element, "table"))
            {
                command.TableIndent = RequireString(indentValue, "indent");
            }
            else
            {
                if (indentValue.ValueKind != JsonValueKind.Object)
                    throw new JsonException("'indent' must be an object with paragraph indent values");
                command.Indent = JsonSerializer.Deserialize<IndentSpec>(indentValue.GetRawText(), JsonOptions)
                    ?? throw new JsonException("Failed to parse 'indent'");
            }
        }

        return command;
    }

    /// <summary>
    /// Reads an option that takes one ID or a list of IDs. With <paramref name="keepFirst"/>, the JSON
    /// keeps the first ID as a string (the operation key stays a string target); otherwise a single ID
    /// becomes a one-element list. Returns every ID, or null when the key is absent.
    /// </summary>
    private static string[]? NormalizeIdList(JsonObject jsonObject, string propertyName, bool keepFirst)
    {
        var actualName = jsonObject.Select(property => property.Key)
            .FirstOrDefault(key => key.Equals(propertyName, StringComparison.OrdinalIgnoreCase));
        if (actualName == null || jsonObject[actualName] is not { } node)
            return null;

        string[] ids;
        if (node is JsonArray array)
        {
            ids = array.Select((item, index) => item is JsonValue value && value.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id)
                ? id
                : throw new JsonException($"'{propertyName}' item {index} must be an ID string")).ToArray();
            if (ids.Length == 0)
                throw new JsonException($"'{propertyName}' must name at least one ID");
        }
        else if (node is JsonValue single && single.TryGetValue<string>(out var id))
        {
            ids = [id];
        }
        else
        {
            throw new JsonException($"'{propertyName}' must be an ID string or an array of ID strings");
        }

        jsonObject[actualName] = keepFirst ? JsonValue.Create(ids[0]) : new JsonArray(ids.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray());
        return ids;
    }

    private static JsonElement? RemoveProperty(JsonObject jsonObject, string propertyName)
    {
        var actualName = jsonObject.Select(property => property.Key)
            .FirstOrDefault(key => key.Equals(propertyName, StringComparison.OrdinalIgnoreCase));
        if (actualName == null)
            return null;

        JsonElement value;
        if (jsonObject[actualName] == null)
        {
            using var nullDocument = JsonDocument.Parse("null");
            value = nullDocument.RootElement.Clone();
        }
        else
        {
            value = jsonObject[actualName]!.Deserialize<JsonElement>();
        }
        jsonObject.Remove(actualName);
        return value;
    }

    private static bool HasOperation(JsonElement element, string operation) =>
        element.EnumerateObject().Any(property =>
            property.Name.Equals(operation, StringComparison.OrdinalIgnoreCase));

    private static bool HasAnyOperation(JsonElement element, params string[] operations) =>
        operations.Any(operation => HasOperation(element, operation));

    private static string RequireString(JsonElement value, string propertyName)
    {
        if (value.ValueKind != JsonValueKind.String)
            throw new JsonException($"'{propertyName}' must be a string for this command");
        return value.GetString()!;
    }

    /// <summary>
    /// Determines the type of this command based on which properties are set.
    /// </summary>
    public CommandType GetCommandType()
    {
        if (RepairMissingIds.HasValue) return CommandType.RepairMissingIds;
        if (AcceptChanges != null) return CommandType.AcceptChanges;
        if (RejectChanges != null) return CommandType.RejectChanges;
        if (ImportMarkdown != null) return CommandType.ImportMarkdown;
        if (Edit != null) return CommandType.Edit;
        if (Delete != null) return CommandType.Delete;
        if (Move != null) return CommandType.Move;
        if (Copy != null) return CommandType.Copy;
        
        // Shortcut commands (can be standalone or with AddAfter/AddBefore)
        if (H1 != null || H2 != null || H3 != null || H4 != null || H5 != null || H6 != null)
            return CommandType.AddHeading;
        if (P != null) return CommandType.AddParagraph;
        if (Bullet != null) return CommandType.AddBulletList;
        if (Numbered != null) return CommandType.AddNumberedList;
        if (Table != null) return CommandType.AddTable;
        
        // Generic add (text content only, no shortcut)
        if (AddAfter != null || AddBefore != null) return CommandType.Add;
        if (AddRow != null || AddRowBefore != null) return CommandType.AddRow;
        if (DeleteRow != null) return CommandType.DeleteRow;
        if (DeleteTable != null) return CommandType.DeleteTable;
        if (EditCell != null) return CommandType.EditCell;
        if (AddColumn != null) return CommandType.AddColumn;
        if (DeleteColumn != null) return CommandType.DeleteColumn;
        if (MergeCells != null) return CommandType.MergeCells;
        if (MergeRows != null) return CommandType.MergeRows;
        if (SplitCell != null) return CommandType.SplitCell;
        if (EditTable != null) return CommandType.EditTable;
        if (EditRow != null) return CommandType.EditRow;
        if (MoveRow != null) return CommandType.MoveRow;
        if (AddCaption != null) return CommandType.AddCaption;
        // Table repair commands
        if (FixTableGrid != null) return CommandType.FixTableGrid;
        if (FixOrphanedMerges != null) return CommandType.FixOrphanedMerges;
        if (RedistributeColumns != null) return CommandType.RedistributeColumns;
        if (ClearCellMerge != null) return CommandType.ClearCellMerge;
        if (EditGridColumn != null) return CommandType.EditGridColumn;
        if (RemoveList != null) return CommandType.RemoveList;
        if (SetList != null) return CommandType.SetList;
        if (EditListItem != null) return CommandType.EditListItem;
        if (EditListLevel != null) return CommandType.EditListLevel;
        if (MatchListIndent != null) return CommandType.MatchListIndent;
        if (FixAllListIndents == true) return CommandType.FixAllListIndents;
        if (EditAbstractNum != null) return CommandType.EditAbstractNum;
        if (EditListsWhere != null) return CommandType.EditListsWhere;
        if (NormalizeListHierarchy != null) return CommandType.NormalizeListHierarchy;
        if (ReassignList != null) return CommandType.ReassignList;
        if (DeleteAbstractNum != null) return CommandType.DeleteAbstractNum;
        if (PruneUnusedLists == true) return CommandType.PruneUnusedLists;
        if (ConsolidateLists != null) return CommandType.ConsolidateLists;
        if (RenumberAbstractNums == true) return CommandType.RenumberAbstractNums;
        if (CreateAbstractNum != null) return CommandType.CreateAbstractNum;
        if (SetHeader != null) return CommandType.SetHeader;
        if (SetFooter != null) return CommandType.SetFooter;
        if (RemoveHeader != null) return CommandType.RemoveHeader;
        if (RemoveFooter != null) return CommandType.RemoveFooter;
        if (AddImage != null) return CommandType.AddImage;
        if (DeleteImage != null) return CommandType.DeleteImage;
        if (ReplaceImage != null) return CommandType.ReplaceImage;
        if (MoveImage != null) return CommandType.MoveImage;
        if (AddComment != null) return CommandType.AddComment;
        if (ReplyComment != null) return CommandType.ReplyComment;
        if (ResolveComment != null) return CommandType.ResolveComment;
        if (AddFootnote != null) return CommandType.AddFootnote;
        if (AddEndnote != null) return CommandType.AddEndnote;
        if (DeleteComment != null) return CommandType.DeleteComment;
        if (DeleteFootnote != null) return CommandType.DeleteFootnote;
        if (DeleteEndnote != null) return CommandType.DeleteEndnote;
        if (AddPageBreak != null) return CommandType.AddPageBreak;
        if (AddSectionBreak != null) return CommandType.AddSectionBreak;
        if (SectionBreak != null) return CommandType.AddSectionBreak;  // Shortcut alias
        if (EditSection != null) return CommandType.EditSection;
        if (AddBookmark != null) return CommandType.AddBookmark;
        if (DeleteBookmark != null) return CommandType.DeleteBookmark;
        if (AddHyperlink != null) return CommandType.AddHyperlink;
        if (EditHyperlink != null) return CommandType.EditHyperlink;
        if (DeleteHyperlink != null) return CommandType.DeleteHyperlink;
        if (AddMath != null) return CommandType.AddMath;
        if (AddField != null) return CommandType.AddField;
        if (AddToc != null) return CommandType.AddToc;
        if (AddSeq != null) return CommandType.AddSeq;
        if (UpdateFields != null) return CommandType.UpdateFields;
        if (AddPlaceholder != null) return CommandType.AddPlaceholder;
        if (AddCheckbox != null) return CommandType.AddCheckbox;

        // Document-level commands
        if (SetMetadata != null) return CommandType.SetMetadata;
        if (SetThemeFonts != null) return CommandType.SetThemeFonts;
        if (SetThemeColors != null) return CommandType.SetThemeColors;
        if (SetBackground != null) return CommandType.SetBackground;
        if (SetWatermark != null) return CommandType.SetWatermark;
        if (RemoveWatermark == true) return CommandType.RemoveWatermark;
        if (RemoveContentControls == true) return CommandType.RemoveContentControls;

        // Style definition commands
        if (CreateStyle != null) return CommandType.CreateStyle;
        if (EditStyle != null) return CommandType.EditStyle;
        if (DeleteStyle != null) return CommandType.DeleteStyle;
        if (ChangeStyle != null) return CommandType.ChangeStyle;
        if (MatchStyle != null) return CommandType.MatchStyle;
        if (Convert != null) return CommandType.ConvertStyle;
        if (ClearDirectFormatting != null) return CommandType.ClearDirectFormatting;
        if (NormalizeStyle != null) return CommandType.NormalizeStyle;

        return CommandType.Unknown;
    }

    /// <summary>
    /// Gets the target element ID for this command.
    /// </summary>
    public string? GetTargetId()
    {
        // ClearDirectFormatting returns the target if it's a specific ID (not "all")
        var clearTarget = ClearDirectFormatting;
        if (clearTarget != null && !clearTarget.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            return clearTarget;
        }

        if (ImportMarkdown != null)
            return ReplaceTarget ?? After ?? Before ?? "last";

        // For content-adding shortcut commands (p, h1-h6, bullet, numbered, table),
        // also check After/Before as position specifiers. This allows users to write
        // {"after": "ID", "p": "text"} as an alternative to {"add_after": "ID", "p": "text"}.
        // Note: After/Before also serve as position modifiers for Move commands, but since
        // Move is checked first in the chain, those commands will return Move's target ID.
        return Edit ?? AddAfter ?? AddBefore ?? Delete ?? Move ?? Copy
            ?? AddRow ?? AddRowBefore ?? DeleteRow ?? DeleteTable ?? EditCell ?? EditRow
            ?? AddColumn ?? DeleteColumn ?? MergeCells ?? MergeRows
            ?? SplitCell ?? EditTable ?? MoveRow ?? AddCaption
            ?? FixTableGrid ?? FixOrphanedMerges ?? RedistributeColumns ?? ClearCellMerge ?? EditGridColumn
            ?? RemoveList ?? SetList ?? EditListItem ?? EditListLevel ?? MatchListIndent ?? ReassignList
            ?? AddImage ?? DeleteImage ?? ReplaceImage ?? MoveImage
            ?? AddComment ?? AddFootnote ?? AddEndnote
            ?? DeleteComment ?? DeleteFootnote ?? DeleteEndnote
            ?? AddPageBreak ?? AddSectionBreak ?? SectionBreak ?? EditSection
            ?? AddBookmark ?? DeleteBookmark ?? AddHyperlink ?? EditHyperlink ?? DeleteHyperlink
            ?? AddMath ?? AddField ?? AddToc ?? AddSeq ?? AddPlaceholder ?? AddCheckbox
            ?? (UpdateFields?.Equals("all", StringComparison.OrdinalIgnoreCase) == true ? null : UpdateFields)
            ?? Convert ?? MatchStyle
            ?? After ?? Before;  // Allow after/before as position specifiers for content shortcuts
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

/// <summary>
/// Command type enumeration for routing.
/// </summary>
public enum CommandType
{
    Unknown,
    RepairMissingIds,
    AcceptChanges,
    RejectChanges,
    ImportMarkdown,
    Edit,
    Add,
    Delete,
    Move,
    Copy,
    AddHeading,
    AddParagraph,
    AddBulletList,
    AddNumberedList,
    AddTable,
    AddRow,
    DeleteRow,
    DeleteTable,
    EditCell,
    AddColumn,
    DeleteColumn,
    MergeCells,
    MergeRows,
    SplitCell,
    EditTable,
    EditRow,
    MoveRow,
    AddCaption,
    RemoveList,
    SetList,
    EditListItem,
    EditListLevel,
    MatchListIndent,
    FixAllListIndents,
    EditAbstractNum,
    EditListsWhere,
    NormalizeListHierarchy,
    ReassignList,
    DeleteAbstractNum,
    PruneUnusedLists,
    ConsolidateLists,
    RenumberAbstractNums,
    CreateAbstractNum,
    SetHeader,
    SetFooter,
    RemoveHeader,
    RemoveFooter,
    AddImage,
    DeleteImage,
    ReplaceImage,
    MoveImage,
    AddComment,
    AddFootnote,
    AddEndnote,
    DeleteComment,
    DeleteFootnote,
    DeleteEndnote,
    ReplyComment,
    ResolveComment,
    AddPageBreak,
    AddSectionBreak,
    EditSection,
    AddBookmark,
    DeleteBookmark,
    AddHyperlink,
    EditHyperlink,
    DeleteHyperlink,
    AddMath,
    AddField,
    AddToc,
    AddSeq,
    UpdateFields,
    AddPlaceholder,
    AddCheckbox,
    SetMetadata,
    SetThemeFonts,
    SetThemeColors,
    SetBackground,
    SetWatermark,
    RemoveWatermark,
    RemoveContentControls,
    // Style definition commands
    CreateStyle,
    EditStyle,
    DeleteStyle,
    ChangeStyle,
    ConvertStyle,    // Convert single paragraph to different style
    MatchStyle,      // Copy style from one paragraph to another
    ClearDirectFormatting, // Remove direct formatting overrides
    NormalizeStyle,  // Remove direct formatting from all paragraphs with a style
    // Table repair commands
    FixTableGrid,    // Fix grid/span mismatches
    FixOrphanedMerges, // Fix vMerge continuations without restarts
    RedistributeColumns, // Redistribute column widths evenly
    ClearCellMerge,  // Clear merge from a cell
    EditGridColumn   // Edit grid column width directly
}

/// <summary>
/// Indent specification for paragraphs: numbers are inches, strings carry a unit ("0.5in", "36pt").
/// </summary>
public class IndentSpec
{
    [JsonConverter(typeof(InchesLengthConverter))]
    public double? Left { get; set; }
    [JsonConverter(typeof(InchesLengthConverter))]
    public double? Right { get; set; }
    [JsonPropertyName("firstLine")]
    [JsonConverter(typeof(InchesLengthConverter))]
    public double? FirstLine { get; set; }
    [JsonConverter(typeof(InchesLengthConverter))]
    public double? Hanging { get; set; }
}

/// <summary>
/// Spacing specification for paragraphs: before/after numbers are points, strings carry a unit ("12pt").
/// </summary>
public class SpacingSpec
{
    [JsonConverter(typeof(PointsLengthConverter))]
    public double? Before { get; set; }
    [JsonConverter(typeof(PointsLengthConverter))]
    public double? After { get; set; }
    [JsonConverter(typeof(LineSpacingConverter))]
    public double? Line { get; set; }
    public string? LineRule { get; set; }  // "auto", "exact", "atLeast"
}

/// <summary>
/// Tab stop specification.
/// </summary>
public class TabStopSpec
{
    public string? Pos { get; set; }       // Position with unit: "0.5in", "3cm", "72pt"
    public string? Type { get; set; }      // "left", "right", "center", "decimal", "bar"
    public string? Leader { get; set; }    // "none", "dot", "hyphen", "underscore", "middleDot"
}

/// <summary>
/// Per-level format specification for multi-level lists.
/// </summary>
public class LevelFormatSpec
{
    public int Level { get; set; }         // Level index (0-8)
    public string? Format { get; set; }    // "decimal", "lowerLetter", "upperLetter", "lowerRoman", "upperRoman", "bullet"
    public string? Text { get; set; }      // Level text pattern, e.g., "%1.", "%1.%2", "•"
    public string? Suffix { get; set; }    // Punctuation in generated number text: ".", ")", " ", "none"
    public string? Follow { get; set; }    // Character after the number: "tab", "space", "nothing"
    public int? Start { get; set; }        // Starting number for this level
    public string? Font { get; set; }      // Font name (for bullets)
    public string? Indent { get; set; }    // Left indent from margin: "0.5in", "720" (twips)
    public string? Hanging { get; set; }   // Hanging indent for text: "0.25in", "360" (twips)
    public string? Alignment { get; set; } // Number/bullet alignment: "left", "center", "right"
    public string? Style { get; set; }     // Paragraph style associated with this numbering level
}

/// <summary>
/// Paragraph border specification for a single side.
/// </summary>
public class BorderSideSpec
{
    public string? Style { get; set; }     // "single", "double", "dashed", "dotted", "thick", "none"
    public string? Color { get; set; }     // "#RRGGBB"
    public string? Width { get; set; }     // Size with unit: "1pt", "0.5pt"
    public string? Space { get; set; }     // Space from text: "1pt"
}

/// <summary>
/// Paragraph borders specification.
/// </summary>
public class ParagraphBorderSpec
{
    public object? Top { get; set; }       // String (style) or BorderSideSpec
    public object? Bottom { get; set; }    // String (style) or BorderSideSpec
    public object? Left { get; set; }      // String (style) or BorderSideSpec
    public object? Right { get; set; }     // String (style) or BorderSideSpec
    public object? Between { get; set; }   // Border between paragraphs with same style
    public object? Bar { get; set; }       // Vertical bar at paragraph edge
}
