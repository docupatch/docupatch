# DocuPatch usage reference

DocuPatch is an MCP server and command-line development tool for surgical editing of Word documents (`.docx`) with JSON commands.

## Features

- Explore Word documents and expose stable target IDs for editing.
- Record edits as Word tracked changes, and accept or reject changes one by one or all together.
- Add, answer, resolve, and delete comments.
- Apply structured edits such as paragraphs, headings, lists, tables, sections, headers, footers, fields, annotations, and images.
- Copy a paragraph, table, or whole block (such as a form appendix) one or more times with its exact formatting, with per-copy text changes.
- Import Markdown block structure into a DOCX template through reusable, validated JSON profiles.
- Run the entire server in enforced read-only mode when editing must be disabled.
- Run as an MCP server over stdio.
- Run in direct mode for local development and scripted testing.

## Requirements

- .NET 10 SDK, version 10.0.403 or later (`dotnet --version`)

## Run

Start the MCP server:

```sh
dotnet run --project DocuPatch
```

Start the MCP server with all editing disabled:

```sh
dotnet run --project DocuPatch -- --read-only
```

Use direct mode during development:

```sh
echo '{"tool":"help"}' | dotnet run --project DocuPatch -- --direct
```

Add `--read-only` to direct mode to reject every edit request:

```sh
echo '{"tool":"explore","params":{"source":"path/to/document.docx"}}' \
  | dotnet run --project DocuPatch -- --direct --read-only
```

Explore a document:

```sh
echo '{"tool":"explore","params":{"source":"path/to/document.docx","view":"targets"}}' \
  | dotnet run --project DocuPatch -- --direct
```

Long documents are split into pages in the `full` view; request later pages with `page`:

```sh
echo '{"tool":"explore","params":{"source":"path/to/document.docx","view":"full","page":2}}' \
  | dotnet run --project DocuPatch -- --direct
```

Repair missing or repeated Word paragraph/row IDs explicitly (needed when a document
reports `MISSING_PARA_IDS`, or when `edit` reports `DUPLICATE_PARA_IDS`). Missing IDs are added and later
copies of a repeated ID get fresh ones; the first copy and all unique IDs are kept:

```sh
echo '{"tool":"edit","params":{"source":"path/to/document.docx","output":"path/to/repaired.docx","commands":[{"repair_missing_ids":true}]}}' \
  | dotnet run --project DocuPatch -- --direct
```

Validate an edit without writing changes:

```sh
echo '{"tool":"edit","params":{"source":"path/to/document.docx","commands":[{"p":"New paragraph"}],"dryRun":true}}' \
  | dotnet run --project DocuPatch -- --direct
```

Tool parameters use the names the MCP schema shows (`dryRun`, `preserveLayout`,
`includeUnused`); the snake_case spellings `dry_run`, `preserve_layout`, and
`include_unused` are accepted as well, in MCP and direct mode. Any other parameter is rejected.

Dry runs execute the batch and validate the candidate DOCX package without publishing
it. Structured results report protected-element and package-integrity checks as
`passed`, `failed`, or `not run`; `safety_checks_passed` is true only when both pass.
Batches are atomic: one failure stops execution and saves none of the requested edits.
A batch that would leave a structurally broken table fails with `INVALID_STRUCTURE`.
When creating from a `template` with a separate `output`, the document is created only
at `output`, and failed or dry runs leave no file behind.

`full` and `targets` views include comments, footnotes, endnotes, and bookmarks.
Annotations expose their native `annotation_id`, reference paragraph IDs, and editable
content paragraph IDs. Use `annotation_id` to select which comment or note to delete
when a paragraph has several; use the annotation's paragraph ID to edit its text.
Adding an annotation, hyperlink, or image preserves the body `PREV` cursor.

`set_watermark` supports text and local image files; use `help(command="set_watermark")`
for sizing, opacity, and removal options.

Protect an existing template from explicit layout and formatting edits:

