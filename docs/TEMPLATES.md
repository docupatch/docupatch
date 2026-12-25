# Template tool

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

## Inspect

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

## Validate and dry run

`validate` and `fill` with `"dryRun": true` run the complete fill in memory: every
placeholder is resolved, repeated rows are built, the result package is assembled and
reopened, and every problem is reported at once (in direct mode also as the list
`error_info.problems`, one line each). They stop only before the final write,
so a dry run that succeeds is a reliable preview of the real fill (the result lists the
parts that would change, repeated rows and unused data keys). Neither creates the output
file or leaves a temporary file.

## Export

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

## Limits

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

## Template fill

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
