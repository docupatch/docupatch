param([ValidateSet("contract-amendment", "annual-report")][string]$Example = "contract-amendment")
# Run from any working directory. Requires PowerShell 5.1+ and the .NET 10 SDK.
$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$runDirectory = Join-Path $repoRoot ('test_output/' + $Example + '/run-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $runDirectory -Force | Out-Null

function Invoke-DocuPatch($Request, $Name) {
    $json = $Request | ConvertTo-Json -Depth 30 -Compress
    $responseText = $json | & dotnet $script:dll --direct --json-output 2> (Join-Path $runDirectory ($Name + '.log'))
    if ($LASTEXITCODE -ne 0) { throw "DocuPatch exited with code $LASTEXITCODE. See $runDirectory." }
    $responseText | Set-Content -LiteralPath (Join-Path $runDirectory ($Name + '.json')) -Encoding UTF8
    $response = ($responseText -join "`n") | ConvertFrom-Json
    if (-not $response.ok) { throw "${Name}: $($response.error_info.message)" }
    return $response
}

Push-Location $repoRoot
try {
    & dotnet build DocuPatch/DocuPatch.csproj --verbosity quiet
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    $script:dll = Join-Path $repoRoot 'DocuPatch/bin/Debug/net10.0/DocuPatch.dll'
    $exampleDirectory = Join-Path $PSScriptRoot $Example
    $request = Get-Content -LiteralPath (Join-Path $exampleDirectory 'edit.json') -Raw | ConvertFrom-Json
    $request.params.source = Join-Path $exampleDirectory 'before.docx'
    $request.params.output = Join-Path $runDirectory 'after.docx'
    $beforeHash = (Get-FileHash -LiteralPath $request.params.source -Algorithm SHA256).Hash

    $explored = Invoke-DocuPatch @{ tool = 'explore'; params = @{ source = $request.params.source; view = 'full' } } 'explore-before'
    Write-Host $explored.result
    $request.params | Add-Member -NotePropertyName dryRun -NotePropertyValue $true
    $dryRun = Invoke-DocuPatch $request 'dry-run'
    if (-not $dryRun.result.validation.safety_checks_passed -or $dryRun.result.saved) {
        throw 'The dry run did not pass validation without saving.'
    }
    if (Test-Path -LiteralPath $request.params.output) { throw 'The dry run unexpectedly wrote a file.' }
    if ((Get-FileHash -LiteralPath $request.params.source -Algorithm SHA256).Hash -ne $beforeHash) {
        throw 'The dry run changed the source.'
    }

    $request.params.dryRun = $false
    $applied = Invoke-DocuPatch $request 'edit'
    if (-not $applied.result.saved -or -not $applied.result.validation.safety_checks_passed) {
        throw 'The edit did not save successfully with passing validation.'
    }
    if (-not (Test-Path -LiteralPath $request.params.output)) { throw 'The output file is missing.' }
    if ((Get-FileHash -LiteralPath $request.params.source -Algorithm SHA256).Hash -ne $beforeHash) {
        throw 'The edit changed the source.'
    }
    $after = Invoke-DocuPatch @{ tool = 'explore'; params = @{ source = $request.params.output; view = 'full' } } 'explore-after'
    Write-Host $after.result
    Write-Host "Dry run passed; source unchanged. Edited document: $($request.params.output)"
    Write-Host "JSON results and logs: $runDirectory"
}
finally { Pop-Location }