```sh
echo '{"tool":"edit","params":{"source":"path/to/document.docx","commands":[{"edit":"PARA_ID","text":"Replacement text"}],"preserveLayout":true}}' \
  | dotnet run --project DocuPatch -- --direct
```

`preserveLayout` allows content and metadata edits but rejects explicit page setup,
header/footer, image, table/list-definition, style, and direct-formatting commands.
A successful result means DocuPatch's batch execution, package-integrity, and protected-element
checks passed. It does not verify rendered appearance or full OOXML schema conformance.
Text replacement preserves run properties common to the original text; targeted
`find`/`replace_with` edits preserve surrounding mixed formatting. Whole-paragraph
annotation ranges are retained; ambiguous partial ranges require targeted edits.

Saves detect source and output changes using content hashes. Existing destinations
are handed off to a unique `.recovery.docx` file, checked while locked against writers,
and replaced by publishing a complete prepared file without overwriting concurrent
output. Recovery files are removed after success. If another process claims the
destination, the error identifies the preserved original. A process interruption
during the handoff can also leave the original at the recovery path. If a recovery file
cannot be removed after a successful save, the result lists its path under `Warnings:`.
A read-only destination file is refused with `DESTINATION_READ_ONLY` before anything changes.
An `output` that names an existing file other than `source` is replaced only with
`"overwrite": true` (otherwise `OUTPUT_EXISTS`). A path that is a symbolic link saves to
the linked file and leaves the link in place. The saved file keeps the original's
permissions (Unix mode) and attributes, and gets a new modification time. On macOS and
Linux, where editors hold no lock DocuPatch can see, a document whose Word or LibreOffice
owner file is present (beside the path or, for a link, beside its target) is refused with
`FILE_LOCKED`, on dry runs too; if no program has it open, delete the leftover owner file.
Word names its owner file from the name without extension: up to 6 characters get a `~$`
prefix, 7 lose their first character, 8 or more their first two (`report.docx` →
`~$port.docx`), so two names differing only there share one, as they do in Word. Temporary and recovery files are
hidden (leading dot) and named to fit the 255-byte file name limit.

## Tracked changes and comments

Record edits as tracked changes, under a name of your choice:

```sh
echo '{"tool":"edit","params":{"source":"contract.docx","output":"reviewed.docx","trackChanges":true,"author":"Reviewer","commands":[{"edit":"PARA_ID","text":"Payment is due within sixty days."}]}}' \
  | dotnet run --project DocuPatch -- --direct
```

The commands are the usual ones. Changes already in the document stay as they are, with
their authors and dates. Before saving, DocuPatch checks that rejecting the new changes
gives back the original and that accepting everything gives the edited text; if not,
nothing is saved (`TRACKING_CHECK_FAILED`).

- Without `trackChanges`, a document that has pending changes or has Track Changes turned
  on is refused, as before. `explore` shows such documents as they read once every change
  is accepted.
- `explore` with `"view":"changes"` lists the pending changes with their IDs and authors.
- `{"accept_changes":"all"}` and `{"reject_changes":"all"}` settle everything. Instead of
  `"all"`, give a change ID, a paragraph or row ID, or a list; `"author"` limits it to one
  person's changes. Send these without `trackChanges`.
- Moved text is recorded as a deletion and an insertion, not as a Word "move".
- Edits that cannot be tracked are refused with `CHANGE_NOT_TRACKABLE`: changes to existing
  styles, list definitions or document settings, added or removed table columns, merged
  cells, section breaks, new or removed headers and footers, and text inside text boxes. Edits that collide with someone's pending change are refused with
  `PENDING_CHANGE_CONFLICT`.

Comments work with or without tracking and are never tracked themselves:

```json
{"add_comment":"PARA_ID","text":"Is this date right?","author":"Reviewer"}
{"reply_comment":3,"text":"Yes, confirmed.","author":"Editor"}
{"resolve_comment":3}
{"resolve_comment":3,"resolved":false}
```

See [DEV_TESTING.md](../DEV_TESTING.md) for more direct-mode examples.

## Template tool

