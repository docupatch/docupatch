# DocuPatch Dev Testing

Test DocuPatch tools during development without an MCP client.

## Quick Start

```
echo '{"tool":"help"}' | dotnet run --project DocuPatch -- --direct
```

This pipes a JSON command to DocuPatch in direct mode. The `--direct` flag bypasses the MCP protocol and accepts raw JSON.

Use `--direct --read-only` to keep exploration available while enforcing that every
edit request fails with `READ_ONLY_MODE`.

## How It Works

- **Input**: JSON commands via stdin, one per line
- **Output**: JSON responses to stdout, debug logs to stderr
- **Cache**: Preserved between commands (IDs stay stable)
- **Track Changes**: Explorable in automatic read-only current/final view; edits are rejected
- **Exit**: EOF or Ctrl+C

## Request Format

```json
{
  "tool": "tool_name",
  "params": { ... }
}
```

## Response Format

```json
{
  "ok": true,
  "result": "...",
  "metadata": {
    "tool": "tool_name",
    "execution_time_ms": 12.3
  }
}
```

On error:
```json
{
  "ok": false,
  "result": "error details...",
  "error_info": {
    "code": "ERROR_CODE",
    "message": "...",
    "suggestion": "..."
  }
}
```

## Available Tools

Use `{"tool":"help"}` to see current tools and their parameters.

## Safe Commands for Auto-Approval

These commands are **read-only** and safe to auto-approve:

```json
{"tool":"help"}
{"tool":"help","params":{"topic":"explore"}}
{"tool":"help","params":{"topic":"edit"}}
{"tool":"explore","params":{"source":"path/to/doc.docx"}}
{"tool":"explore","params":{"source":"path/to/doc.docx","view":"targets"}}
```

When Track Changes is enabled or tracked revisions exist, `explore` prepends a
read-only warning. The same document remains non-editable even after it has entered
the shared cache.

## Commands That Modify Files

These require review before approval:

```json
{"tool":"edit","params":{"source":"doc.docx","commands":[...]}}
{"tool":"edit","params":{"source":"new.docx","template":"blank","commands":[...]}}
{"tool":"edit","params":{"source":"doc.docx","output":"repaired.docx","commands":[{"repair_missing_ids":true}]}}
```

Work with a template's `{{placeholders}}` through the `template` tool (the template is
never written; missing data writes nothing). See
[docs/USAGE.md](docs/USAGE.md#template-tool):
```json
{"tool":"template","params":{"action":"inspect","source":"template.docx"}}
{"tool":"template","params":{"action":"inspect","source":"template.docx","data":{"items":[]}}}
{"tool":"template","params":{"action":"validate","source":"template.docx","data_file":"data.json"}}
{"tool":"template","params":{"action":"fill","source":"template.docx","data_file":"data.json","output":"filled.docx"}}
{"tool":"template","params":{"action":"fill","source":"template.docx","data_file":"data.json","output":"filled.docx","dryRun":true}}
{"tool":"template","params":{"action":"export","source":"template.docx","output":"template-kit"}}
```
`fill` is also a direct-mode alias for template action `fill` (not offered over MCP):
```json
{"tool":"fill","params":{"source":"template.docx","data_file":"data.json","output":"filled.docx"}}
```

Parameter names match the MCP schema (`dryRun`, `preserveLayout`, `includeUnused`);
`dry_run`, `preserve_layout`, and `include_unused` are accepted too; giving both spellings
of one parameter is an error. Requests are read and responses written as UTF-8. Unknown parameters
are rejected, and explore rejects parameters the chosen view does not use (for example
`page` outside `view:"full"`).

Use `dryRun` to validate without saving:
```json
{"tool":"edit","params":{"source":"doc.docx","commands":[...],"dryRun":true}}
{"tool":"edit","params":{"source":"doc.docx","commands":[{"repair_missing_ids":true}],"dryRun":true}}
```

Preflight a Markdown import through a reusable template profile:
```json
{"tool":"edit","params":{"source":"doc.docx","commands":[{"import_markdown":"report.md","profile":"report-profile.json"}],"dryRun":true}}
```

The profile may use a stable Word bookmark anchor such as
`"replace_target":"bookmark:ReportBody"` and a `styles` object that maps Markdown
roles to exact Word style IDs. Run `explore` with `view:"styles"` to discover them.

Use `preserveLayout` for content-only work on an existing template:
```json
{"tool":"edit","params":{"source":"doc.docx","commands":[{"edit":"PARA_ID","text":"Replacement"}],"preserveLayout":true}}
```

This guard rejects explicit layout and formatting commands. It does not promise
unchanged pagination because replacement text can reflow. A successful edit result is
sufficient validation unless the user explicitly requests separate visual QA; do not
automatically render, convert, or open/resave the document in an office application.

## Tips

- **Debug logs** go to stderr, JSON output goes to stdout
- **Cache persists** between commands - explore, edit, explore again without re-parsing
- **Auto-rebuild**: `dotnet run` rebuilds on code changes
- **Multiple commands**: Pipe multiple lines for sequential execution
