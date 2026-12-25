# DocuPatch usage reference

DocuPatch is an MCP server and command-line development tool for surgical editing of Word documents (`.docx`) with JSON commands.

## Features

- Explore Word documents and expose stable target IDs for editing.
- Record edits as Word tracked changes, and accept or reject changes one by one or all together.
- Add, answer, resolve, and delete comments.
- Apply structured edits such as paragraphs, headings, lists, tables, sections, headers, footers, fields, annotations, and images.
- Copy a paragraph, table, or whole block (such as a form appendix) one or more times with its exact formatting, with per-copy text changes.
- Import Markdown block structure into a DOCX template through reusable, validated JSON profiles.
- Fill `{{placeholder}}` templates from JSON data. See [the template tool](TEMPLATES.md).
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
  cells, section breaks, new or removed headers and footers, and text inside text boxes.
  Edits that collide with someone's pending change are refused with
  `PENDING_CHANGE_CONFLICT`.

Adding, answering and resolving comments is never recorded as a tracked change. In a
document that has pending changes, send these with `trackChanges` like any other edit:

```json
{"add_comment":"PARA_ID","text":"Is this date right?","author":"Reviewer"}
{"reply_comment":3,"text":"Yes, confirmed.","author":"Editor"}
{"resolve_comment":3}
{"resolve_comment":3,"resolved":false}
```

See [DEV_TESTING.md](../DEV_TESTING.md) for more direct-mode examples.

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