`template` works with a Word template that uses `{{placeholders}}`: it lists what the
template needs, checks data against it, fills it into a new document, and exports it as
a small kit that runs without an agent. It is plain text substitution: **no AI model is
involved** at any step. It is available over MCP and in direct mode, and it never
modifies the template. Tool parameters: `action`, `source`, and, depending on the action,
`data`, `dataFile`, `output`, `overwrite`, `dryRun`.

| `action` | Needs | Result |
| --- | --- | --- |
| `inspect` | `source`; optional `data` (shape hint) | JSON `{fields, schema, example}`: every placeholder with where it is used, a JSON Schema for the data, and sample data that fills the template. Writes nothing. |
| `validate` | `source`, and `data` or `dataFile` | The same checks as `fill`, performed in memory; writes nothing. `output` is optional: nothing is written there, but it gets fill's output checks (a Word file extension, not the template, its folder exists, not a folder, not a read-only file); an existing file is fine. |
| `fill` | `source`, `output`, and `data` or `dataFile` | A new document. `output` must end in `.docx`, `.dotx`, `.docm` or `.dotm`. `overwrite` replaces an existing output file; `dryRun` checks only. |
| `export` | `source` (a real `.docx`), `output` (a new folder) | A new self-contained folder (below). `dryRun` checks only. |

Typical flow: `inspect`, build the data, `validate`, then `fill`.

```sh
echo '{"tool":"template","params":{"action":"inspect","source":"letter-template.docx"}}' \
  | dotnet run --project DocuPatch -- --direct
```

Parameters an action does not use are rejected, not ignored: for example `inspect`
takes no `output`, `dataFile`, `overwrite` or `dryRun`, `validate` takes no `overwrite`
or `dryRun` (it never writes), and `export` takes no data or `overwrite`. The flags
`overwrite` and `dryRun` count as given when they are `true`; `false` is their default
and is the same as leaving them out. Over MCP an argument the tool does not declare is
refused, and `data_file` and `dry_run` are accepted as `dataFile` and `dryRun`. With `--read-only` (or an MCP
server started read-only), `validate`, `fill` and `export` are refused; `inspect` still
works because it only reads.

### Inspect

`inspect` returns three things:

- `fields`: one entry per distinct placeholder name, with `kind` (`value`, `list-value`
  or `list-item-field`), `occurrences` (uses in the template; the copy Word keeps of a
  text box for older versions is not counted), `inTableRow`, `locations` (body, a header or
  footer part, footnotes, endnotes, comments) and, for list members, `list`, `field` and
  `listSource`.
- `schema`: a JSON Schema (draft 2020-12) for the data object the fill accepts.
- `example`: sample data that fills the template. It is illustrative only: the values
  are placeholders, not real or checked data.

The template is read with the fill's own rules, so syntax errors (`{{name}`, stray
`}}`), a name used as both a value and an object (`{{client}}` with `{{client.name}}`),
a template without placeholders, and tracked changes are reported as errors rather than
guessed at.

**Ambiguity.** Whether a name is a list is decided by the data at fill time. Without
data, a dotted name used only inside table rows (`{{items.qty}}`) is inferred to be a
field of a list `items`, because a repeating row looks like that. Every inferred list is
flagged: the field carries a `note` beginning "Ambiguous", the `schema` description
carries a note beginning `AMBIGUOUS`, and the schema accepts either an array of items or
a single object. A name used anywhere outside a table is a plain object. The inference
keeps to what the fill supports, so the `example` always fills the template:

- One list per row. A list that an earlier row already uses stays that row's list; a
  second dotted name in the same row becomes a plain object field (and an earlier
  inferred list that meets another list in one row becomes a plain object everywhere).
- No list inside a repeated row. A row whose nested table repeats over a list is treated
  as a layout row: its own names are plain object fields.

Each such decision is explained in the schema description; a fill with real data fails if
a name it turned into an object really is a list.

**Shape hint.** To settle the ambiguity, pass `data` to `inspect`: an object shaped like
the real data (`{"items": []}` makes `items` a list, `{"items": {}}` makes it an object).
Only the structure is read: arrays are treated as empty and every other value is replaced
before inspection, so no value reaches the schema, the example or the reply. `dataFile`
is not accepted by `inspect`.

