# DocuPatch

**An AI-first engine for structured Word editing. No Microsoft Word required.**

DocuPatch gives AI agents explicit control over the structure and formatting of
existing `.docx` documents. Agents explore the document, identify stable targets,
and submit JSON commands to edit text, styles, numbering, tables, sections, and
other Word content. The engine validates and saves those commands as one atomic batch.

Developed over years of practical use, DocuPatch is built around the details that
matter when editing an existing document: finding the right element, understanding
its formatting, changing it deliberately, and checking for unintended changes.

It runs locally as an MCP server or through a direct command-line interface.
The engine edits the DOCX package itself using .NET XML and ZIP APIs; it requires
neither a Word installation nor Word automation, Microsoft Graph, or `python-docx`.

## Built for agents working with real documents

| What the agent needs | What DocuPatch provides |
| --- | --- |
| Understand the document before editing | Outline, targets, styles, lists, tables, links, and detailed content views |
| Refer to the same element through a sequence of edits | Stable paragraph and row IDs, relative positioning, and bookmark anchors for Markdown imports |
| Work with Word's structure and formatting | Paragraph styles, multilevel numbering definitions, sections, headers, footers, table grids, and merged cells |
| Make a local text change | Targeted replacement across text runs, preserving surrounding mixed formatting and checking structural boundaries |
| Repeat existing content | `copy` duplicates a paragraph, table, or whole block with its formatting, optionally with different text in each copy |
| Apply a coordinated change | Ordered command batches with all-or-nothing saving and a dry run through the same validation pipeline |
| Detect unintended changes | Fingerprints of protected elements, package-integrity checks, and source/output conflict detection |
| Fill an existing template | Markdown import profiles that map content roles to Word styles and placement anchors; or `{{placeholder}}` templates that are inspected, checked and filled from JSON, with no AI model involved |

