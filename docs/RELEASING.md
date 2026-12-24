# Building and releasing DocuPatch

## Requirements

Source builds use the .NET 10 SDK selected by `global.json`. Release scripts require
PowerShell 7. Archive validation uses Python 3's standard library. These are build
and verification requirements; the resulting application needs none of those tools
installed on the user's machine.

Package versions and hashes are committed in `packages.lock.json` for both projects.
The application also has one lock file per release runtime under `DocuPatch/locks/`.
CI restores in locked mode and treats reported NuGet vulnerabilities as errors.
Development scripts no longer disable NuGet auditing.

## Build a self-contained archive

Run on the target operating system, from the repository root:

```powershell
dotnet restore DocuPatch.sln --locked-mode
dotnet test DocuPatch.sln -c Release --no-restore
./scripts/publish-release.ps1 -RuntimeIdentifier win-x64
```

Supported targets: `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`,
and `osx-arm64`. The default version comes from the application project. Override
it with `-Version 0.1.0-rc.1`, for example. Use `-OutputDirectory <path>` to select
another destination. Existing archive names are refused, not overwritten.

Outputs under `dist/releases/`:

- `docupatch-<version>-<rid>.zip` for Windows, or `.tar.gz` for macOS/Linux.
- A companion `.sha256` file containing the SHA-256 checksum and archive filename.

Each archive contains a single named directory with the executable, required
libraries, .NET runtime, `Templates/blank.docx`, usage instructions, and license
notices. Keep that directory intact. This is a self-contained folder deployment,
not a single-file, trimmed, or Native AOT build. Reflection-based MCP registration
and JSON command handling remain available without trimming assumptions.

The publisher stages files in a unique `dist/publish/` subdirectory and retains it
for inspection. On Unix it uses `tar` to preserve executable permissions; archives
must be built on their target OS family. CI builds and runs each architecture on a
matching native runner. Linux targets glibc distributions supported by .NET 10;
Alpine/musl is not included. Release binaries are currently unsigned on Windows and
not notarized on macOS.

## Verify the actual archive

```powershell
./scripts/check-release.ps1 -Archive dist/releases/docupatch-0.2.0-win-x64.zip
```

This verifies the checksum, extracts into a new `dist/verify/` directory, and runs
the extracted executable. Use `-PythonExecutable <path>` if Python is not on PATH.
The checks exercise direct-mode document creation, bundled-template lookup from an
unrelated working directory, an actual MCP stdio handshake, tool schemas, help,
snake-case dry runs, unknown/duplicate argument rejection, successful editing,
failure flags, and enforced read-only mode. The runtime configuration must identify
a self-contained deployment; .NET environment roots point at an empty directory.

For development, the same protocol check can run a built DLL:

```sh
python3 scripts/smoke-test.py DocuPatch/bin/Debug/net10.0/DocuPatch.dll
```

## GitHub workflows

`CI` runs on branch pushes, pull requests, or manual dispatch. It restores and tests
on Windows x64, Linux x64, and macOS ARM64, checks NuGet tool packaging, then builds
and smoke-tests self-contained archives. Successful archives are retained as workflow
artifacts for seven days.

The release workflow runs on a pushed version tag such as `v0.1.0` or `v0.1.0-rc.1`.
It runs the test suite and extracted-archive checks on all six native targets before
creating a **draft GitHub release** with archives, per-file checksums, and a combined
`SHA256SUMS`. The tag supplies the packaged version. Rerunning a tag can refresh its
draft assets, but cannot overwrite an already-published release. No NuGet package
is uploaded automatically.

To prepare a release after committing and reviewing the changes:

```sh
git tag v0.1.0
git push origin v0.1.0
```

Review the generated draft and publish it when ready. Committing these workflow
files alone does not publish a release or change repository visibility.

## Dependency and runtime updates

After changing package versions, intentionally regenerate all locks:

```powershell
dotnet restore DocuPatch.sln --force-evaluate
foreach ($rid in @('win-x64','win-arm64','linux-x64','linux-arm64','osx-x64','osx-arm64')) {
    dotnet restore DocuPatch/DocuPatch.csproj -p:RuntimeIdentifier=$rid --force-evaluate
    if ($LASTEXITCODE -ne 0) { throw "Restore failed: $rid" }
}
dotnet restore DocuPatch.sln --locked-mode
```

Review the lock changes and upstream license notices. Rerun tests and release
checks. Update `global.json` for SDK servicing updates and rebuild the release
archives to deliver newer runtime patches. A self-contained application does not
use a newer globally installed .NET runtime automatically.

The NuGet development-tool route remains available via `dotnet pack`; it requires
an appropriate installed .NET runtime and is separate from self-contained downloads.