### Validate and dry run

`validate` and `fill` with `"dryRun": true` run the complete fill in memory: every
placeholder is resolved, repeated rows are built, the result package is assembled and
reopened, and every problem is reported at once (in direct mode also as the list
`error_info.problems`, one line each). They stop only before the final write,
so a dry run that succeeds is a reliable preview of the real fill (the result lists the
parts that would change, repeated rows and unused data keys). Neither creates the output
file or leaves a temporary file.

### Export

`export` writes a new folder that can be handed to someone who has neither an agent nor
the DocuPatch source:

| File | Content |
| --- | --- |
| `template.docx` | A byte copy of the source template |
| `schema.json` | The JSON Schema from `inspect` |
| `example.json` | The sample data from `inspect` (illustrative only) |
| `README.md` | How to run the kit, plus the list of fields |
| `generate.py` | Runner for Python 3 (standard library only) |
| `generate.ps1` | Runner for PowerShell 7 (`pwsh`) |

```sh
echo '{"tool":"template","params":{"action":"export","source":"letter-template.docx","output":"letter-kit"}}' \
  | dotnet run --project DocuPatch -- --direct
python letter-kit/generate.py data.json letter.docx
pwsh ./letter-kit/generate.ps1 data.json letter.docx
```

- **DOCX only.** The source must have the extension `.docx` and its package must really
  be a Word document. A `.dotx`, `.docm` or `.dotm`, or one of those renamed to `.docx`,
  is refused (`EXPORT_SOURCE_NOT_DOCX`); save a plain `.docx` copy in Word first. (`inspect`,
  `validate` and `fill` accept `.dotx` templates.)
- **New folder only.** `output` must be a path that does not exist yet and whose parent
  does. An existing file or folder, even an empty folder, is refused
  (`EXPORT_OUTPUT_NOT_FRESH`), as is a missing parent (`EXPORT_PARENT_MISSING`). The kit is
  built in a temporary sibling folder and moved into place in one step, so a failure
  leaves nothing at `output`. `dryRun` performs the same checks and the inspection and
  writes nothing.
- **Runners.** Both take `data.json output.docx`, can be run from any directory and with the
  folder moved anywhere, and refuse to overwrite an existing `output.docx`. They look for
  DocuPatch in this order: `--docupatch <path>` (or `--docupatch=<path>`), the
  `DOCUPATCH_EXE` environment variable, then `DocuPatch` on `PATH`; a path ending in `.dll`
  is run with `dotnet`. Each sends one `fill` request to `DocuPatch --direct`, treats the
  run as failed unless the reply says `"ok": true` and the file exists, and on failure
  prints DocuPatch's message (every problem; it can name the files involved), the names
  of the missing fields and the suggestion; `--debug` (or `DOCUPATCH_DEBUG=1`) adds the
  full reply and stderr. Both accept `--help`. `generate.ps1` needs PowerShell 7
  (`pwsh`), not Windows PowerShell 5.1. On Linux and macOS both are exported executable,
  so `./generate.py` works too.
- The kit needs a DocuPatch executable at run time but no AI, no MCP server and no
  network.

### Limits

- No arithmetic, formatting or business validation: values go in as given, so supply
  totals and formatted text (`"$1,234.50"`, dates) yourself.
- No conditional sections and no loops outside table rows. A row may use only one list,
  and lists inside a repeated row are not supported: neither a list inside a list item
  (`{{items.parts.name}}` with `parts` an array) nor a nested table that repeats over
  another list. A table that repeats inside a layout table works when the layout row
  itself does not repeat.
- Placeholders inside math (`m:t`), deleted text (`w:delText`), field instructions and
  DrawingML chart text are not filled.
- Templates with tracked changes or Track Changes turned on are refused.
- `inspect` can only infer a list from table rows; use the shape hint when a layout
  table also looks like a repeating row.
