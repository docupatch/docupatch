# DocuPatch

AI-first editing of structured Word documents through MCP or JSON commands.

This archive contains the application, its .NET runtime, libraries, and blank
document template. No .NET SDK, separate .NET runtime, Word, Python, or PowerShell
installation is needed to run it. Keep the extracted folder intact.

## Connect an MCP client

Configure a stdio MCP server with the absolute path to the executable:

```json
{
  "mcpServers": {
    "docupatch": {
      "command": "C:/tools/docupatch/DocuPatch.exe",
      "args": []
    }
  }
}
```

On macOS and Linux use the `DocuPatch` executable (no `.exe`), for example
`/home/user/tools/docupatch/DocuPatch`. Configuration placement depends on your MCP
client. Do not add `--direct` to an MCP connection. Add `--read-only` to the arguments
to disable edits. Use absolute document paths when the client's working directory
is unknown. The server runs with the permissions of the launching user.

## Direct mode

PowerShell on Windows:

```powershell
'{"tool":"help"}' | ./DocuPatch.exe --direct
```

Bash on macOS or Linux:

```sh
echo '{"tool":"help"}' | ./DocuPatch --direct
```

Direct mode reads one JSON request per line. Add `--json-output` for structured edit
results. Logs go to stderr; stdout is reserved for tool responses or MCP transport.

## Platform and updates

Choose the archive for your operating system and processor. Linux archives target
glibc-based distributions supported by .NET 10, not Alpine/musl. Native operating
system prerequisites still apply. macOS builds are not notarized and Windows builds
are not Authenticode-signed; follow your organization's software policy.

Self-contained releases include a particular runtime patch. Update DocuPatch to
receive a newer bundled runtime; installing a newer system .NET runtime does not
patch these files. Close running DocuPatch sessions and extract a new release to a
separate folder, then update the client's executable path. Retain the previous
folder if you need to roll back.

Documentation, source, and examples: https://github.com/docupatch/docupatch

DocuPatch's license is in `LICENSE`. Upstream license texts and notices are in
`THIRD-PARTY-NOTICES.md` and `licenses/`.
