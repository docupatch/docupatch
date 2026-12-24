# DocuPatch v2 Spec

**NOTE**
This spec document is for MCP tool development. MCP users will NOT have access to this information!

## AI Agent Development Rules

**MANDATORY. No exceptions.**

| Rule | Description |
|------|-------------|
| **No Silent Failures** | Every error logged with full context before throwing. Never swallow exceptions. Never return null/empty on error. |
| **No Fallbacks** | If it fails, it fails. No "try this, if fails try that". Return clear error codes, not degraded results. |
| **No Guessing** | Ambiguous input = reject with clear error. Require explicit parameters. No inferring intent. |
| **No Backwards Compatibility** | Clean APIs over compatibility. Remove dead code immediately. One way to do things. |
| **No Redundancy** | No duplicate functionality. No convenience wrappers. No speculative features. |
| **Fail Fast & Loud** | Validation at every stage. Unknown keys = error, not ignored. Atomic operations only. |
| **Use Logs for Debugging** | `ILogger<T>` only. Levels: Error/Warning/Info/Debug/Trace. Include context: IDs, paths, timing. |

---

## Core Philosophy

### Follow the Word Way

> When in doubt, don't invent. Preserve what Word put there.

| Don't Invent | Use Word's Native |
|--------------|-------------------|
| `dp:id` internal IDs | `w14:paraId` (repair explicitly when missing) |
| List grouping logic | `numId` references |
| XPath tracking | Direct `w14:paraId` lookup |
| Skeleton documents | Pristine document IS the reference |

### Surgical Editing

Edits target explicit elements and protect unrelated content. Some commands also
update supporting package parts, relationships, or shared definitions; changing a
shared style or numbering definition can affect every element that uses it.

### Standard document output

DocuPatch edits the DOCX package and maintains document IDs without requiring a
Word add-in. This is not a promise of undetectable editing or byte-identical output:
XML serialization, ZIP packaging, IDs, relationships, and explicitly edited
properties can change. Validation checks preservation and package integrity, not
forensic indistinguishability or complete OOXML schema conformance.

### Token Efficiency

- Minimal by default (outline view, not full dump)
- Progressive drill-down
- Actionable errors with suggestions

---

## Building

```
dotnet build DocuPatch.sln
```

---

## Architecture

```
DocuPatch/
├── Program.cs                 # MCP bootstrap
├── Tools/
│   ├── ExploreTool.cs         # Read document, multiple views
│   ├── EditTool.cs            # Make changes
│   ├── FillTool.cs            # Fill {{placeholders}} from JSON into a new file (used by TemplateTool; direct alias "fill")
│   ├── TemplateTool.cs        # MCP/direct "template": inspect, validate, fill, export
│   └── HelpTool.cs            # Command schemas and examples
├── Engine/
│   ├── DocumentReader.cs      # Load DOCX, navigate by w14:paraId
│   ├── DocumentWriter.cs      # Save DOCX, manage relationships
│   ├── DocumentIdRepairer.cs  # Add missing native paragraph/row IDs
│   ├── TemplateFiller.cs      # Placeholder fill: split runs, repeated rows, strict errors
│   ├── TemplateInspector.cs   # Read-only: fields, JSON Schema and example data of a template
│   ├── TemplateExporter.cs    # New folder: template.docx, schema, example, README, generate.py/.ps1
│   ├── Revisions/             # Tracked changes: merge markup, accept/reject, pre-save check, comment threads
│   ├── DocumentCache.cs       # Cache by path+mtime, auto-invalidate
│   ├── CommandExecutor.cs     # Route and apply commands
│   ├── CommandValidator.cs    # Validate keys, suggest fixes
│   ├── SafetyGuard.cs         # Fingerprint, validate, atomic scope
│   ├── IdRegistry.cs          # Centralized ID generation
│   ├── ErrorFormatter.cs      # Error formatting for MCP responses
│   ├── Namespaces.cs          # XML namespace constants
│   ├── DirectRunner.cs        # Direct tool invocation (bypasses MCP)
│   ├── IndentResolver.cs      # List indentation calculation
│   ├── ListNumberCalculator.cs # List numbering computation
│   ├── RunBuilder.cs          # Text run XML construction
│   └── WordUnits.cs           # Word measurement conversions
├── Commands/
│   ├── ICommandHandler.cs
│   ├── CommandHelpers.cs
│   ├── ParagraphCommands.cs
│   ├── HeaderFooterCommands.cs
│   ├── ImageCommands.cs
│   ├── FormattingCommands.cs
│   ├── BreakCommands.cs
│   ├── SectionCommands.cs
│   ├── AnnotationCommands.cs
│   ├── FieldCommands.cs
│   ├── DocumentCommands.cs
│   ├── List/
│   │   ├── ListCreationCommands.cs
│   │   ├── ListModificationCommands.cs
│   │   ├── ListDefinitionCommands.cs
│   │   ├── ListCleanupCommands.cs
│   │   └── ListHelpers.cs
│   ├── Style/
│   │   ├── StyleApplicationCommands.cs
│   │   ├── StyleDefinitionCommands.cs
│   │   └── StyleHelpers.cs
│   └── Table/
│       ├── TableCreationCommands.cs
│       ├── TableRowCommands.cs
│       ├── TableColumnCommands.cs
│       ├── TableCellCommands.cs
│       ├── TableMergeCommands.cs
│       ├── TablePropertyCommands.cs
│       ├── TableCaptionCommands.cs
│       ├── TableRepairCommands.cs
│       └── TableHelpers.cs
├── Views/
│   ├── OutlineView.cs         # Headings + IDs (~150 tokens)
│   ├── TargetsView.cs         # Editable elements list
│   ├── SectionView.cs         # Single section content
│   ├── StylesView.cs          # Paragraph style definitions
│   ├── LinksView.cs           # Hyperlinks with URLs and types
│   ├── ListsView.cs           # List structure and numbering
│   ├── TablesView.cs          # Table structure with cell IDs
│   ├── TableStyleParser.cs    # Table style XML parsing
│   └── FullView.cs            # Complete document
├── Parsing/
│   └── MarkdownParser.cs
├── Exceptions/
│   └── DocuPatchExceptions.cs
├── Templates/
│   ├── blank.docx             # Minimal blank document template
│   ├── floating_image.xml     # Floating image XML template
│   └── inline_image.xml       # Inline image XML template
└── Models/
    ├── Command.cs
    ├── DocumentStructure.cs
    ├── EditResult.cs
    ├── EditSession.cs
    └── Run.cs
```

### Dependencies

| Use | Don't Use |
|-----|-----------|
| `ModelContextProtocol` | `DocumentFormat.OpenXml` |
| `Microsoft.Extensions.Hosting` | `OfficeIMO` |
| `System.IO.Compression` | |
| `System.Text.Json` | |

---

## Tools

### `help(command?)`

Get schema and usage examples for a specific command. Lists all commands when called without argument.

### `explore(source, view?, target?, includeUnused?, page?)`

| View | Output |
|------|--------|
| `outline` | Headings + IDs, image markers (~150 tokens) |
| `targets` | All editable element IDs, images by paragraph |
| `section` | Content by ID with image details (requires `target`) |
| `styles` | Paragraph style definitions |
| `lists` | List definitions, indents, diagnostics |
| `tables` | Table grid structure, cell spans, merges |
| `links` | Hyperlinks with URLs, text, and types |
| `full` | Complete document |

**Options:**
- `target`: Element ID for section/lists/tables/links view, or style name for styles view
- `includeUnused`: For lists view, show unused abstractNums (default: false)
- `page`: For full view, 1-based page (MCP and direct mode). Output over 60,000 characters is split between blocks, table rows, or annotations (a page starting inside a table or annotation list opens with a `(… continued …)` line) and ends with `*Full view page k of N. Continue with page=k+1.*`; the last page says `(end of document)`. An out-of-range page is an error.
- `targets`: Several IDs for the section view.
- A parameter the view does not use is an error, not ignored: `page` outside `full` (or with `target`), `targets` outside `section` (or with `target`), `includeUnused` outside `lists`, and `target` with `outline`/`targets`.

Parameter names are the MCP schema's camelCase (`includeUnused`, `dryRun`, `preserveLayout`); the snake_case spellings `include_unused`, `dry_run`, and `preserve_layout` are accepted in MCP and direct mode. Other unknown arguments are rejected.