- `example.json` shows the shape of the data, not correct values.

### Template fill

`fill` (as `{"tool":"template","params":{"action":"fill",...}}`, or in direct mode the
alias `{"tool":"fill",...}`; the alias is not an MCP tool) fills the placeholders from
JSON and writes a new document.

```sh
echo '{"tool":"fill","params":{"source":"letter-template.docx","data_file":"letter-data.json","output":"letter.docx"}}' \
  | dotnet run --project DocuPatch -- --direct
```

Parameters: `source` (template, only read), `output` (required; a `.docx`, `.dotx`,
`.docm` or `.dotm` path, a different file from the template, and it must not exist
unless `"overwrite": true`), exactly one of `data` (inline JSON object) or `dataFile`
(path to a UTF-8 JSON file; `data_file` in direct mode too), and optional `dryRun` to
check the template against the data without writing anything. `--json-output` returns
the result as JSON (`placeholders_filled`, `repeated_rows`, `unused_data_keys`, ...).
`placeholders_filled` counts the values written as they appear in the result: a
placeholder in a repeated row counts once per copy, and a text box counts once although
Word stores a second copy of it for older versions (`mc:Fallback`), which is filled too.

- **Placeholders**: `{{name}}` or `{{client.address.city}}` (dots walk nested objects);
  spaces inside the braces are allowed. Names are case-sensitive.
- **Split runs**: Word often splits a placeholder over several runs (spelling marks,
  partial formatting). They are joined; the value takes the formatting of the run that
  holds the first character of the name, and the other pieces are removed.
- **Where**: body, headers, footers, footnotes, endnotes, comments, text boxes.
- **Values**: text, numbers (written exactly as in the JSON, e.g. `2` or `1234.5`; send
  formatted strings such as `"$1,234.50"` for display), `true`/`false`. `\n` becomes a line
  break and `\t` a tab. Values are inserted literally and never re-read as placeholders.
- **Repeating table rows**: a table row whose placeholders reach into a JSON array
  (`{{items.description}}` with `"items": [{...}, {...}]`) is a prototype. It is repeated
  once per item, keeping row, cell, paragraph and run formatting; the prototype is removed.
  A row of plain values uses `{{tags}}` with `"tags": ["a", "b"]`. An empty array removes
  the row, and the table too if it has no other rows; a cell, header, footer, note,
  comment or text box left without a paragraph gets an empty one. A row may use only one
  list; lists inside repeated rows are not supported. Each copy gets fresh paragraph/row
  IDs; bookmarks and comment anchors stay on the first copy only. A footnote or endnote
  referenced from the row belongs to each copy: it is filled with that copy's item (so it
  can use `{{items.source}}`), and every copy after the first gets its own copy of the
  note, as when Word copies a row.
- **Removed rows take what is wholly theirs**: when an empty array removes a row, a
  bookmark with both ends in the row, a comment whose reference is in the row (with its
  other markers and its `commentsExtended`/`commentsIds`/`commentsExtensible` entries), and
  a note referenced only from that row are removed. A bookmark or comment range that only
  starts or ends in the row keeps the rest of its text, as in Word: its boundary moves to
  the row's edge.
- **Strict**: a missing key, a `null`, a malformed placeholder (`{{ first name }}`,
  `{{name}`, stray `}}`), an object or list where text is expected, two lists in one row,
  a value with a control character or an unpaired surrogate escape (`"\ud800"`), or a
  template without placeholders stops the fill and reports every problem at once with
  its location (`MISSING_TEMPLATE_DATA`, `TEMPLATE_SYNTAX_ERROR`, `INVALID_TEMPLATE_DATA`,
  `NO_PLACEHOLDERS`). The code names the most basic kind present: syntax, then missing,
  then invalid. Data with a key that is not valid text is refused up front
  (`INVALID_TEMPLATE_DATA`). Nothing is written in these cases. Data keys the template
  does not use are listed in the result but are not an error.
