# Runnable document examples

These examples use synthetic documents with no real client, employer, or personal
information. Each folder contains a `before.docx`, a visually checked `after.docx`,
the exact `edit.json` request, and an `expected.json` regression manifest.

- [Contract amendment](contract-amendment/README.md): precise clause and pricing changes.
- [Annual report](annual-report/README.md): edits across a heavily formatted document.
- [Template fill](template-fill/README.md): fill `{{placeholders}}` from JSON, including
  headers/footers and repeated table rows (`template` tool, `fill` action).

## Run an example

From the repository root, with the .NET 10 SDK (10.0.403 or later) and PowerShell installed:

```powershell
./examples/run-demo.ps1 -Example contract-amendment
./examples/run-demo.ps1 -Example annual-report
```

The script builds DocuPatch, explores the source, runs a dry run, applies the batch,
and explores the result. Each run gets a fresh output directory under
`test_output/<example>/`, including JSON responses and logs. It checks that no file
is created by the dry run and that the source bytes remain unchanged.

To use an AI client, provide the request in the individual example's README and the
absolute path to its `before.docx`. Ask the agent to explore first, inspect the
relevant structures, validate a dry run, and save a separate copy. Over MCP, the
`params` object in `edit.json` is the argument to `edit`; the outer `tool`/`params`
wrapper is for direct mode. Use absolute source and output paths if the client's
working directory is unknown.

## Individual requests

Build once with `dotnet build DocuPatch.sln`. Direct mode reads one JSON request per
line. For example, this works in PowerShell and Bash:

```sh
echo '{"tool":"explore","params":{"source":"examples/contract-amendment/before.docx","view":"full"}}' | dotnet run --project DocuPatch --no-build -- --direct
```

Use `view:"lists"`, `view:"tables"`, or `view:"styles"` for detailed inspection.

PowerShell:

```powershell
$example = 'contract-amendment' # or 'annual-report'
New-Item -ItemType Directory -Force "test_output/$example" | Out-Null
$request = Get-Content "examples/$example/edit.json" -Raw | ConvertFrom-Json
$request.params | Add-Member -NotePropertyName dryRun -NotePropertyValue $true
$request | ConvertTo-Json -Depth 30 -Compress | dotnet run --project DocuPatch --no-build -- --direct --json-output
# Check ok:true and result.validation.safety_checks_passed:true before saving.
$request.params.dryRun = $false
$request | ConvertTo-Json -Depth 30 -Compress | dotnet run --project DocuPatch --no-build -- --direct --json-output
```

Bash (requires `jq` to compact the JSON):

```sh
example=contract-amendment # or annual-report
mkdir -p "test_output/$example"
jq -c '.params.dryRun = true' "examples/$example/edit.json" | dotnet run --project DocuPatch --no-build -- --direct --json-output
# Check ok:true and result.validation.safety_checks_passed:true before saving.
jq -c '.params.dryRun = false' "examples/$example/edit.json" | dotnet run --project DocuPatch --no-build -- --direct --json-output
```

These individual commands create `test_output/<example>/after.docx`; to run them again,
add `"overwrite": true` to the params (for example `.params.overwrite = true` in the `jq`
filter), since an existing output is replaced only when asked. The complete PowerShell script uses a fresh directory instead.
The request IDs belong to the supplied input file. Re-explore if using another file.

## Verification and regeneration

```sh
dotnet test DocuPatch.sln --filter FullyQualifiedName~LaunchExampleTests
```

Tests exercise the exact published requests, dry runs, successful saves, reopening,
and rollback after a later command fails, with both new and existing destinations.
They compare every non-body package part byte for byte and the body XML after
allowing only the requested paragraph changes and cell shading. Paragraph and run
formatting are checked separately. The regenerated output must match the visually
reviewed output fixture.

Both source and result files were exported and visually inspected in Microsoft Word
without resaving the DOCX files. Word is used only for that visual check; it is not
needed to run DocuPatch or these examples. Rendering can vary with fonts and software.

[build-examples.py](build-examples.py) generates both input files and applies their
edits using DocuPatch itself. It uses Python's standard library to invoke the engine,
read IDs from the fixture XML, and write requests and test manifests; it does not
use a separate document-authoring library. After building DocuPatch, run:

```sh
python3 examples/build-examples.py
```

This optional maintenance step needs Python 3. It writes to a fresh directory in
`test_output/` and prints its location. Regenerated IDs differ, so replace each
example's DOCX, request, and manifest together if adopting a regenerated fixture.
Do not copy the generated logs or response JSON into the public example folders:
those diagnostic files include local filesystem paths.
