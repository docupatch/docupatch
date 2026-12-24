# Template fill

Fill a Word template's `{{placeholders}}` from JSON into a new document with the
`template` tool's `fill` action (direct mode also accepts the shorter `{"tool":"fill"}`
used below). Deterministic substitution only; no AI model is involved.

## The template

`statement-template.docx` (generated, see below) is a fictional account statement:

| Where | Template text | Notes |
|---|---|---|
| Heading | `Statement for {{client.name}}` | bold, blue, 16 pt |
| Greeting | `Dear {{client.contact}},` | the placeholder is split over four runs with spelling marks; the name runs are bold italic |
| Line | `Date: {{date}} \| Reference: {{ reference }}` | reference run is Consolas, red |
| Address | `{{client.address}}` | multi-line value becomes line breaks |
| Table | header row, then `{{items.description}}` · `{{items.qty}}` · `{{items.amount}}`, then `Total · · {{total}}` | the item row is the prototype: shaded cells, italic, right-aligned, green amount, a bookmark; `{{items.qty}}` is split over two runs |
| Notes | `Notes: {{notes}}` | |
| Header | `{{company.name}} – Confidential` | grey, 9 pt |
| Footer | `Ref {{reference}} · Page` + PAGE field | the field is kept |

## Run it

Build once with `dotnet build DocuPatch.sln`, then generate the sample template (the
test writes the template, data, filled output and the error response):

```sh
DOCUPATCH_FILL_SAMPLE_DIR="$PWD/test_output/template-fill" \
  dotnet test DocuPatch.sln --filter FullyQualifiedName~TemplateFillTests
```

Fill it:

```sh
echo '{"tool":"fill","params":{"source":"test_output/template-fill/statement-template.docx","data_file":"examples/template-fill/data.json","output":"test_output/template-fill/statement.docx"}}' \
  | dotnet run --project DocuPatch --no-build -- --direct
```

Result (abridged):

```
✓ Filled template into .../statement.docx
  Placeholders filled: 18 (parts: word/document.xml, word/header1.xml, word/footer1.xml)
  Repeated row: 'items' -> 3 row(s) in word/document.xml
  Template unchanged: .../statement-template.docx
```

With incomplete data nothing is written and every gap is listed:

```sh
echo '{"tool":"fill","params":{"source":"test_output/template-fill/statement-template.docx","data_file":"examples/template-fill/data-missing.json","output":"test_output/template-fill/should-not-exist.docx"}}' \
  | dotnet run --project DocuPatch --no-build -- --direct
```

```
"code": "MISSING_TEMPLATE_DATA",
"message": "Template fill stopped: 6 problems. Nothing was written.
- missing: {{items.amount}} needs 'items[1].amount' (body, paragraph \"{{items.amount}}\", in the row for items[1])
- missing: {{client.contact}} needs 'client.contact' (body, paragraph \"Dear {{client.contact}},\")
- missing: {{date}} needs 'date' (body, ...)
- missing: {{reference}} needs 'reference' (body, ...)
- missing: {{company.name}} needs 'company.name' (header (word/header1.xml), ...)
- missing: {{reference}} needs 'reference' (footer (word/footer1.xml), ...)"
```

Add `"dryRun": true` to check a template against data without writing, and
`--json-output` for a machine-readable result. The dry run performs the whole fill in
memory, including the reopen check, so it finds every problem a real fill would.

## Inspect and export

Before building the data, ask the template what it needs (nothing is written):

```sh
echo '{"tool":"template","params":{"action":"inspect","source":"test_output/template-fill/statement-template.docx"}}' \
  | dotnet run --project DocuPatch --no-build -- --direct
```

The reply is JSON `{fields, schema, example}`. Here `items.description`, `items.qty` and
`items.amount` are used only in a table row, so `items` is reported as an inferred list
and flagged `AMBIGUOUS` (the schema accepts an array or a single object). Pass the
shape of your real data as `"data"` to settle it; only its structure is read, never its
values:

```sh
echo '{"tool":"template","params":{"action":"inspect","source":"test_output/template-fill/statement-template.docx","data":{"items":[]}}}' \
  | dotnet run --project DocuPatch --no-build -- --direct
```

To hand the template to someone who has no agent, export a kit into a new folder. The
source must be a real `.docx`:

```sh
echo '{"tool":"template","params":{"action":"export","source":"test_output/template-fill/statement-template.docx","output":"test_output/template-fill/statement-kit"}}' \
  | dotnet run --project DocuPatch --no-build -- --direct
python test_output/template-fill/statement-kit/generate.py --docupatch DocuPatch/bin/Debug/net10.0/DocuPatch.dll \
  examples/template-fill/data.json test_output/template-fill/kit-statement.docx
```

`generate.ps1` (PowerShell 7, `pwsh`) does the same. See the
[template tool](../../docs/USAGE.md#template-tool) for details and limits.
