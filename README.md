# DocuPatch

**Precise Word editing for AI agents.**

DocuPatch is a local MCP server that lets Claude, Codex and other AI agents work on your
existing `.docx` files. The agent changes what you asked for, and the rest of the document
stays as it was: styles, numbering, tables, headers, footnotes and cross-references. It can
make its edits as tracked changes and answer the comments in the margin.

It runs on Windows, macOS and Linux and does not need Microsoft Word.

## What you can ask for

Once it is [connected](#install), you ask in plain words:

> Change the payment deadline in contract.docx to 45 days, as tracked changes.

> Answer Jordan's comments, make the edits they ask for, and resolve the ones that are done.

> Reject Jordan's changes in this draft and accept everyone else's.

> Correct North's Q4 figure in the annual report, then fix every total that depends on it.

> Put this Markdown draft into our report template, using the template's own styles.

## What makes it good

### The agent sees the document the way Word does

A `.docx` is a large pile of XML. Read as plain text, it loses its structure. DocuPatch
shows the agent a short outline first, then whatever detail it asks for. Every paragraph
and table row has an ID, and each view says where its formatting comes from:

```text
[1AF3B1DE] Paragraph
  Style: ListParagraph (based on Normal, left: 0.50in, after: 8pt, 11pt)
  Indent: 0.3" hang:0.3" ← numbering (numId:1, level:0)
  Content:
    "Payment. Invoices are payable within "
    [bold] "30 calendar days"
    " of receipt. The invoice must identify the applicable ser..."
  List: numbered (decimal), level=0 → 1.
```

So the agent can tell that the deadline is bold, that the "1." is real numbering, and that
the indent comes from the list and not the style. The outline of this two-page example
contract is about 1,500 characters; its body XML is over 19,000.

### It edits your document instead of rebuilding it

Edits go into the original file's own structure. Changing "30" to "45" keeps the bold, and
nothing is converted to another format and back. After each batch of edits, DocuPatch
checks that the paragraphs and rows it was not asked to touch are unchanged:

```text
✓ 2/2 commands applied
  → reviewed.docx
  2 tracked changes recorded

Protected: 36 elements verified unchanged
```

### All of it works, or nothing is saved

If one edit in a batch fails, the file is left alone. Ambiguous requests are refused, not
guessed at, and the error tells the agent what to do next. The agent can also do a dry run,
which performs every check without saving.

### Tracked changes hold up in a real review

Edits can be recorded under a name you choose, next to changes other people have already
made, which keep their authors and dates. Before saving, DocuPatch checks both outcomes:
rejecting its changes must give back the original, and accepting them must give the edited
text. If either check fails, nothing is saved.

The agent can also list pending changes, accept or reject them one at a time or by author,
and add, answer, resolve and reopen comments.

### It knows the awkward parts of Word

Lists that restart on their own, indents that ignore the style, tables that break when a
column goes missing: most trouble in Word files comes from rules Word never shows you.
DocuPatch follows those rules, points out list and table problems, and explains them to the
agent through built-in help. The agent looks things up as it needs them, so you don't have
to teach it.

## What it can edit

| Area | Includes |
| --- | --- |
| Text | Edit, find and replace, move, copy and delete, keeping mixed formatting |
| Review | Tracked changes, accept and reject, comments and replies |
| Styles and lists | Create, change and apply styles; multilevel numbering; list cleanup |
| Tables | Rows, columns, cells, merges, widths, borders, shading and captions |
| Layout | Sections, page size and orientation, headers, footers, page breaks, watermarks |
| References | Footnotes, endnotes, bookmarks, links, fields, tables of contents |
| Other content | Images, equations, checkboxes, document properties |
| New documents | From a blank page, from one of your templates, or from Markdown |

For documents you produce repeatedly, there is also a [template tool](docs/TEMPLATES.md)
that fills `{{placeholders}}` from data.

## See complete edits

| Example | What changes | What has to survive |
| --- | --- | --- |
| [Contract amendment](examples/contract-amendment/README.md) | Two deadlines, a fee and its total | Numbered clauses, bold terms, a cross-reference, the pricing table |
| [Annual report](examples/annual-report/README.md) | A quarterly result and every figure based on it | Custom styles, multilevel lists, merged tables, portrait and landscape sections, a footnote |

Each has before and after Word files, and tests confirm that nothing else changed. The
documents are fictional.

## Install

Download the archive for your system from
[GitHub Releases](https://github.com/docupatch/docupatch/releases). Everything it needs is
included.

| Platform | Archive targets |
| --- | --- |
| Windows | `win-x64`, `win-arm64` (`.zip`) |
| Linux with glibc | `linux-x64`, `linux-arm64` (`.tar.gz`) |
| macOS | `osx-x64` for Intel, `osx-arm64` for Apple Silicon (`.tar.gz`) |

Extract the whole archive and keep its files together. To update later, extract the new
version and change the path in your client's settings. See the
[distribution notes](docs/DISTRIBUTION.md) for system requirements.

### 1. Allow the download to run

The archives are not signed yet, so Windows and macOS may warn about or block them.
Compare the archive with its `.sha256` file on the release page first, then:

- **Windows:** before extracting, right-click the `.zip`, choose **Properties**, tick
  **Unblock** if it is shown, and select **OK**. If SmartScreen still appears, choose
  **More info**, then **Run anyway**.
- **macOS:** after extracting, remove the quarantine flag from the folder:

  ```sh
  xattr -dr com.apple.quarantine ~/tools/docupatch-0.2.0-osx-arm64
  ```

On a managed computer, follow your organization's software policy.

### 2. Connect Claude or Codex

Use the full path to the program inside the extracted folder: `DocuPatch.exe` on
Windows, `DocuPatch` on macOS and Linux. The paths below are examples.

**Claude Code**

```sh
claude mcp add --scope user docupatch -- /home/user/tools/docupatch-0.2.0-linux-x64/DocuPatch
```

**Codex**

```sh
codex mcp add docupatch -- /home/user/tools/docupatch-0.2.0-linux-x64/DocuPatch
```

On Windows, put the path in quotes, for example
`"C:/tools/docupatch-0.2.0-win-x64/DocuPatch.exe"`.

**Claude Desktop**

Open **Settings > Developer > Edit Config**, add DocuPatch to
`claude_desktop_config.json`, then quit and reopen Claude Desktop:

```json
{
  "mcpServers": {
    "docupatch": {
      "command": "C:/tools/docupatch-0.2.0-win-x64/DocuPatch.exe",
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

## Good to know

- **It saves over the original** unless you ask for a separate file. An edit that fails
  leaves the original as it was.
- **It does not draw pages.** DocuPatch checks structure, not appearance, so look at
  important documents in Word before you send them. New text can still move page breaks.
- **Some edits can't be tracked**, such as adding table columns, merging cells or changing
  a style. DocuPatch refuses these when tracking is on instead of making them silently.
  See [the full list](docs/USAGE.md#tracked-changes-and-comments).
- **Tracked changes have been checked in Word for the web and LibreOffice**, but not yet in
  desktop Word. Please report anything that opens badly.
- **Changing a shared style or list** affects everything that uses it, as it does in Word.
- **Your documents stay on your computer** as far as DocuPatch is concerned. Your AI client
  still sends what the agent reads to its model provider. DocuPatch only goes online if an
  edit inserts an image from a web address.
- **It can open any file you can.** Add `--read-only` to turn off all editing.

## Documentation

- [Usage reference](docs/USAGE.md): editing, tracked changes, comments, Markdown import,
  saving and recovery
- [Template tool](docs/TEMPLATES.md)
- [Examples](examples/README.md)
- [Command line use without an AI client](DEV_TESTING.md)
- [Detailed specification](spec.md)

## Build from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), version
10.0.403 or later.

```sh
git clone https://github.com/docupatch/docupatch.git
cd docupatch
dotnet build DocuPatch.sln
dotnet test DocuPatch.sln
```

To use your build, set the client's command to `dotnet` with the full path to
`DocuPatch/bin/Debug/net10.0/DocuPatch.dll` as its argument. The
[example guide](examples/README.md) shows how to run the examples.

## Contributing

DocuPatch comes out of years of practical use on real documents, and awkward ones are the
best bug reports. The [contribution guide](CONTRIBUTING.md) explains how to share a
problem file safely. Please follow the [Code of Conduct](CODE_OF_CONDUCT.md), and report
security problems privately through the [security policy](SECURITY.md).

Licensed under the [MIT License](LICENSE).
