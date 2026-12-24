#Requires -Version 7.0
# Uses the SDK selected by global.json.
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64')]
    [string]$RuntimeIdentifier,
    [ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z]+([.-][0-9A-Za-z]+)*)?$')]
    [string]$Version,
    [string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $repoRoot 'dist/releases' }
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$hostFamily = if ($IsWindows) { 'win' } elseif ($IsMacOS) { 'osx' } else { 'linux' }
if (-not $RuntimeIdentifier.StartsWith($hostFamily + '-')) {
    throw 'Build release archives on the target OS family to preserve native file permissions.'
}
Push-Location $repoRoot
try {
    if (-not $Version) {
        $Version = (& dotnet msbuild DocuPatch/DocuPatch.csproj -getProperty:Version).Trim()
        if ($LASTEXITCODE -ne 0) { throw 'Could not read the project version.' }
    }
    if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z]+([.-][0-9A-Za-z]+)*)?$') {
        throw "Invalid release version: $Version"
    }
    $name = "docupatch-$Version-$RuntimeIdentifier"
    $extension = if ($hostFamily -eq 'win') { '.zip' } else { '.tar.gz' }
    $archive = Join-Path $OutputDirectory ($name + $extension)
    if ((Test-Path -LiteralPath $archive) -or (Test-Path -LiteralPath ($archive + '.sha256'))) {
        throw "Release archive already exists: $archive. Choose a new output directory."
    }
    # Each invocation owns a new staging directory; never delete a caller-provided directory.
    $stageRoot = Join-Path $repoRoot ('dist/publish/' + [Guid]::NewGuid().ToString('N'))
    $stage = Join-Path $stageRoot $name
    New-Item -ItemType Directory -Force $stage, $OutputDirectory | Out-Null
    & dotnet publish DocuPatch/DocuPatch.csproj -c Release -r $RuntimeIdentifier --self-contained true `
        -p:Version=$Version -p:RestoreLockedMode=true -p:PublishTrimmed=false -p:PublishSingleFile=false `
        -p:ContinuousIntegrationBuild=true -p:DebugType=None -p:DebugSymbols=false -o $stage
    if ($LASTEXITCODE -ne 0) { throw 'Self-contained publish failed.' }

    $executable = if ($hostFamily -eq 'win') { 'DocuPatch.exe' } else { 'DocuPatch' }
    foreach ($required in @($executable, 'DocuPatch.runtimeconfig.json', 'Templates/blank.docx')) {
        if (-not (Test-Path -LiteralPath (Join-Path $stage $required))) { throw "Missing published asset: $required" }
    }
    $runtime = Get-Content -LiteralPath (Join-Path $stage 'DocuPatch.runtimeconfig.json') -Raw | ConvertFrom-Json
    if ($runtime.runtimeOptions.framework -or $runtime.runtimeOptions.frameworks -or -not $runtime.runtimeOptions.includedFrameworks) {
        throw 'Publish unexpectedly requires an installed framework.'
    }
    Copy-Item -LiteralPath (Join-Path $repoRoot 'LICENSE') -Destination (Join-Path $stage 'LICENSE')
    Copy-Item -LiteralPath (Join-Path $repoRoot 'docs/DISTRIBUTION.md') -Destination (Join-Path $stage 'README.md')
    Copy-Item -LiteralPath (Join-Path $repoRoot 'THIRD-PARTY-NOTICES.md') -Destination $stage
    Copy-Item -LiteralPath (Join-Path $repoRoot 'licenses') -Destination $stage -Recurse

    if ($hostFamily -eq 'win') {
        Compress-Archive -LiteralPath $stage -DestinationPath $archive -CompressionLevel Optimal
    } else {
        & tar -czf $archive -C $stageRoot $name
        if ($LASTEXITCODE -ne 0) { throw 'Archive creation failed.' }
    }
    $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText($archive + '.sha256', "$hash  $([IO.Path]::GetFileName($archive))`n", [Text.UTF8Encoding]::new($false))
    Write-Host "Release archive: $archive"
    Write-Host "SHA-256: $hash"
}
finally { Pop-Location }