The full view shows every paragraph, including empty ones (`*(empty)*`, `*(whitespace only)*`), so each editable ID appears exactly once across its pages. A body paragraph that ends a section is shown in every view with its ID and `[SECTION BREAK (type)]` (the next section's start type); `targets` also lists it as `Section break paragraph:`, and header/footer IDs under a `Headers/footers:` label. Equations render as `[EQUATION: linear form]`, `w:pgNum` as `[FIELD:PAGE]`, and ruby as base text plus `[ruby:guide]`.

### `edit(source, commands, output?, template?, dryRun?, preserveLayout?, refresh?, overwrite?)`

`preserveLayout: true` rejects commands that explicitly modify page setup,
headers/footers, images, tables/list definitions, styles, or direct formatting,
including layout content placed with `add_after`/`add_before` (for example
`{"add_after":"ID","table":[...]}`). It allows text/content and metadata edits.
It does not guarantee unchanged pagination because content can reflow.

`edit`'s own `template` option (a blank document to start from) is unrelated to the
`template` tool below.

With `template` and an `output` different from `source`, the document is created only
at `output`; failed batches and dry runs leave no file. The blank template's empty
placeholder paragraph is replaced by the first added paragraph, heading, list, or table,
only within the batch that created the document and only if no command targeted or
changed it.

Results can include `warnings` (a Markdown `Warnings:` section), for example the path of a
recovery copy that could not be removed after saving. Commands can also append warnings to
their own details (such as list-indent commands reporting paragraphs whose direct indent wins).

All numeric sizes use `.` as the decimal separator regardless of machine locale; invalid
sizes are errors, never silent defaults.

**Position tokens:** `"first"`, `"last"`, `"PREV"`. They are checked against the command's
required element type like explicit IDs: right after a table, `PREV` is the table's first
row, so `{"edit":"PREV"}` fails.

### `template(action, source, data?, dataFile?, output?, overwrite?, dryRun?)`

Works with a Word template that uses `{{placeholder}}` fields. Plain text substitution: no AI
model, no new syntax, no conditionals. The template is only read. Available over MCP and in
direct mode; direct mode also accepts `{"tool":"fill"}` as an alias for action `fill`.

| `action` | Parameters | Result |
|----------|------------|--------|
| `inspect` | `source`; optional `data` | JSON `{fields, schema, example}`. Rejects `output`, `dataFile`, `overwrite`, `dryRun`. |
| `validate` | `source`, `data` or `dataFile`; optional `output` | The fill checks, run in memory; writes nothing. `output` gets fill's output checks but may exist. Rejects `overwrite`, `dryRun`. |
| `fill` | `source`, `output` (`.docx`/`.dotx`/`.docm`/`.dotm`), `data` or `dataFile`; optional `overwrite`, `dryRun` | `TemplateFillResult`; a new document unless `dryRun`. |
| `export` | `source`, `output`; optional `dryRun` | A new folder: `template.docx`, `schema.json`, `example.json`, `README.md`, `generate.py`, `generate.ps1`. Rejects data and `overwrite`. |

- A parameter the action does not use is an error, not ignored (the flags `overwrite` and
  `dryRun` count as given when `true`). An unknown action is an error.
  Exactly one of `data` and `dataFile` for `fill` and `validate`. In direct mode snake_case
  `data_file` and `dry_run` are accepted (MCP: the strict-arguments wrapper maps them).
- `fill`, `validate` and `export` are refused in read-only mode; `inspect` is not.
- **Dry run is real.** `validate` and `fill` with `dryRun` run the whole fill (placeholders,
  repeated rows, assembled package, reopen check) and skip only the final write. A failure
  lists every problem in the message and, in direct mode, in `error_info.problems`.
- **Errors.** `TEMPLATE_SYNTAX_ERROR`, `MISSING_TEMPLATE_DATA`, `INVALID_TEMPLATE_DATA` (the
  code is the most basic kind present), `NO_PLACEHOLDERS`; `INCOMPATIBLE_OUTPUT_TYPE` for an
  output that is not a Word file type or a macro-enabled template filled without macros;
  `ACCESS_DENIED` for an unreadable template or data file or an unwritable output folder;
  `INVALID_COMMAND` for a path with a NUL character. Data keys or values that are not valid
  text (unpaired surrogate escapes) are `INVALID_TEMPLATE_DATA`.
- **Ambiguity.** Without data, a dotted name used only in table rows is inferred to be a list
  and flagged `AMBIGUOUS` (field `note`, schema description); its schema is `anyOf` an array of
  items or one object. Data decides at fill time. Inference keeps to what the fill supports
  (one list per row, a list an earlier row uses stays that row's list, no list in a row whose
  nested table repeats over a list), so the example always fills the template.
- **Repeated and removed rows.** Each copy of a repeated row gets fresh IDs; bookmarks and
  comment anchors stay on the first copy; a footnote or endnote referenced from the row is
  filled with the copy's item and copied for every copy after the first. A row removed for an
  empty list removes what is wholly in it, as deleting the row does in Word: a bookmark with both
  ends in the row, a comment whose reference is in the row (with its markers and metadata), and a
  note referenced only from the row; a range that merely starts or ends in the row keeps its other
  text, its boundary moving to the row's (or, for the table's last row, the table's) edge; a cell,
  header, footer, note, comment or text box left without a paragraph gets an empty one.
- **Counts.** `occurrences` counts uses in the template and `placeholders_filled` the values
  written (once per repeated copy); the `mc:Fallback` copy of a text box is filled but not
  counted.
- **Shape hint.** `inspect` with inline `data` uses only its structure (objects stay, arrays
  become empty, every other value becomes 0 or null): arrays make a name a list, objects or
  values make it not a list. Values never reach the schema, example or result.
- **Export.** The source must have extension `.docx` and a package whose main content type is
  the Word document type (`EXPORT_SOURCE_NOT_DOCX` for `.dotx`, `.docm`, `.dotm`, renamed or
  not). `output` must not exist, even as an empty folder (`EXPORT_OUTPUT_NOT_FRESH`) and its
  parent must (`EXPORT_PARENT_MISSING`). The folder is built beside `output` and moved into
  place in one step; failure leaves nothing. `dryRun` does the same checks plus the inspection.
- **Runners.** `generate.py` (Python 3, standard library) and `generate.ps1` (PowerShell 7)
  send one `fill` request to `DocuPatch --direct`, find DocuPatch by `--docupatch`, then
  `DOCUPATCH_EXE`, then `PATH` (a `.dll` runs with `dotnet`), refuse an existing output file,
  and succeed only on `"ok": true` plus an existing output file. On failure they print the
  message, the missing field names (from `error_info.problems`) and the suggestion. Both are
  UTF-8 without a byte order mark and start with a `#!` line; on Unix they are executable.
- **Limits.** No arithmetic or formatting; no conditional sections; lists only as repeated
  table rows (one list per row, no list inside a list item and no table that repeats inside a
  repeated row); math, `w:delText`, field instructions and chart text are not filled; tracked
  changes are refused.

---

## ID System

`w14:paraId` — 8-char uppercase hex, Word 2010+

| Element | Address |
|---------|---------|
| `w:p` | `A1B2C3D4` |
| `w:tr` | `75A60E69` |
| `w:tbl` | First row's ID |
| `w:tc` | `ROW_ID[index]` |

`explore` and `edit` reject documents with missing `w14:paraId`. `edit` also rejects
documents where a `w14:paraId` is used by more than one paragraph or row
(`DUPLICATE_PARA_IDS`); `explore` still works. The explicit `repair_missing_ids` edit
command (alone in its batch) adds missing Word-native IDs and gives fresh IDs to repeated
copies: the first copy keeps its ID, in scan order body → headers/footers → comments →
footnotes → endnotes, and other IDs never change. Text-box content in `mc:Fallback` is
ignored (Word shows `mc:Choice`). Normal loading never mutates a document.

---

## Commands

### Content Creation

| Command | Example |
|---------|---------|
| Heading | `{"h1": "Title"}` ... `{"h6": "Sub"}` |
| Paragraph | `{"p": "Text"}` or `{"p": "Text", "style": "Text"}` |
| Bullet list | `{"bullet": ["A", "B"]}` or `{"bullet": ["A"], "style": "Text"}` |
| Numbered list | `{"numbered": ["1", "2"], "start": 1}` |
| Table | `{"table": [["H1","H2"],["A","B"]]}` |
| Markdown import | `{"import_markdown": "report.md", "profile": "report-profile.json"}` |

**Common options for paragraphs and lists:** `style` (paragraph style name applied to each item)

#### Markdown Import Profiles

`import_markdown` is expanded into the existing content commands before normal
fingerprinting, execution, rollback, and saving. It does not maintain a second DOCX
writing path.

```json
{
  "version": 1,
  "replace_target": "bookmark:ReportBody",
  "styles": {
    "heading.1": "ReportTitle",
    "heading.2": "Heading1",
    "paragraph": "BodyText",
    "blockquote": "Quote",
    "code_block": "CodeBlock",
    "list.bullet": "ListParagraph",
    "list.numbered": "ListParagraph",
    "table": "ReportTable"
  }
}
```

The command or profile accepts one placement: `after`, `before`, or
`replace_target`. Targets may be paragraph IDs, position tokens, or
`bookmark:Name`; `replace_target` must resolve to a paragraph. Direct command
placement overrides profile placement. Profiles reject unknown keys and mappings,
and every used style is validated against the template before editing.

Supported block syntax: headings, paragraphs, block quotes, fenced code, homogeneous
bullet/numbered lists, and pipe tables. Unsupported syntax fails explicitly. A heading's
closing `#` run is removed only after a space (`## Learning C#` keeps `C#`). Backslash
escapes work in paragraphs and table cells (`\|` for a literal pipe).
`preserveLayout` rejects `import_markdown`; use `dryRun` to preflight its expanded
primitive command sequence.

### Targeted Operations

| Command | Example |
|---------|---------|
| Edit | `{"edit": "ID", "text": "..."}` |
| Add after | `{"add_after": "ID", "text": "..."}` |
| Add before | `{"add_before": "ID", "text": "..."}` |
| Delete | `{"delete": "ID"}` |
| Move | `{"move": "ID", "after": "ID2"}` |
| Copy | `{"copy": "ID", "through": "ID3", "after": "ID2", "count": 3}` |

Sequential add or move commands sharing the same direction and target preserve
command order within one `edit` call. The cursor is direction- and operation-scoped,
so before/after and add/move sequences do not interfere with each other. Repeated
insertion at `first` also advances the cursor instead of reversing the batch. The
cursor resets on each call, so repeated `add_after` across separate calls reverses.

**Copy:** `copy` duplicates a paragraph, a table (addressed by its first row), or the
consecutive block from `copy` through `through` (same container; block content
controls around either end are included) to `after`/`before` a destination in the same
part, `count` times (1-100) or once per `replacements` entry. Each `replacements` entry
maps literal text to that copy's text, applied in order with find/replace semantics;
every search text must occur in the copy (`TEXT_NOT_FOUND`). All copies are built from the
untouched source before any is inserted. A copy that starts or ends with a table next to
another table gets an empty paragraph between them (touching tables are one table in
Word). Each copy gets new paragraph/row IDs (an
mc:Fallback copy keeps matching its mc:Choice), wp:docPr and pic:cNvPr IDs, wp14
anchor/edit IDs, content control IDs, and legacy shape IDs (`_x0000_sN`, `_x0000_iN`, and `#` references to them in o:rules). Bookmarks and
permission ranges are left out (they stay with the original, as in Word). Comments whose
reference is in the block are copied (new ID, paragraphs, and commentsExtended,
commentsIds, and commentsExtensible entries; a reply stays linked to its copied parent);
comment markers without their reference are dropped. Each note reference gets its own
copy of the footnote or endnote. A list instance (numId set on a paragraph) starts in the
block when no earlier paragraph in the part uses its definition, or when it carries a
start override and no earlier paragraph uses it; each copy then gets a clone of that
instance with every level restarted (keeping the original's overrides), unless
`continue_lists` is true or the copy meets that definition with an item of its own (its
first paragraph right after an item of the definition, or its last paragraph right before
one; then the copy joins that list, as a paste does in Word). Later paragraphs of a restarted definition keep their displayed numbers
(ListHelpers.RestoreSequences). Style numbering (a numId some paragraph style uses) and
lists begun earlier continue. A comment whose range starts before the block gets a range
start at the beginning of each copy. PREV and the insertion cursor continue from the last
block-level paragraph or table, never from a text box. SEQ fields
in the copies are renumbered through the part; other field results are left as they are.
Refused: section breaks in the block, a block starting or ending inside a field that spans
paragraphs, relationships other than images and hyperlinks (charts, diagrams, OLE objects,
controls, alt chunks), a table row other than the first, and `preserveLayout`. The source
stays protected by the collateral-damage check; only the containers the copies land in
are released.

**Formatting preservation:** Full text replacement keeps the run properties common to all original text runs (including uniform bold/italic); with mixed formatting only the shared properties carry forward. Use markdown (`**bold**`, `*italic*`) or explicit properties (`"bold": true`) to control emphasis, or `find`/`replace_with` to keep surrounding runs. To force all text bold: `{"edit": "ID", "text": "...", "bold": true}`.

**Text forms:** An edit uses at most one of `text`, `find`+`replace_with`, `replace`+`with`, or `insert`+`at` (`"start"`, `"end"`, or a character index as a number or string); incomplete or mismatched pairs are errors. `insert`, `replace_with`, and `with` support the same inline markup as `text`: plain text joins the existing run, and other content takes that run's formatting. `find` and `replace` are literal search text. Find/replace cannot span a line break, tab, non-breaking hyphen, soft hyphen, or symbol; when the search text matches explore's rendering across one of these, the error says so (replace each side separately or replace the whole text). `insert` at `"start"` in a footnote/endnote paragraph goes after the note mark. Numeric positions inside a surrogate pair (emoji) are rejected. Text containing control characters other than tab/CR/LF, or unpaired surrogates, is rejected.

**Non-text content:** Full `text` replacement is rejected for paragraphs with pictures, objects, or equations; use `find`/`replace_with` or `insert`/`at`, which keep them. `insert` at `start` or `end` places text on either side of a picture, including in a paragraph with no text. Page and column breaks before or after all the text are retained around replacement text, and a break inside the text is rejected. To remove such a break, delete the paragraph and add it again.

**Delete in table cells:** Deleting a cell's only or final paragraph is rejected; clear its text with `{"edit": "ID", "text": ""}` or use `delete_row`/`delete_table`.

**Content controls:** Editing a paragraph's text removes any content controls (`w:sdt`) inside it. Style-only or formatting-only edits preserve them. A text edit to a paragraph directly inside a control showing a placeholder ends the placeholder, as typing does in Word.

### Table Operations

| Command | Example |
|---------|---------|
| Add row | `{"add_row": "ROW_ID", "cells": [...]}` |
| Delete row | `{"delete_row": "ROW_ID"}` |
| Delete table | `{"delete_table": "ROW_ID"}` |
| Move row | `{"move_row": "ROW_ID", "after": "OTHER_ROW_ID"}` |
| Edit cell properties | `{"edit_cell": "ROW_ID[0]", "shading": "#FFFF00"}` |
| Merge horiz | `{"merge_cells": "ROW_ID", "start": 0, "count": 2}` |
| Merge vert | `{"merge_rows": "ROW_ID", "column": 0, "count": 3}` |
| Split cell | `{"split_cell": "ROW_ID[0]", "count": 2}` |
| Add column | `{"add_column": "ROW_ID", "index": 1}` |
| Delete column | `{"delete_column": "ROW_ID", "index": 0}` |
| Table props | `{"edit_table": "ROW_ID", "width": "100%", "style": "Table Grid"}` |
| Caption | `{"add_caption": "ROW_ID", "text": "Table 1", "position": "above"}` |
| Fix grid | `{"fix_table_grid": "ROW_ID"}` |
| Fix merges | `{"fix_orphaned_merges": "ROW_ID"}` |
| Redistribute | `{"redistribute_columns": "ROW_ID", "method": "equal"}` |
| Clear merge | `{"clear_cell_merge": "ROW_ID[0]"}` |

**Cell properties:** `shading`, `borders`, `valign`, `padding`, `width`, `nowrap`

**Note on cell content:** To edit paragraph content inside a table cell, use the `edit` command with the paragraph ID shown in the cell. Use `explore(view="full")` or `explore(view="tables")` to see paragraph IDs within cells.

**Table properties:** `width`, `alignment`, `borders`, `style`, `indent`, `layout`, `look`

**Widths** (`table`, `edit_table`, `edit_cell`): absolute sizes (`in`, `cm`, `mm`, `pt`, `px`, or plain twips), percentages (`"50%"`), or `"auto"`; invalid sizes are rejected.

**Wrapped rows:** Row and column commands (`add_row`, `move_row`, `edit_row`, `edit_cell`, `split_cell`, `merge_cells`, `merge_rows`, `add_column`, `delete_column`, `redistribute_columns`, `fix_table_grid`, `fix_orphaned_merges`, `clear_cell_merge`, `edit_grid_column`) reject tables whose rows are inside a content control or `customXml` (for example repeating sections).

**Structure check:** A batch that would leave a broken table (row without cells, cell not ending in a paragraph, paragraph/run directly in a table or row, missing `tblGrid`, grid/span mismatch) or duplicate IDs fails with `INVALID_STRUCTURE` and saves nothing. Problems already present in the document do not block edits.

### List Operations

| Command | Example |
|---------|---------|
| Set list | `{"set_list": "ID", "type": "bullet"}` |
| Remove list | `{"remove_list": "ID"}` |
| Edit item | `{"edit_list_item": "ID", "indent_level": 2}` |
| Edit level | `{"edit_list_level": "ID", "indent_level": 0, "list_indent": "0.5in"}` |
| Match indent | `{"match_list_indent": "ID", "match_from": "SOURCE_ID"}` |
| Continue | `{"numbered": [...], "continue_from": "ID"}` |
| Legal nums | `{"numbered": [...], "legal": true}` |
| Custom indent | `{"bullet": [...], "list_indent": "0.25in", "list_hanging": "0.25in"}` |
| Normalize | `{"normalize_list_hierarchy": 5, "base_indent": "0.5in", "increment": "0.5in"}` |
| Reassign | `{"reassign_list": "ID", "to_abstract_num": 5}` |
| Consolidate | `{"consolidate_lists": 1, "from_abstract_nums": [4, 6, 14]}` |
| Create def | `{"create_abstract_num": "bullet"}` or `{"create_abstract_num": "numbered"}` |
| Renumber | `{"renumber_abstract_nums": true}` |
| Delete def | `{"delete_abstract_num": 5}` |
| Prune unused | `{"prune_unused_lists": true}` |

**List options:** `indent_level` (0-8), `start`, `number_format`, `bullet_preset`, `bullet_char`, `level_formats`, `list_indent`, `list_hanging`

**Indent precedence:** direct paragraph indent > list level > paragraph style > document defaults. When the numbering comes from the paragraph style rather than the paragraph's own numPr, the style carrying the numPr and the styles derived from it outrank the level (the level still outranks that style's base styles), as measured in Word 16: a numbered Heading 1 with its own `ind` renders at the style's indent. Indent-changing list commands warn about paragraphs whose direct indent wins.

**Number formats:** `decimal`, `lowerLetter`, `upperLetter`, `lowerRoman`, `upperRoman`

### Section/Header/Footer

| Command | Example |
|---------|---------|
| Set header | `{"set_header": "default", "content": "..."}` |
| Set footer | `{"set_footer": "first", "content": [...]}` |
| Remove header | `{"remove_header": "even"}` |
| Section break | `{"add_section_break": "ID", "type": "nextPage"}` |
| Page break | `{"add_page_break": "ID"}` |
| Edit section | `{"edit_section": "document", "orientation": "landscape"}` |

**Header/footer types:** `default`, `first`, `even`

**Section break types:** `nextPage`, `continuous`, `evenPage`, `oddPage`

**Section properties:** `orientation`, `margins`, `columns`, `width`, `height`, `page_numbers`, `line_numbers`, `page_borders`

Sections without their own header/footer inherit the previous section's. `set_header`/`set_footer` give a section its own copy when its part is shared with other sections, leaving the others unchanged. `remove_header`/`remove_footer` remove the section's reference, or give it an empty part when it would otherwise inherit an earlier section's header/footer of that type.

`content` is a text value or an array of `p`, `h1`-`h6`, and `table` items; other commands in the array are rejected. To put a logo and text on one line, set the text first, find the header paragraph ID with explore, then use `add_image` with `"at": "start"`.

### Document Properties

| Command | Example |
|---------|---------|
| Metadata | `{"set_metadata": {"title": "Report", "author": "Name"}}` |
| Background | `{"set_background": "#FFFFCC"}` |
| Watermark | `{"set_watermark": "DRAFT", "diagonal": true}` |
| Remove content controls | `{"remove_content_controls": true}` |
| Placeholder control | `{"add_placeholder": "PARA_ID", "text": "Enter the client name"}` |

### Images

| Command | Example |
|---------|---------|
| Add | `{"add_image": "PARA_ID", "file": "logo.png", "width": "2in"}` |
| Add before text | `{"add_image": "PARA_ID", "file": "logo.png", "at": "start"}` |
| Replace | `{"replace_image": "PARA_ID", "url": "https://example.com/new.png", "index": 0}` |
| Delete | `{"delete_image": "PARA_ID", "index": 1}` |
| Move | `{"move_image": "PARA_ID", "at": "start"}` |
| Move to another paragraph | `{"move_image": "PARA_ID", "index": 1, "to": "OTHER_PARA_ID", "at": "end"}` |

Sources: `file` (local path only; UNC, network, and device paths are rejected), `url` (http/https on a public host; private, loopback, link-local, and metadata addresses are rejected; at most 5 redirects; 30 s timeout), or `base64`. Each source is limited to 50 MB. Floating images take `floating: true`, `position` (an offset object with `x` and `y`), and `wrap`; `position` and `wrap` are rejected on an inline image. `wrap` values: `square`, `tight`, `through`, `topAndBottom`, `behindText`/`behind`, `inFrontOfText`/`front`, `none` (case-insensitive; others rejected).

**Native size** (no `width`/`height`, or one of them for the aspect ratio) follows Word (measured in Word 16): pixels at the resolution stored in the file, from PNG `pHYs` (meters only), JPEG EXIF resolution (which wins over JFIF density), BMP pixels per meter, and TIFF resolution; GIF and WebP always use 96 DPI, as do files without a usable resolution. Word also shrinks pictures wider than the text column on insertion; DocuPatch does not. When the header cannot be read, both `width` and `height` are required. `replace_image` replaces a picture wrapped in `mc:AlternateContent` together with its VML fallback.

`replace_image`, `delete_image`, and `move_image` affect only pictures; charts, shapes, SmartArt, and text boxes are untouched. `index` (0-based) selects among several pictures in a paragraph and is required then.

`move_image` keeps the picture as it is, including crop, size, wrapping, and alt text. It needs `at`, `to` (a destination paragraph), or both; `at` defaults to `end` when only `to` is given. Moves between document parts, such as from a header to the body, are rejected, as are pictures inside a link or content control.

**Inline placement:** `add_image`, `move_image`, `add_hyperlink`, `add_field`, `add_math`, `add_seq`, `add_footnote`, and `add_endnote` take `at`: `"start"`, `"end"` (default), or a text character index as a number or string. An index inside a run splits it, and an index inside a field result is rejected. A trailing note reference or range end stays after content added at `end`. `add_footnote` and `add_endnote` also keep `position` (`start` or `end`); use one or the other. `position` on `add_image` is the floating offset, not the place in the text. `at` on any other command is an error.

### Styles

| Command | Example |
|---------|---------|
| Create | `{"create_style": "MyStyle", "based_on": "Normal"}` |
| Edit | `{"edit_style": "Heading1", "font_size": 18}` |
| Delete | `{"delete_style": "MyStyle"}` |
| Batch change | `{"change_style": "Normal", "to": "Text"}` |
| Match style | `{"match_style": "TARGET_ID", "from": "SOURCE_ID"}` |

The `change_style` command is useful for fixing documents where content was created with the wrong style. It finds all paragraphs with the source style and changes them to the target style. `change_style`, `convert`, and `normalize_style` treat unstyled paragraphs as the document's real default paragraph style (for example `Standard` in localized templates), and targets must be existing paragraph styles. Sources are resolved by ID or display name too; a `change_style` source the document does not define is accepted only while paragraphs still reference it (so stray references can be moved), otherwise it is STYLE_NOT_FOUND.

**`style` options:** every command that applies a paragraph style (`p`, `h1`-`h6`, `edit`, `add_after`/`add_before` content, `bullet`, `numbered`, `set_list`, header/footer content) resolves it by style ID or unambiguous display name and writes the style ID. An unknown style is STYLE_NOT_FOUND and a character, table or numbering style is INVALID_COMMAND, because Word ignores such a `w:pStyle` and shows the paragraph in the default style. Built-in styles DocuPatch adds on save when referenced (Caption, Footnote Text, Endnote Text) are accepted by ID. `explore(view="styles")` lists undefined style IDs that content already references under "Undefined Styles Referenced".

`clear_direct_formatting` (`"all"` or a paragraph ID, optional `style` filter) and `normalize_style` remove direct paragraph formatting but keep `pStyle`, `numPr`, `sectPr`, `pPrChange`, `framePr`, `bidi`, `divId`, `cnfStyle`, `textDirection`, and revision marks in the paragraph-mark properties.

The `match_style` command acts like the Format Painter, copying the style from a source paragraph to a target paragraph.

**Style visibility:** Controls whether a style appears in Word's style gallery and Quick Styles panel.

| Property | Values | Description |
|----------|--------|-------------|
| `semi_hidden` | `true`, `false` | Hide from style gallery (still usable by name) |
| `unhide_when_used` | `true`, `false` | Auto-show in gallery once applied to content |
| `hidden` | `true`, `false` | Fully hide style from all UI |
| `qformat` | `true`, `false` | Show in Quick Styles gallery |
| `q_format` | `true`, `false` | Backward-compatible alias for `qformat` |
| `ui_priority` | Integer | Sort order in style gallery (lower = higher) |

**Defaults for `create_style`:** New styles get `qFormat` enabled and are fully visible unless explicitly set otherwise. Use `edit_style` on built-in styles like Heading 3 to clear `semi_hidden` if Word marked them hidden by default.

```json
{"edit_style": "Heading3", "semi_hidden": false, "qformat": true}
{"create_style": "MyStyle", "based_on": "Normal", "semi_hidden": false, "qformat": true}
```

### Formatting

**Paragraph:** `alignment`, `spacing`, `indent`, `tabs`, `borders`, `shading`, `keep_with_next`, `keep_lines_together`, `page_break_before`

**Character:** `bold`, `italic`, `underline`, `strike`, `font`, `font_size`, `color`, `highlight`, `subscript`, `superscript`

**Toggles:** For `bold`, `italic`, `strike`, `double_strike`, `all_caps`, `small_caps`, `keep_with_next`, `keep_lines_together`, and `page_break_before`, `true` turns the property on even if it was explicitly off; `false` removes direct formatting and writes an explicit off when a style or the document defaults would otherwise apply it.

**Values:** In content and `edit` commands, `font_size` is 1–1638 pt, rounded to the nearest half point. `color` must be hex `RRGGBB` (optional `#`) or `auto` when adding or editing. `highlight` and `underline` names are case-insensitive and written in Word's spelling. `spacing.line_rule` is `auto`, `exact`, or `atLeast` (case-insensitive); other values are errors.

**Inline markup scope:** Inline markdown, tab markers, and field markers apply to `text`, `p`, headings, list items, table cells, captions, header/footer `content`, annotation text, and the edit values `insert`, `replace_with`, and `with`. Search text (`find`, `replace`) and hyperlink display text are literal.

**Inline markdown:** Text values support `**bold**`, `*italic*`, `~~strike~~`, `[text](url)`. Combines with preserved formatting. Emphasis needs a matching closer with no space just inside the markers; unmatched markers stay literal. A backslash before `*`, `_`, `~`, `[`, `]`, `{`, `}`, `|`, or a backtick gives the literal character (in paragraphs and table cells); all other backslashes, including doubled ones, are kept (`C:\temp`, `\\server\share`), and `\{PAGE\}` is literal text. `import_markdown` follows CommonMark instead: a backslash before any ASCII punctuation is an escape (`\$100` imports as `$100`). Link URLs may contain balanced parentheses.

**Tab markers:** Only `[TAB]`, `[TAB:left]`, `[TAB:center]`, and `[TAB:right]` (case-insensitive). Any other `[TAB:x]` is an error; text such as `[Table 3]` is literal; `\[TAB]` writes the marker text literally.

**Tab and line-break characters:** A tab character in a text value writes `w:tab`; LF, CR, or CRLF writes `w:br`.

**Note:** Explore output uses markdown tables/formatting for readability. This is display only—do not attempt to edit explore output directly.

**Underline styles:** `single`, `words`, `double`, `thick`, `dotted`, `dottedHeavy`, `dash`, `dashedHeavy`, `dashLong`, `dashLongHeavy`, `dotDash`, `dashDotHeavy`, `dotDotDash`, `dashDotDotHeavy`, `wave`, `wavyHeavy`, `wavyDouble`, `none`

**Highlight colors:** `yellow`, `green`, `cyan`, `magenta`, `blue`, `red`, `darkBlue`, `darkCyan`, `darkGreen`, `darkMagenta`, `darkRed`, `darkYellow`, `darkGray`, `lightGray`, `black`, `white`, `none`

### Hyperlinks and Bookmarks

| Command | Example |
|---------|----------|
| Add hyperlink | `{"add_hyperlink": "PARA_ID", "url": "https://example.com", "text": "Link"}` |
| Edit hyperlink | `{"edit_hyperlink": "PARA_ID", "url": "https://new-url.com"}` |
| Delete hyperlink | `{"delete_hyperlink": "PARA_ID"}` |
| Bookmark link | `{"add_hyperlink": "PARA_ID", "bookmark_name": "section1"}` |
| Add bookmark | `{"add_bookmark": "PARA_ID", "bookmark_name": "section1"}` |
| Delete bookmark | `{"delete_bookmark": "section1"}` |

**Hyperlink options:** `url` (external/mailto) OR `bookmark_name` (internal), optional `text`

**Edit hyperlink options:** `url`, `bookmark_name`, `text` (at least one required), `hyperlink_index` (for multiple links in one paragraph)

**Delete hyperlink:** Removes the hyperlink but preserves the display text as plain text. Use `hyperlink_index` if multiple links exist.

**Discovery:** Use `explore(view="links")` to see all hyperlinks with targets, types, and surrounding context.

### Fields

Fields are dynamic placeholders that Word evaluates at runtime. DocuPatch inserts the field structure; Word calculates the values when the document opens or when the user updates fields (Ctrl+F9 or right-click > Update Field).

**Important:** Page-dependent fields (PAGE, NUMPAGES, TOC page numbers) cannot be pre-calculated—Word determines pagination at render time based on fonts, printer settings, and layout.

#### Generic Field Insertion

```json
{"add_field": "PARA_ID", "field_code": "DATE \\@ \"MMMM d, yyyy\""}
{"add_field": "PARA_ID", "field_code": "AUTHOR"}
{"add_field": "PARA_ID", "field_code": "FILENAME \\p"}
```

| Option | Values | Description |
|--------|--------|-------------|
| `add_field` | Para ID | Target paragraph (required) |
| `field_code` | String | Field instruction with switches |

**Common field codes:** `PAGE`, `NUMPAGES`, `DATE`, `TIME`, `AUTHOR`, `TITLE`, `FILENAME`, `FILESIZE`, `NUMWORDS`, `CREATEDATE`, `SAVEDATE`

**Validation:** no braces (nested fields are not supported); the first word must be a Word field name, `=` (formula), or an existing bookmark name; REF/PAGEREF/NOTEREF need an existing bookmark; SEQ needs a valid identifier. **Cached result:** computed where known (REF → bookmarked text, AUTHOR/TITLE/SUBJECT → core properties, SEQ → its number), otherwise a placeholder; no `w:dirty` (Word-authored files carry real results, and one dirty field makes Word update every field on open).

**Blocked:** `DDE`, `DDEAUTO`, `INCLUDE`, `INCLUDETEXT`, `INCLUDEPICTURE`, `LINK`, `IMPORT`, and `DATABASE` fields are rejected, as are instructions that reference file paths, network paths, or URLs. `HYPERLINK` fields may target only `http`, `https`, `mailto`, or a bookmark (`\l`).

#### Table of Contents

```json
{"add_toc": "first"}
{"add_toc": "first", "toc_levels": "1-3", "toc_title": "Contents"}
{"add_toc": "PARA_ID", "toc_levels": "1-2"}
```

| Option | Values | Description |
|--------|--------|-------------|
| `add_toc` | `"first"`, `"last"`, or Para ID | Position for TOC |
| `toc_levels` | `"1-3"` (default) | Heading levels to include: `"N-M"`, 1 ≤ N ≤ M ≤ 9 (anything else is rejected) |
| `toc_title` | String | Optional heading above TOC (inline markup as in `p`; `TOCHeading` style) |

**Styles:** the title uses `TOCHeading` and the field paragraph `TOC1`; when the document lacks them, `BuiltInStyles` adds Word's definitions (TOC Heading based on Heading 1; toc N with 5pt after and (N-1) em left indent of the base font size) on save.

**Note:** The TOC is inserted as a field. Users must update the field in Word to populate it with headings and page numbers. The field instruction includes `\h` (hyperlinks), `\z` (hide in web view), and `\u` (use outline levels).

#### Sequence Fields (Auto-Numbering)

```json
{"add_seq": "PARA_ID", "seq_name": "Figure", "text": "Figure "}
{"add_seq": "PARA_ID", "seq_name": "Table", "text": "Table "}
{"add_seq": "PARA_ID", "seq_name": "Equation"}
```

| Option | Values | Description |
|--------|--------|-------------|
| `add_seq` | Para ID | Target paragraph (required) |
| `seq_name` | String | Sequence identifier (e.g., "Figure", "Table") |
| `text` | String | Optional label text before the number |

SEQ fields auto-increment. All fields with the same `seq_name` share a counter. Use for figure captions, table numbers, equation labels, etc. `seq_name` must be one word (letter first; letters, digits, underscores; ≤ 40). The cached result is what Word shows after F9: `SeqFieldNumbering.Renumber` (Engine) numbers every SEQ field of the identifier in document order (`\c`, `\r n`, `\s n`, `\* arabic/roman/alphabetic`) and rewrites later fields' cached numbers; those paragraphs are batch targets for the safety check.

#### Field Markers in Text

In headers, footers, and content strings, use `{FIELDCODE}` markers:

```json
{"set_footer": "default", "content": "Page {PAGE} of {NUMPAGES}"}
{"set_footer": "default", "content": "Company[TAB:center]Report title[TAB:right]Page {PAGE} of {NUMPAGES}"}
{"p": "Document created: {DATE}"}
```

Supported markers: `{PAGE}`, `{NUMPAGES}`, `{DATE}`, `{TIME}`

### Math (OMML)

```json
{"add_math": "PARA_ID", "omml": "<m:oMath>...</m:oMath>", "math_paragraph": true}
```

Raw OMML XML for full control. Core elements: `m:f` (fraction), `m:rad` (root), `m:sSup`/`m:sSub` (super/subscript), `m:nary` (∑∫∏), `m:m` (matrix), `m:d` (delimiters). `OmmlValidator` checks the fragment against the shared-math.xsd content models (ECMA-376 Part 1 §22.1): known `m:` elements only, required children in order, `m:t` only inside `m:r`, no `w:` content except `w:rPr` in `m:r`/`m:ctrlPr`, typed `m:val` values. Inline math takes one `m:oMath`; an `m:oMathPara` with several equations needs `math_paragraph: true`.

### Fields spanning paragraphs

A complex field may start in one paragraph and end in another (a TOC). Full text replacement of any paragraph that is part of such a field, and text inserted into its result (find/replace, `insert`, inline content at `start`/`end`), are rejected. Deleting or moving only some of its paragraphs is caught by a save-time check (`FieldStructure.CollectOrphans`, orphans already present at batch start are ignored); deleting or moving all of them in one batch is allowed.

---

## Safety

1. Fingerprint (SHA256) all non-targeted `w:p` and `w:tr` elements
2. Apply commands
3. Verify fingerprints unchanged
4. Save only if validation passes

**Collateral damage** = fail, don't save, report affected element.

**Targets:** Explicit IDs are collected before the batch runs. `PREV`, `first`, and `last` depend on earlier commands, so each command's real target (a `w:tbl` target means all of its rows), its contents, and its ancestors stop being protected just before that command runs; a `move` also unprotects the destination's ancestors (for example the row of a destination cell).

---

## Command Validation

`CommandValidator` rejects, before the document is touched: unknown keys, duplicate keys, more than one operation, any option the operation does not read, more than one position (`add_after`/`add_before`/`after`/`before`; `to`/`after`/`before` for `move`), and contradictory options (`type`+`break_type`, `url`+`bookmark_name`, `content`+`header_content`, `text`+`content`).

The per-operation allowlist is the single table `CommandValidator.OperationOptions` (shared groups: insert positions, new-paragraph formatting, new-run formatting, `edit` formatting, style definition, image source/placement). Each entry lists exactly what the handler reads. Adding an option means making the handler read it and adding its JSON key there; a check fails fast if an operation lacks an entry or names a key that `Command` does not define. A test validates every JSON example in `help()` against the table.

**Sizes:** every size option parses with `WordUnits.ParseLengthInTwips`/`ParseTwips`: `in`, `cm`, `mm`, `pt`, `px` (96 per inch), or a whole number of twips without a unit. Fractional unitless values, exponents, `NaN`/`Infinity`, and `,` decimals are rejected; results round half away from zero. Images use the same syntax (a unitless number is twips, not pixels) plus `N%`.

**preserve_layout:** the JSON check rejects layout operations and explicit formatting options (including `list_indent`, `list_hanging`, `number_format`, `bullet_char`, `level_formats`, `legal`); the executor also rejects a `delete` or `move` whose resolved target is a section-ending paragraph, a table, or a table row.

---

## Packages and Destinations

- The saved main part content type follows the output extension (`.docx` document, `.dotx` template, `.docm`/`.dotm` macro-enabled). A macro-enabled source cannot be saved as `.docx`/`.dotx` (`INCOMPATIBLE_OUTPUT_TYPE`).
- Destination checks (folder exists, path is not a folder, file not read-only) run before any work, for dry runs too.
- A document created from a template restarts at revision 1 with the current created/modified time; `dc:creator`, `cp:lastModifiedBy`, and `cp:lastPrinted` are removed and `TotalTime` is 0. `Templates/blank.docx` carries no author.
- Removing the last reference to a header/footer deletes its part, `.rels`, unreferenced media, and content-type override.
- Writing a character XML 1.0 forbids (for example U+0001 in a style name or font) is `INVALID_COMMAND` naming the character and part.

---

## Error Handling

**Atomic batches:** Stop at the first failure, save no requested edits, and report attempted changes and the error.

```
✗ [ELEMENT_NOT_FOUND] Element 'X1Y2Z3' not found
  Suggestion: Use explore to get valid IDs
```

**Exceptions:** `InvalidCommandException`, `ElementNotFoundException`, `DocumentCorruptionException`, `CollateralDamageException`, `UnsupportedDocumentException`, `RelationshipException`

| Code | Meaning |
|------|---------|
| `DUPLICATE_PARA_IDS` | Some `w14:paraId` values are used by more than one paragraph/row. Explore works; edit is refused. Run `{"repair_missing_ids":true}` alone, then explore again. |
| `INVALID_PARA_IDS` | Some `w14:paraId` values are outside 00000001–7FFFFFFF (or not 8 hex digits). Explore works; edit is refused until `{"repair_missing_ids":true}` replaces them. |
| `CHANGE_NOT_TRACKABLE` | With `trackChanges`, an edit Word cannot record as a tracked change; nothing changed. |
| `PENDING_CHANGE_CONFLICT` | With `trackChanges`, an edit that collides with a change already pending; nothing changed. |
| `TRACKING_CHECK_FAILED` | Rejecting the new changes would not restore the original, or accepting all would not give the edited text; nothing changed. |
| `DESTINATION_READ_ONLY` | The output file has the read-only attribute; nothing changed. |
| `OUTPUT_EXISTS` | `output` names an existing file other than `source` and `overwrite` is not true (edit and fill); nothing changed. |
| `FILE_LOCKED` | Another program has the document open: a sharing violation (Windows, SMB servers), a held lock, or, on macOS and Linux (dry runs too), an editor's owner file beside it or beside a link's target (Word's: `~$` replacing the first 0/1/2 characters of names of up to 6/7/8+ characters before the extension; LibreOffice's `.~lock.name#`), which is named with a note to delete it if it is left over from a crash; nothing changed. |
| `ACCESS_DENIED` | The document, template, or data file cannot be read, or the output folder cannot be written (edit, explore, template). |
| `OUTPUT_DIRECTORY_NOT_FOUND` / `INVALID_OUTPUT_PATH` | The output folder does not exist / the output path is a folder (also checked on dry runs and template creation). |
| `INCOMPATIBLE_OUTPUT_TYPE` | A macro-enabled package would be saved as `.docx`/`.dotx`. |
| `DOCUMENT_CORRUPTION` | Not a ZIP package, no main document part in the `word` folder (normally `word/document.xml`, otherwise the part `_rels/.rels` names) or no `w:body`, or malformed XML, including any DTD (the part is named). |
| `DOCUMENT_LIMIT_EXCEEDED` | An XML part is over 128 MB uncompressed, all XML parts together over 256 MB, or elements nest over 1,000 deep. Pictures are not counted. Nothing changed. |
| `UNSUPPORTED_FORMAT` | Strict Open XML; re-save as a normal Word document. |

**Results:** a failed batch reports `✗ F/N commands failed, M not run` and lists the commands not run; per-command failures render the exception's suggestion and context (requested/available IDs, style lists). `Created IDs` lists every paragraph and row created (all list items and table rows), never relationship, bookmark, image, or annotation identifiers. Over MCP, a result whose text starts with `✗` is returned with `isError: true`; the `edit` tool's `commands` schema is `{"type":"array","items":{"type":"object"}}`. Direct mode answers a complete or malformed line immediately and buffers only unfinished JSON.
| `INVALID_STRUCTURE` | The batch would leave a broken table (row without cells, cell not ending in a paragraph, paragraph/run directly in a table or row, missing `tblGrid`, grid/span mismatch) or duplicate IDs; nothing saved. Pre-existing problems don't block edits. |

**Logging:** `[STAGE] Component.Stage:` prefix, stderr only (stdout = MCP transport).

**Caching:** Absolute path, validated against mtime and content version; auto-invalidate, 500MB limit.

---

## Not Supported

- Automatic merging of concurrent edits (content-version conflicts are rejected)
- Undo/history
- Documents with missing `w14:paraId` until explicitly repaired
- Tracking changes to styles, list definitions, settings, table columns, or text boxes (refused)
- Nested tables
- Creating or editing content controls, other than `add_placeholder` and removal

### Content Controls (SDT)

Content controls (`w:sdt`) are treated as transparent containers:
- **Views:** Content inside SDTs is displayed; the wrapper is not shown
- **Insertion:** `add_after`/`add_before` targeting an element inside an SDT inserts *outside* the SDT
- **Edit text:** Removes SDTs inside the paragraph (formatting-only edits preserve them)
- **Delete/move:** A block-level SDT left empty by deleting or moving its content is removed
- **Removal:** `{"remove_content_controls": true}` unwraps all SDTs, preserving content
- **Placeholders:** `{"add_placeholder": "PARA_ID", "text": "..."}` wraps a paragraph in a block-level rich text SDT with `w:temporary` and `w:showingPlcHdr`, with the text in the `PlaceholderText` character style (added if missing). The paragraph's formatting moves to `w:sdtPr/w:rPr` for typed text. A placeholder holds only text, so paragraphs with pictures, fields, links, notes, comments, page breaks, or a section break are rejected, as is a paragraph with no text or one already directly inside an SDT. No `w:placeholder` glossary entry is created. A text edit through `edit` ends the placeholder: `PlaceholderText` is removed, `w:sdtPr/w:rPr` is applied, and a temporary SDT is unwrapped (otherwise only `w:showingPlcHdr` is removed). Rejected under `preserveLayout`.
- **Tables:** Row and column commands other than `delete_row` reject tables whose rows are wrapped in an SDT or `customXml` (for example repeating sections); edit their cell paragraphs by ID
- `w:tbl` — Table container (no paraId)
- `w:tblPr` — Table properties
- `w:tblGrid` — Column definitions
- `w:tr` — Table rows (has paraId)
- `w:tc` — Table cells (no paraId, addressed by index)

### Addressing

| Element | How to Address |
|---------|----------------|
| Table | Via first row's ID |
| Row | Directly by paraId: `75A60E69` |
| Cell | Row ID + index: `75A60E69[0]` |

### Create Table

```json
{"table": [["Header1", "Header2"], ["Cell A", "Cell B"]]}
{"add_after": "PARA_ID", "table": [["A", "B"], ["C", "D"]]}
```

Table creation is a layout operation, so `preserveLayout: true` rejects it, including when it is placed with `add_after`/`add_before`. A new table that would end a table cell or header/footer gets a trailing empty paragraph.

| Option | Values | Description |
|--------|--------|-------------|
| `table` | 2D array | Row/column data, first row is header |
| `width` | `"100%"`, `"6in"`, `"auto"` | Table width |
| `alignment` | `"left"`, `"center"`, `"right"` | Table alignment |
| `borders` | `"single"`, `"double"`, `"none"`, or another [border style](#paragraph-borders) | Border style |
| `style` | Existing style ID or display name | Word table style (e.g., `"Table Grid"`) |
| `header` | `true`, `false` | Whether the first row repeats at the top of each page (default `true`); adds no header styling |

### Row Operations

```json
{"add_row": "ROW_ID", "cells": ["A", "B", "C"]}
{"add_row_before": "ROW_ID", "cells": ["A", "B", "C"]}
{"delete_row": "ROW_ID"}
{"delete_table": "ROW_ID"}
{"move_row": "ROW_ID", "after": "OTHER_ROW_ID"}
{"move_row": "ROW_ID", "before": "OTHER_ROW_ID"}
```

| Command | Description |
|---------|-------------|
| `add_row` | Add row after specified row |
| `add_row_before` | Add row before specified row |
| `delete_row` | Delete row; deleting the first row of a vertically merged cell moves its content to the next row, which takes over the merge |
| `delete_table` | Delete entire table (target any row ID) |
| `move_row` | Move row to new position (same table only); merged rows cannot be moved, and rows cannot be moved into a merged region |

Rows added before or after the same anchor preserve command order. New cell paragraphs inherit the paragraph style of the corresponding anchor-row cell. A row added inside a vertically merged region continues the merge; values for the merged cells must be empty.

#### Row Properties

```json
{"edit_row": "ROW_ID", "height": "0.5in"}
{"edit_row": "ROW_ID", "height": "0.5in", "height_rule": "exact"}
{"edit_row": "ROW_ID", "header": true}
```

| Property | Values | Description |
|----------|--------|-------------|
| `height` | Size with unit | Row height |
| `height_rule` | `"auto"`, `"atLeast"`, `"exact"` | Height behavior (default `"atLeast"`); only applies with `height` |
| `header` | `true`, `false` | Repeat as header row on each page |
| `cant_split` | `true`, `false` | Prevent row from splitting across pages |

### Column Operations

```json
{"add_column": "ROW_ID", "index": 1, "text": "New Header"}
{"add_column": "ROW_ID", "index": -1}
{"delete_column": "ROW_ID", "index": 0}
```

| Command | Description |
|---------|-------------|
| `add_column` | Add column after index (-1 = append at end) |
| `delete_column` | Delete column at grid index |

**Note:** Column operations affect all rows and adjust grid spans accordingly. Deleting a table's only column deletes the table (like deleting its last row). `delete_column` is rejected if it would leave a row without cells; a column within a row's omitted grid columns (`gridBefore`/`gridAfter`) shrinks that gap.

### Cell Operations

`edit_cell` modifies cell properties (shading, borders, width, etc.). To edit cell *content*, use the `edit` command with the paragraph ID inside the cell.

```json
// Edit cell properties
{"edit_cell": "ROW_ID[0]", "shading": "#FFFF00"}
{"edit_cell": "ROW_ID[0]", "borders": "single"}
{"edit_cell": "ROW_ID[0]", "valign": "center"}
{"edit_cell": "ROW_ID[0]", "padding": "0.1in"}

// Edit paragraph content inside cell (use paragraph ID from explore view)
{"edit": "PARA_ID", "text": "New content"}
{"edit": "PARA_ID", "text": "*italic* and **bold**", "font": "Arial", "font_size": 12}
```

| Property | Values | Description |
|----------|--------|-------------|
| `shading` | `"#RRGGBB"` | Cell background color |
| `borders` | Style or object | Cell borders |
| `width` | Size with unit, percentage, or `"auto"` | Cell width |
| `valign` | `"top"`, `"center"`, `"bottom"` | Vertical alignment |
| `padding` | Size or object | Cell padding (margins) |
| `nowrap` | `true`, `false` | Prevent text wrapping |

**Note:** Cell content (paragraphs) use the same `edit` command as paragraphs outside tables. The paragraph ID is visible in `explore(view="full")` or `explore(view="tables")` output.

#### Cell Padding Options

```json
{"edit_cell": "ROW_ID[0]", "padding": "0.1in"}
{"edit_cell": "ROW_ID[0]", "padding": {"top": "0.1in", "bottom": "0.1in", "left": "0.05in", "right": "0.05in"}}
```

#### Cell Borders Options

```json
{"edit_cell": "ROW_ID[0]", "borders": "single"}
{"edit_cell": "ROW_ID[0]", "borders": {"top": "double", "bottom": "single", "left": "none", "right": "none"}}
{"edit_cell": "ROW_ID[0]", "borders": {"style": "single", "color": "#FF0000", "width": "2pt"}}
```

Use a [border style](#paragraph-borders) for all sides, an object mapping `top`, `left`, `bottom`, and `right` to style names, or an object with `style`, `color`, and `width` for all sides. The two object forms cannot be mixed, and other keys are rejected.

### Merge Operations

#### Horizontal Merge (within a row)

```json
{"merge_cells": "ROW_ID", "start": 0, "count": 2}
```

Merges cells starting at `start` index, spanning `count` cells. Content from all cells is preserved in the merged cell.

#### Vertical Merge (across rows)

```json
{"merge_rows": "ROW_ID", "column": 0, "count": 3}
```

Merges the cells at grid column `column` (0-based; merged and omitted grid columns count) starting at `ROW_ID` for `count` rows. Each row must have a cell at that grid column covering the same grid columns as the first row's cell. The first cell becomes `vMerge="restart"`, subsequent cells become continuation cells, and their content is moved into the top cell, like Word.

#### Split Cell

```json
{"split_cell": "ROW_ID[0]", "count": 2}
```

Splits a previously merged cell back into `count` cells. A cell that is part of a vertical merge is rejected (splitting one row would break the merge geometry); clear the merge first.

Horizontal merges (`merge_cells`) keep only the content of non-empty cells, like Word. `merge_rows` rejects a range that only partly overlaps an existing vertical merge in that column and suggests the covering range.

**Deleting content** (`delete`, `delete_row`, `delete_column`, `delete_table`) handles annotations like Word: a bookmark or comment boundary inside the deleted content whose partner survives moves to the edge (starts to the beginning of the next paragraph in the same story, ends to the end of the previous one); comment threads, footnotes, and endnotes anchored only in the deleted content are deleted. If no edge paragraph exists, the command is rejected.

### Table Properties

```json
{"edit_table": "ROW_ID", "width": "100%"}
{"edit_table": "ROW_ID", "alignment": "center"}
{"edit_table": "ROW_ID", "borders": "none"}
{"edit_table": "ROW_ID", "style": "Table Grid"}
{"edit_table": "ROW_ID", "indent": "0.5in"}
```

| Property | Values | Description |
|----------|--------|-------------|
| `width` | Percentage or size | Preferred table width; does not rewrite column or cell widths |
| `alignment` | `"left"`, `"center"`, `"right"` | Table alignment |
| `borders` | Style string | Border style for all borders |
| `style` | Existing style ID or display name | Apply Word table style; missing styles are rejected |
| `indent` | Size with unit | Left indent from margin |
| `layout` | `"auto"`, `"fixed"` | Column width calculation |

### Table Styles

Apply Word's built-in or custom table styles:

```json
{"edit_table": "ROW_ID", "style": "Table Grid"}
{"edit_table": "ROW_ID", "style": "Light Shading"}
{"edit_table": "ROW_ID", "style": "Medium Grid 3 - Accent 1"}
```

The style must already exist in `styles.xml`. DocuPatch accepts either its style ID or display name and writes the canonical style ID. The exception is Word's built-in "Table Grid" (`TableGrid`): when the document lacks it, `BuiltInStyles` adds Word's definition at save, as Word does on first use.

#### Table Look Options

Control which style elements apply:

```json
{"edit_table": "ROW_ID", "style": "Table Grid", "look": {"first_row": true, "first_column": true, "banded_rows": true}}
```

| Option | Description |
|--------|-------------|
| `first_row` | Apply header row formatting |
| `last_row` | Apply total row formatting |
| `first_column` | Apply first column formatting |
| `last_column` | Apply last column formatting |
| `banded_rows` | Apply alternating row shading |
| `banded_columns` | Apply alternating column shading |

### Table Caption

```json
{"add_caption": "ROW_ID", "text": "Table 1: Sales Data", "position": "above"}
{"add_caption": "ROW_ID", "label": "Table", "position": "below"}
```

| Option | Values | Description |
|--------|--------|-------------|
| `text` | String | Full caption text |
| `label` | `"Table"`, `"Figure"` | Auto-numbered label (SEQ field; spaces become `_` in the identifier, as Word writes `SEQ My_Table`; the cached number counts earlier same-label captions and later ones are renumbered) |
| `position` | `"above"`, `"below"` | Caption placement |
| `style` | Style name | Caption paragraph style |

### Table Repair Commands

Repair commands fix structural issues in tables. Use `explore(view="tables")` to diagnose issues first.

```json
{"fix_table_grid": "ROW_ID"}
{"fix_orphaned_merges": "ROW_ID"}
{"redistribute_columns": "ROW_ID", "method": "equal"}
{"redistribute_columns": "ROW_ID", "method": "proportional"}
{"redistribute_columns": "ROW_ID", "method": "proportional", "width": "6in"}
{"clear_cell_merge": "ROW_ID[0]"}
```

| Command | Description |
|---------|-------------|
| `fix_table_grid` | Adjusts each row's cell spans so the row (counting `gridBefore`/`gridAfter`) matches the `tblGrid` column count; rows that cannot be fixed are listed |
| `fix_orphaned_merges` | Clears `vMerge="continue"` cells with no `restart` above |
| `redistribute_columns` | Updates grid and cell widths: `equal` (default) equalizes columns; `proportional` preserves their ratios. Optional absolute `width` resizes the total and updates preferred table width. Without it, the existing grid total is retained. |
| `clear_cell_merge` | Restores the original cells like Word's Split Cells: a vertical merge is cleared in every row of the merged region, and a cell spanning N grid columns becomes N cells (widths from the grid; the first keeps the content) |

---

## List Model

### Word's List Structure

Lists in Word use the numbering system (`numbering.xml`):
- `w:numId` — Links paragraph to a numbering definition
- `w:ilvl` — Indent level (0-8)
- `w:abstractNum` — Defines the list format (bullets, numbers, etc.)

### Create Bullet List

```json
{"bullet": ["Item 1", "Item 2", "Item 3"]}
{"add_after": "PARA_ID", "bullet": ["A", "B", "C"]}
{"bullet": ["Native Word bullet"], "bullet_preset": "word_default"}
{"bullet": ["Custom bullet"], "bullet_char": "→"}
{"bullet": ["Styled item"], "style": "Text"}
```

| Option | Values | Description |
|--------|--------|-------------|
| `bullet` | String array | List items (required) |
| `indent_level` | 0-8 | Nesting level (default: 0) |
| `continue_from` | Para ID or `"PREV"` | Continue existing list's numId; new items copy that item's paragraph style unless `style` is set. Rejected with options that define a new list (`bullet_char`, `bullet_preset`, `level_formats`, `list_indent`, `list_hanging`), and `"PREV"` with nothing added earlier in the batch is an error |
| `bullet_preset` | `"word_default"` | Use Word's native Symbol-font glyph pairing; this is also the implicit default |
| `bullet_char` | String | Custom bullet character |
| `style` | Style ID or name | Existing paragraph style applied to each item (e.g., "Text", "List Bullet"); unknown styles are rejected. A style that bullets its paragraphs (List Bullet, a custom list style) supplies the list: the items join it with no numPr of their own at the style's level (default `indent_level`), so the style keeps positioning them, unless options define a new list (`level_formats`, `list_indent`, `list_hanging`, `bullet_char`, `bullet_preset`) |

**Note:** The `style` option sets the paragraph style for each individual list item. Word lists are paragraphs with numbering properties—there is no separate "list container" element. To control list indentation separately from paragraph style, use `list_indent` and `list_hanging`.

**Word list behavior.** List commands write what Word 16's Bullets, Numbering, and Increase/Decrease Indent buttons write:

- Without `style`, new items get List Paragraph (added with Word's definition if the document lacks it), as Word gives a Normal paragraph. `set_list` does the same for Normal paragraphs and keeps any other style.
- Level 0 sits 0.5in right of the indent the paragraph had before it became a list item, with a 0.25in hanging indent (0.125in on roman levels), and each level adds 0.5in. That base is the style's left indent, except that List Paragraph counts as the style it is based on (Word swaps List Paragraph in while numbering, so its 0.5in is never added). For `set_list`, a direct left indent is the base instead, and the direct indent is then removed; a paragraph that already has List Paragraph is measured from List Paragraph's own indent, so its level 0 lands at 1.0in (Word 16).
- Every new list gets its own definition, so changing one list's indents never moves another.
- `remove_list` resets List Paragraph to the default style, and switches numbering inherited from the paragraph style off with Word's `numId 0`.

### Create Numbered List

```json
{"numbered": ["First", "Second", "Third"]}
{"numbered": ["Step 1", "Step 2"], "start": 5}
{"numbered": ["Item A"], "number_format": "upperLetter"}
{"numbered": ["Styled item"], "style": "Text"}
```

| Option | Values | Description |
|--------|--------|-------------|
| `numbered` | String array | List items (required) |
| `indent_level` | 0-8 | Nesting level (default: 0) |
| `start` | Number | Starting number for the selected `indent_level` (default: 1) |
| `continue_from` | Para ID or `"PREV"` | Continue existing list's numId; new items copy that item's paragraph style unless `style` is set. Rejected with options that define a new list (`start`, `number_format`, `legal`, `level_formats`, `list_indent`, `list_hanging`) |
| `number_format` | Format string | Number format (see below) |
| `legal` | `true`, `false` | Use legal numbering (1.1, 1.2, 1.1.1) |
| `level_formats` | Array | Per-level format definitions |
| `style` | Style ID or name | Existing paragraph style applied to each item (e.g., "Text", "List Number"); unknown styles are rejected. A style that numbers its paragraphs (List Number, a custom list style) supplies the list: the items join it with no numPr of their own at the style's level (default `indent_level`), unless options define a new list (`start`, `number_format`, `legal`, `level_formats`, `list_indent`, `list_hanging`) |

**Note:** The `style` option sets the paragraph style for each individual list item, not a list container (Word lists don't have containers—each item is a paragraph with numbering properties).

New numbered lists (created by `numbered`, or by `set_list` with `type: "numbered"`) start at 1 (or `start`) regardless of other lists in the document; use `continue_from` to continue an existing list. Each independent list gets its own definition when the default one is already in use, because Word shares counters between all instances of one abstractNum. Explore numbering matches Word: counters are shared per abstractNum and honor `startOverride`, `lvlRestart`, `isLgl`, content controls, and nested tables. A level that has not been used yet counts as being at its start value once a deeper level is used, so a list whose first item is on level 1 reads `a.`, `2.`, `3.` (Word 16). A `lvlOverride` that redefines a level with its own `w:lvl` numbers it from that `w:lvl`'s start, even when the same override also has a `startOverride`.

#### Number Formats

| Format | Example | Description |
|--------|---------|-------------|
| `decimal` | 1, 2, 3 | Arabic numerals (default) |
| `lowerLetter` | a, b, c | Lowercase letters |
| `upperLetter` | A, B, C | Uppercase letters |
| `lowerRoman` | i, ii, iii | Lowercase Roman numerals |
| `upperRoman` | I, II, III | Uppercase Roman numerals |

### Continue List After Intervening Content

Use `continue_from: "PREV"` to continue numbering even after non-list content:

```json
{"numbered": ["First", "Second", "Third"]}
{"p": "Some intervening text"}
{"numbered": ["Fourth", "Fifth"], "continue_from": "PREV"}
```

This produces: 1. First, 2. Second, 3. Third, [paragraph], 4. Fourth, 5. Fifth

**Note:** `PREV` for `continue_from` intelligently tracks the last list item, not just the last element. So even if the previous command created a paragraph, `PREV` will reference the last list item.

### Multi-Level Lists

Create nested lists by specifying `indent_level`:

```json
{"numbered": ["Level 0"], "indent_level": 0}
{"numbered": ["Level 1 - nested"], "indent_level": 1, "continue_from": "PREV"}
{"numbered": ["Level 2 - deeper"], "indent_level": 2, "continue_from": "PREV"}
{"numbered": ["Back to Level 0"], "indent_level": 0, "continue_from": "PREV"}
```

Default level formats cycle through:

- **Bullets:** `• ○ ■ ● ◦ ▪ ▸ ▹ ▻`
- **Numbers:** `decimal → lowerLetter → lowerRoman` (repeating), written `1.`, `a.`, `i.` as Word's Numbering button does; roman levels are right-aligned with a 0.125in hanging indent, the others left-aligned with 0.25in

#### Legal Numbering

Use `legal: true` for outline-style numbering (1., 1.1, 1.1.1):

```json
{"numbered": ["Chapter 1"], "legal": true, "indent_level": 0}
{"numbered": ["Section 1.1"], "indent_level": 1, "continue_from": "PREV"}
{"numbered": ["Subsection 1.1.1"], "indent_level": 2, "continue_from": "PREV"}
```

#### Custom Level Formats

Define per-level formatting with `level_formats`:

```json
{
  "numbered": ["Item"],
  "level_formats": [
    {"level": 0, "format": "upperRoman", "suffix": "."},
    {"level": 1, "format": "upperLetter", "suffix": ")"},
    {"level": 2, "format": "decimal", "suffix": "."}
  ]
}
```

| Level Option | Values | Description |
|--------------|--------|-------------|
| `level` | 0-8 | Level index (required) |
| `format` | Format string | Number format for this level |
| `text` | String | Custom level text pattern (e.g., `"%1.%2"`) |
| `suffix` | String | Punctuation appended to generated number text: `"."`, `")"`, `" "`, `"none"`; cannot be combined with `text`, and cannot be applied to existing bracketed text such as `(%1)` (use `text`) |
| `follow` | `"tab"`, `"space"`, `"nothing"` | Word separator after the complete number; `tab` also creates a numbering tab stop at the text indent |
| `start` | Number | Starting number for this level |
| `font` | Font name | Font for bullet characters |
| `indent` | Size with unit | Left indent from margin: `"0.5in"`, `"720"` |
| `hanging` | Size with unit | Hanging indent for text: `"0.25in"`, `"360"` |
| `alignment` | `"left"`, `"center"`, `"right"` | Number/bullet alignment |
| `style` | Paragraph style ID | Link this level to a paragraph style; DocuPatch writes both OOXML links |

When `style` is supplied, the style must already exist. The association is structural: paragraphs using that style receive numbering without a direct paragraph-level `numPr`.

### List Indentation

Control list indentation at creation time or modify existing lists:

```json
{"bullet": ["Item 1"], "list_indent": "0.25in", "list_hanging": "0.25in"}
{"numbered": ["Step 1"], "list_indent": "0.5in", "list_hanging": "0.3in"}
```

| Option | Values | Description |
|--------|--------|-------------|
| `list_indent` | Size with unit | Left indent for all levels (base) |
| `list_hanging` | Size with unit | Hanging indent for all levels |

**Size units:** `in` (inches), `cm`, `mm`, `pt` (points), `px` (96 per inch), or a whole number of twips (see Command Validation).

For per-level customization, use `level_formats`:

```json
{
  "numbered": ["Item"],
  "level_formats": [
    {"level": 0, "indent": "0.25in", "hanging": "0.25in"},
    {"level": 1, "indent": "0.5in", "hanging": "0.25in"},
    {"level": 2, "indent": "0.75in", "hanging": "0.25in"}
  ]
}
```

### Continue Existing List

Use `continue_from` to continue a list after other content:

```json
{"bullet": ["First batch"], "indent_level": 0}
{"p": "Some intervening text"}
{"bullet": ["Continues numbering"], "continue_from": "FIRST_ITEM_ID"}
```

### Convert Paragraph to List

```json
{"set_list": "PARA_ID", "type": "bullet"}
{"set_list": "PARA_ID", "type": "numbered", "indent_level": 1}
{"set_list": "PARA_ID", "type": "numbered", "number_format": "upperRoman"}
{"set_list": "PARA_ID", "type": "bullet", "bullet_preset": "word_default"}
{"set_list": "PARA_ID", "type": "bullet", "bullet_char": "★"}
{"set_list": "PARA_ID", "type": "bullet", "style": "List Bullet"}
```

| Option | Values | Description |
|--------|--------|-------------|
| `set_list` | Para ID | Target paragraph (required) |
| `type` | `"bullet"`, `"numbered"` | List type (default: bullet) |
| `indent_level` | 0-8 | Nesting level |
| `start` | Number | Starting number (numbered only) |
| `number_format` | Format string | Number format (numbered only) |
| `bullet_preset` | `"word_default"` | Use Word's native Symbol-font glyph pairing |
| `bullet_char` | String | Custom bullet character |
| `style` | Style ID or name | Existing paragraph style to apply; unknown styles are rejected |

Like Word's Bullets and Numbering buttons, `set_list` on the paragraph immediately after or immediately before a directly numbered list of the same kind (bullet or numbered) joins that list, so `set_list` on consecutive paragraphs numbers them 1, 2, 3. A list of the other kind is never joined (measured in Word 16 for all four before/after × bullet/numbered cases). Otherwise, or when `start`, `number_format` or `bullet_char` is given, it starts a new list at 1 (or `start`). A `style` whose own list is of the requested kind (List Bullet, List Number, a custom list style) comes first: the paragraph joins that style's list, with no numPr of its own at the style's level (the default `indent_level`), so the style's indent keeps positioning it.

Like Word, `set_list` changes a Normal paragraph to List Paragraph (other styles are kept unless `style` is set), places a new list 0.5in right of the paragraph's direct indent or else its style's indent (a paragraph already in List Paragraph: its 0.5in, so level 0 at 1.0in), and removes the paragraph's direct left, hanging, and first-line indent so the list level positions it. Only the base moves; each level keeps Word's own hanging indent.

### Edit List Item

Modify properties of an existing list item:

```json
{"edit_list_item": "PARA_ID", "indent_level": 2}
{"edit_list_item": "PARA_ID", "restart_numbering": true, "start": 1}
```

| Option | Values | Description |
|--------|--------|-------------|
| `edit_list_item` | Para ID | Target list item (required) |
| `indent_level` | 0-8 | Change nesting level |
| `restart_numbering` | `true` | Restart numbering at `start` |

Restarting creates a new numbering instance with a `startOverride` and gives only the target a direct numPr to it, as Word's Restart Numbering does. For a paragraph whose numbering is inherited from its style, later style-linked paragraphs keep their style numbering and continue from the restarted number, because the instances share the definition's counters (measured in Word 16: restarting the second of three numbered Heading 1s gives 1, 1, 2).

Changing `indent_level` sets the item's level, as Tab/Increase Indent does on an item that is not the first of its list; the item's direct left, hanging, and first-line indent is cleared so its new level positions it. On a list's first item Word's Increase Indent moves the whole list instead (every level by 0.25in); use `edit_list_level` with `list_indent` for that.

### Edit List Level

Modify the formatting of a specific level in an existing list definition:

```json
{"edit_list_level": "PARA_ID", "indent_level": 0, "list_indent": "0.25in", "list_hanging": "0.25in"}
{"edit_list_level": "PARA_ID", "indent_level": 1, "list_indent": "0.5in"}
{"edit_list_level": "PARA_ID", "indent_level": 0, "number_format": "upperRoman"}
{"edit_list_level": "PARA_ID", "indent_level": 0, "bullet_char": "→"}
{"edit_list_level": "PARA_ID", "indent_level": 1, "level_style": "Heading2"}
{"edit_list_level": "PARA_ID", "level_formats": [{"level": 0, "text": "%1.", "style": "Heading1"}, {"level": 1, "text": "%1.%2.", "style": "Heading2"}]}
```

| Option | Values | Description |
|--------|--------|-------------|
| `edit_list_level` | Para ID | Any paragraph in the target list (required) |
| `indent_level` | 0-8 | Which level to modify (default: 0) |
| `list_indent` | Size with unit | New left indent for the level |
| `list_hanging` | Size with unit | New hanging indent for the level |
| `number_format` | Format string | Change number format |
| `bullet_char` | String | Change bullet character |
| `start` | Number | Change starting number |
| `level_style` | Style ID or `false` | Associate the selected level with a paragraph style, or unlink it |
| `level_formats` | Array | Edit multiple levels, including format, text, suffix, follow, alignment, indent, font, and style |

**Note:** For heading styles that use Word's numbering system (e.g., Heading1, Heading2), this command detects the style-linked numbering and edits the underlying abstractNum.

`number_format` on a bullet level makes it a numbered level (text `%n.`, bullet font removed) and `bullet_char` on a numbered level makes it a bullet level (with DocuPatch's bullet font for that level); the two cannot be combined. The same applies in `edit_abstract_num`, `edit_lists_where`, and to `level_formats` `format`. `start` also updates the `startOverride` of the item's own list instance (lists created with `start` have one), since it outranks the definition's start; other instances that override the level keep their start and are named in the result.

Changing a level's left indent (here, in `edit_abstract_num`, and in `edit_lists_where`) also moves every deeper level the command does not set by the same amount, as Word's Increase/Decrease Indent shifts a whole list, so nested items stay right of their parents. To place several levels exactly, set them together in one `level_formats` command.

### Edit Abstract Numbering Definition (Direct)

Modify a list definition by abstractNumId directly (useful when you know the ID from `explore(view="lists")`):

```json
{"edit_abstract_num": 5, "indent_level": 0, "list_indent": "0.5in"}
{"edit_abstract_num": 12, "indent_level": 1, "list_indent": "1.0in", "list_hanging": "0.25in"}
{"edit_abstract_num": 5, "indent_level": 0, "level_style": "Heading1"}
{"edit_abstract_num": 5, "level_formats": [{"level": 0, "text": "%1.", "style": "Heading1"}, {"level": 1, "text": "%1.%2.", "style": "Heading2"}]}
```

| Option | Values | Description |
|--------|--------|-------------|
| `edit_abstract_num` | Integer | The abstractNumId to modify (required) |
| `indent_level` | 0-8 | Which level to modify (default: 0) |
| `list_indent` | Size with unit | New left indent for the level |
| `list_hanging` | Size with unit | New hanging indent for the level |
| `number_format` | Format string | Change number format |
| `bullet_char` | String | Change bullet character |
| `start` | Number | Change starting number |
| `level_style` | Style ID or `false` | Associate or unlink the selected level's paragraph style |
| `level_formats` | Array | Edit multiple levels and their paragraph-style associations |

### Bulk Edit Lists by Filter

Edit multiple lists at once based on filter criteria, or reassign paragraphs to a different list:

```json
{"edit_lists_where": {"style": "Text1"}, "set_indent": "0.5in"}
{"edit_lists_where": {"current_indent": "0.75in"}, "set_indent": "1.0in"}
{"edit_lists_where": {"abstract_num_id": 5}, "set_indent": "0.5in"}
{"edit_lists_where": {"type": "bullet", "style": "ListParagraph"}, "set_indent": "0.375in"}
{"edit_lists_where": {"style": "Text1"}, "reassign_to": 5}
{"edit_lists_where": {"abstract_num_id": 12}, "reassign_to": 1}
```

| Filter Option | Values | Description |
|---------------|--------|-------------|
| `style` | String | Match paragraphs using this style (ID or display name) |
| `current_indent` | Size with unit | Match lists whose edited level has this indent (`in`, `cm`, `mm`, `pt`, or raw twips; `.` decimal separator regardless of locale; invalid values are `INVALID_COMMAND`) |
| `type` | "bullet" or "numbered" | Match lists whose edited level is a bullet or numbered level |
| `abstract_num_id` | Integer | Match lists using this abstractNumId |
| `level` | 0-8 | The level to edit (default 0); not allowed with `reassign_to` |

Unknown filter keys and invalid `type` values are rejected.

| Action | Values | Description |
|--------|--------|-------------|
| `set_indent` | Size with unit | New left indent for the edited level (level 0 by default) |
| `list_hanging` | Size with unit | New hanging indent for the edited level |
| `number_format` / `bullet_char` | Format / string | New format or bullet for the edited level (switching kind rewrites the level text and font) |
| `reassign_to` | Integer | Reassign all matching paragraphs to this abstractNumId |

**Behavior for set_indent:** Updates the abstractNum definition for each matching list: the edited level gets the new indent and every deeper level moves by the same amount, as Word's Increase/Decrease Indent moves a whole list (the levels are never flattened to one indent). All paragraphs using that abstractNum will be affected. Paragraphs whose direct indent wins are reported as a warning.

**Behavior for reassign_to:** Finds all paragraphs matching the filter and moves them onto the target abstractNum; each matched list keeps its own sequence. Useful for consolidating paragraphs before deleting unused list definitions.

`preview: true` reports what would change and never changes the document.

### List Cleanup Commands

Commands for fixing and consolidating messy list definitions.

#### Normalize List Hierarchy

Fix broken indent progressions (flat, jumping, inconsistent) to proper increments:

```json
{"normalize_list_hierarchy": 5, "base_indent": "0.5in", "increment": "0.5in"}
{"normalize_list_hierarchy": "PARA_ID", "base_indent": "0.25in", "increment": "0.5in"}
```

| Option | Values | Description |
|--------|--------|-------------|
| `normalize_list_hierarchy` | Int or Para ID | abstractNumId or paragraph in the list |
| `base_indent` | Size with unit | Starting indent for level 0 (default: 0.5in) |
| `increment` | Size with unit | Indent increment per level (default: 0.5in) |

**Before:** `2.00" → 2.00" → 4.50"` (flat first two levels, then jumps)
**After:** `0.5" → 1.0" → 1.5"` (consistent 0.5" increments)

Only left indents change: each level keeps its own hanging indent (Word's 0.125in on roman levels, 0.5in on style-linked heading levels); a level without one gets 0.25in (at most the increment). A numbering tab stop at a level's old text position moves with it.

The same tab-stop rule applies to every command that changes a level's left indent (`edit_list_level`, `edit_abstract_num`, `edit_lists_where`, `match_list_indent`, `fix_all_list_indents`).

#### Reassign List

Move paragraphs from one list definition to another:

```json
{"reassign_list": "PARA_ID", "to_abstract_num": 5}
{"reassign_list": "PARA_ID", "to_num_id": 12}
```

| Option | Values | Description |
|--------|--------|-------------|
| `reassign_list` | Para ID | Paragraph to reassign (required) |
| `to_abstract_num` | Integer | Target abstractNumId; joins the definition's main instance (a numId without overrides, created if needed) |
| `to_num_id` | Integer | Target numId directly |

Use this to consolidate paragraphs onto the "good" list definitions before deleting the bad ones.

#### Consolidate Lists

Merge multiple abstractNums into a single target in one command:

```json
{"consolidate_lists": 1, "from_abstract_nums": [4, 6, 14, 18, 34]}
```

| Option | Values | Description |
|--------|--------|-------------|
| `consolidate_lists` | Integer | Target abstractNumId to merge into (required) |
| `from_abstract_nums` | Integer array | Source abstractNumIds to merge from (required) |

This command:
1. Moves every list using a source abstractNum onto the target; each source list keeps its own sequence (and restarts)
2. Updates references in the body, headers, footers, notes, comments, and styles
3. Deletes the now-unused source abstractNums and their num elements
4. Skips any missing abstractNumIds (reports them in the result)

The target cannot also appear in `from_abstract_nums`.

**Example workflow:**
```json
// Before: 9 different abstractNums with similar formatting
// After: All paragraphs use abstractNum 1, others deleted
{"consolidate_lists": 1, "from_abstract_nums": [4, 6, 14, 18, 34, 35, 47, 54, 63]}
```

This is more efficient than calling `reassign_list` for each paragraph followed by `delete_abstract_num` for each source.

#### Create Abstract Num

Create a new list definition without attaching it to any paragraph:

```json
{"create_abstract_num": "bullet"}
{"create_abstract_num": "bullet", "bullet_preset": "word_default", "level_formats": [{"level": 0, "style": "ExampleBullet"}]}
{"create_abstract_num": "numbered"}
{"create_abstract_num": "numbered", "number_format": "upperRoman"}
{"create_abstract_num": "bullet", "list_indent": "0.25in", "list_hanging": "0.25in"}
{"create_abstract_num": "numbered", "legal": true, "level_formats": [{"level": 0, "text": "%1.", "follow": "tab", "style": "Heading1"}, {"level": 1, "text": "%1.%2.", "follow": "tab", "style": "Heading2"}]}
```

| Option | Values | Description |
|--------|--------|-------------|
| `create_abstract_num` | `"bullet"` or `"numbered"` | List type (required) |
| `number_format` | Format string | Number format for numbered lists |
| `bullet_preset` | `"word_default"` | Explicitly select Word's native bullet glyph/font pairing |
| `bullet_char` | String | Custom bullet character |
| `list_indent` | Size with unit | Base indent for level 0 |
| `list_hanging` | Size with unit | Hanging indent |
| `level_formats` | Array | Per-level definitions, including optional paragraph-style IDs |

Returns the new `abstractNumId` in the result. When level styles are supplied, DocuPatch also creates the numId and synchronizes `numbering.xml` level `pStyle` entries with each style's `numPr` in `styles.xml`.

`bullet_preset: "word_default"` is the semantic spelling for Word's standard bullet glyph/font pattern. It is equivalent to leaving `bullet_char` and per-level `text`/`font` unspecified. Use `bullet_char` or level `text`/`font` only when intentionally creating a non-default glyph.

Style-linked levels use Word-like geometry when indentation is omitted: level 0 defaults to `indent: "0.50in"` and `hanging: "0.50in"`, level 1 defaults to `indent: "1.00in"` and `hanging: "0.50in"`, and later levels continue in 0.50in steps. This places the level-0 number at the body margin and reserves enough room for composite numbers. Style-linked levels also default to `follow: "tab"`, with a numbering tab stop at the text indent. Explicit per-level `indent`/`hanging`/`follow` or command-wide `list_indent`/`list_hanging` values take precedence. Levels without a style link retain the standard nested-list defaults.

#### Delete Abstract Num

Delete a specific list definition:

```json
{"delete_abstract_num": 5}
```

**Fails if any paragraphs still use this definition.** Use `reassign_list` first to move them.

#### Prune Unused Lists

Delete all unused list definitions and list instances in one command:

```json
{"prune_unused_lists": true}
{"prune_unused_lists": true, "preview": true}
```

| Option | Values | Description |
|--------|--------|-------------|
| `prune_unused_lists` | true | Enable the cleanup |
| `preview` | true | List the abstractNum and num IDs that would be removed; the document is never changed |

References in every part (body, headers, footers, notes, comments), tracked previous properties, and styles count as uses.

#### Fix List Indents

```json
{"fix_all_list_indents": true, "preview": true}
{"match_list_indent": "PARA_ID"}
```

`fix_all_list_indents`, and `match_list_indent` without `match_from`, set level N's left indent to where Word's Bullets/Numbering buttons put it: the paragraph style's left indent + 0.5in × (N + 1), with List Paragraph counting as the style it is based on (so List Paragraph items land at 0.5in, 1.0in, ...). Word also lists a paragraph that already had List Paragraph from List Paragraph's own 0.5in (level 0 at 1.0in), and the XML cannot tell the two apart, so a List Paragraph level at either position is accepted and left unchanged; a fix always moves to the first. `explore(view="lists")` reports a level as a potential issue by the same rule, for directly numbered paragraphs only (style-supplied numbering follows its style's design). Deeper levels no paragraph uses move with the fixed level above them. `fix_all_list_indents` considers every paragraph on a level and leaves a level unchanged, reporting it, when its paragraphs' styles need different indents. Both warn about paragraphs whose direct indent wins.

**Cleanup workflow:**
1. `explore(view="lists")` → see the mess
2. `normalize_list_hierarchy` → fix the ones worth keeping
3. `consolidate_lists` → merge many abstractNums into one (bulk reassign + delete)
4. `prune_unused_lists` → delete any remaining empty definitions
5. `renumber_abstract_nums` → resequence IDs to 0, 1, 2, ...

**Alternative for single paragraphs:**
- `reassign_list` → move individual paragraphs between list definitions
- `delete_abstract_num` → delete individual abstractNums (must be empty)

### Remove List Formatting

```json
{"remove_list": "PARA_ID"}
```

Converts the list item back to a normal paragraph. As when bullets are switched off in Word, a List Paragraph item returns to the default (Normal) style; other styles are kept. When the paragraph style supplies numbering (numbered headings, List Number), the paragraph gets `<w:numPr><w:ilvl w:val="0"/><w:numId w:val="0"/></w:numPr>`, exactly what Word 16 writes when Numbering is toggled off on a style-numbered Heading 1 or Heading 2, so it stays unnumbered while the style keeps numbering other paragraphs.

---

## Section Model

### Word's Section Structure

Documents contain one or more **sections**, each with its own properties and headers/footers.

| Location | What It Defines |
|----------|-----------------|
| `w:p/w:pPr/w:sectPr` | Section break — ends a section at that paragraph |
| `w:body/w:sectPr` | Final section properties (always present) |

### Section Properties

Each section's `sectPr` contains:

- **Page setup:** orientation, margins, columns
- **Header/footer refs:** `headerReference` and `footerReference` with types

### Header/Footer Types

| Type | Description |
|------|-------------|
| `default` | All pages (unless overridden) |
| `first` | First page only (requires `titlePg` in sectPr) |
| `even` | Even-numbered pages (requires `evenAndOddHeaders` in settings) |

### Header/Footer Parts

- Root element: `w:hdr` for headers, `w:ftr` for footers (NOT `w:body`)
- Same content model as body (paragraphs, tables, etc.)
- Referenced by `rId` in section's `sectPr`

### Display Names

Views show friendly names: `Header (default)`, `Footer (first page)`, etc.

### Header/Footer Commands

```json
{"set_header": "default", "content": "Header text"}
{"set_header": "first", "section": 1, "content": "Title page header"}
{"set_footer": "default", "content": "Page {PAGE} of {NUMPAGES}"}
{"remove_header": "even", "section": 2}
```

The `section` parameter (1-based index) targets a specific section. Omit for final section.

A section without its own header/footer of a type inherits the previous section's (Word's "Link to Previous"). `set_header`/`set_footer` on a section whose part is shared with other sections gives that section its own copy; the other sections are unchanged. `remove_header`/`remove_footer` give the section an empty part when it would otherwise inherit an earlier section's header/footer of that type; otherwise the reference is removed. Explore shows inherited parts as `Header (default) — inherited from section N`; editing such a part's paragraphs changes every section that uses it.

### Section Property Commands

Edit page setup properties for a section:

```json
{"edit_section": "document", "orientation": "landscape"}
{"edit_section": "document", "margins": {"top": "1in", "bottom": "1in", "left": "0.75in", "right": "0.75in"}}
{"edit_section": "document", "margins": {"header": "0.25in", "footer": "0.25in"}}
{"edit_section": "document", "columns": 2}
{"edit_section": "PARA_ID", "width": "8.5in", "height": "11in"}
{"edit_section": "document", "page_numbers": {"start": 1, "format": "decimal"}}
{"edit_section": "document", "line_numbers": {"count_by": 1, "restart": "newPage"}}
{"edit_section": "document", "page_borders": {"style": "single", "color": "#000000"}}
```

| Property | Values | Description |
|----------|--------|-------------|
| `orientation` | `"portrait"`, `"landscape"` | Page orientation |
| `margins` | Object with any of `top`, `bottom`, `left`, `right`, `header`, `footer`, `gutter` | Page margins; `header` and `footer` are the distance from the page edge (top and bottom may be negative; other keys are rejected) |
| `columns` | 1-10 | Number of text columns |
| `width`, `height` | Size with unit | Page dimensions |
| `page_numbers` | Object (see below) | Page numbering format |
| `line_numbers` | Object or `false` | Line numbering |
| `page_borders` | Object or `false` | Page border styling |

**Size units:** `in` (inches), `cm`, `mm`, `pt` (points), `px` (96 per inch), or a whole number of twips, with `.` as the decimal separator regardless of locale. Invalid sizes, page-number formats, and line-number `restart` values are rejected.

**Target:** Use `"document"` for final section, or a paragraph ID that contains a section break.

Unknown keys inside `margins`, `page_numbers`, `line_numbers`, and `page_borders` are rejected rather than ignored, including on `dryRun`.

#### Page Numbering Options

```json
{"start": 1, "format": "decimal"}
```

| Option | Values | Description |
|--------|--------|-------------|
| `start` | Number | Starting page number |
| `format` | `"decimal"`, `"upperRoman"`, `"lowerRoman"`, `"upperLetter"`, `"lowerLetter"` | Number format |

Set to `false` to remove: `{"edit_section": "document", "page_numbers": false}`

#### Line Numbering Options

```json
{"count_by": 1, "start": 1, "restart": "newPage", "distance": "0.25in"}
```

| Option | Values | Description |
|--------|--------|-------------|
| `count_by` | Number | Show every Nth line number (1 = all) |
| `start` | Number | Starting line number |
| `restart` | `"continuous"`, `"newPage"`, `"newSection"` | When to restart counting |
| `distance` | Size with unit | Distance from text margin |

Set to `false` to disable: `{"edit_section": "document", "line_numbers": false}`

#### Page Border Options

```json
{"style": "single", "color": "#000000", "width": "4pt", "offset": "24pt"}
```

| Option | Values | Description |
|--------|--------|-------------|
| `style` | `"single"`, `"double"`, `"dashed"`, `"dotted"`, `"thick"`, `"none"`, or another Word line style such as `"dotDash"` or `"triple"` (any case; art borders are not supported) | Border style |
| `color` | `"#RRGGBB"`, `"RRGGBB"`, or `"auto"` | Border color |
| `width` | Size with unit | Border width |
| `offset` | Size with unit | Distance from page edge or text |
| `sides` | Object with `top`, `bottom`, `left`, `right` | Per-side settings |

Set to `false` to remove: `{"edit_section": "document", "page_borders": false}`

### Section Break Commands

```json
{"add_section_break": "PARA_ID", "type": "nextPage"}
{"add_section_break": "PARA_ID", "type": "continuous"}
{"add_section_break": "PARA_ID", "type": "evenPage"}
{"add_section_break": "PARA_ID", "type": "oddPage"}
```

| Type | Description |
|------|-------------|
| `nextPage` | New section starts on next page (default) |
| `continuous` | New section starts immediately, same page |
| `evenPage` | New section starts on next even-numbered page |
| `oddPage` | New section starts on next odd-numbered page |

`type` controls how the section after the break starts. The section ending at the target paragraph keeps the original section's start type and headers/footers. If the paragraph already ends a section, `type` changes how the next section starts. The target must be a body-level paragraph (it may be inside a block-level content control); section breaks inside content controls or custom XML count as section breaks, while section properties in table cells or text boxes are ignored, as in Word.

### Page Break Commands

```json
{"add_page_break": "PARA_ID"}
{"add_page_break": "PARA_ID", "position": "before"}
```

`position` is `end` (default) or `before`; other values are errors.

### Comments, Footnotes, and Endnotes

```json
{"add_comment":"PARA_ID","text":"Review [source](https://example.com)","author":"Reviewer"}
{"add_footnote":"PARA_ID","text":"Supporting evidence","position":"end"}
{"add_endnote":"PARA_ID","text":"Further reading","position":"start"}
{"reply_comment":3,"text":"Agreed","author":"Editor"}
{"resolve_comment":3}
{"resolve_comment":3,"resolved":false}
{"delete_comment":"PARA_ID","annotation_id":3}
{"delete_footnote":"PARA_ID","annotation_id":2}
{"delete_endnote":"PARA_ID","annotation_id":1}
```

The `full` and `targets` views expose annotation IDs, reference paragraph IDs, and editable
content paragraph IDs. Edit annotation text using its paragraph ID. Deletion requires
`annotation_id` when the target paragraph has more than one annotation of that kind;
it is optional for a single annotation. An ID absent from the target paragraph is an error.
Text supports Markdown emphasis and links, tabs, and Word field markers. Footnote and
endnote references require a body paragraph outside any text box; `position` is `start` or `end` (default).
Annotation creation preserves the body `PREV` cursor. Unrelated annotation paragraphs
are protected by the same fingerprint checks as body content. `add_comment` cannot target
paragraphs inside comments, and comment ranges never attach inside text boxes.

`reply_comment` and `resolve_comment` take the comment's annotation ID. A reply to a reply joins the same
thread; `"resolved": false` reopens one. Both write entries to `commentsExtended.xml`, creating the part if
needed. Comments are never tracked changes, so they work the same with `trackChanges`.

`delete_comment` deletes the whole thread like Word: replies are found through
`commentsExtended.xml` (`w15:commentEx` `paraIdParent` = the parent's last paragraph `paraId`), and
their range markers and references are removed too. Stale entries in `commentsExtended.xml`,
`commentsIds.xml` (`w16cid:commentId`), and `commentsExtensible.xml` (`w16cex:commentExtensible`,
matched by durable ID) are pruned. These three parts are loaded as raw XML
(`DocumentStructure.CommentMetadata`) and saved only when changed; `add_comment` writes no entries
to them (Word treats a comment without entries as an open top-level comment).

### Document Property Commands

Set document-level metadata and properties:

```json
{"set_metadata": {"title": "Q3 Report", "author": "John Smith"}}
{"set_metadata": {"subject": "Financial Summary", "keywords": "finance, quarterly"}}
{"set_background": "#FFFFCC"}
{"set_background": false}
```

| Command | Description |
|---------|-------------|
| `set_metadata` | Set document metadata (stored in docProps/core.xml) |
| `set_background` | Set document background color (also sets Word's `displayBackgroundShape` setting), or `false` to remove both |

#### Metadata Properties

The metadata object must contain at least one supported property. Unknown or duplicate
keys and values other than strings or null are rejected. Null or an empty string removes
the property; omitted properties are retained. Background colors require six hex digits,
optionally prefixed with `#`.

| Property | Description |
|----------|-------------|
| `title` | Document title |
| `author` | Document author |
| `subject` | Document subject |
| `keywords` | Keywords/tags (comma-separated) |
| `description` | Document description/comments |
| `category` | Document category |

#### Watermark Commands

```json
{"set_watermark": "DRAFT", "color": "#C0C0C0", "diagonal": true}
{"set_watermark": {"image": "logo.png"}, "opacity": 0.5}
{"remove_watermark": true}
```

| Option | Values | Description |
|--------|--------|-------------|
| `set_watermark` | String or object | Text watermark or image watermark |
| `color` | `"#RRGGBB"` | Text watermark color |
| `diagonal` | `true`, `false` | Diagonal orientation (default: true) |
| `opacity` | 0.0-1.0 | Transparency level |
| `font` | Font name | Font for text watermark |
| `width`, `height` | Size with unit | Image watermark dimensions |
| `alt` | String | Image watermark alternative text |

The object form requires exactly one string property, `text` or `image` (a local file
path). Watermarks are placed in headers, including shared and inherited headers, anchored
in each header's existing first paragraph (no blank line is added). Every header type a section
displays gets the watermark (default; first page with `titlePg`; even pages with `evenAndOddHeaders`);
a displayed type without its own or an inherited header part gets a new header part.
Images are centered behind document text. Replacing or removing a watermark preserves
ordinary header text and shapes. Opacity defaults to 0.5; 0 is transparent and 1 is opaque.

---

## MCP Tools (4 Total)

### `help`
```typescript
help(command?: string)
```

Get schema and usage examples for commands. Use this when you need to know the correct JSON structure for a specific operation.

**Without argument:** Lists all available commands
```
Available Commands:
- add_column
- add_row
- delete_column
- delete_row
- delete_table
- edit
- edit_cell
- explore
- image
- merge_cells
...

Use help(command="command_name") for details.
```

**With command name:** Returns detailed schema and example
```
help(command="add_row")
```
```
### Command: add_row
Add a new row to a table.

Usage:
{"add_row": "ROW_ID", "cells": ["Cell 1", "Cell 2"]}
{"add_row_before": "ROW_ID", "cells": ["A", "B"]}

Options:
- cells: Array of strings for cell content
- Note: Target any existing row in the table (ROW_ID) to specify position.
```

### `explore`
```typescript
explore(source: string, view?: "outline"|"targets"|"section"|"styles"|"lists"|"tables"|"links"|"full", target?: string, page?: number)
```

**Text rendering (all views):** line breaks as `\n` (`⏎` in single-line views), non-breaking hyphens as `-`, `[PAGE BREAK]`/`[COLUMN BREAK]`; `[IMAGE …]`, `[FLOAT-IMAGE …]`, `[SHAPE]`, `[CHART]`, `[OBJECT]`; a text box as `[TEXT BOX]` plus an indented block of its paragraphs with IDs (the targets view lists them on a `Text box paragraphs:` line). HYPERLINK fields render as links; PAGE/NUMPAGES/SECTIONPAGES/DATE/TIME as `[FIELD:NAME]`; other fields as `{NAME:result}` (e.g. `{REF:Section 2}`). Content controls (TOC, cover pages, form fields) and nested tables are shown. Unstyled paragraphs show the document's actual default style name.

**Headers/footers:** A part shared by several sections is rendered in full once; later sections show `Header (default) — inherited from section N (shown above)` (or `— same part as section N`), and the outline's section context adds `; inherited by sections …`. With Different First Page (or odd/even pages) on and no such header defined, the view shows `Header (first page) — none (blank)`. Tables whose rows are inside content controls are marked `(in content controls)` and list cell paragraph IDs instead of row targets.

**Track Changes:** The current/final view includes insertions and moved-to content, omits deletions and moved-from content, removes deleted rows and cells, and joins a paragraph whose mark was deleted to the next one. Edits need `trackChanges: true` (otherwise `TRACKED_CHANGES_PRESENT` or `TRACK_CHANGES_ENABLED`), or `accept_changes`/`reject_changes`. `view="changes"` lists pending changes.

**Outline (default):** ~150 tokens for typical document
```
## Outline
- [A1B2C3D4] Title: "Q3 Report"
- [E5F6G7H8] Heading1: "Summary"
  - [I9J0K1L2] Table 4×3
Stats: 4 headings, 12 paragraphs, 1 table
Styles: 5 paragraph styles in use (use view=styles for details)
```

**Styles:** Shows paragraph style definitions and usage
```
## Styles In Use
- `Normal`: Normal — default, used 42x
- `Heading1`: Heading 1 — based on Normal, outline level 1, used 3x
- `Heading2`: Heading 2 — based on Normal, outline level 2, used 8x

## Available Styles
- `Quote`: Quote — based on Normal
- `ListParagraph`: List Paragraph — based on Normal

*Total: 15 paragraph styles, 5 in use*
```

With `target` parameter, shows detailed style definition:
```
explore(source, view="styles", target="Heading1")
```

### `edit`
```typescript
edit(source: string, commands: Command[], options?: {
  output?: string,
  template?: string,
  dryRun?: boolean,
  preserveLayout?: boolean,
  refresh?: boolean,
  overwrite?: boolean   // replace an existing output that is a different file from source
})
```
`preserveLayout` is a command-scope guard, not a pagination guarantee.

**Commands:**
```json
{"repair_missing_ids": true}
{"edit": "A1B2C3D4", "text": "New content"}
{"add_after": "A1B2C3D4", "text": "New paragraph"}
{"delete": "A1B2C3D4"}
{"move": "A1B2C3D4", "after": "E5F6G7H8"}
{"h1": "Heading"}
{"p": "Paragraph"}
{"bullet": ["Item 1", "Item 2"]}
{"numbered": ["Step 1", "Step 2"], "start": 1}
{"table": [["H1","H2"],["A","B"]]}
```

**Sequential Tokens:**
Annotations, hyperlinks, and inline images do not replace the body `PREV` cursor. Content added or copied next to a header, footer, or note paragraph moves `PREV` to it.
- `"first"` — first position
- `"last"` — after last element  
- `"PREV"` — the element just created; like `first`/`last`, it must resolve to the element type the command needs (after a table it is the table's first row)

### `template`
```typescript
template(action: "inspect" | "validate" | "fill" | "export", source: string, options?: {
  data?: object,      // values (fill, validate) or a shape hint (inspect)
  dataFile?: string,  // UTF-8 JSON file of values (fill, validate)
  output?: string,    // fill: new .docx/.dotx/.docm/.dotm; validate: optional, checked only; export: NEW folder
  overwrite?: boolean, // fill only
  dryRun?: boolean     // fill, export
})
```
See the `template` entry under Tools for the per-action rules. The template is never modified.

---

## Paragraph Style Model

### Scope
Only **paragraph styles** are supported. Character styles are excluded per design.

### View Styles

```typescript
explore(source, view="styles")           // All paragraph styles
explore(source, view="styles", target="Heading1")  // Specific style details
```

### Create Style

```json
{"create_style": "MyCustomStyle", "based_on": "Normal"}
{"create_style": "ChapterTitle", "based_on": "Heading1", "font_size": 24, "bold": true}
{"create_style": "BodyText", "alignment": "both", "spacing": {"after": 12, "line": 1.15}}
{"create_style": "Section Heading", "based_on": "Heading1", "next_style": "ExampleBody"}
{"create_style": "NumberedHeading", "based_on": "Normal", "outline_level": 1, "numbering": {"abstract_num_id": 5, "level": 0}}
```

| Option | Values | Description |
|--------|--------|-------------|
| `create_style` | String | Name for the new style |
| `based_on` | Style ID or name | Existing paragraph style to inherit from; `edit_style` rejects a change that would create a cycle |
| `next_style` | Style ID | Style Word applies to a new paragraph after Enter |
| `next_style_name` | Style ID | Backward-compatible alias for `next_style` |
| `outline_level` | 1-9 | Outline level for TOC/navigation |
| `numbering` | Object or `false` | Link by `abstract_num_id` or `num_id` plus level 0-8; `false` explicitly disables numbering |

### Edit Style

```json
{"edit_style": "Heading1", "font_size": 18, "color": "#2E74B5"}
{"edit_style": "Normal", "spacing": {"after": 10, "line": 1.15}}
{"edit_style": "Quote", "italic": true, "indent": {"left": 0.5}}
{"edit_style": "BodyText", "indent": {"left": 1.0, "hanging": 0.5}}
{"edit_style": "Heading1", "numbering": {"abstract_num_id": 5, "level": 0}}
{"edit_style": "Heading1", "numbering": false}
```

#### Clearing Style Properties

Use `clear` to remove specific property overrides from a style, allowing it to inherit from its parent style:

```json
{"edit_style": "Heading1", "clear": ["font", "color"]}
{"edit_style": "MyStyle", "clear": ["spacing", "indent", "bold"]}
{"edit_style": "Quote", "clear": ["font_size"], "italic": true}
{"edit_style": "Heading1", "clear": ["numbering"]}
```

Valid clear targets: `alignment`, `spacing`, `indent`, `outline_level`, `keep_with_next`, `keep_lines_together`, `page_break_before`, `widow_control`, `tabs`, `borders`, `shading`, `numbering`, `font`, `font_size`, `bold`, `italic`, `underline`, `strike`, `double_strike`, `color`, `highlight`, `text_shading`, `all_caps`, `small_caps`, `subscript`, `superscript`

**Note:** `clear` can be combined with other properties in the same command. Properties are set first, then `clear` removes the specified ones. Boolean properties like `bold` can also be removed by setting to `false`.

`clear: ["numbering"]` removes the style's direct numbering link and allows inheritance from `based_on`. `numbering: false` writes Word's explicit `numId=0` directive, preventing inherited numbering. Linking a style updates both `styles.xml` and the target level's `pStyle` entry in `numbering.xml`.

#### Indent Object Format

The `indent` property accepts an object with the following properties (numbers are **inches**; strings carry a unit: `"0.5in"`, `"1.27cm"`, `"12.7mm"`, `"36pt"`, `"48px"`, `"720twips"`; a string without a unit is rejected). Paragraph `spacing.before`/`after` work the same way with numbers in points; `spacing.line` is a number only (multiple for `auto`, points for `exact`/`atLeast`). `LengthJsonConverter` (Models) does the conversion.

| Property | Description |
|----------|-------------|
| `left` | Left indent from margin |
| `right` | Right indent from margin |
| `firstLine` | First line indent (positive = indent, use with `left`) |
| `hanging` | Hanging indent (first line outdented, use with `left`) |

**Note:** `firstLine` and `hanging` are mutually exclusive: on `edit`, setting one removes the other (and the matching `*Chars` attribute, which Word prefers); giving both is rejected. Use `hanging` for list-style indentation where the first line is outdented.

**Important:** For heading styles that use Word's numbering system (e.g., Heading1, Heading2), Word renders the indent set on the style that carries the numbering (or a style derived from it) and uses the numbering level's indent only for what that style leaves unset; the level does outrank the indents of that style's base styles, and a paragraph with its own numPr always uses the level's indent. So `edit_style` indent changes do move a numbered heading whose style sets an indent; otherwise use `edit_list_level`:

```json
{"edit_list_level": "HEADING_PARA_ID", "indent_level": 0, "list_indent": "0.5in", "list_hanging": "0.25in"}
```

Use `explore(source, view="styles", target="Heading1")` to see the indentation Word renders for a numbered style and whether it comes from the style definition or from numbering.

### Delete Style

```json
{"delete_style": "MyCustomStyle"}
```

**Note:** Cannot delete the default style. Deletion is refused while paragraphs use the style; the error lists them and suggests `change_style` first. Styles based on the deleted style are re-based onto its parent, and `next`/`link` references to it are removed. Its linked character style ("… Char") is deleted with it, as Word does, unless runs still use that character style (then it stays, unlinked).

### Style Formatting Properties

#### Paragraph Properties

| Property | Values | Description |
|----------|--------|-------------|
| `alignment` | `"left"`, `"center"`, `"right"`, `"both"` | Text alignment |
| `spacing` | Object | Before/after/line spacing |
| `indent` | Object | Left/right/firstLine/hanging |
| `outline_level` | 1-9 | Heading outline level |
| `keep_with_next` | `true`, `false` | Keep with following paragraph |
| `keep_lines_together` | `true`, `false` | Prevent page break within |
| `page_break_before` | `true`, `false` | Start on new page |
| `widow_control` | `true`, `false` | Prevent widow/orphan lines |
| `tabs` | Array | Custom tab stops (see below) |
| `shading` | `"#RRGGBB"` | Paragraph background color |
| `borders` | Object | Paragraph borders (see below) |

#### Tab Stops

```json
{"edit": "PARA_ID", "tabs": [
  {"pos": "0.5in", "type": "left"},
  {"pos": "3in", "type": "center"},
  {"pos": "6in", "type": "right", "leader": "dot"}
]}
{"edit": "PARA_ID", "tabs": []}
{"edit_style": "TOC1", "tabs": [{"pos": "6in", "type": "right", "leader": "dot"}]}
```

| Property | Values | Description |
|----------|--------|-------------|
| `pos` | Size with unit | Tab position from left margin |
| `type` | `"left"`, `"right"`, `"center"`, `"decimal"`, `"bar"` | Alignment at tab stop |
| `leader` | `"none"`, `"dot"`, `"hyphen"`, `"underscore"`, `"middleDot"` | Fill character before tab |

Set `tabs` to empty array `[]` to clear all custom tab stops.

#### Paragraph Borders

```json
{"edit": "PARA_ID", "borders": {"bottom": "single"}}
{"edit": "PARA_ID", "borders": {"left": {"style": "thick", "color": "#2E74B5", "width": "3pt"}}}
{"edit": "PARA_ID", "borders": {"top": "single", "bottom": "single", "left": "none", "right": "none"}}
{"edit_style": "Quote", "borders": {"left": {"style": "single", "color": "#5B9BD5", "width": "4pt"}}}
```

| Property | Values | Description |
|----------|--------|-------------|
| `top` | Style or object | Top border |
| `bottom` | Style or object | Bottom border |
| `left` | Style or object | Left border |
| `right` | Style or object | Right border |
| `between` | Style or object | Border between paragraphs with same style |
| `bar` | Style or object | Vertical bar at paragraph edge |

**Border style values:** `"single"`, `"double"`, `"dashed"`, `"dotted"`, `"thick"`, `"none"`, or another Word line style such as `"dotDash"` or `"triple"` (any case; art borders are not supported). A side must be a style name or an object; other values and unknown keys are rejected.

**Border object properties:**

| Property | Values | Description |
|----------|--------|-------------|
| `style` | Border style | Line style |
| `color` | `"#RRGGBB"`, `"RRGGBB"`, or `"auto"` | Border color |
| `width` | Size with unit | Border width |
| `space` | Size with unit | Space between border and text |

#### Paragraph Shading

```json
{"edit": "PARA_ID", "shading": "#FFFF00"}
{"edit": "PARA_ID", "shading": false}
{"edit_style": "CodeBlock", "shading": "#F5F5F5"}
```

Set `shading` to `false` to remove background color.

#### Character Properties

| Property | Values | Description |
|----------|--------|-------------|
| `font` | Font name | Font family (e.g., `"Arial"`) |
| `font_size` | Number | Font size in points |
| `bold` | `true`, `false` | Bold formatting |
| `italic` | `true`, `false` | Italic formatting |
| `underline` | `"single"`, `"double"`, `"wave"`, `"none"`, etc. | Underline style |
| `strike` | `true`, `false` | Strikethrough |
| `double_strike` | `true`, `false` | Double strikethrough |
| `subscript` | `true`, `false` | Subscript text (e.g., H₂O) |
| `superscript` | `true`, `false` | Superscript text (e.g., x²) |
| `color` | `"#RRGGBB"` | Text color |
| `highlight` | Word color name | Highlight using Word's 17 named colors (see below) |
| `text_shading` | `"#RRGGBB"` | Text background with any hex color |
| `all_caps` | `true`, `false` | All caps |
| `small_caps` | `true`, `false` | Small caps |

#### Highlight Colors

Word supports 17 named highlight colors:

`black`, `blue`, `cyan`, `darkBlue`, `darkCyan`, `darkGray`, `darkGreen`, `darkMagenta`, `darkRed`, `darkYellow`, `green`, `lightGray`, `magenta`, `red`, `white`, `yellow`, `none`

Use `highlight` for these predefined colors. For any hex color, use `text_shading` instead.

#### Underline Styles

| Style | Description |
|-------|-------------|
| `single` | Single underline (default) |
| `double` | Double underline |
| `thick` | Thick underline |
| `dotted` | Dotted underline |
| `dash` | Dashed underline |
| `dotDash` | Dot-dash pattern |
| `dotDotDash` | Dot-dot-dash pattern |
| `wave` | Wavy underline |
| `wavyDouble` | Double wavy underline |
| `words` | Underline words only (not spaces) |
| `none` | Remove underline |

#### Character Formatting Examples

```json
{"edit": "PARA_ID", "subscript": true}
{"edit": "PARA_ID", "superscript": true}
{"edit": "PARA_ID", "double_strike": true}
{"edit": "PARA_ID", "highlight": "yellow"}
{"edit": "PARA_ID", "text_shading": "#FFCCCC"}
{"edit": "PARA_ID", "underline": "wave", "color": "#FF0000"}
```

---

## Safety System

### Fingerprint-Based Validation
```
1. Load pristine document (read-only)
2. Clone for editing
3. Collect target IDs from commands
4. Fingerprint all non-targeted elements (SHA256 of XML)
5. Apply commands
6. Validate fingerprints unchanged
7. Only save if validation passes
```

### What Gets Fingerprinted
- All `w:p` and `w:tr` with `w14:paraId` NOT in target set
- Complete subtree (content, formatting, nested elements)

### Collateral Damage Detection
Any fingerprint mismatch = fail loudly, don't save, report which element changed unexpectedly.

### Validation Boundary

DocuPatch validates command syntax, atomic execution, package integrity, and unchanged
fingerprints for protected XML elements. A successful result is authoritative evidence
that these safety checks passed and is sufficient validation for the edit.

MCP clients must not launch external rendering, conversion, or open/resave workflows
after a successful edit unless the user explicitly requests visual QA. In particular,
they must not use LibreOffice, Word, or another office application as an automatic
post-edit validation step. External applications can alter the document and generate
unnecessary temporary artifacts.

---

## Error Recovery

**Default: Atomic batches. Stop on the first failure and save none of the requested edits.**

A structured failure response identifies attempted changes and the failed command:

```json
{
  "success": false,
  "saved": false,
  "changes": [{"index": 0, "type": "added", "element_id": "A1B2C3D4"}],
  "errors": [{"index": 1, "code": "ELEMENT_NOT_FOUND", "message": "Element not found"}]
}
```

Attempted changes and created IDs in a failed response are not durable. Later commands in the batch are not run. Protected-element and package-integrity checks report `passed`, `failed`, or `not run`; the aggregate `safety_checks_passed` is true only when both checks passed. Dry runs validate the candidate package without publishing it. Publication can still fail if files change after preflight.

---

## Logging & Error Handling

> Every error is actionable. Every stage is logged.

### Stage Logging Pattern

All logs use `[STAGE] Component.Stage:` prefix for traceability:

```text
[STAGE] DirectRunner.Execute: tool=explore
[STAGE] DocumentReader.Load: path=doc.docx
[STAGE] DocumentReader.ValidateFormat: checking w14:paraId
[STAGE] Explore.RenderView: rendering Outline, 61 elements
[STAGE] DirectRunner.Complete: tool=explore, elapsed=54ms
```

### Log Levels

| Level | Use | Example |
|-------|-----|---------|
| Info | Stage start/complete | `[STAGE] Explore.Start: source=doc.docx` |
| Debug | Sub-steps | `[STAGE] DocumentReader.OpenArchive: opening ZIP` |
| Warning | Recoverable | `Style 'Custom' not found, using Normal` |
| Error | Failed, will throw | `[STAGE] DirectRunner.Error: [ELEMENT_NOT_FOUND]` |

**Required context**: IDs, paths, counts, timing on completion.  
**Never log to stdout** — that's MCP transport. All logs to stderr.

### Exception Hierarchy

```text
DocuPatchException (base)
├── InvalidCommandException      // Bad syntax, unknown keys
├── ElementNotFoundException     // Target ID doesn't exist  
├── DocumentCorruptionException  // Invalid structure
├── CollateralDamageException    // Safety validation failed
├── UnsupportedDocumentException // Missing w14:paraId
└── RelationshipException        // Failed to create/resolve relationship
```

### Error Response Format

**Tool output** (text, for MCP result string):

```text
✗ [ELEMENT_NOT_FOUND] Element 'X1Y2Z3' not found
  Suggestion: Use explore to get valid IDs
  requested_id: X1Y2Z3
```

**Dev runner wrapper** (JSON, for programmatic use):

```json
{"ok": false, "error_info": {"code": "ELEMENT_NOT_FOUND", "message": "...", "suggestion": "..."}}
```

Unknown keys trigger helpful errors:

```text
✗ [INVALID_COMMAND] Unknown key 'stlye'
  Suggestion: Did you mean 'style'?
  valid_keys: text, style, bold, italic
```

---

## Caching


- **Key:** Absolute path; modification time and content hash detect stale entries.
- **Invalidation:** Auto on file change
- **Limit:** Evict LRU at 500MB

---

## Math (OMML)

```json
{"add_math": "PARA_ID", "omml": "<m:oMath>...</m:oMath>", "math_paragraph": true}
```

Raw OMML XML. Namespace: `m:` = `http://schemas.openxmlformats.org/officeDocument/2006/math`

| Element | Description |
|---------|-------------|
| `m:oMath` | Inline container |
| `m:oMathPara` | Display (centered) container |
| `m:r` > `m:t` | Text run |
| `m:f` | Fraction (`m:num`, `m:den`) |
| `m:rad` | Root (`m:deg`, `m:e`) |
| `m:sSup`, `m:sSub` | Super/subscript |
| `m:nary` | Summation/integral (`m:chr`, `m:sub`, `m:sup`, `m:e`) |
| `m:m` | Matrix (`m:mr` rows, `m:e` cells) |
| `m:d` | Delimiters (parens, brackets) |

---

## Not Supported

- Automatic merging of concurrent edits to the same document (content-version conflicts are rejected)
- Undo/history (use output parameter for new file)
- Documents with missing `w14:paraId` until explicitly repaired
- Tracking changes to styles, list definitions, settings, table columns, or text boxes (refused)
- Nested tables (tables inside table cells)
