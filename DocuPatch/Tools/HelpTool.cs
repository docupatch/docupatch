using System.ComponentModel;
using System.Text.Json;
using DocuPatch.Engine;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace DocuPatch.Tools;

/// <summary>
/// MCP Tool: help
/// Provides command schemas and usage examples on demand.
/// This implements the "Tier 2" dynamic lookup strategy for agents.
/// </summary>
[McpServerToolType]
public class HelpTool
{
    private readonly ILogger<HelpTool> _logger;

    public HelpTool(ILogger<HelpTool> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Get the schema and usage example for a specific command.
    /// </summary>
    /// <param name="command">The command name (e.g., "add_row", "merge_cells", "table"). If omitted, lists all available commands.</param>
    /// <returns>Formatted help text with JSON example.</returns>
    [McpServerTool(Name = "help")]
    [Description("Get schema and examples for a specific command. Use this to find the correct JSON structure for commands like 'add_row', 'merge_cells', etc.")]
    public string GetHelp(
        [Description("Command name to get help for")] string? command = null)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return ListAllCommands();
        }

        var normalizedCmd = command.ToLowerInvariant().Trim();
        if (_commandDocs.TryGetValue(normalizedCmd, out var doc))
        {
            return doc;
        }

        if (_commandAliases.TryGetValue(normalizedCmd, out var documentedCommand) &&
            _commandDocs.TryGetValue(documentedCommand, out var aliasedDoc))
        {
            return aliasedDoc;
        }

        if (CommandValidator.SupportedOperations.Contains(normalizedCmd, StringComparer.OrdinalIgnoreCase))
        {
            return BuildSupportedCommandFallback(normalizedCmd);
        }

        // Try to find a partial match
        var match = CommandValidator.SupportedOperations
            .Concat(_commandDocs.Keys)
            .FirstOrDefault(k => k.Contains(normalizedCmd) || normalizedCmd.Contains(k));
        if (match != null)
        {
            return $"Command '{command}' not found. Did you mean '{match}'?\n\n{GetHelp(match)}";
        }

