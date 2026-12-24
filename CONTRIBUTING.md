# Contributing to DocuPatch

Bug reports, focused fixes, documentation improvements, and reproducible document
examples are welcome. Participation follows the [Code of Conduct](CODE_OF_CONDUCT.md).
Report vulnerabilities privately using the [security policy](SECURITY.md).

## Getting started

Check existing issues and pull requests before starting. For a substantial change
to command syntax, supported document structures, or save behavior, open an issue
to discuss the approach first. Fork the repository, clone your fork, and create a
branch for your change.

Source builds require the .NET 10 SDK selected by [global.json](global.json).
From the repository root:

```sh
dotnet restore DocuPatch.sln --locked-mode
dotnet build DocuPatch.sln -c Release --no-restore
dotnet test DocuPatch.sln -c Release --no-build --no-restore
```

Microsoft Word is not required to build or test the engine. PowerShell 7 is needed
for release scripts; Python 3 is used by the optional protocol smoke checks
and example builder. Self-contained release users do not need those development tools.

## Project layout

| Path | Purpose |
| --- | --- |
| `DocuPatch/Tools/` | MCP tools, strict arguments, and discoverable command help |
| `DocuPatch/Commands/` | Document-editing command handlers |
| `DocuPatch/Engine/` | Reading, validation, preservation checks, caching, and saving |
| `DocuPatch/Views/` | Document exploration output |
| `DocuPatch/Models/`, `DocuPatch/Parsing/`, `DocuPatch/Import/` | Command models, inline syntax, and Markdown import |
| `DocuPatch.Tests/` | Regression and integration tests |
| `examples/` | Synthetic before/after documents and runnable requests |
| `scripts/` | Development launchers, packaging, and release verification |

Read the relevant parts of the [specification](spec.md) before changing engine
behavior. The [usage reference](docs/USAGE.md) and [direct-mode guide](DEV_TESTING.md)
describe the public interfaces.

## Making changes

- Follow the surrounding C# style and existing command/engine boundaries.
- Use `ILogger<T>` for diagnostics. Reserve stdout for MCP transport or direct-mode
  responses; logs belong on stderr.
- Reject unknown or ambiguous command input with an actionable error.
- Preserve atomic saving, dry-run validation, read-only enforcement, and conflict
  detection. A failed batch must not publish earlier commands from that batch.
- Preserve unrelated document content, formatting, relationships, and package parts.
  Shared styles or numbering definitions can affect multiple elements; document
  those effects explicitly.
- Update command help, the specification, and user documentation alongside changes
  to syntax or behavior.
- Keep dependencies and their locks intentional. See the [release guide](docs/RELEASING.md)
  for updating all runtime-specific lock files and reviewing license notices.

Use descriptive commit messages, for example:

```text
fix: preserve merged-cell formatting when inserting a row
test: cover rollback after a failed paragraph edit
docs: clarify the preserveLayout guard
```

Prefixes such as `feat:`, `fix:`, `docs:`, `refactor:`, `test:`, and `chore:` help
readers identify the purpose of a change.

## Testing your changes

For an engine fix, add a regression that reproduces the failure and checks the
saved document, including relevant XML, relationships, or unchanged package parts.
Test rejection and rollback when the change affects validation or saving. Reopen
the result with fresh services when cache behavior could hide a defect.

Run the test suite before submitting code changes. For MCP transport or argument
changes, also run the protocol check against the Release build:

```sh
python3 scripts/smoke-test.py DocuPatch/bin/Release/net10.0/DocuPatch.dll
```

The [example guide](examples/README.md) explains the document walkthroughs and
preservation assertions. If a change affects visual layout, inspect rendered
before/after copies and record the renderer and fonts used. Do not resave a fixture
in Word merely to render it; resaving can change the package being tested. Passing
XML checks alone does not establish identical pagination or appearance.

For packaging changes, follow the extracted-archive checks in the [release guide](docs/RELEASING.md).
Documentation-only changes need link and example review, not a new engine test.
CI checks Windows, Linux, and macOS; note any platform checks you could not run locally.

## Safe reproductions and fixtures

Create a small synthetic document that retains the structure needed to reproduce
the issue. Start with the bundled blank template or an existing synthetic example.
Include the exact JSON request and expected result. IDs must match the supplied
document; re-explore after changing the fixture.

Do not upload client, employer, personal, or confidential documents. Replacing the
visible text is not sufficient: DOCX packages can retain author/editor/company
metadata, comments, revisions, hidden text, external links, embedded objects, and
thumbnails. Inspect the entire package before sharing it. Redact identifying paths,
credentials, and private URLs from logs and screenshots too.

Keep generated logs, build output, and local configuration out of commits.

## Pull requests

Keep each pull request focused. Explain the trigger, previous behavior, resulting
behavior, and validation performed. Use the [PR template](.github/PULL_REQUEST_TEMPLATE.md),
link a related issue when applicable, and describe any compatibility or preservation
limitations. Include screenshots for visual changes when they help reviewers.

Review checks focus on correctness, preservation of unrelated content, useful
errors, tests appropriate to the change, and documentation that matches behavior.

## Bugs, features, and questions

Use the [bug report template](.github/ISSUE_TEMPLATE/bug_report.md) for reproducible
defects and the [feature request template](.github/ISSUE_TEMPLATE/feature_request.md)
for proposed capabilities. Include the DocuPatch version or commit, OS/architecture,
installation method, and whether the issue occurs over MCP or in direct mode.
Use an issue for usage questions if the documentation does not answer them.

Security findings belong in the private channel described in [SECURITY.md](SECURITY.md).