- **Safety**: the template is never written (`OUTPUT_IS_SOURCE`); the output is published
  atomically like other saves; templates with tracked changes or Track Changes on are
  refused as for `edit`; `--read-only` refuses `fill`, `validate` and `export`. A `.dotx` template filled to a
  `.docx` output gets the document content type; an output that is not a Word file type
  (`.txt`, no extension) is refused (`INCOMPATIBLE_OUTPUT_TYPE`), as is a macro-enabled
  template filled to `.docx`/`.dotx`. A template or data file that cannot be read, or an
  output folder that cannot be written, is `ACCESS_DENIED`; a path with a NUL character
  is `INVALID_COMMAND`.

See [examples/template-fill](../examples/template-fill/README.md) for a worked example
of inspect, fill, a failed fill and export.

## Markdown Import

`import_markdown` parses an `.md` file into DocuPatch's existing paragraph, list,
table, delete, and positioning commands. Those primitive commands still run through
the normal atomic edit and safety pipeline.

```json
{
  "tool": "edit",
  "params": {
    "source": "report.docx",
    "commands": [{
      "import_markdown": "report.md",
      "profile": "report-profile.json"
    }],
    "dryRun": true
  }
}
```

A reusable profile selects a template anchor and maps Markdown roles to exact Word
style IDs:

```json
{
  "version": 1,
  "replace_target": "bookmark:ReportBody",
  "styles": {
    "heading.1": "ReportTitle",
    "heading.2": "ReportHeading",
    "paragraph": "BodyText",
    "blockquote": "Quote",
    "code_block": "CodeBlock",
    "list.bullet": "ListParagraph",
    "list.numbered": "ListParagraph",
    "table": "ReportTable"
  }
}
```

Profiles accept exactly one of `after`, `before`, or `replace_target`. Targets can
be paragraph IDs, `first`, `last`, or a stable `bookmark:Name` reference. A command's
placement overrides the profile placement. All used mapped styles are checked before
the document is changed. `dryRun` expands and validates the same primitive command
sequence without saving.

Sequential additions and moves that use the same direction and target retain command
order. Direction-specific cursors also keep `add_before` and repeated `first`
insertions from reversing their content.

Supported block syntax is ATX/setext headings, paragraphs, block quotes, fenced code,
homogeneous bullet or numbered lists (including indentation levels), and pipe tables.
Existing inline support handles bold, italic, strike, links, and backslash escapes
(`\|` for a literal pipe in a table cell). A heading's closing `#` run is removed only
after a space, so `## Learning C#` keeps `C#`. Markdown images,
inline code, HTML blocks, thematic breaks, and mixed bullet/numbered items in one
list fail explicitly rather than being inserted incorrectly. Inline HTML tags, HTML
entities, reference links, `<https://...>` links, and footnote markers have no special
meaning: they are inserted as the text you typed. Input files must be UTF-8.

Importing with `replace_target` replaces the target paragraph, including a bookmark
in it, so use it once per output document.

Because an import can create structural content and assign styles, it is rejected by
`preserveLayout: true`. Use `dryRun: true` to preflight an import into a template.

## Build

### Codex development launcher (Windows)

To rebuild the current working copy whenever Codex starts the MCP server, configure
`~/.codex/config.toml` with absolute paths for your checkout:

```toml
[mcp_servers.docupatch]
command = 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe'
args = ['-NoLogo', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', 'C:\src\docupatch\scripts\start-dev.ps1']
startup_timeout_sec = 120
```

The launcher requires the .NET 10 SDK on `PATH`. It builds the current source,
including uncommitted changes, into a separate `dist/dev/<unique-id>` directory for
each server process. Build logs go to stderr, and a failed build prevents server
startup. The directory is removed when the server exits normally; force-terminated
launchers may leave directories that can be deleted after their servers stop.

After editing source, restart Codex to use the new code. No package installation or
configuration update is needed. Existing server processes keep their current build.
For a fallback, keep a versioned installation and restore its executable as `command`,
removing the launcher `args`.

### Build and package manually

```sh
dotnet build DocuPatch.sln
dotnet pack DocuPatch/DocuPatch.csproj
```