The MCP interface has four tools: **`explore`**, **`help`**, **`edit`**, and **`template`**
(inspect, validate, fill and export `{{placeholder}}` templates; see the
[template tool](docs/USAGE.md#template-tool)).
The agent can discover document structure and command syntax as needed, then send
several edits together. The direct interface calls the same tools.

## See complete edits

Two fictional examples demonstrate different editing demands:

| Example | Requested changes | Structure and formatting retained |
| --- | --- | --- |
| [Contract amendment](examples/contract-amendment/README.md) | Change payment and delivery deadlines; revise a fee and its total | Numbered clauses, emphasized terms, definitions, a bookmark and REF field, pricing-table formatting, headers and footer |
| [Heavily formatted annual report](examples/annual-report/README.md) | Correct a quarterly result and its annual summaries; highlight the revised annual value | Custom styles, multilevel lists, merged and shaded tables, three portrait/landscape sections, section-specific headers, a footnote, bookmark, and page fields |

Each example includes before and after Word files, the exact JSON batch, and a
runnable walkthrough. Regression tests check the requested changes and compare all
other document structure and formatting. All content, organizations, and figures
are fictional. See the [example guide](examples/README.md).

## Install

Self-contained release archives bundle the .NET 10 runtime, libraries, and document
template. Users do not need to install .NET, Word, Python, or PowerShell to run them.

Choose the archive for your operating system and processor from
[GitHub Releases](https://github.com/docupatch/docupatch/releases):

| Platform | Archive targets |
| --- | --- |
| Windows | `win-x64`, `win-arm64` (`.zip`) |
| Linux with glibc | `linux-x64`, `linux-arm64` (`.tar.gz`) |
| macOS | `osx-x64` for Intel, `osx-arm64` for Apple Silicon (`.tar.gz`) |

Extract the entire archive and keep its files together. Launch `DocuPatch.exe` on
Windows or `DocuPatch` on macOS/Linux. Native OS prerequisites still apply. See
[distribution instructions](docs/DISTRIBUTION.md) for setup and update behavior,
and [release documentation](docs/RELEASING.md) for builds, checksums, and CI.

### 1. Allow the download to run

The archives are not signed yet, so Windows and macOS may warn about or block them.
Compare the archive with its `.sha256` file on the release page first, then:

- **Windows:** before extracting, right-click the `.zip`, choose **Properties**, tick
  **Unblock** if it is shown, and select **OK**. If SmartScreen still appears, choose
  **More info**, then **Run anyway**.
- **macOS:** after extracting, remove the quarantine flag from the folder:

  ```sh
  xattr -dr com.apple.quarantine ~/tools/docupatch-0.1.0-osx-arm64
  ```

On a managed computer, follow your organization's software policy.

### 2. Connect Claude or Codex

Use the full path to the program inside the extracted folder: `DocuPatch.exe` on
Windows, `DocuPatch` on macOS and Linux. The paths below are examples.

**Claude Code**

```sh
claude mcp add --scope user docupatch -- /home/user/tools/docupatch-0.1.0-linux-x64/DocuPatch
```

**Codex**

```sh
codex mcp add docupatch -- /home/user/tools/docupatch-0.1.0-linux-x64/DocuPatch
```

On Windows, put the path in quotes, for example
`"C:/tools/docupatch-0.1.0-win-x64/DocuPatch.exe"`.

**Claude Desktop**

Open **Settings > Developer > Edit Config**, add DocuPatch to
`claude_desktop_config.json`, then quit and reopen Claude Desktop:

```json
{
  "mcpServers": {
    "docupatch": {
      "command": "C:/tools/docupatch-0.1.0-win-x64/DocuPatch.exe",
      "args": []
    }
  }
}
```

If the file already has an `mcpServers` section, add the `docupatch` entry to it.

**Other MCP clients** need the same thing: a local (stdio) server whose command is the
full path to the program. Do not add `--direct` to an MCP connection. To prevent all
editing, add `--read-only` after the path, or use `"args": ["--read-only"]`.

### 3. Try it

Start a new chat and ask, using the full path to a document:

> Use DocuPatch to outline /home/user/Documents/report.docx.

The agent looks up command syntax itself with the `help` tool. DocuPatch saves to the
original file unless you ask for a separate output file, so keep a copy of anything
important.

## Build from source and run the examples

The current checkout requires the **.NET 10 SDK**, version 10.0.403 or later. Build from source:

```sh
git clone https://github.com/docupatch/docupatch.git
cd docupatch
dotnet build DocuPatch.sln
```

Run the included example from the repository root.

PowerShell:

```powershell
./examples/run-demo.ps1 -Example contract-amendment
./examples/run-demo.ps1 -Example annual-report
```

The script explores the source, validates a dry run, then writes a separate result
under `test_output/<example>/`. It checks that the source is unchanged and
that the dry run writes no file. It needs only PowerShell and the .NET SDK.
For Bash or individual JSON requests, see the [example guide](examples/README.md).

### Connect a source build

Build once, then configure your client's stdio MCP connection to launch the built
DLL. Use an absolute path; do not add `--direct` to an MCP connection.

```json
{
  "mcpServers": {
    "docupatch": {
      "command": "dotnet",
      "args": ["/absolute/path/to/docupatch/DocuPatch/bin/Debug/net10.0/DocuPatch.dll"]
    }
  }
}
```

This is the common JSON configuration shape; the enclosing configuration depends
on your client. On Windows, use a path such as
`C:/src/docupatch/DocuPatch/bin/Debug/net10.0/DocuPatch.dll`.
For enforced read-only operation, append `--read-only` to `args`.

### Call the same tools directly

```sh
echo '{"tool":"help"}' | dotnet run --project DocuPatch --no-build -- --direct
```

Direct mode reads one JSON request per input line. Tool results go to stdout and
logs go to stderr. `--help` lists the options. Add `--json-output` for structured edit results, or `--read-only`
to disable edits. See [direct-mode usage](DEV_TESTING.md).

## Validation and compatibility

- **Atomic batches:** if a command or validation check fails, none of the batch's
  edits are published. Dry runs execute and validate the candidate package without
  publishing it.
- **Targeted preservation:** checks cover protected elements and package integrity.
  Whole-paragraph replacement retains common run formatting; targeted replacement
  preserves surrounding mixed formatting. Ambiguous operations are rejected.
- **Layout guard:** `preserveLayout` rejects explicit layout and formatting changes.
  Replacement text can still reflow and change pagination.
- **Track Changes:** pass `trackChanges: true` to record edits as Word tracked
  changes, beside any that are already there. Documents with pending changes, or with
  tracking on, can be edited only this way. Edits Word cannot track, such as changes to
  styles or table columns, are refused. See [USAGE](docs/USAGE.md#tracked-changes-and-comments).
- **Document IDs:** missing or duplicate paragraph/row IDs can require explicit
  `repair_missing_ids`, followed by another exploration.
- **Size limits:** packages with an XML part over 128 MB uncompressed, or elements
  nested over 1,000 deep, are refused.
- **Rendering:** successful validation does not establish identical visual layout
  or full OOXML schema conformance. DocuPatch is not a Word rendering engine.
- **Local access:** the server runs with its process's filesystem permissions.
  Remote image commands can fetch URLs; editing a local document does not require
  uploading it to a document service. Your AI client's handling of tool results is
  separate from DocuPatch.

For save recovery behavior, Markdown support, and detailed editing examples, see
the [usage reference](docs/USAGE.md). Use `help(command="...")` for command-specific
options and restrictions.

## Development

```sh
dotnet test DocuPatch.sln
dotnet pack DocuPatch/DocuPatch.csproj
```

- [Usage reference and development launcher](docs/USAGE.md)
- [Direct-mode testing](DEV_TESTING.md)
- [Detailed specification](spec.md)

## Contributing and community

See the [contribution guide](CONTRIBUTING.md) for development setup, tests, and
safe synthetic document reproductions. Use the repository's bug and feature
templates for issues, and follow the [Code of Conduct](CODE_OF_CONDUCT.md).
Report vulnerabilities privately using the [security policy](SECURITY.md).

Licensed under the [MIT License](LICENSE).
