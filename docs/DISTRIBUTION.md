# DocuPatch

Lets Claude, Codex and other AI agents edit Word documents precisely, with tracked
changes and comments, and leave everything else alone.

This archive contains the application, its .NET runtime, libraries, and blank
document template. No .NET SDK, separate .NET runtime, Word, Python, or PowerShell
installation is needed to run it. Keep the extracted folder intact.

## 1. Allow the download to run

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

## 2. Connect Claude or Codex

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

## 3. Try it

Start a new chat and ask, using the full path to a document:

> Use DocuPatch to outline /home/user/Documents/report.docx.

The server runs with the permissions of the launching user.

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
