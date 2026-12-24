#Requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$Archive,
    [string]$PythonExecutable = $(if ($IsWindows) { 'python' } else { 'python3' }),
    # Optional .nupkg from `dotnet pack`; checked with .NET zip APIs, so no nuget/dotnet pack is needed here.
    [string]$NuGetPackage
)
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$Archive = (Resolve-Path -LiteralPath $Archive).Path
$expected = (Get-Content -LiteralPath ($Archive + '.sha256') -Raw).Split(' ')[0].Trim()
if ($expected -notmatch '^[0-9a-fA-F]{64}$' -or (Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash -ne $expected) {
    throw 'Release archive checksum mismatch.'
}
$destination = Join-Path $repoRoot ('dist/verify/' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $destination | Out-Null
if ($Archive.EndsWith('.zip')) {
    Expand-Archive -LiteralPath $Archive -DestinationPath $destination
} elseif ($Archive.EndsWith('.tar.gz')) {
    & tar -xzf $Archive -C $destination
    if ($LASTEXITCODE -ne 0) { throw 'Could not extract release archive.' }
} else { throw 'Expected .zip or .tar.gz archive.' }
$folders = @(Get-ChildItem -LiteralPath $destination -Directory)
if ($folders.Count -ne 1) { throw 'Expected one top-level release folder.' }

# License files that must ship byte-for-byte: LICENSE, THIRD-PARTY-NOTICES.md and every licenses/*.txt.
# Relative names use '/', matching zip/nupkg entry names; Join-Path is used for on-disk paths.
$licenseFiles = @('LICENSE', 'THIRD-PARTY-NOTICES.md') +
    @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'licenses') -File -Filter '*.txt' | Sort-Object Name | ForEach-Object { 'licenses/' + $_.Name })
if ($licenseFiles.Count -lt 3) { throw 'No licenses/*.txt found in the source tree.' }
$sourceHash = @{}
foreach ($name in $licenseFiles) {
    $path = $repoRoot
    foreach ($part in $name.Split('/')) { $path = Join-Path $path $part }
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Source license file missing: $name" }
    $sourceHash[$name] = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
}
$problems = @()
foreach ($name in $licenseFiles) {
    $path = $folders[0].FullName
    foreach ($part in $name.Split('/')) { $path = Join-Path $path $part }
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { $problems += "archive missing $name"; continue }
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $sourceHash[$name]) { $problems += "archive differs from source: $name" }
}
if ($NuGetPackage) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $NuGetPackage).Path)
    try {
        foreach ($name in $licenseFiles) {
            $entry = $zip.Entries | Where-Object { $_.FullName.Replace('\', '/') -ceq $name } | Select-Object -First 1
            if (-not $entry) { $problems += "nupkg missing $name"; continue }
            $stream = $entry.Open()
            try { $actual = [BitConverter]::ToString([Security.Cryptography.SHA256]::HashData($stream)).Replace('-', '') }
            finally { $stream.Dispose() }
            if ($actual -ne $sourceHash[$name]) { $problems += "nupkg differs from source: $name" }
        }
    } finally { $zip.Dispose() }
}
if ($problems.Count -gt 0) { throw ('License file check failed: ' + ($problems -join '; ')) }
Write-Host "Verified $($licenseFiles.Count) license files in the archive$(if ($NuGetPackage) { ' and nupkg' })."

$binary = if ($IsWindows) { 'DocuPatch.exe' } else { 'DocuPatch' }
$executable = Join-Path $folders[0].FullName $binary
& $PythonExecutable (Join-Path $PSScriptRoot 'smoke-test.py') $executable
if ($LASTEXITCODE -ne 0) { throw 'Extracted release smoke test failed.' }
Write-Host "Verified archive: $Archive"