        return $"Command '{command}' not found. Use help() without arguments to see a list of all commands.";
    }

    private string ListAllCommands()
    {
        var commands = string.Join("\n- ", CommandValidator.SupportedOperations);
        var topics = string.Join(", ", _commandDocs.Keys
            .Where(key => !CommandValidator.SupportedOperations.Contains(key, StringComparer.OrdinalIgnoreCase))
            .Where(key => !_commandAliases.ContainsKey(key))
            .OrderBy(key => key, StringComparer.Ordinal));

        return $"Available edit operations ({CommandValidator.SupportedOperations.Count}):\n- {commands}\n\n" +
               $"Additional help topics: {topics}\n\n" +
               "Use help(command=\"command_name\") for details.";
    }

    private static string BuildSupportedCommandFallback(string command) => $"""
### Command: {command}

This is a supported DocuPatch edit operation. Use the exact JSON operation key `{command}` in one command object.

Options: {(CommandValidator.GetOperationOptions(command).Count == 0 ? "none" : string.Join(", ", CommandValidator.GetOperationOptions(command).Select(option => $"`{option}`")))}.

Dedicated option-level help has not yet been added for this operation. Unknown options and options this operation does not use are rejected before the document is changed, and `dry_run: true` validates the command without saving.
""";

    private static readonly IReadOnlyDictionary<string, string> _commandAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["h2"] = "h1",
            ["h3"] = "h1",
            ["h4"] = "h1",
            ["h5"] = "h1",
            ["h6"] = "h1",
            ["add_image"] = "image",
            ["replace_image"] = "image",
            ["delete_image"] = "image",
            ["move_image"] = "image",
            ["remove_header"] = "set_header",
            ["remove_footer"] = "set_footer",
            ["match_list_indent"] = "fix_all_list_indents",
            ["normalize_style"] = "clear_direct_formatting",
            ["convert"] = "change_style",
            ["add_page_break"] = "page_break",
            ["add_section_break"] = "section_break",
            ["add_row_before"] = "add_row",
            ["add_comment"] = "annotations",
            ["reply_comment"] = "annotations",
            ["resolve_comment"] = "annotations",
            ["reject_changes"] = "accept_changes",
            ["track_changes"] = "accept_changes",
            ["tracked_changes"] = "accept_changes",
            ["add_footnote"] = "annotations",
            ["add_endnote"] = "annotations",
            ["delete_comment"] = "annotations",
            ["delete_footnote"] = "annotations",
            ["delete_endnote"] = "annotations",
            ["remove_watermark"] = "set_watermark",
            ["fill"] = "template"
        };

    // Curated "Tier 2" command documentation
    // This is hardcoded to ensure it is clearer and more actionable than reflection-based schemas.
    private static readonly Dictionary<string, string> _commandDocs = new()
    {
        ["annotations"] = """
### Commands: add_comment, reply_comment, resolve_comment, add_footnote, add_endnote, delete_comment, delete_footnote, delete_endnote
Add annotations to a paragraph, or delete a selected annotation without deleting surrounding text.

```json
{"add_comment":"PARA_ID","text":"Review [source](https://example.com)","author":"Reviewer"}
{"reply_comment":3,"text":"Fixed in the new wording","author":"Reviewer"}
{"resolve_comment":3}
{"resolve_comment":3,"resolved":false}
{"add_footnote":"PARA_ID","text":"Supporting evidence","position":"end"}
{"add_endnote":"PARA_ID","text":"Further reading","position":"start"}
{"delete_comment":"PARA_ID","annotation_id":3}
{"delete_footnote":"PARA_ID","annotation_id":2}
{"delete_endnote":"PARA_ID","annotation_id":1}
```

`text` supports Markdown emphasis and links, tabs, and Word field markers. Footnote and endnote references must target body paragraphs; `position` is `start` or `end` (default), or use `at` instead with `start`, `end`, or a text character index to place the reference inside the paragraph. Comments cannot target paragraphs inside another comment, and comment ranges never attach inside text boxes.
Use `explore(view="full")` to read annotations and their references, or `view="targets"` to discover native annotation IDs and editable paragraph IDs. Edit annotation text with `edit` on its paragraph ID.
`reply_comment` and `resolve_comment` take the comment's annotation ID. A reply to a reply joins the same thread. `"resolved": false` reopens a thread. Comments are never tracked changes, so these work with or without `trackChanges`.
Like Word, `delete_comment` deletes the whole thread: the comment and its replies. Deletion requires `annotation_id` when the paragraph references more than one annotation of that kind; it is optional for a single annotation. A missing ID is an error. Returned `comment-N`, `footnote-N`, and `endnote-N` identifiers are annotation identifiers; use paragraph IDs for content edits. Annotation creation leaves the body `PREV` cursor unchanged.
""",
        ["set_watermark"] = """
### Commands: set_watermark, remove_watermark
Add or replace a text or image watermark in document headers. Shared and inherited headers are processed once; ordinary header text, logos, and other shapes are preserved.

```json
{"set_watermark":"DRAFT","color":"#C0C0C0","font":"Calibri","diagonal":true,"opacity":0.5}
{"set_watermark":{"image":"logo.png"},"width":"3in","height":"2in","opacity":0.25,"alt":"Company watermark"}
{"remove_watermark":true}
```

`set_watermark` accepts a nonempty text string or an object with exactly one string property, `text` or `image` (local path). `opacity` is 0–1 and defaults to 0.5. Text defaults to Calibri, gray, and diagonal; use `color`, `font`, and `diagonal` to change it. Images are centered behind document text; `width` and `height` use the shared size units (`in`, `cm`, `mm`, `pt`, `px`, or whole twips), and `alt` supplies alternative text. An omitted dimension uses the image sizing rules. The watermark is anchored in each header's existing first paragraph; no blank line is added. Every header a section displays gets it: the default header, the first-page header of a section with a different first page, and even-page headers when odd and even pages differ; such a header that does not exist yet (nor is inherited from an earlier section) is created. Removal recognizes Word watermark names and preserves unrelated shapes.
""",
        ["set_metadata"] = """
### Command: set_metadata
Update core document metadata in `docProps/core.xml`. Unknown, duplicate, or incorrectly typed properties are rejected.

```json
{"set_metadata":{"title":"Report","author":"Author","keywords":"report, review"}}
{"set_metadata":{"subject":null}}
```

Supported keys: `title`, `author`, `subject`, `keywords`, `description`, `category`. Values must be strings or null. Null and empty strings remove a property. At least one property is required; omitted properties are retained.

The save bookkeeping is not settable: every saved edit, as in Word, sets the last-modified date to the save time and counts the revision number up by one. Dry runs and failed batches change neither. Last modified by is left as it was, since DocuPatch does not know the user's Office name.
""",
        ["set_theme_fonts"] = """
### Command: set_theme_fonts
Change the document theme's heading and body fonts, as Word's Design > Fonts does.

```json
{"set_theme_fonts": {"heading": "Georgia", "body": "Verdana"}}
{"set_theme_fonts": {"body": "Calibri"}}
```

Keys: `heading` (the theme's major font) and `body` (its minor font); give one or both, as font names. Word documents usually set their fonts through the theme: Normal and the document defaults use the body font, and the Heading and Title styles use the heading font. Changing the theme font therefore changes every style, table, footnote, comment, and caption that uses it at once, which `edit_style` on a few styles cannot do.

Styles that set a font by name (through `edit_style` `font`, or as written by another tool) do not follow the theme. The result lists them. To make one follow the theme again, point it at the theme font it should use: `{"edit_style": "Heading3", "font": "+Headings"}` or `"+Body"`; its linked "... Char" style follows. Clearing the font instead makes the style inherit its base style's font, which for a heading based on Normal is the body font. Text with a direct font (`edit` `font`) also keeps its own font.

`explore(view="styles")` shows the current theme fonts, the document default font, and, for each style, "theme heading font (Georgia)" or "theme body font (Verdana)" when it uses one. Only the Latin (Western) fonts change; East Asian and complex-script theme fonts are kept. A document without a theme part is rejected; set fonts with `edit_style` instead. The font must be installed where the document is opened, as in Word. Rejected with `preserveLayout`.
""",
        ["set_theme_colors"] = """
### Command: set_theme_colors
Change colors of the document theme's color scheme, as Word's Design > Colors does.

```json
{"set_theme_colors": {"accent1": "1F4E79", "accent2": "C55A11"}}
{"set_theme_colors": {"text2": "203864", "hyperlink": "0563C1", "followed_hyperlink": "7030A0"}}
```

Keys, as in Word's Create New Theme Colors dialog: `text1` (= `dark1`), `background1` (= `light1`), `text2` (= `dark2`), `background2` (= `light2`), `accent1`–`accent6`, `hyperlink`, `followed_hyperlink`. Values are hex colors. Give any subset; the others are kept.

Word's built-in styles color headings, titles, links, and table styles with theme colors (for example Heading 1 uses "accent1 darker 25%"), so they all change at once. Lighter and darker variants follow the new color. Text with a fixed hex color keeps it; give text a theme color with `color` (`"accent1"`, `"accent1 lighter 40%"`) so it follows the theme. DocuPatch also updates the stored copy of every theme-colored value, as Word does, so previews and converters show the new colors; the result says how many it updated.

`explore(view="styles")` lists the theme colors, and style details show a theme color by name, such as "accent1 darker 25% (#0F4761)". A document without a theme part is rejected. Rejected with `preserveLayout`.
""",
        ["set_background"] = """
### Command: set_background
Set a six-digit hex background color, or remove the background.

```json
{"set_background":"#F0F0F0"}
{"set_background":false}
```

Setting a color also turns on Word's `displayBackgroundShape` setting so the background is shown; removing the background removes that setting too.
""",
        ["add_toc"] = """
### Command: add_toc
Insert a Table of Contents field (Word's `TOC \o "levels" \h \z \u`: hyperlinked entries for paragraphs with heading outline levels).

```json
{"add_toc": "first", "toc_title": "Contents"}
{"add_toc": "PARA_ID", "toc_levels": "1-2"}
{"add_toc": "last"}
```

- Target: `first` (before the first paragraph or table), `last` (end of the body), or a paragraph ID (the TOC goes after it; after the enclosing content control when the paragraph is inside one).
- `toc_levels`: Heading level range `N-M` with levels 1-9 (default `1-3`); anything else is rejected.
- `toc_title`: Optional title paragraph (style `TOCHeading`) placed before the field.

The field paragraph uses style `TOC1` and holds the placeholder text "Update this field to show table of contents."; Word fills in the entries and page numbers when the field is updated (References > Update Table, or F9). Explore shows it as `{TOC:…}`. The result reports the field paragraph's ID; explore to find the title paragraph's ID.
""",
        ["split_cell"] = """
### Command: split_cell
Split a horizontally merged cell (one spanning several grid columns) back into separate cells. Address format: `ROW_ID[index]` (0-based cell index).

```json
{"split_cell": "ROW_ID[0]"}
{"split_cell": "ROW_ID[0]", "count": 3}
```

- `count`: Number of cells to produce (default 2). The cell must span at least `count` grid columns; spans are shared out evenly (any remainder stays on the first cell) and the cell width is divided equally.
- Content stays in the first cell; each new cell gets one empty paragraph (explore again for its ID).
- A cell spanning one grid column cannot be split (use `add_column` for a new column). To undo a vertical merge, use `clear_cell_merge`.
""",
        ["clear_cell_merge"] = """
### Command: clear_cell_merge
Remove the vertical merge marker (`vMerge`) from one cell, addressed as `ROW_ID[index]`.

```json
{"clear_cell_merge": "ROW_ID[0]"}
```

- To undo a vertical merge, clear every cell of it in one batch. The top cell keeps the merged content (`merge_rows` moved the lower cells' content up), and the lower cells stay empty.
- Clearing only the top cell leaves the cells below marked as continuing a merge that no longer starts anywhere; add `{"fix_orphaned_merges": "ROW_ID"}` to the batch to make the first of them a new merge start.
- The command also removes a horizontal span (`gridSpan`), but that leaves the row short of the table grid, so such an edit is rejected with `INVALID_STRUCTURE`; use `split_cell` to undo a horizontal merge.
- A cell without merge properties is reported and left unchanged.
""",
        ["fix_orphaned_merges"] = """
### Command: fix_orphaned_merges
Repair vertical merges that have no start: a cell marked as continuing a merge (`vMerge` continue) with no merge start above it in the same grid column becomes a merge start.

```json
{"fix_orphaned_merges": "ROW_ID"}
```

Target any row of the table; the whole table is checked. Cell content is not changed. The result says how many cells were fixed (or that none were found). Use `explore(view="tables")` to inspect merges first.
""",
        ["normalize_list_hierarchy"] = """
### Command: normalize_list_hierarchy
Reset all nine levels of one list definition to evenly stepped indents: level N gets left indent `base_indent + N × increment` and a hanging indent of `increment` or 0.25in, whichever is smaller; first-line indents are removed.

```json
{"normalize_list_hierarchy": "PARA_ID"}
{"normalize_list_hierarchy": 3, "base_indent": "0.25in", "increment": "0.25in"}
```

- Target: a list paragraph's ID (its definition is used) or an abstractNumId number from `explore(view="lists")`.
- `base_indent` and `increment`: Sizes such as `0.5in`, `1.27cm`, `36pt`, or twips (both default to 0.5in).

Every list that uses the definition changes. A paragraph's direct indent still overrides its list level. The result lists each level whose left indent changed.
""",
        ["renumber_abstract_nums"] = """
### Command: renumber_abstract_nums
Renumber list definitions (abstractNumIds) to 0, 1, 2, … in ascending order of their current IDs, and update the list instances (`w:num`) that point to them.

```json
{"renumber_abstract_nums": true}
```

List instance IDs (numIds) are unchanged, so paragraphs keep their lists and numbering. This is cosmetic, for example after `prune_unused_lists` or `consolidate_lists`; abstractNumIds shown by earlier explore calls are invalid afterwards, so explore `view="lists"` again.
""",
        ["delete_abstract_num"] = """
### Command: delete_abstract_num
Delete one list definition by abstractNumId, together with the list instances (nums) that use it.

```json
{"delete_abstract_num": 4}
```

Refused while any paragraph (in any part) or paragraph style still uses the definition; the error names them. Move them first with `reassign_list` or `consolidate_lists`, or unlink the style (`edit_style` with `"clear": ["numbering"]`). To delete every unused definition at once, use `prune_unused_lists`. Find abstractNumIds with `explore(view="lists", includeUnused=true)`.
""",
        // ===================
        // CONTENT CREATION
        // ===================
        ["h1"] = """
### Commands: h1, h2, h3, h4, h5, h6
Create headings.

Usage:
```json
{"h1": "Document Title"}
{"h2": "Section Heading"}
```

Options:
- `style`: Override heading style
""",

        ["p"] = """
### Command: p
Create a paragraph.

Usage:
```json
{"p": "Regular paragraph text"}
{"p": "Styled paragraph", "style": "Quote"}
{"p": "**Bold** and *italic* text"}
```

Options:
- `style`: Paragraph style ID or display name ("Heading1" or "heading 1"); it must exist in the document (see `explore(view="styles")`, or create it with `create_style`), otherwise the command fails with STYLE_NOT_FOUND. The same applies to `style` on headings, `edit`, `add_after`/`add_before`, `bullet`, `numbered`, and `set_list`.
- Supports markdown: **bold**, *italic*, ~~strike~~, [link](url); see `help(command="markdown")` for escapes, tabs, and fields
""",

        ["markdown"] = """
### Topic: inline text markup
Applies to `text`, `p`, headings, list items, table cells, captions, header/footer `content`, annotation text, and the edit values `insert`, `replace_with`, and `with`. Search text (`find`, `replace`) and hyperlink display text are literal.

```json
{"p": "**Bold**, *italic*, ~~strike~~ and [a link](https://en.wikipedia.org/wiki/Foo_(bar))"}
{"p": "Name[TAB:right]Page {PAGE} of {NUMPAGES}"}
{"p": "Literal \\*stars\\*, \\[TAB] and \\{PAGE\\}; C:\\temp and \\\\server\\share stay as typed"}
```

- Emphasis (`*`/`_` italic, `**`/`__` bold, `~~` strike) needs a matching closer and no space just inside the markers; unmatched markers stay literal (`5 * 3`). As in CommonMark, underscores inside a word are literal (`snake_case`, `2_000`).
- A backslash before `*`, `_`, `~`, `[`, `]`, `{`, `}`, `|`, or a backtick makes that character literal. All other backslashes, including doubled ones, are kept as typed (`C:\temp`, `\\server\share`). `\{PAGE\}` is literal text. (In JSON, write each backslash as `\\`.)
- `import_markdown` follows CommonMark: there a backslash before any ASCII punctuation is an escape (`\$100`, `1\.`, `\#` import as `$100`, `1.`, `#`).
- Links follow CommonMark: the URL may contain balanced parentheses, or be written `<like this>` to include spaces; an optional title (`[text](url "Title")`) becomes the link's ScreenTip; link text may contain escaped (`\]`) or balanced brackets.
- Tab markers (case-insensitive): `[TAB]`, `[TAB:left]`, `[TAB:center]`, `[TAB:right]`. Any other `[TAB:x]` is an error; text such as `[Table 3]` is literal. Write `\[TAB]` for the literal marker text.
- Field markers: `{PAGE}`, `{NUMPAGES}`, `{DATE}`, `{TIME}`.
- A tab character writes a Word tab; LF, CR, or CRLF writes a line break.
- Other control characters, and unpaired surrogates, are rejected.
""",

        ["import_markdown"] = """
### Command: import_markdown
Import Markdown block structure into a DOCX template by expanding it into existing DocuPatch commands.

Usage:
```json
{"import_markdown":"report.md","profile":"report-profile.json"}
{"import_markdown":"report.md","replace_target":"bookmark:ReportBody","profile":{"styles":{"heading.1":"ReportTitle","paragraph":"BodyText"}}}
```

Placement:
- Use exactly one of `after`, `before`, or `replace_target` on the command or in the profile.
- Targets may be paragraph IDs, `first`, `last`, or `bookmark:Name` (`replace_target` must resolve to a paragraph).
- Command placement overrides profile placement; default is `after:"last"`.

Profile:
- `profile`: Reusable JSON file path or inline object.
- Profile keys: `version` (must be 1), `after`, `before`, `replace_target`, `styles`.
- Style roles: `paragraph`, `heading.1` through `heading.6`, `blockquote`, `code_block`, `list.bullet`, `list.numbered`, `table`.
- Values are exact Word style IDs and are validated before editing.

Supported Markdown blocks: headings, paragraphs (a line ending in two spaces or a backslash is a line break; other line ends become spaces), block quotes (one Word paragraph per quote paragraph), fenced and indented (four-space) code, homogeneous bullet/numbered lists (item text may continue on following lines; an item indented further than the one above it, by two spaces, four, or a tab, is nested one level deeper), and pipe tables (the delimiter row needs only one hyphen per column: `|-|-|`, `|:-:|`). Inline bold, italic, strike, links, and backslash escapes (`\|` for a literal pipe in a cell) use existing DocuPatch parsing. A heading's closing `#` run is removed only after a space (`## Learning C#` keeps `C#`). Unsupported constructs fail explicitly.

The import runs through the existing command handlers, atomic rollback, and safety checks. Use the edit tool's `dryRun: true` to preflight. `preserveLayout: true` rejects structural Markdown imports.
""",

        ["bullet"] = """
### Command: bullet
Create a bullet list.

Usage:
```json
{"bullet": ["Item 1", "Item 2", "Item 3"]}
{"bullet": ["Nested"], "indent_level": 1, "continue_from": "PREV"}
{"bullet": ["Word-style bullet"], "bullet_preset": "word_default"}
```

Options:
- `indent_level`: 0-8 (default: 0)
- `continue_from`: Para ID, or "PREV" for the last list item added earlier in the same edit call, to join that list. New items copy that item's paragraph style unless `style` is set. The list's definition is kept, so `bullet_char`, `bullet_preset`, `list_indent`, `list_hanging`, and `level_formats` are rejected with it.
- `bullet_preset`: `word_default` for Word's native Symbol-font glyph pairing (also the default when no custom glyph is supplied)
- `bullet_char`: Custom bullet (for level 0; `level_formats` `text` sets other levels). Ordinary characters such as `-` on levels 2, 5, and 8, whose default font is Wingdings, are written without that font so they show as typed; a `font` in `level_formats` chooses one explicitly
- `style`: Paragraph style ID or display name, which must exist (default: List Paragraph, as Word's Bullets button applies; added to the document if missing)

**List styles:** when `style` is a style that already bullets its paragraphs (List Bullet, or a custom list style linked to a bullet list), the items join that style's list instead of starting one, as applying the style does in Word. They get no numbering of their own, so the style's indent positions them; `indent_level` defaults to the style's level. `bullet_char`, `bullet_preset`, `list_indent`, `list_hanging`, or `level_formats` start a separate list instead.

Otherwise indents follow Word's Bullets button: level 0 sits 0.5in right of the style's indent (List Paragraph counts as Normal), with a 0.25in hanging indent, and each level adds 0.5in. Every new list gets its own definition, so changing one list's indents never moves another. (Word's button places only the first list this way; later clicks can reuse that list and its position. See `help("lists")`.) A new list that starts deeper than level 0, such as `{"bullet": ["Sub-point"], "indent_level": 1}` right under a numbered item, shows "•" (or `bullet_char`) on that level, as Word's Bullets button does; deeper items keep the usual "o", "▪" sequence. Items added to a bullet list with `continue_from` and a deeper `indent_level` keep that list's glyph for the level ("o" on level 1). See `help("lists")` for how Word decides list indents.

**Wrong:** `{"p": "• Item"}` — this creates a paragraph with a bullet character, not a real list.
**Right:** `{"bullet": ["Item"]}` — this creates proper list formatting.
""",

        ["numbered"] = """
### Command: numbered
Create a numbered list.

Usage:
```json
{"numbered": ["First", "Second", "Third"]}
{"numbered": ["Step 5"], "start": 5}
{"numbered": ["Continued"], "continue_from": "PREV"}
```

A new list always starts at 1 (or `start`), even when other numbered lists exist; use `continue_from` to continue one. The exception is a numbered list style (see **List styles** below): its items continue the style's numbering unless `start` is given.

Options:
- `start`: Starting number for the selected `indent_level` (default: 1)
- `continue_from`: Para ID, or "PREV" for the last list item added earlier in the same edit call, to join that list. New items copy that item's paragraph style unless `style` is set. The list's definition and numbering are kept, so `start`, `number_format`, `legal`, `list_indent`, `list_hanging`, and `level_formats` are rejected with it (use `edit_list_level` to change the list).
- `number_format`: "decimal", "lowerLetter", "upperLetter", "lowerRoman", "upperRoman"
- `indent_level`: 0-8
- `legal`: true for outline numbering (1.1, 1.1.1)
- `style`: Paragraph style ID or display name, which must exist (default: List Paragraph, as Word's Numbering button applies)

**List styles:** when `style` is a style that already numbers its paragraphs (List Number, or a custom list style linked to a numbered list), the items join that style's list and continue its numbering, as applying the style does in Word. They get no numbering of their own, so the style's indent positions them; `indent_level` defaults to the style's level. `start` restarts the style's list, as Word's Restart Numbering does: the definition stays the style's (so later edits to that list reach these items), the first item gets a new instance of it numbered from `start`, and the items after it count on from there. Use it for each separate list in the same style, such as deliverables and clarifications that each start at 1. `number_format`, `legal`, `list_indent`, `list_hanging`, or `level_formats` start a separate list with its own definition instead.

Otherwise levels match Word's Numbering button: `1.`, `a.`, `i.` repeating, 0.5in apart; roman levels are right-aligned with a 0.125in hanging indent, the others left-aligned with 0.25in. Level 0 sits 0.5in right of the style's indent (List Paragraph counts as Normal); each level keeps its own hanging indent. (Word's button places only the first list this way; later clicks can reuse that list and its position.) As in Word, a list whose first item is deeper than level 0 counts the unused levels from their start: `a.`, then `2.`, `3.` on level 0. See `help("lists")` for how Word decides list indents and numbering.
""",

        // ===================
        // TARGETED OPERATIONS
        // ===================
        ["delete"] = """
### Command: delete
Delete a paragraph or list item entirely. A table row ID deletes that row, as `delete_row` does; use `delete_table` for a whole table.
Comments, footnotes, and endnotes anchored only in the deleted content are deleted with it.

Usage:
```json
{"delete": "PARA_ID"}
```

Note: To clear text but keep paragraph, use `{"edit": "PARA_ID", "text": ""}`.
Deleting a table cell's only or final paragraph is rejected (every cell must end with a paragraph); clear its text instead, or use `delete_row`/`delete_table`.
A field that spans paragraphs (such as a table of contents) must be deleted whole: delete all of its paragraphs in the same batch. Deleting only some of them is rejected. PREV moves to the previous paragraph only when the deleted paragraph was PREV.
""",

        ["add_after"] = """
### Command: add_after
Insert content after an element.

Usage:
```json
{"add_after": "PARA_ID", "p": "New paragraph"}
{"add_after": "PARA_ID", "p": "Styled text", "style": "Quote"}
{"add_after": "PARA_ID", "h2": "New Heading"}
{"add_after": "PARA_ID", "bullet": ["A", "B"], "style": "Quote"}
{"add_after": "PARA_ID", "table": [["A", "B"], ["C", "D"]]}
```

Options:
- `style`: Paragraph style ID or display name to apply (works with `p`, `text`, `bullet`, `numbered`); it must exist in the document
- All paragraph formatting options are supported (alignment, indent, etc.)

`preserveLayout: true` rejects layout content such as tables even when placed with `add_after`/`add_before`.

Ordering: repeated `add_after` on one ID keeps command order only within a single `edit` call. Separate calls reverse, because each one inserts directly after the ID. Send the inserts together, or target the last created ID in the next call.
""",

        ["add_before"] = """
### Command: add_before
Insert content before an element.

Usage:
```json
{"add_before": "PARA_ID", "p": "New paragraph"}
{"add_before": "PARA_ID", "p": "Styled text", "style": "Quote"}
```

Options:
- `style`: Paragraph style ID or display name to apply; it must exist in the document
- All paragraph formatting options are supported
""",

        ["move"] = """
### Command: move
Move a paragraph.

Usage:
```json
{"move": "PARA_ID", "after": "TARGET_ID"}
{"move": "PARA_ID", "before": "TARGET_ID"}
```

The paragraphs of a field that spans paragraphs (such as a table of contents) must move together in one batch; moving only some of them is rejected.
""",

        ["copy"] = """
### Command: copy
Copy a paragraph, a table, or a block of consecutive content to another place in the same part, once or several times, like copy and paste in Word. Formatting, shading, borders, merged cells, pictures, links, fields, content controls, comments, and footnotes/endnotes come along exactly as they are.

Usage:
```json
{"copy": "PARA_ID", "after": "TARGET_ID"}
{"copy": "TABLE_FIRST_ROW_ID", "before": "TARGET_ID"}
{"copy": "FIRST_ID", "through": "LAST_ID", "after": "LAST_ID", "count": 3}
{"copy": "FIRST_ID", "through": "LAST_ID", "after": "LAST_ID", "replacements": [{"Item 1": "Item 2"}, {"Item 1": "Item 3"}]}
```

Options:
- `through`: Last element of the block (default: just the `copy` element). The block is everything from `copy` through `through`; both must be in the same place (the body, one table cell, header, or note). A table is addressed by its first row ID. When one end is inside a block content control and the other is outside it, the whole control is copied; content inside a single control is copied without the control.
- `after` / `before`: Where the copies go (an element ID, `PREV`, `first`, or `last`). Required. Copies go in order; the destination must be in the same part as the block. An empty paragraph is added where a copied table would touch another table, because Word shows touching tables as one.
- `count`: Number of copies, 1-100 (default 1).
- `replacements`: One object per copy (it sets the count) mapping text in the block to that copy's text, applied in order and keeping each run's formatting, e.g. `{"Appendix A-1": "Appendix A-2", "Pump 1": "Pump 2"}`. Each search text must occur in the copy (case-sensitive, within one paragraph, not across a field, link, tab, or line break), otherwise `TEXT_NOT_FOUND`. Use `count` or `replacements`, not both.
- `continue_lists`: true to let copied lists continue the original's numbering (default: false).

What each copy gets:
- **New IDs** for its paragraphs, rows, pictures, content controls, legacy shapes, comments, and notes. The result lists where each copy starts and every new paragraph and row ID (cell paragraphs: use explore). `PREV` and later copies to the same destination continue after the last copy.
- **Lists:** a list that starts in the block starts again in each copy, numbered like the original, and later items of that list keep their numbers. A copy whose first paragraph lands right after an item of the same list, or whose last paragraph lands right before one, joins that list, as a paste does in Word (duplicating an item gives 1, 2, 3, 4); a section with a heading copied after its list's last item restarts. Numbering that runs on through the document (numbered headings, a list begun before the block) keeps counting. `continue_lists: true` keeps every list running on.
- **Captions:** SEQ fields (Table 1, Figure 2) are renumbered through the document. Other fields, such as a table of contents or cross-references, keep their results until `update_fields` or Word updates them.
- **Comments** whose reference is in the block are copied with their replies; **footnotes and endnotes** get their own copy with the next number.
- **Bookmarks** stay with the original, as in Word, so cross-references still point to it.

Refused: a block with a section break, a block that starts or ends inside a field spanning paragraphs (include the whole table of contents), charts, diagrams, embedded objects, and controls (copy the content around them and insert the object again), a table row other than the first (use `add_row`), and `preserveLayout: true`. A copy into a table cell must leave the cell ending with a paragraph.
""",

        // ===================
        // LIST OPERATIONS
        // ===================
        ["remove_list"] = """
### Command: remove_list
Remove list formatting from a paragraph.

Usage:
```json
{"remove_list": "PARA_ID"}
```

Like switching bullets off in Word, a List Paragraph item goes back to the default (Normal) style; other styles are kept. When the paragraph's style numbers it (numbered headings, List Number), Word's own `numId 0` override is written so the style numbering is switched off for this paragraph only.

Note: `change_style` does NOT remove list formatting. Use this command.
""",

        ["reassign_list"] = """
### Command: reassign_list
Move a paragraph to a different list definition.

Usage:
```json
{"reassign_list": "PARA_ID", "to_abstract_num": 5}
```

Options:
- `to_abstract_num`: Target abstractNumId; the paragraph joins the definition's main list instance (one without level overrides, created if needed)
- `to_num_id`: Target numId directly

Use `explore(view="lists")` to find abstractNumIds.
""",

        ["consolidate_lists"] = """
### Command: consolidate_lists
Merge multiple list definitions into one.

Usage:
```json
{"consolidate_lists": 1, "from_abstract_nums": [4, 6, 14]}
```

Moves every list using a source definition onto the target, then deletes the source definitions. The target cannot also be listed in `from_abstract_nums`. Each source list keeps its own numbering sequence (and restarts), and so do the lists that already used the target definition: where one of them would otherwise continue a moved list's numbers, it is given a restart at the number it had (reported as "Kept the numbering of N list sequence(s)"). `edit_lists_where` with `reassign_to` does the same. References in the body, headers, footers, notes, comments, and styles are updated. Missing source IDs are skipped and reported.
""",

        ["prune_unused_lists"] = """
### Command: prune_unused_lists
Delete list definitions (abstractNums) and list instances (nums) that nothing references.

Usage:
```json
{"prune_unused_lists": true, "preview": true}
{"prune_unused_lists": true}
```

References in every part (body, headers, footers, notes, comments), tracked previous properties, and styles count as uses. `preview: true` lists the IDs it would remove and never changes the document.
""",

        ["edit_lists_where"] = """
### Command: edit_lists_where
Change one level (level 0 by default) of, or reassign, every list matching a filter.

Usage:
```json
{"edit_lists_where": {"style": "Text1", "type": "bullet"}, "set_indent": "0.5in"}
{"edit_lists_where": {"current_indent": "1.27cm"}, "set_indent": "0.75in"}
{"edit_lists_where": {"type": "numbered", "level": 1}, "number_format": "lowerRoman"}
{"edit_lists_where": {"abstract_num_id": 12}, "reassign_to": 1, "preview": true}
```

Filter keys: `style` (ID or display name), `type` (`bullet`/`numbered`), `abstract_num_id`, `current_indent` (in, cm, mm, pt, or raw twips; '.' is the decimal separator regardless of locale; invalid values are rejected), and `level` (0-8, default 0: the level that is edited and that `type`/`current_indent` are checked on). Unknown filter keys are rejected. Actions: `set_indent` (that level's left indent), `list_hanging`, `number_format` / `bullet_char` (switching between bullet and number also rewrites the level text and bullet font), or `reassign_to` (abstractNumId; each matched list keeps its own sequence; cannot be combined with `level`). `preview: true` reports matches and never changes the document. Deeper levels move by the same amount as the edited level, as Word's Increase/Decrease Indent moves a whole list, so nesting is kept. Indent changes warn about paragraphs whose direct indent overrides the list level.
""",

        ["fix_all_list_indents"] = """
### Commands: fix_all_list_indents, match_list_indent
Align list level indents with paragraph styles.

Usage:
```json
{"fix_all_list_indents": true, "preview": true}
{"match_list_indent": "PARA_ID"}
{"match_list_indent": "PARA_ID", "match_from": "SOURCE_PARA_ID"}
```

`fix_all_list_indents`, and `match_list_indent` without `match_from`, set level N's left indent to where Word's Bullets/Numbering buttons put it: the paragraph style's left indent + 0.5in × (N + 1), where List Paragraph counts as the style it is based on (so List Paragraph items land at 0.5in, 1.0in, ...). Word also places a list on a paragraph that already had List Paragraph 0.5in right of List Paragraph's own indent (level 0 at 1.0in), so a level at that position is accepted and left unchanged. `match_from` copies the source paragraph's level indent and hanging instead. Deeper levels no paragraph uses move along with the fixed level above them. `fix_all_list_indents` checks every paragraph on a level and leaves a level unchanged, and reports it, when its paragraphs' styles need different indents. Indent precedence is direct paragraph indent > list level > style > document defaults, so these commands warn about paragraphs whose direct indent still wins.
""",

        ["edit_list_item"] = """
### Command: edit_list_item
Modify list item properties.

Usage:
```json
{"edit_list_item": "PARA_ID", "indent_level": 2}
{"edit_list_item": "PARA_ID", "restart_numbering": true, "start": 1}
```

Changing `indent_level` sets the item's level, as Tab/Increase Indent does on any item but a list's first, and clears the item's direct left, hanging, and first-line indent so the new level positions it. (On a list's first item, Word's Increase Indent moves the whole list instead; for that, change the level's indent with `edit_list_level` and `list_indent`.)

`restart_numbering` also works when numbering is inherited from a paragraph style. As with Word's Restart Numbering, only this item gets a new numbering instance; later items, including style-numbered headings, continue from the restarted number.
""",

        ["edit_list_level"] = """
### Command: edit_list_level
Edit one or more levels in the numbering definition used by a paragraph.

Usage:
```json
{"edit_list_level":"PARA_ID","indent_level":1,"number_format":"decimal","level_style":"Heading2"}
{"edit_list_level":"PARA_ID","level_formats":[{"level":0,"text":"%1."},{"level":1,"text":"%1.%2.","style":"Heading2"}]}
```

Options:
- `indent_level`: Single level to edit (0-8)
- `list_indent`, `list_hanging`, `number_format`, `bullet_char`, `start`: Single-level changes
- `level_style`: Paragraph style ID or unambiguous display name to associate with the selected level, or `false` to unlink it
- `level_formats`: Edit multiple levels; supports `level`, `format`, `text`, `suffix`, `follow`, `start`, `font`, `indent`, `hanging`, `alignment`, and `style`

Style associations update both the list level and the paragraph style's numbering properties. `number_format` on a bullet level makes it numbered (`%1.` text, bullet font removed) and `bullet_char` on a numbered level makes it a bullet level; they cannot be combined. `start` also updates the start this item's list instance overrides (lists created with `start` carry one), so the change shows; other list instances that override the level keep theirs and are named in the result. `suffix` cannot be applied to a level whose text wraps the number in brackets, such as `(%1)`; set the full pattern with `text`. Like Word's Increase/Decrease Indent on a list's first item, changing a level's left indent moves every deeper level the command does not set by the same amount, so nested items stay right of their parents; set several levels in one `level_formats` command to place each one exactly. Indent changes warn about paragraphs whose direct indent overrides the level. When the number is followed by a tab (`follow: "tab"`, which is also what a level with no follow setting means), the level's numbering tab stop moves with its left indent, so the text after the number stays aligned.

This edits the list definition, so every list that shares it changes. A paragraph whose numbering comes from its style uses the style's indent rather than the level's when the style sets one; see `help("lists")`.
""",

        ["lists"] = """
### Topic: how Word lists work
Word list behavior is layered, and most surprising results come from one of these rules.

**Two ways a paragraph is in a list**
- Its own numbering: the paragraph carries a list (numId) and level. `bullet`, `numbered`, and `set_list` write this for ordinary styles.
- Its style's numbering: a list style (List Bullet, List Number, numbered headings, custom list styles) carries the list, and every paragraph in that style is a list item with no numbering of its own. `bullet`/`numbered`/`set_list` with such a style join its list.
- numId 0 on a paragraph means "not numbered", even if its style numbers paragraphs; `remove_list` writes it for style-numbered paragraphs.

**Lists vs list definitions**
- A list (numId) is one numbering sequence. A definition (abstractNum) holds the formats, indents, and tabs of all nine levels, and several lists can share one.
- `edit_list_level` and `edit_abstract_num` change the definition, so every list that shares it changes. `explore(view="lists")` shows which lists share which definition.
- Lists that share a definition also share its counters unless they restart. New lists from `bullet`/`numbered`/`set_list` get a definition of their own, and `consolidate_lists` gives each merged list a restart, so separate lists keep numbering separately.

**Which indent wins** (measured in Word 16)
1. A direct indent on the paragraph always wins.
2. With the paragraph's own numbering, the list level's indent beats every style indent.
3. With numbering from the style, the indent set on the style that carries the numbering (or a style based on it) beats the level; the level still beats that style's base styles.
Consequence: giving a list-style paragraph numbering of its own moves it to the level's indent. When that numbering is another instance of the style's own definition, it is a restart (what Word's Restart Numbering writes, and what `numbered`/`set_list` with the style and `start` write); that is normal. When it points to a different definition, the paragraph no longer follows the style's list: edits to the style's list do not reach it. `explore(view="styles")` reports only those under "List Overrides Detected".

**Restarting numbering** in a list style: use `numbered` (or `set_list`) with the style and `start`, or `edit_list_item` with `restart_numbering`. Both keep the style's definition. Do not start a new list with `number_format`, `level_formats`, or indent options to get a restart; that creates a separate definition with Word's default levels.

**Where new lists land** (Word's Bullets/Numbering buttons)
- Level 0 sits 0.5in right of the style's indent (List Paragraph counts as the style it is based on, so 0.5in on a Normal-based document), and each level adds 0.5in. A Normal paragraph becomes List Paragraph; other styles are kept.
- List styles are the exception: their paragraphs join the style's list and keep the style's indent.
- These positions are for the first list Word makes in a stretch of the document. A later Bullets/Numbering click can reuse the list Word made last or the one next to the paragraph, so the item lands at that list's level-0 position instead of 0.5in right of its own style's indent, and Tab on its first item indents the whole list instead of demoting it. `bullet` and `numbered` always start a new list at the paragraph's own position (`set_list` joins only an adjacent list). When an exact level position matters in a template people will edit in Word, use a list style (`bullet`/`set_list` with that style), which places its items the same way every time.
- Spacing between items: Word's list styles turn on contextual spacing ("Don't add space between paragraphs of the same style"), so items of one list sit together while the list keeps its space before and after. A custom list style built with `create_style` needs `contextual_spacing: true` for the same look.

**Text after the number**
- A level follows its number with a tab, a space, or nothing. A level with no follow setting uses a tab (Word does not write the setting for tabs).
- With a tab, the numbering tab stop sets where the text starts on the first line; DocuPatch moves it whenever the level's left indent changes.

**Finding problems**
- `explore(view="lists")`: definitions, which lists and styles use them, indent mismatches. A list used only by a style is in use, not unused.
- `explore(view="styles")`: direct formatting and list overrides per style.
- `prune_unused_lists` deletes only lists and definitions that nothing (paragraphs in any part, tracked changes, or styles) references.
""",

        ["edit_abstract_num"] = """
### Command: edit_abstract_num
Edit a multilevel list definition directly by abstractNumId.

Usage:
```json
{"edit_abstract_num":5,"indent_level":0,"level_style":"Heading1"}
{"edit_abstract_num":5,"level_formats":[{"level":0,"text":"Article %1","style":"Heading1"},{"level":1,"text":"%1.%2","style":"Heading2"}]}
```

Use `level_style: false` to remove the style association from the selected level. `level_formats` can update several levels in one command; `suffix` cannot be applied to bracketed level text such as `(%1)` (use `text`). A `start` change applies to the definition; list instances that override the level's start (startOverride) keep their own and are named in the result.
""",

        ["create_abstract_num"] = """
### Command: create_abstract_num
Create a nine-level bullet or numbered definition, optionally linked to paragraph styles.

Usage:
```json
{"create_abstract_num":"numbered","legal":true,"level_formats":[{"level":0,"text":"%1.","follow":"tab","style":"Heading1"},{"level":1,"text":"%1.%2.","follow":"tab","style":"Heading2"}]}
{"create_abstract_num":"bullet","bullet_preset":"word_default","level_formats":[{"level":0,"style":"ListBullet"}]}
```

`bullet_preset: "word_default"` explicitly selects Word's native Symbol-font bullet glyphs. It is equivalent to omitting custom bullet text and font, but makes that intent visible in generated commands. Each `level_formats` entry supports `level`, `format`, `text`, `suffix`, `follow`, `start`, `font`, `indent`, `hanging`, `alignment`, and `style`. `suffix` controls punctuation in the number text; it cannot be combined with `text`. `follow` controls what Word places after the number and accepts `tab`, `space`, or `nothing`. Named styles must already exist. DocuPatch creates a numId and writes both sides of every style link. Style-linked levels with omitted geometry use a Word-like 0.50in step: level 0 has 0.50in left and hanging indents, level 1 has 1.00in left and 0.50in hanging indents, and so on. They default to `follow: "tab"`, with a numbering tab stop coordinated to the text position. Explicit `indent`, `hanging`, `follow`, `list_indent`, or `list_hanging` values take precedence.
""",

        // ===================
        // EXPLORE & EDIT
        // ===================
        ["repair_missing_ids"] = """
### Command: repair_missing_ids
Explicitly add missing Word paragraph and table-row IDs, and give fresh IDs to repeated ones.

Usage:
```json
{"tool":"edit","params":{"source":"document.docx","commands":[{"repair_missing_ids":true}]}}
{"tool":"edit","params":{"source":"document.docx","output":"repaired.docx","commands":[{"repair_missing_ids":true}]}}
```

Behavior:
- Adds `w14:paraId` and `w14:textId` only where missing
- Gives a fresh `w14:paraId` to every later copy of a repeated ID; the first copy keeps its ID (scan order: body, headers/footers, comments, footnotes, endnotes). Unique IDs never change
- Ignores text-box copies in `mc:Fallback` (Word shows the `mc:Choice` copy)
- Preserves document content
- Repairs paragraphs and rows in supported document parts
- Must be the only command in its edit batch
- Saves atomically; the edit tool's `dryRun` reports what would change without writing

Use this command intentionally when `explore` or `edit` reports `MISSING_PARA_IDS`, or when `edit` reports `DUPLICATE_PARA_IDS` (explore still works on such documents). Explore again afterwards to get the new IDs.
""",

        ["accept_changes"] = """
### Tracked changes: trackChanges, accept_changes, reject_changes
Pass `trackChanges: true` to `edit` (`"track_changes": true` in direct mode) to record a batch as Word tracked changes. `author` sets the name shown on them.

```json
{"tool":"edit","params":{"source":"doc.docx","output":"reviewed.docx","track_changes":true,"author":"Reviewer","commands":[{"edit":"PARA_ID","text":"Payment is due within sixty days."}]}}
```

List pending changes with `explore(view="changes")`. Resolve them with:
```json
{"accept_changes":"all"}
{"accept_changes":"all","author":"Reviewer"}
{"reject_changes":[12,13]}
{"accept_changes":"PARA_ID"}
```

- A document with pending changes, or with Track Changes on, can be edited only with `trackChanges: true`. Other commands see it as if every change were accepted. Existing changes keep their author, date, and place.
- Before saving, DocuPatch checks that rejecting the new changes gives back the document as it was and that accepting everything gives the edited document. If either fails, nothing is saved (`TRACKING_CHECK_FAILED`).
- `CHANGE_NOT_TRACKABLE`: changes to existing styles, list definitions, theme, document properties, page background, content control settings, text boxes, section breaks, new or removed headers and footers, and table columns or merged cells. Run them in a separate edit without `trackChanges`. New styles and list definitions that an edit needs are added without tracking.
- `PENDING_CHANGE_CONFLICT`: the edit touches formatting or a paragraph break that already has a pending change. Accept or reject that one first.
- A moved paragraph is recorded as a deletion and an insertion.
- `accept_changes` and `reject_changes` cannot share a batch with other commands. Both halves of a move are resolved together. Comments and notes go when the text they are attached to goes.
""",

        ["explore"] = """
### Command: explore
Read document structure to find IDs for editing.

Exploration never writes the source document. Documents with Track Changes enabled or
tracked revisions present are opened automatically in read-only current/final view:
inserted and moved-to content is included; deleted and moved-from content is omitted,
deleted rows and cells are removed, and a paragraph whose mark was deleted is joined to
the next one. DocuPatch reports a warning when this projection is active. Edits need
`trackChanges: true`; without it they are refused (`TRACKED_CHANGES_PRESENT`, or
`TRACK_CHANGES_ENABLED` when tracking is on without revisions). `view="changes"` lists the changes.

Usage (direct-mode request form; over MCP, pass the `params` object as the tool's arguments):
```json
{"tool":"explore","params":{"source":"doc.docx","view":"outline"}}
{"tool":"explore","params":{"source":"doc.docx","view":"full","page":2}}
{"tool":"explore","params":{"source":"doc.docx","view":"section","targets":["PARA_ID","ROW_ID"]}}
{"tool":"explore","params":{"source":"doc.docx","view":"tables","target":"ROW_ID","rows":"10-20","compact":true}}
{"tool":"explore","params":{"source":"doc.docx","view":"tables","match":"extinguisher"}}
```

Parameters: `source`, `view`, `target`, `targets`, `page`, `includeUnused` (`include_unused` is accepted too), `refresh`, `rows`, `match`, `compact`. A parameter the chosen view does not use is rejected rather than ignored: `page` is for `full` only (and not with `target`), `targets` for `section` and `tables` only (not together with `target`), `includeUnused` for `lists` only, `rows`/`match`/`compact` for `tables` only, and `outline`/`targets` take no `target`.

**Selected table rows (tables view):** `rows` ("5" or "10-20", 0-based and inclusive; needs `target`), `match` (rows whose text contains it, case-insensitive), and `targets` (row IDs, or cell paragraph IDs for their rows) limit the view to those rows, shown with their cells and paragraph IDs; table properties and diagnostics are left out. `compact: true` prints one line per row instead: `Row 3 [ROW_ID]: [0] PARA_ID "text" | [1] PARA_ID "text"` (several paragraphs in a cell are joined with `+`, `↑` marks a vertical-merge continuation). They combine, e.g. `compact` with `match`.

**Rows in the section view:** a row target shows its whole table, then `Cells of row N [ROW_ID]:` with each cell's paragraph IDs and text. Several row targets from the same table show the table once, followed by the cells of each of those rows.

Views:
- `outline`: Headings + content summary + image markers (default)
- `targets`: All editable element IDs by section/type (including "Text box paragraphs:", "Section break paragraph:", and a "Headers/footers:" group), images by paragraph
- `section`: Content/formatting for element(s), image details (requires `target` or `targets`)
- `styles`: Paragraph styles, usage, diagnostics: direct formatting, and list overrides (paragraphs whose own numbering replaces their list style's list) (`target`: a style name for details)
- `lists`: List definitions, indents, mismatches (`includeUnused: true` shows unused definitions; a list used only by a style counts as used). See `help("lists")` for how Word lists work.
- `tables`: Table grid structure, merges (`target`: a row ID); `rows`, `match`, `targets`, and `compact` select rows (see below)
- `links`: Hyperlinks with URLs and types
- `full`: Complete document content with image markers, including empty paragraphs (`*(empty)*`); with `target`, detailed formatting of one element

**Paging (full view):** Output longer than 60,000 characters is split between blocks, between table rows, and between annotations. A page that starts inside a table or annotation list begins with a line such as `(table [ID] continued, rows N–M …)`. A page ends with `*Full view page k of N. Continue with page=k+1.*`; the last says `(end of document)`. `page` is 1-based; an out-of-range page is an error.

**Headers/footers:** A header/footer shared by several sections (inherited or the same part) is shown in full once; later sections show `Header (default) — inherited from section N (shown above)` (or `— same part as section N`), and the outline adds `; inherited by sections …`. Editing that part's paragraphs changes every section that uses it. With Different First Page (or odd/even pages) on and no such header defined, the view shows `Header (first page) — none (blank)`.

**Sections:** Sections are numbered in document order: a section ends at a body paragraph with section properties, including one inside a block-level content control or custom XML; section properties in table cells or text boxes are ignored (as in Word). `set_header`/`set_footer` `section` numbers use the same rule. That paragraph is always shown with its ID and a `[SECTION BREAK (type)]` marker (`type` is how the next section starts, e.g. `nextPage`, `continuous`); use its ID with `edit_section`, or `"document"` for the final section.

**Tables with rows in content controls** (e.g. repeating sections) are marked `(in content controls)` in the tables view and list `Cell paragraphs:` in targets; row/column commands other than `delete_row` are unavailable for them.

**Text rendering:** Line breaks appear as `\n` (`⏎` in single-line views), non-breaking hyphens as `-`, and `[PAGE BREAK]`/`[COLUMN BREAK]`. Objects show as `[IMAGE …]`, `[FLOAT-IMAGE …]`, `[SHAPE]`, `[CHART]`, `[OBJECT]`; a text box shows `[TEXT BOX]` followed by an indented block of its paragraphs with their IDs. Equations show as `[EQUATION: …]` in a readable linear form (`^` superscript, `_` subscript, `a/b` fraction); they are not editable text: find/replace cannot match or cross them, and numeric `insert` positions do not count them. Ruby (phonetic guide) text shows as the base text followed by `[ruby:guide]`. Content controls (TOC, cover pages, form fields) and nested tables are shown. Unstyled paragraphs show the document's actual default style name (for example `Standard` in localized templates).

**Field markers:** HYPERLINK fields render as links; PAGE, NUMPAGES, SECTIONPAGES, DATE, and TIME as `[FIELD:NAME]` (a legacy page-number element also shows as `[FIELD:PAGE]`); other fields as `{NAME:result}` (for example `{REF:Section 2}`). Fields update in Word; `update_fields` refreshes the stored results DocuPatch can compute (dates, document properties, REF, SEQ). To keep a page/date field when replacing text, include `{PAGE}`, `{NUMPAGES}`, `{DATE}`, or `{TIME}` in the new text.

**Tab markers:** Text like `[TAB:center]` or `[TAB:right]` are positional tabs used for multi-column alignment (common in headers/footers). Include `[TAB]` for a regular tab or `[TAB:center]`/`[TAB:right]` for positional tabs in your edit text to preserve them.

**Placeholder text:** Text like "xx/xx/xx" or "[Enter Name]" is literal text that CAN be edited with the `edit` command.
""",

        ["template"] = """
### Tool: template (inspect, validate, fill, export)
Fills a Word template's `{{placeholder}}` fields from JSON into a new document. Plain text substitution: no AI, no conditionals, no arithmetic. The template is only read.

```text
{"tool":"template","params":{"action":"inspect","source":"letter.docx"}}
{"tool":"template","params":{"action":"validate","source":"letter.docx","dataFile":"data.json"}}
{"tool":"template","params":{"action":"fill","source":"letter.docx","data":{"client":{"name":"Ada"},"items":[{"qty":2}]},"output":"out.docx"}}
{"tool":"template","params":{"action":"export","source":"letter.docx","output":"letter-kit"}}
```

Actions (a parameter the action does not use is rejected):
- `inspect`: `{fields, schema, example}`. Optional `data` is a shape hint only (arrays make lists); its values are never copied.
- `validate`: every fill check in memory, writes nothing. `data` or `dataFile`; optional `output` is checked like fill's.
- `fill`: `source`, `output` (.docx, .dotx, .docm or .dotm; not the template), `data` or `dataFile`; `overwrite`, `dryRun`.
- `export`: a NEW folder with template.docx, schema.json, example.json, README.md and the generate.py / generate.ps1 runners. The source must be a real .docx.

Placeholders: `{{name}}`, `{{client.address.city}}` (dots walk objects); spaces inside the braces are allowed; names are case-sensitive. Filled in the body, headers, footers, footnotes, endnotes, comments and text boxes. Values are text, numbers or true/false; `\n` becomes a line break, `\t` a tab.

Lists: a table row whose placeholders reach into an array (`{{items.qty}}` with `"items": [...]`) is repeated once per item; `{{tags}}` with an array of values repeats per value. An empty array removes the row (and the table if no rows remain), with the bookmarks, comments and notes anchored in it. A row may use only one list, and a list inside a repeated row (a nested table that repeats over another list) is not supported. Footnotes and endnotes referenced from a repeated row are filled per copy, each copy with its own note.

Errors: every problem is reported at once and nothing is written. `TEMPLATE_SYNTAX_ERROR` (malformed braces, `{{a}}` with `{{a.b}}`), `MISSING_TEMPLATE_DATA` (missing key or null), `INVALID_TEMPLATE_DATA` (an object or list where text is expected, a list outside a table row, two lists in one row, a list inside a repeated row, a control character or an unpaired surrogate in a value or key), `NO_PLACEHOLDERS`, `INCOMPATIBLE_OUTPUT_TYPE` (output is not a Word file type, or a macro-enabled template filled to .docx/.dotx), `OUTPUT_EXISTS`, `OUTPUT_IS_SOURCE`, `ACCESS_DENIED` (a file that cannot be read or a folder that cannot be written). In direct mode the error's `problems` lists every problem, one line each.

Direct mode also accepts `{"tool":"fill","params":{...}}` (the fill action) and snake_case spellings of `dataFile` and `dryRun`.
""",

        ["edit_tool"] = """
### Tool: edit (batches, templates, results, errors)
Runs a batch of commands atomically: one failure saves nothing.

Usage:
```json
{"tool":"edit","params":{"source":"new.docx","template":"blank","commands":[{"h1":"Report"},{"p":"Body"}]}}
{"tool":"edit","params":{"source":"template.docx","output":"filled.docx","commands":[{"edit":"PARA_ID","text":"Name"}],"dryRun":true}}
```

These show the direct-mode request form; over MCP, pass the `params` object as the tool's arguments.

**Parameters:** `source`, `commands`, `output`, `template`, `dryRun` (validate and report without saving), `preserveLayout` (reject explicit layout and formatting changes), `refresh` (reload the document from disk first, as in explore), `overwrite` (allow `output` to replace an existing file other than `source`; without it that is `OUTPUT_EXISTS`; not used with `template`, which never replaces a file). A `source` or `output` that is a symbolic link saves to the linked file. The snake_case spellings `dry_run` and `preserve_layout` are accepted too; any other argument is rejected.

**Templates:** With `template` (`"blank"` or a .docx/.dotx path), the new document is created only at `output` (or `source` when no output is given); neither may already exist. The commands list must not be empty. Failed batches and dry runs leave no file behind. The blank template's empty placeholder paragraph is replaced by the first added paragraph, heading, list, or table, but only within the batch that created the document and only if no command targeted or changed the placeholder. A new document starts at revision 1 with the current creation time and no author or last-modified-by name.

**Output type:** The saved main part type follows the output extension, so a .dotx template saved as .docx (or the reverse) opens in Word. A macro-enabled .docm/.dotm cannot be saved as .docx/.dotx (`INCOMPATIBLE_OUTPUT_TYPE`).

**Options:** Each operation accepts only the options it uses; any other key is rejected (`help(command=...)` lists them). New content takes at most one position (`add_after`, `add_before`, `after`, or `before`; `move` takes one of `to`, `after`, `before`).

**Targets:** `PREV`, `first`, and `last` are resolved when each command runs, so after a delete or move they address the document as it is at that point; `last` can be a table.

**preserve_layout:** Rejects layout operations (tables, rows, sections, headers/footers, images, list definitions, styles), explicit formatting options (including `list_indent`, `list_hanging`, `number_format`, `bullet_char`, `level_formats`, `legal` on new lists), and a `delete` or `move` whose target is a section-ending paragraph, a table, or a table row.

**Dry runs** run the same destination checks as a real save (folder exists, output is not read-only or open in an editor, an existing output needs `overwrite`), so a dry run passes only when the save would.

**Results:** A failed batch reports `✗ F/N commands failed, M not run`: the batch stops at its first failure and later commands are not run. Failures show the error's suggestion and details (such as available IDs). `Created IDs` lists every paragraph and row the batch created (all list items and table rows). A result can end with a `Warnings:` section, for example when a recovery copy of the previous file could not be removed (its path is given). Commands may also append warnings to their own result line, such as list-indent commands naming paragraphs whose direct indent still wins.

**Errors (nothing is saved):**
- `FILE_LOCKED`: the document (or output) is open in Word or another program, which blocks reading or saving it. On macOS and Linux, where editors keep no lock DocuPatch can see, the owner file an editor leaves beside an open document (Word's `~$…`, LibreOffice's `.~lock.…#`) also counts. The message names the editor and its owner file. Close the file and retry; if no program has it open, the owner file is left over from a crash and can be deleted. Explore reports the same error for a file it cannot read.
- `OUTPUT_EXISTS`: `output` names an existing file other than `source`; pass `"overwrite": true` to replace it.
- `ACCESS_DENIED`: the document cannot be read or the output folder cannot be written to (file permissions).
- `DUPLICATE_PARA_IDS`: some `w14:paraId` values are used by more than one paragraph or row. Explore works; run `{"repair_missing_ids":true}` as the only command, then explore again.
- `INVALID_PARA_IDS`: some `w14:paraId` values are outside Word's range (00000000, 80000000-FFFFFFFF, or not 8 hex digits). Explore works; run `{"repair_missing_ids":true}` to replace them.
- `DESTINATION_READ_ONLY`: the output file has the read-only attribute; clear it or choose another output.
- `OUTPUT_DIRECTORY_NOT_FOUND` / `INVALID_OUTPUT_PATH`: the output folder does not exist, or the output path is a folder.
- `DOCUMENT_CORRUPTION`: the file is not a Word package or has malformed XML; `UNSUPPORTED_FORMAT`: Strict Open XML, which Word can re-save as a normal .docx.
- `INVALID_STRUCTURE`: the batch would leave a broken table (row without cells, cell not ending in a paragraph, paragraph/run directly in a table or row, missing tblGrid, grid/span mismatch) or duplicate IDs. Problems that already existed in the document do not block edits.

**Sizes:** Every size option (margins, page size, tabs, list indents, table/cell/grid widths, row heights, padding, image sizes and offsets) uses one syntax: a number with a unit, `in`, `cm`, `mm`, `pt`, `px` (96 per inch), or `twips`, or a whole number of twips without a unit (`720` and `720twips` = 0.5in; `0.5` is rejected). Numbers use '.' as the decimal separator regardless of the machine's locale; invalid values are errors.
""",

        ["edit"] = """
### Command: edit
Modify text content in a paragraph (including paragraphs inside table cells).

**Formatting preservation:** Full replacement retains all direct run properties shared by the original text runs, including uniform bold/italic and character styles. For mixed formatting, only common properties carry forward; use Markdown or explicit options to define the new emphasis. Use `find`/`replace_with` for a targeted change that preserves the surrounding runs and their formatting.

Usage:
```json
{"edit": "PARA_ID", "text": "New content"}
{"edit": "PARA_ID", "text": "New content", "bold": true}
{"edit": "PARA_ID", "text": "**markdown bold**", "italic": true}
{"edit": "PARA_ID", "find": "old phrase", "replace_with": "new phrase"}
{"edit": "PARA_ID", "replace": "old phrase", "with": "new phrase"}
{"edit": "PARA_ID", "insert": "Prefix ", "at": "start"}
{"edit": "PARA_ID", "insert": "[TAB:right]Page {PAGE}", "at": "end"}
{"edit": "PARA_ID", "find": "CLIENT", "replace_with": "**Acme**[TAB]Inc."}
```

Text forms: use at most one of `text`, `find`+`replace_with`, `replace`+`with`, or `insert`+`at` (`"start"`, `"end"`, or a character index as a number or string). Incomplete or mismatched pairs (e.g. `find`+`with`) are errors. Omit all of them for a formatting-only edit.

Options:
- `text`: String content (supports markdown: *italic*, **bold**, ~~strike~~, [link](url), {PAGE}/{NUMPAGES}/{DATE}/{TIME} fields, [TAB]/[TAB:left]/[TAB:center]/[TAB:right] tabs; see `help(command="markdown")`)
- `insert`, `replace_with`, `with`: Support the same markup as `text`. Plain text joins the existing run; other content takes that run's formatting. `find` and `replace` are literal search text.
- `style`: Change paragraph style (but see note below)
- `bold`, `italic`, `strike`: `true` turns on (even if explicitly off); `false` removes direct formatting and writes an explicit off when the style or document defaults would otherwise apply it; omit to preserve
- `underline`: Word underline name (case-insensitive, e.g. "single", "double", "wave", "none") or true/false; "none"/false also overrides an underline the style applies
- `font`, `font_size`, `color`, `highlight`: Override formatting (see `help(command="formatting")` for valid values)
- `subscript`, `superscript`: true/false

**Stacking:** Formatting combines. `{"bold": true, "underline": true}` applies both.
**Explicit false:** `{"bold": false}` removes bold even from **markdown bold** text.

**Targets:** `PREV`, `first`, and `last` must resolve to the element type the command needs, like explicit IDs. Right after a table, `PREV` is the table's first row, so `{"edit":"PREV"}` fails; use the paragraph ID.

**Table cells:** Works on paragraphs inside table cells. Use `explore(view="full")` or `explore(view="tables")` to see paragraph IDs within cells.

**List paragraphs:** Changing `style` does NOT remove list formatting. To convert a list item to a normal paragraph, use `{"remove_list": "PARA_ID"}` instead.

**Content controls:** Editing text removes any content controls (SDT) inside the paragraph. Style-only or formatting-only edits (without `text`) preserve them. A text edit (`text`, `insert`, or find/replace) to a paragraph showing a placeholder makes the text real, as typing does in Word: the placeholder style goes and a temporary control is removed.

**Ranges and objects:** Whole-paragraph bookmarks and comments, and page or column breaks before or after all the text, are retained around replacement text. To remove such a break, delete the paragraph and add it again. Partial annotation ranges, breaks inside the text, and paragraphs with pictures or equations require `find`/`replace_with` or `insert`/`at`, which keep that content. In a paragraph with no text, use `insert` at `start` or `end`, which places text on either side of a picture. Search text can span runs but cannot cross annotation, hyperlink, field, or non-text boundaries, nor a line break, tab, non-breaking hyphen, soft hyphen, or symbol. If the search text matches what explore shows across one of those, the error says so; replace each side separately or replace the whole paragraph text. Otherwise no match returns `TEXT_NOT_FOUND`. Numeric insertion positions count text characters (an emoji counts as two, and a position between its halves is rejected); `start`/`end` insert outside fields and other non-text runs, and `start` in a footnote/endnote paragraph goes after the note mark.

**Fields and tabs:** Use `{PAGE}`, `{NUMPAGES}`, `{DATE}`, `{TIME}` in text to create Word fields. Use `[TAB]`, `[TAB:left]`, `[TAB:center]`, `[TAB:right]` for tab stops. Example: `"Page {PAGE} of {NUMPAGES}"` or `"Left text[TAB:center]Center[TAB:right]Right"`.
""",
        
        ["add_row"] = """
### Command: add_row
Add a new row to a table.

Usage:
```json
{"add_row": "ROW_ID", "cells": ["Cell 1", "Cell 2"]}
{"add_row_before": "ROW_ID", "cells": ["A", "B"]}
```

Options:
- `cells`: Array of strings for cell content
- `bold`, `italic`, `underline`, `strike`, `color`, `highlight`, `font`, `font_size`, `subscript`, `superscript`: run formatting for every new cell's text; these override the formatting copied from the anchor (for example `"bold": false` after a bold total row)
- Note: Target any existing row in the table (`ROW_ID`) to specify position.
- As in Word's Insert Row Above/Below, the new row copies the anchor row's formatting: row height, can't-split and the repeat-as-header flag; each cell's width, borders, shading, padding, no-wrap and vertical alignment; and each cell's first-paragraph formatting (style, alignment, spacing, indents) with the character formatting of that cell's first run (font, size, color, bold). Anchor on the kind of row you want: a row added beside a header row is a header row too, and the result says so.
- Cell values map to physical cells in the anchor row; merged spans and omitted edge columns are retained.
- A row inserted inside a vertically merged region continues that merge; values for the merged cells must be empty.
- Row and column commands other than `delete_row` reject tables whose rows are wrapped in a content control or customXml (for example repeating sections); edit their cell paragraphs by ID instead.
""",

        ["edit_cell"] = """
### Command: edit_cell
Edit properties of a specific table cell (not content - use `edit` for that).

Address format: `ROW_ID[index]` (0-based column index)

Usage:
```json
{"edit_cell": "ROW_ID[0]", "shading": "#FFFF00"}
{"edit_cell": "ROW_ID[1]", "valign": "center", "borders": "single"}
{"edit_cell": "ROW_ID[0]", "padding": "0.1in", "nowrap": true}
```

Cell property options:
- `shading`: Background color "#RRGGBB"
- `valign`: "top", "center", "bottom"
- `borders`: A Word line style such as "single", "double", or "none" for all sides; an object mapping `top`, `left`, `bottom`, and `right` to style names; or an object with `style`, `color`, and `width` for all sides. Those two object forms cannot be mixed, and other keys are rejected.
- `padding`: The cell's own margins: one size for all sides, or an object with `top`, `left`, `bottom`, `right` (sides not named follow the table). `"table"` removes the cell's own margins so it uses the table's default (Word's "Same as the whole table"); set those with `edit_table` `padding`.
- `width`: Cell width: absolute (`in`, `cm`, `mm`, `pt`, `px`, or plain twips), a percentage such as `"50%"`, or `"auto"`; invalid sizes are rejected
- `nowrap`: true to prevent text wrapping

Rejected for tables whose rows are wrapped in a content control or customXml (for example repeating sections).

**To edit cell content:** Use `explore(view="full")` or `explore(view="tables")` to find the paragraph ID inside the cell, then use `{"edit": "PARA_ID", "text": "..."}`.

Example workflow:
1. `explore(view="tables", target="ROW_ID")` → shows `[PARA_ID]` for each paragraph in cells
2. `{"edit": "PARA_ID", "text": "New content"}` → edits that paragraph
""",

        ["merge_cells"] = """
### Command: merge_cells
Merge cells horizontally within a single row.

Usage:
```json
{"merge_cells": "ROW_ID", "start": 0, "count": 2}
```

Options:
- `start`: Starting column index (0-based)
- `count`: Number of cells to merge

Like Word, the merged cell keeps the content of the non-empty cells in order; empty cells add no blank paragraphs.
""",

        ["merge_rows"] = """
### Command: merge_rows
Merge cells vertically across consecutive rows.

Usage:
```json
{"merge_rows": "ROW_ID", "column": 0, "count": 3}
```

Options:
- `column`: 0-based grid column (counts merged and omitted grid columns, not physical cells; default 0)
- `count`: Number of rows to merge, starting at `ROW_ID` (at least 2; default 2)

Each row must have a cell at that grid column covering the same grid columns as the first row's cell. Like Word, content of the merged cells is moved into the top cell. An existing vertical merge in that column must lie entirely inside the requested rows; a partial overlap is rejected with the merge_rows command that covers both.
""",

        ["move_row"] = """
### Command: move_row
Move a table row to a new position.

Usage:
```json
{"move_row": "ROW_ID", "after": "TARGET_ROW_ID"}
{"move_row": "ROW_ID", "before": "TARGET_ROW_ID"}
```

Rows that are part of a vertical merge cannot be moved, and rows cannot be moved into a vertically merged region; clear the merge first.
""",

        ["table"] = """
### Command: table (Create Table)
Insert a new table.

Usage:
```json
{"table": [["Header1","Header2"], ["Row1Col1", "Row1Col2"]]}
{"table": [["Item","Qty"], ["Widget", "3"]], "style": "Table Grid", "width": "100%"}
```

Options:
- `style`: Existing Word table style ID or display name; missing styles are rejected, except Word's built-in "Table Grid", whose definition is added when the document lacks it
- `width`: "100%", "6in", "15cm", "auto" (absolute sizes in `in`, `cm`, `mm`, `pt`, `px`, or twips; invalid sizes are rejected)
- `alignment`: "left", "center", "right"
- `indent`: Left indent of the table, e.g. "0.5in"; `"0"` keeps it at the margin
- `header`: The first row is marked to repeat at the top of each page (Word's Repeat Header Rows) unless this is `false`. This adds no header styling. `edit_row` can change it later.
- `like`: Any row ID or cell paragraph ID of an existing table whose look to copy (see below)
- `column_widths`: One absolute width per column, e.g. `["1.5in", "1in", "4in"]`; the table is as wide as their sum (not together with `width`)
- `header_style` / `cell_style`: Paragraph style (ID or name) for the first row's cells / for every other cell (and for the first row too when `header_style` is not given)
- `header_shading`: Fill for the first row's cells, e.g. `"#D9E2F3"`
- `valign`: Vertical alignment of every cell: `top`, `center`, `bottom`
- `row_height`: Height of every row, with `height_rule` `atLeast` (default), `exact`, or `auto`

**Matching an existing table:** `like` copies the source table's style, borders, shading, cell margins (padding), layout, alignment, and look, and row by row its heights, can't-split flags, cell shading, borders, vertical alignment, padding, and each cell's paragraph style and first-run formatting (bold, font, color...). The new first row copies the source's first row (including whether it repeats as a header); every other new row copies the source's first body row. Column widths, cell merges, the width, and the indent are not copied: the new table is placed like any other table, and `column_widths` sets its columns. Options given with `like` win over what it copies (e.g. `header: false`, `cell_style`, `style`).

```json
{"add_after": "PARA_ID", "table": [["Item", "Status"], ["Pump", ""]], "like": "EXISTING_ROW_ID", "column_widths": ["4in", "2.5in"]}
{"table": [["Item", "Qty"], ["Widget", "3"]], "header_style": "TableHeader", "cell_style": "TableText", "header_shading": "#D9E2F3", "valign": "center", "row_height": "0.3in"}
```

**Placement:** like Word's Insert Table, a table added before or after an indented paragraph (a direct or style indent, or a list item) starts at that paragraph's left indent, and without `width` it fills the remaining text width (e.g. 6in on a 6.5in page after a 0.5in indent). First-line, hanging, and right indents do not move it. Otherwise the table spans the full text width (`width` "100%"). `indent` replaces the paragraph's indent; centered and right-aligned tables are not indented. A percentage `width` on an indented table is taken of the width left after the indent, so `"100%"` ends at the right margin.

A table placed directly before or after another table gets an empty paragraph between the two (the result gives its ID): tables that touch are one table in Word.

A table that would be the last block of a table cell or header/footer gets a trailing empty paragraph, as Word requires.
""",

        ["edit_row"] = """
### Command: edit_row
Edit the properties of one table row.

Usage:
```json
{"edit_row": "ROW_ID", "height": "0.5in"}
{"edit_row": "ROW_ID", "height": "0.5in", "height_rule": "exact"}
{"edit_row": "ROW_ID", "header": true, "cant_split": true}
{"edit_row": "ROW_ID", "valign": "center", "shading": "#D9E2F3"}
```

Options:
- `valign`: Vertical alignment of every cell in the row: `top`, `center`, `bottom`
- `shading`: Fill of every cell in the row, e.g. `"#D9E2F3"` (`auto` for none)
- `height`: Row height: an absolute size (`in`, `cm`, `mm`, `pt`, `px`, or twips); invalid sizes are rejected
- `height_rule`: How `height` applies: `atLeast` (default), `exact`, or `auto`. It only takes effect together with `height`.
- `header`: `true` repeats the row at the top of each page (Word's Repeat Header Rows); `false` stops it
- `cant_split`: `true` keeps the row from breaking across pages; `false` allows it

Rejected for tables whose rows are wrapped in a content control or customXml (for example repeating sections).
""",

        ["edit_grid_column"] = """
### Command: edit_grid_column
Set the width of one column in the table grid (`w:tblGrid`), using any row ID in the table.

Usage:
```json
{"edit_grid_column": "ROW_ID", "grid_column": 1, "grid_width": "2in"}
```

Options:
- `grid_column`: 0-based grid column index (required)
- `grid_width`: New width, greater than zero (required): an absolute size (`in`, `cm`, `mm`, `pt`, `px`, or twips); invalid sizes are rejected

This changes only the grid. Cell widths are left as they are, so Word may still lay the column out from them. To resize columns and cells together, use `redistribute_columns`.

Rejected for tables whose rows are wrapped in a content control or customXml (for example repeating sections).
""",

        ["edit_table"] = """
### Command: edit_table
Edit table properties using any row ID in the table.

```json
{"edit_table":"ROW_ID","width":"100%","alignment":"center"}
{"edit_table":"ROW_ID","valign":"center","row_height":"0.3in"}
{"edit_table":"ROW_ID","padding":{"left":"0.08in","right":"0.08in"},"clear_cell_padding":true}
```

`valign` sets the vertical alignment of every cell (`top`, `center`, `bottom`); `row_height` sets the height of every row, with `height_rule` `atLeast` (default), `exact`, or `auto`. Both are rejected for tables whose rows are inside a content control.

`padding` sets the table's default cell margins (Word's Table Properties > Options): one size for all four sides, or an object with any of `top`, `left`, `bottom`, `right`; sides not named keep their current value. A cell with margins of its own ignores the table's; the result counts such cells. `clear_cell_padding: true` removes every cell's own margins so all cells use the table's (in Word, "Same as the whole table" ticked); like `valign`, it is rejected for tables whose rows are inside a content control. To clear one cell, use `{"edit_cell": "ROW_ID[N]", "padding": "table"}`.

`width` changes Word's preferred table width: an absolute size (`in`, `cm`, `mm`, `pt`, `px`, or twips), a percentage, or `auto`; invalid sizes are rejected. It does not rewrite column or cell widths; Word determines the rendered layout. To resize columns as well, use `redistribute_columns` with an absolute `width` and `method:"proportional"`.
Other options: `style`, `borders`, `indent`, `layout` (auto/fixed), and `look`. `look` changes only the options it names (`first_row`, `last_row`, `first_column`, `last_column`, `banded_rows`, `banded_columns`, each true or false); the others keep the table's current values. `borders` is one Word line style such as `"single"`, `"double"`, or `"none"`, applied to every table border; invalid styles are rejected.
""",

        ["redistribute_columns"] = """
### Command: redistribute_columns
Redistribute table grid widths and synchronize cell widths, including merged cells and omitted grid columns.

```json
{"redistribute_columns":"ROW_ID","method":"equal"}
{"redistribute_columns":"ROW_ID","method":"proportional","width":"6in"}
```

- `method`: `equal` (default) makes columns equal; `proportional` preserves existing column ratios and requires positive existing grid widths.
- `width`: Optional absolute total width, such as `6in`, `15cm`, or integer twips. When supplied, also updates the table's preferred width. Percentage widths are not supported here.

Without `width`, retains the existing grid's total width (uses 6 inches when no widths are defined). Inconsistent row spans must be repaired first. Content, merges, and nested table widths are preserved.
""",

        ["delete_row"] = """
### Command: delete_row
Delete a row from a table.

Usage:
```json
{"delete_row": "ROW_ID"}
```

Deleting the first row of a vertically merged cell moves that cell's content to the next row, which takes over the merge.

Like Word, a bookmark or comment that starts in the deleted row and ends outside it now starts at the next paragraph (one ending in it now ends at the previous paragraph), and comments (with their replies), footnotes, and endnotes anchored only in the deleted row are deleted. The same applies to `delete_table` and `delete_column`.
""",

        ["delete_table"] = """
### Command: delete_table
Delete an entire table. Target any row ID within the table.

Usage:
```json
{"delete_table": "ROW_ID"}
```

Note: All rows, cells, and content within the table are removed. Bookmarks and comments crossing the table's edge move to the edge; comments, footnotes, and endnotes anchored only in the table are deleted (see `delete_row`).
""",

        ["delete_column"] = """
### Command: delete_column
Delete a column from a table.

Usage:
```json
{"delete_column": "ROW_ID", "index": 1}
```

Options:
- `index`: 0-based grid column index

Deleting a table's only column deletes the table (like deleting its last row). A deletion that would leave a row without cells is rejected. A column inside a row's omitted grid columns (gridBefore/gridAfter) shrinks that gap; a merged cell spanning the column is narrowed.
""",

        ["fix_table_grid"] = """
### Command: fix_table_grid
Make each row's cell spans add up to the table's grid column count.

Usage:
```json
{"fix_table_grid": "ROW_ID"}
```

A row's omitted grid columns (gridBefore/gridAfter) count toward its width. Short rows get a wider last cell; long rows lose omitted columns first, then span from merged cells. Rows that cannot be fixed (more cells than grid columns, or no cells) are listed in the result. Use `explore(view="tables")` to diagnose grid problems first.
""",

        ["add_column"] = """
### Command: add_column
Insert a new column into a table.

Usage:
```json
{"add_column": "ROW_ID", "index": 1}
{"add_column": "ROW_ID", "index": -1}
{"add_column": "ROW_ID", "cells": ["Header", "Row value"]}
```

`index` is the zero-based column to insert after; -1 or omission appends. `cells` supplies at most one value per row; omitted values are empty. Alternatively, `text` supplies only the first row's value. Do not combine them. Inserting inside a merged cell expands its span; a nonempty supplied value for that row is rejected because there is no separate cell to receive it. Split that cell first to insert a distinct value.

As in Word's Insert Column Right, each new cell copies the borders, shading, paragraph formatting and character formatting of the cell to its left; like Word, it does not copy no-wrap, padding or vertical alignment (set those with `edit_cell`). Run formatting options (`bold`, `font`, ...) override the copied formatting.
""",

        ["set_list"] = """
### Command: set_list
Convert a paragraph into a list item. When `style` is a list style whose own list is of the requested `type` (List Bullet, List Number, a custom list style), the paragraph joins that style's list with no numbering of its own, so the style's indent positions it; with `start` (numbered), it restarts the style's list on the style's own definition, as Word's Restart Numbering does. Otherwise, as with Word's Bullets/Numbering buttons, `set_list` on the paragraph right after or right before a list of the same kind joins that list (so `set_list` on consecutive paragraphs numbers them 1, 2, 3); a list of the other kind is not joined. Otherwise, or with `start`/`number_format`/`bullet_char`, it starts a new list.

Usage:
```json
{"set_list": "PARA_ID", "type": "bullet"}
{"set_list": "PARA_ID", "type": "bullet", "bullet_preset": "word_default"}
{"set_list": "PARA_ID", "type": "numbered", "indent_level": 1}
```

Options:
- `type`: "bullet" or "numbered". When omitted, a list style in `style` gives its own kind (List Number is numbered); otherwise `number_format` or `start` means numbered, and the default is bullet. Options of the other kind than the style's are rejected without an explicit `type`.
- `indent_level`: 0-8
- `bullet_preset`: `word_default` for Word's native Symbol-font bullet glyph

When `set_list` starts a new numbered list, it begins at 1 (or `start`) regardless of other numbered lists in the document.
Like Word's Bullets/Numbering buttons: a Normal paragraph becomes List Paragraph (other styles are kept unless `style`, an existing style ID or display name, is set), and the list starts 0.5in right of the paragraph's direct indent or, without one, its style's indent (List Paragraph counts as Normal for a Normal paragraph; a paragraph that already has List Paragraph starts from its 0.5in, so level 0 is at 1.0in). The direct left, hanging, and first-line indent is then removed so the list level positions the item. Word's buttons can also reuse the list they made last, and its position, on a later click; `set_list` does not (see `help("lists")`).
To join an existing list instead: use `continue_from` with `bullet`/`numbered`, or `reassign_list`.
To remove list formatting: use `remove_list`.
""",

        ["formatting"] = """
### Formatting-Only Edits
Apply formatting to a paragraph without changing its text.

Usage:
```json
{"edit": "PARA_ID", "bold": true}
{"edit": "PARA_ID", "alignment": "center", "font_size": 14}
{"edit": "PARA_ID", "style": "Heading1"}
```

Character formatting (applies to all runs):
- `bold`, `italic`, `strike`, `double_strike`, `all_caps`, `small_caps`: `true` turns on even if explicitly off; `false` removes direct formatting and writes an explicit off when the style or document defaults would otherwise apply it
- `underline`: Word underline name (case-insensitive, written in Word's spelling, e.g. "single", "double", "dotDash", "wave", "none") or true/false; "none"/false removes direct underlining and writes an explicit "none" when the style would otherwise underline the text
- `font`: a font name, or a theme font: `"+Headings"` (the theme heading font) or `"+Body"` (the theme body font), as typed in Word's Font box (`"theme_heading"`/`"theme_body"` also work). A theme font follows `set_theme_fonts`; a font name stays fixed. Also on `create_style`/`edit_style`.
- `font_size` (1–1638 pt, rounded to the nearest half point)
- `color`: hex `RRGGBB` (optional `#`), `auto`, or a theme color: `text1`, `background1`, `text2`, `background2`, `accent1`–`accent6`, `hyperlink`, `followed_hyperlink`, optionally with `lighter N%` or `darker N%` as in Word's color gallery (`"accent1 darker 25%"`). A theme color follows `set_theme_colors`; a hex color stays fixed and replaces any theme color the text had. Also on `create_style`/`edit_style`.
- `highlight`: case-insensitive Word name: black, blue, cyan, green, magenta, red, yellow, white, darkBlue, darkCyan, darkGreen, darkMagenta, darkRed, darkYellow, darkGray, lightGray, none (use `text_shading` for other colors)
- `subscript`, `superscript`: `true` sets that position (not both at once); `false` removes only that position
- Character formatting also formats the paragraph mark, as selecting the whole paragraph in Word does, so text typed at its end (or into an empty paragraph) matches

Paragraph formatting:
- `alignment`: "left", "center", "right", "both"
- `style`: Apply a paragraph style by name
- `spacing`: {"before": 12, "after": 12, "line": 1.5}; `before`/`after` are points (0-1584) or a string with a unit ("12pt", "0.25in"); add `"line_rule"`: "auto" (`line` is a multiple, default), "exact", or "atLeast" (`line` in points), case-insensitive
- `indent`: {"left": 0.5, "right": 0, "firstLine": 0.25}; numbers are inches, strings carry a unit: "0.5in", "1.27cm", "12.7mm", "36pt", "48px", "720twips". `firstLine` and `hanging` exclude each other: setting one removes the other (giving both is an error), and neither may be negative (use `hanging` rather than a negative `firstLine`). The same rules apply to `indent` on new paragraphs, headings, and styles
- `keep_with_next`, `keep_lines_together`, `page_break_before`: same true/false behavior as `bold`
- `contextual_spacing`: true ignores the space before/after between consecutive paragraphs of the same style (Word's "Don't add space between paragraphs of the same style"); paragraphs of other styles keep their spacing. `false` turns it off, writing an explicit off when the style turns it on (List Paragraph and the List styles do)
- `tabs`: [{"pos": "3in", "type": "right", "leader": "dot"}] (use `[]` to clear all tab stops)

Sizes and numbers always use '.' as the decimal separator, regardless of the machine's locale; invalid values are errors, never silently defaulted.

**Note:** Omit `text` to change only formatting. Existing text and its inline markdown formatting are preserved.
""",

        ["image"] = """
### Commands: add_image, replace_image, delete_image, move_image
Insert, replace, delete, or move a picture in a paragraph.

Usage:
```json
{"add_image": "PARA_ID", "file": "/path/to/image.png", "width": "3in"}
{"add_image": "PARA_ID", "url": "https://example.com/img.jpg"}
{"add_image": "PARA_ID", "file": "logo.png", "floating": true, "wrap": "tight"}
{"add_image": "PARA_ID", "file": "logo.png", "at": "start"}
{"replace_image": "PARA_ID", "file": "new.png", "index": 1}
{"delete_image": "PARA_ID", "index": 0}
{"move_image": "PARA_ID", "at": "start"}
{"move_image": "PARA_ID", "index": 1, "to": "OTHER_PARA_ID", "at": "end"}
```

Options:
- `file`, `url`, OR `base64`: Image source. `file` must be a local path (UNC, network, and device paths are rejected). `url` must be http/https on a public host (private, loopback, link-local, and metadata addresses are rejected); at most 5 redirects and a 30 s timeout; the system/environment proxy is used when configured. Every source is limited to 50 MB.
- `width`, `height`: Dimensions in the shared size units (`in`, `cm`, `mm`, `pt`, `px`; a number without a unit is whole twips, so give pixels as `"96px"`), or a percentage of the text width such as `"50%"`. Without them the picture gets Word's native size: its pixels at the resolution stored in the file (PNG pHYs, JPEG EXIF or JFIF, BMP, TIFF; GIF and WebP at 96 DPI); with one, the other keeps the aspect ratio. Word additionally shrinks a picture wider than the text column when inserting it; DocuPatch does not, so give `width` for large images. When the image header cannot be read, both are required.
- `alt`: Alt text
- `at`: Where the picture goes in the paragraph: `start`, `end` (default), or a text character index. Use this to put a logo before existing text.
- `floating`, `position`, `wrap`: Floating placement. `position` and `wrap` require `floating: true` and are rejected on an inline picture. `position` is an offset object such as `{"x": "1in", "y": "0.5in"}`, not the place in the text; use `at` for that. `wrap` (case-insensitive): square, tight, through, topAndBottom, behindText/behind, inFrontOfText/front, none
- `position` keys, matching Word's Layout > Position dialog:
  - `x`, `y`: an offset (any length; negative moves left or up) or an alignment. `x` accepts left, center, right, inside, outside; `y` accepts top, center, bottom, inside, outside.
  - `from`: what both axes are measured from: `page`, `margin`, `inside_margin`, or `outside_margin`.
  - `x_from`: page, margin, column (default), character, left_margin, right_margin, inside_margin, outside_margin.
  - `y_from`: page, margin, paragraph (default), line, top_margin, bottom_margin, inside_margin, outside_margin.
  - `from` cannot be combined with `x_from`/`y_from`. On `replace_image`, only the parts given change.
- Full-bleed letterhead or background: anchor to the page, behind text, at the page size: `{"add_image": "HEADER_PARA_ID", "file": "letterhead.png", "floating": true, "wrap": "behind", "width": "8.5in", "height": "11in", "position": {"x": "0", "y": "0", "from": "page"}}`. Put it in a header paragraph (IDs under "Headers/footers:" in `explore(view="targets")`) so it repeats on every page that uses that header. A page-anchored picture stays at the same place on the page however the text around its paragraph moves.
- `index`: 0-based picture in the paragraph for `replace_image`/`delete_image`/`move_image`; required when the paragraph has several pictures
- `to`: Destination paragraph for `move_image`; defaults to the same paragraph. `move_image` needs `at`, `to`, or both, and `at` defaults to `end` when only `to` is given.

`replace_image`, `delete_image`, and `move_image` affect only pictures; charts, shapes, SmartArt, and text boxes are untouched.

`move_image` keeps the picture as it is, including crop, size, wrapping, and alt text. It works within one document part, so a move between a header and the body is rejected, as is a picture inside a link or content control.
""",

        ["add_hyperlink"] = """
### Command: add_hyperlink
Add a hyperlink to a paragraph.

Usage:
```json
{"add_hyperlink": "PARA_ID", "url": "https://www.example.com", "text": "Click here"}
{"add_hyperlink": "PARA_ID", "bookmark_name": "section1", "text": "Go to Section 1"}
```

Required:
- Target: Paragraph ID
- One of: `url` (external/email) OR `bookmark_name` (internal; the bookmark must exist, and giving both is an error)

Options:
- `text`: Literal display text (defaults to URL/bookmark name); tabs and line breaks become Word tabs and breaks
- `at`: Where the link goes in the paragraph: `start`, `end` (default), or a text character index

**Discovery:** Use `explore(view="links")` to see all hyperlinks with context.
""",

        ["edit_hyperlink"] = """
### Command: edit_hyperlink
Edit an existing hyperlink's URL or text. **Preserves surrounding paragraph content.**

Usage:
```json
{"edit_hyperlink": "PARA_ID", "url": "https://new-url.com"}
{"edit_hyperlink": "PARA_ID", "text": "New text", "url": "https://new-url.com"}
```

Options: `url` or `bookmark_name` (not both; the bookmark must exist), `text` (at least one option required), `hyperlink_index` (for multiple links, 0-based). `text` replaces all of the link's text with one run in the first run's formatting.

**Why not `edit`?** The `edit` command replaces ALL paragraph content. Use `edit_hyperlink` to fix a URL without losing surrounding text.
""",

        ["delete_hyperlink"] = """
### Command: delete_hyperlink
Remove hyperlink, keep text as plain text.

Usage:
```json
{"delete_hyperlink": "PARA_ID"}
{"delete_hyperlink": "PARA_ID", "hyperlink_index": 1}
```

Options: `hyperlink_index` (for multiple links, 0-based, default 0). Everything inside the link (bookmarks, content controls) stays in place; its runs lose the Hyperlink style.
""",

        ["add_bookmark"] = """
### Command: add_bookmark
Add a bookmark to a paragraph for internal linking.

Usage:
```json
{"add_bookmark": "PARA_ID", "bookmark_name": "section1"}
```

Required:
- Target: Paragraph ID
- `bookmark_name`: Unique bookmark identifier

**Use with hyperlinks:** Create bookmark first, then link to it with `{"add_hyperlink": "OTHER_PARA", "bookmark_name": "section1"}`
""",

        ["delete_bookmark"] = """
### Command: delete_bookmark
Remove a bookmark from the document.

Usage:
```json
{"delete_bookmark": "section1"}
```

The value of `delete_bookmark` is the bookmark's name (not a paragraph ID); no other option is needed. Bookmark names are listed under "Bookmarks" in `explore(view="full")` and `view="targets"`.
""",
        
        ["section_break"] = """
### Command: add_section_break
Insert a section break.

Usage:
```json
{"add_section_break": "PARA_ID", "type": "nextPage"}
```

Options:
- `type`: "nextPage" (default), "continuous", "evenPage", "oddPage"

`type` controls how the section after the break starts. The section ending at the target paragraph keeps the original section's start type and headers/footers. If the paragraph already ends a section, `type` changes how the next section starts.
""",

        ["page_break"] = """
### Command: add_page_break
Insert a manual page break.

Usage:
```json
{"add_page_break": "PARA_ID"}
{"add_page_break": "PARA_ID", "position": "before"}
```

`position` is `end` (default, at the end of the paragraph) or `before` (in a new paragraph before it).

**Prefer `page_break_before`** to start a heading or paragraph on a new page: `{"edit": "HEADING_ID", "page_break_before": true}`. A break in a paragraph of its own takes up a line; directly after a table that ends near the bottom of a page, that paragraph moves to the next page and its break leaves a blank page. The result warns when the break paragraph directly follows a table.
""",

        ["set_header"] = """
### Commands: set_header, remove_header
Set or remove a header.

Usage:
```json
{"set_header": "default", "content": "Company Confidential"}
{"set_header": "first", "content": "Title Page Header"}
{"remove_header": "even", "section": 2}
```

Sections without their own header inherit the previous section's. If the section's header part is shared with other sections, `set_header` gives this section its own copy and the others are unchanged. `remove_header` removes the section's reference, or, when the section would then inherit an earlier section's header of that type, gives it an empty one instead.

First parameter is the header type:
- "default": All pages (unless overridden)
- "first": First page only
- "even": Even-numbered pages

Options:
- `content`: Text with inline markup (see `help(command="markdown")`), or an array of `p`, `h1`-`h6`, and `table` items. Other commands in the array are rejected, and so is malformed content (a number, or a `table` that is not an array of row arrays); the existing header or footer is then kept.
- `section`: Section index (1-based) for multi-section docs

**Logo and text on one line:** Set the text first (`"content": "[TAB:right]Report title"`), find the header paragraph ID with explore, then use `{"add_image": "PARA_ID", "file": "logo.png", "at": "start"}`.

**Dynamic vs Static:** `{DATE}` creates a Word field that auto-updates to the current date when opened. For a fixed year like "© 2025", use literal text: `"© 2025 Company"`
""",

        ["add_math"] = """
### Command: add_math
Insert an equation from OMML in a paragraph.

```json
{"add_math": "PARA_ID", "omml": "<m:oMath><m:f><m:num><m:r><m:t>1</m:t></m:r></m:num><m:den><m:r><m:t>2</m:t></m:r></m:den></m:f></m:oMath>"}
{"add_math": "PARA_ID", "omml": "<m:oMath><m:sSup><m:e><m:r><m:t>x</m:t></m:r></m:e><m:sup><m:r><m:t>2</m:t></m:r></m:sup></m:sSup></m:oMath>", "math_paragraph": true, "at": "start"}
```

`omml` is one `m:oMath`, one `m:oMathPara`, or the math elements of one equation; the `m:` and `w:` prefixes need no declaration. Text always goes in `<m:r><m:t>...</m:t></m:r>`. The fragment is checked against the OMML schema (ECMA-376 Part 1 §22.1) and rejected with the offending element's path if Word could not open it: unknown elements, missing required parts (`m:f` needs `m:num` and `m:den`, `m:rad` needs `m:deg` and `m:e`, `m:sSup` needs `m:e` and `m:sup`, ...), parts out of order, `w:` runs or loose text inside math, and invalid property values.

`at` places the equation at `start`, `end` (default), or a text character index. `math_paragraph` creates display math; an `m:oMathPara` holding several equations requires it.
""",

        ["add_seq"] = """
### Command: add_seq
Insert an automatically numbered SEQ field, with optional literal label text before it.

```json
{"add_seq": "PARA_ID", "seq_name": "Figure", "text": "Figure "}
{"add_seq": "PARA_ID", "seq_name": "Figure", "text": "Figure ", "at": "start"}
```

`at` places the label and number at `start`, `end` (default), or a text character index.

`seq_name` is one word: a letter, then letters, digits, or underscores (at most 40). The number shown is the one Word gives after updating fields (1 + the earlier SEQ fields of that name in document order, honouring `\c`, `\r`, and `\s` switches), and later fields of the sequence are renumbered.
""",

        ["add_caption"] = """
### Command: add_caption
Add a caption paragraph above or below a table.

```json
{"add_caption": "ROW_ID", "text": "Table 1: Sales Data", "position": "above"}
{"add_caption": "ROW_ID", "label": "Table", "position": "below"}
{"add_caption": "ROW_ID", "label": "Table", "text": "Sales Data"}
```

`text` supports inline markup (see `help(command="markdown")`). `label` writes an auto-numbered label such as "Table 1: ", followed by `text` when both are given. `position` is `above` or `below` (default).
Like Word's Insert Caption, the number counts the earlier captions with the same label (case-insensitive), and later ones are renumbered. Spaces in a label become underscores in the SEQ field identifier ("My Table" numbers as `SEQ My_Table`); labels with quotes or backslashes are rejected.
""",

        ["set_footer"] = """
### Commands: set_footer, remove_footer
Set or remove a footer.

Usage:
```json
{"set_footer": "default", "content": "Page {PAGE} of {NUMPAGES}"}
{"set_footer": "first", "content": "Draft - Not for distribution"}
{"set_footer": "default", "content": "© 2025 Company Name"}
{"set_footer": "default", "content": "Company[TAB:center]Report title[TAB:right]Page {PAGE} of {NUMPAGES}"}
{"remove_footer": "first", "section": 1}
```

Sections without their own footer inherit the previous section's. If the section's footer part is shared with other sections, `set_footer` gives this section its own copy and the others are unchanged. `remove_footer` removes the section's reference, or, when the section would then inherit an earlier section's footer of that type, gives it an empty one instead.

For three-column footers, `[TAB:center]` and `[TAB:right]` create Word alignment tabs relative to the margins, so no fixed column widths are needed. `[TAB]` uses regular tab stops; supply `tabs` for explicit positions. Markdown formatting, links, and fields can be combined with either form.

First parameter is the footer type:
- "default": All pages (unless overridden)
- "first": First page only
- "even": Even-numbered pages

Options:
- `content`: Text content (supports {PAGE}, {NUMPAGES}, {DATE} fields)
- `section`: Section index (1-based) for multi-section docs

**Dynamic vs Static:** `{DATE}` creates a Word field that auto-updates to the current date when opened. For a fixed year like "© 2025", use literal text: `"© 2025 Company"`
""",

        ["edit_section"] = """
### Command: edit_section
Edit the final document section or a paragraph that contains section properties.

Usage:
```json
{"edit_section": "document", "margins": {"top": "1in", "bottom": "1in", "left": "0.75in", "right": "0.75in"}}
{"edit_section": "document", "margins": {"header": "0.25in", "footer": "0.25in"}}
{"edit_section": "document", "orientation": "landscape"}
```

Target:
- `"document"`: Final document section
- Paragraph ID: A paragraph that ends an earlier section (explore marks it `[SECTION BREAK (…)]`; `view="targets"` lists it as "Section break paragraph")

Options:
- `margins`: Object with any of `top`, `bottom`, `left`, `right`, `header`, `footer`, and `gutter`. `header` and `footer` set the distance from the page edge to the header and footer. Top and bottom may be negative, letting text overlap the header/footer. Other keys are rejected.
- `orientation`: `"portrait"` or `"landscape"`
- `columns`: Positive integer
- `width`, `height`: Page dimensions
- `page_numbers`: Object with `start` and `format`, or `false` to remove
- `line_numbers`: Object with `count_by`, `start`, `restart`, and `distance`, or `false` to remove
- `page_borders`: Object with `style`, `color`, `width`, `offset`, and `sides`, or `false` to remove. `sides` maps `top`, `left`, `bottom`, and `right` to their own `style`, `color`, `width`, and `offset`. `style` is a Word line style such as `single`, `double`, `dashed`, `dotted`, `thick`, `dotDash`, `triple`, or `none`; art borders are not supported. `color` is `#RRGGBB`, `RRGGBB`, or `auto`.

Unknown keys inside these objects are rejected, including on `dryRun`.

Sizes use '.' as the decimal separator regardless of locale. A value without a unit is a whole number of twips (1440 twips = 1 inch), so `0.5` is rejected and `0.5in` is correct. Invalid sizes, page-number formats, and line-number `restart` values are rejected.

This is an explicit page-layout operation and is rejected when `preserveLayout: true`.
""",

        ["remove_content_controls"] = """
### Command: remove_content_controls
Remove all content controls (w:sdt elements) from the document while preserving their text content.

Content controls are Word's "structured document tags" - form fields, placeholders, and other interactive elements. This command "unwraps" them, keeping the text but removing the control wrapper.

Usage:
```json
{"remove_content_controls": true}
```

This is a document-wide operation that:
- Removes all content controls from the main body
- Removes all content controls from headers and footers
- Preserves all text and formatting inside the controls

Use case: Clean up template documents that use content controls for placeholders.
""",

        ["add_checkbox"] = """
### Command: add_checkbox
Insert clickable checkboxes: Word check box content controls (`w14:checkbox`), which toggle between ☐ and ☒ when clicked.

Usage:
```json
{"add_checkbox": "PARA_ID", "label": "I agree"}
{"add_checkbox": "PARA_ID", "labels": ["Yes", "No", "N/A"]}
{"add_checkbox": ["ROW_ID_1[2]", "ROW_ID_2[2]", "ROW_ID_3[2]"], "labels": ["Yes", "No", "N/A"]}
```

Required:
- Target: a paragraph ID or `ROW_ID[N]` (the first paragraph of cell N), or a list of them to add the same checkboxes to each

Optional:
- `label`: Text after the checkbox
- `labels`: One checkbox per label, in order, separated by spaces ("☐ Yes   ☐ No   ☐ N/A"); not together with `label`
- `checked`: `true` to start checked (default unchecked)
- `at`: `end` (default), `start`, or a text character index

A space separates the checkboxes from text already in the paragraph. Every target is checked before any paragraph changes. Explore shows each checkbox as ☐ or ☒.
""",

        ["add_placeholder"] = """
### Command: add_placeholder
Turn a paragraph into click-to-replace prompt text. The paragraph is wrapped in a rich text content control showing its text as a placeholder: clicking selects the whole prompt, and the first thing typed replaces it and removes the control.

Usage:
```json
{"add_placeholder": "PARA_ID", "text": "Enter the client name"}
{"add_placeholder": "PARA_ID"}
```

Required:
- Target: Paragraph ID

Optional:
- `text`: Prompt text, replacing the paragraph's text. Without it, the existing text becomes the prompt.

The control sets `w:showingPlcHdr` and `w:temporary`, and the prompt uses the Placeholder Text character style, which is added to the document if missing. Direct text color is cleared from the prompt so that style shows; the paragraph's current formatting is kept on the control and applied to whatever replaces the prompt. The paragraph keeps its ID.

Rejected when the paragraph:
- Has no text and no `text` is given
- Is already directly inside a content control
- Ends a section
- Contains a picture, equation, field, link, note, comment, or page break, because typing over the prompt would delete it

**Later edits:** `{"edit": ID, "text": "..."}` (or `insert`, or find/replace) fills the placeholder: the text becomes real and the control is removed. To reword a prompt, edit it and add the placeholder again in one batch. Formatting-only edits keep the placeholder. `add_after`/`add_before` insert outside the control, and deleting or moving the paragraph takes the control with it.

Explore views show the prompt as ordinary paragraph text.

This changes formatting, so it is rejected when `preserveLayout: true`.
""",

        // ===================
        // STYLE DEFINITIONS
        // ===================
        ["create_style"] = """
### Command: create_style
Create a new paragraph style.

Usage:
```json
{"create_style": "MyCustomStyle", "based_on": "Normal"}
{"create_style": "MyHeading", "based_on": "Heading1", "font_size": 16, "bold": true}
{"create_style": "NumberedHeading", "based_on": "Normal", "outline_level": 1, "numbering": {"abstract_num_id": 5, "level": 0}}
```

Options:
- `based_on`: Parent style to inherit from (recommended; ID or name of an existing paragraph style)
- `next_style`: Paragraph style ID or display name to apply when Enter creates the next paragraph (`next_style_name` remains accepted as a legacy alias)
- Character formatting: `font`, `font_size`, `bold`, `italic`, `color`, etc.
- Paragraph formatting: `alignment`, `spacing`, `indent`, `tabs`, `keep_with_next`, `keep_lines_together`, `page_break_before`, `widow_control`, `contextual_spacing`
- `contextual_spacing`: true for Word's "Don't add space between paragraphs of the same style": the style's space before/after is kept around a run of its paragraphs but not between them. List styles usually want it, so a list with space after has no gaps between items. `false` turns it off even when `based_on` turns it on (List Paragraph does)
- `numbering`: `{ "abstract_num_id": N, "level": 0-8 }`, `{ "num_id": N, "level": 0-8 }`, or `false`
- Visibility: `semi_hidden`, `unhide_when_used`, `hidden`, `qformat`, `ui_priority` (`q_format` remains accepted as a legacy alias)

**Defaults:** New styles are visible and have `qformat` enabled (shown in Quick Styles gallery). Set `qformat: false` to exclude from the gallery.

**Note:** Only paragraph styles are supported. Character styles and table styles cannot be created.
""",

        ["edit_style"] = """
### Command: edit_style
Modify an existing paragraph or character style definition.

Accepts a style ID or an unambiguous display name (for example, `Example Appendix Heading 1` or `Header Char`). IDs take precedence over names; numbering links are saved using the actual style ID.

**Linked styles:** Word pairs many paragraph styles with a linked character style ("Header" and "Header Char", "Heading 1" and "Heading 1 Char") and keeps their character formatting identical: Word applies the character style when only part of a paragraph has the style. As in Word, a character change or clear on either style of a pair (font, font_size, bold, color, ...) is made on both, and the result names the linked style. Paragraph formatting stays on the paragraph style.

**Character styles** (linked "... Char" styles, Hyperlink, Strong, Emphasis, ...) take only character options: `font`, `font_size`, `bold`, `italic`, `underline`, `strike`, `color`, `all_caps`, `small_caps`, `based_on` (a character style), visibility, and `clear` of those. Paragraph formatting, `numbering`, and `next_style` are rejected for them.

Usage:
```json
{"edit_style": "Heading1", "font_size": 18}
{"edit_style": "Normal", "font": "Arial", "font_size": 11}
{"edit_style": "MyStyle", "based_on": "BodyText", "alignment": "both"}
{"edit_style": "Heading3", "semi_hidden": false, "qformat": true}
{"edit_style": "Heading1", "numbering": {"abstract_num_id": 5, "level": 0}}
{"edit_style": "Heading1", "numbering": false}
{"edit_style": "Header Char", "clear": ["font"]}
{"edit_style": "Heading 3 Char", "font": "+Headings"}
```

Options:
- `based_on`: Change parent style (ID or name of an existing style of the same type; a change that would create an inheritance cycle is rejected)
- `next_style`: Change the style Word selects after Enter; a paragraph style ID or display name (`next_style_name` remains accepted as a legacy alias)
- Character formatting: `font`, `font_size`, `bold`, `italic`, `underline`, `strike`, `color`, `all_caps`, `small_caps`. `font` takes a name or `"+Headings"`/`"+Body"` for the theme heading/body font; `color` takes hex or a theme color (see `help(command="formatting")`)
- Paragraph formatting: `alignment`, `spacing`, `indent`, `tabs`, `keep_with_next`, `keep_lines_together`, `page_break_before`, `widow_control`, `contextual_spacing`
- `contextual_spacing`: true/false for Word's "Don't add space between paragraphs of the same style" (see `create_style`); `false` writes an explicit off when a base style turns it on, and `clear: ["contextual_spacing"]` removes the setting so the style inherits it again
- `numbering`: Link the style by `abstract_num_id` (joins the definition's main list instance, one without overrides) or `num_id` and level; `false` disables inherited and direct numbering
- `clear`: Array of property names to remove from the style (see below)
- `semi_hidden`: Hide from style gallery (`true`/`false`)
- `unhide_when_used`: Auto-show in gallery once applied (`true`/`false`)
- `hidden`: Fully hide style from all UI (`true`/`false`)
- `qformat`: Show in Quick Styles gallery (`true`/`false`); `q_format` remains accepted as a legacy alias
- `ui_priority`: Sort order in style gallery (integer, lower = higher)

Clearing properties (removes the override so the style inherits from its parent):
```json
{"edit_style": "Heading1", "clear": ["font", "color"]}
{"edit_style": "MyStyle", "clear": ["spacing", "indent", "bold"]}
```

Valid clear targets include `numbering` plus all documented paragraph and character properties. Clearing `numbering` removes the direct link so the style may inherit one; `numbering: false` explicitly disables numbering.

**Note:** Boolean properties like `bold` can also be cleared by setting to `false`. The `clear` array is needed for string/numeric properties like `font`, `font_size`, `color`, and `alignment` where `null` cannot be expressed in JSON commands.
""",

        ["delete_style"] = """
### Command: delete_style
Remove a paragraph style from the document.

Usage:
```json
{"delete_style": "MyCustomStyle"}
```

Deletion is refused while any paragraph uses the style; the error lists them and suggests `change_style` to move them first. The default paragraph style cannot be deleted. Styles based on the deleted style are re-based onto its parent, and `next`/`link` references to it are removed. As in Word, its linked character style ("… Char") is deleted with it unless runs still use that character style.
""",

        ["change_style"] = """
### Commands: change_style, convert
Change paragraphs from one style to another: all paragraphs with a style (`change_style`), or one paragraph (`convert`).

Usage:
```json
{"change_style": "Normal", "to": "BodyText"}
{"change_style": "OldStyle", "to": "NewStyle"}
{"convert": "PARA_ID", "to": "Heading1"}
{"change_style": "Normal", "to": "TableText", "in_table": "ROW_ID"}
{"convert": ["PARA_ID_1", "PARA_ID_2", "PARA_ID_3"], "to": "TableHeader"}
```

`in_table` limits `change_style` to the tables containing the given row or cell paragraph IDs (one ID or a list), including tables nested in them; every other paragraph is left alone and stays protected. `convert` also takes a list of paragraph IDs; every ID is checked before any paragraph changes. Explore `view="tables"` with `compact: true` lists cell paragraph IDs.

This finds all paragraphs with the source style and changes them to the target style. Useful for fixing documents where content was created with the wrong style. Unstyled paragraphs count as the document's real default paragraph style (for example `Standard` in localized templates, not always `Normal`). The target must be an existing paragraph style (ID or name). The source may also be given by ID or name; a source ID the document does not define is accepted only while paragraphs still reference it (to move them onto a real style; `explore(view="styles")` lists such undefined references), anything else fails with STYLE_NOT_FOUND.

**Note:** This changes the style reference on paragraphs, not the style definition itself.
""",

        ["clear_direct_formatting"] = """
### Commands: clear_direct_formatting, normalize_style
Remove direct paragraph formatting so paragraphs follow their style.

Usage:
```json
{"clear_direct_formatting": "PARA_ID"}
{"clear_direct_formatting": "all", "style": "BodyText", "preview": true}
{"normalize_style": "BodyText"}
```

Removes overrides such as alignment, spacing, indent, shading, borders, tabs, and paragraph-mark run formatting. Keeps `pStyle`, list membership (`numPr`), section breaks (`sectPr`), `framePr`, `bidi`, `divId`, `cnfStyle`, `textDirection`, tracked property changes (`pPrChange`), and revision marks on the paragraph mark. `normalize_style` applies this to every paragraph with the style (unstyled paragraphs count as the document's default style). `preview: true` reports what would change.
""",

        ["add_field"] = """
### Command: add_field
Insert a Word field in a paragraph.

Usage:
```json
{"add_field": "PARA_ID", "field_code": "DATE \\@ \"MMMM d, yyyy\""}
{"add_field": "PARA_ID", "field_code": "HYPERLINK \"https://example.com\""}
{"add_field": "PARA_ID", "field_code": "AUTHOR", "at": "start"}
```

`at` places the field at `start`, `end` (default), or a text character index.

`field_code` is the instruction without braces (`"PAGE"`, not `"{PAGE}"`); nested fields are not supported. The first word must be a Word field name, `=` for a formula, or an existing bookmark name; REF, PAGEREF, and NOTEREF need an existing bookmark. The displayed result is computed where DocuPatch knows it (REF shows the bookmarked text; AUTHOR, TITLE, and SUBJECT show the document properties; SEQ numbers as in `add_seq`; DATE, TIME, CREATEDATE, and SAVEDATE show the current date or time, or for CREATEDATE the document's creation date, formatted with the field's `\@` picture such as `"MMMM d, yyyy"` → "November 9, 2026"); other fields show a placeholder until Word updates fields. Without `\@`, date fields use Word's defaults: DATE "11/9/2026", TIME "3:12 PM", CREATEDATE and SAVEDATE "11/9/2026 3:12:00 PM". So previews, converters, and `explore` show the same date Word would. The result is today's date when DocuPatch writes the file; Word updates it when it recalculates fields. Picture codes: M–MMMM month, d–dddd day, yy/yyyy year, h/hh or H/HH hour, mm minute, ss second, AM/PM, and 'quoted' literal text.

DDE, DDEAUTO, INCLUDE, INCLUDETEXT, INCLUDEPICTURE, LINK, IMPORT, and DATABASE fields are rejected, as are instructions that reference file paths, network paths, or URLs. HYPERLINK fields may target only http, https, mailto, or a bookmark (`\l`). Use `add_hyperlink` for ordinary links and `add_toc`/`add_seq` for tables of contents and numbering. To refresh fields already in the document, use `update_fields`.
""",

        ["update_fields"] = """
### Command: update_fields
Refresh the displayed results of the fields already in the document that DocuPatch can compute exactly, so previews, converters, PDF exports, and `explore` show current values without opening the file in Word and pressing F9.

```json
{"update_fields": "all"}
{"update_fields": "PARA_ID"}
```

`all` covers the body, headers, footers, footnotes, endnotes, and comments; a paragraph (or row) ID covers the fields that start inside it. The field codes and the formatting of each result stay as they are; only the result text changes.

Refreshed fields:
- DATE and TIME: now. CREATEDATE: the document's creation date. PRINTDATE: its last print date. SAVEDATE: this save, the same time the saved file records as its last-modified date. All use the field's `\@` picture or Word's default format (see `add_field`).
- REVNUM: the revision number this save gives the file.
- TITLE, SUBJECT, AUTHOR, KEYWORDS, COMMENTS, and DOCPROPERTY of those or Category: the document properties (set them with `set_metadata` earlier in the same batch). `\* Upper`, `Lower`, `Caps`, and `FirstCap` are applied.
- REF (and a bare bookmark name): the bookmarked text, when the bookmark lies within one paragraph.
- SEQ: renumbered as in `add_seq`.

Left for Word, and named in the result: TOC, PAGE, NUMPAGES, SECTIONPAGES, PAGEREF, STYLEREF, INDEX, and TOA, whose results depend on where pages break. Word refreshes them when it updates fields (F9, or References > Update Table for a table of contents). Also reported, unchanged: fields DocuPatch does not compute (IF, formulas, MERGEFIELD, FILENAME, ...), fields with a switch it does not reproduce, fields containing other fields, a PRINTDATE in a never-printed document, and results that span paragraphs or hold more than plain text. Hyperlinks and form fields are never touched.

Word itself refreshes DATE, TIME, and SAVEDATE when it opens a document; the other fields keep their stored result in Word until fields are updated. The stored result is also what every tool that reads the file without Word shows. Run `update_fields` last in a batch so the results reflect the batch's other changes.
""",

        ["match_style"] = """
### Command: match_style
Copy the style from one paragraph to another (like Format Painter).

Usage:
```json
{"match_style": "TARGET_PARA_ID", "from": "SOURCE_PARA_ID"}
```

Copies the paragraph style from the source paragraph to the target paragraph.
"""
    };
}
