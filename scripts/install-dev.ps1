# Publish the working copy to %LOCALAPPDATA%\DocuPatch for use as an MCP server:
#   dotnet "%LOCALAPPDATA%\DocuPatch\DocuPatch.dll"
# Close chats using DocuPatch before reinstalling; Windows locks the running DLL.
# Compatible with Windows PowerShell 5.1 and PowerShell 7.
$ErrorActionPreference = 'Stop'
$projectPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'DocuPatch\DocuPatch.csproj'
$installDir = Join-Path $env:LOCALAPPDATA 'DocuPatch'

# The Claude desktop app is a packaged (MSIX) app: inside it, AppData\Local\DocuPatch is redirected to
# the package's LocalCache folder, so an install run outside the app would never reach its chats.
$installDirs = @($installDir) + @(Get-ChildItem (Join-Path $env:LOCALAPPDATA 'Packages') -Directory -Filter 'Claude_*' -ErrorAction SilentlyContinue |
    ForEach-Object { Join-Path $_.FullName 'LocalCache\Local\DocuPatch' } |
    Where-Object { Test-Path $_ })

$running =@(Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" | Where-Object { $_.CommandLine -like "*$installDir\DocuPatch.dll*" })
if ($running.Count -gt 0) {
    throw "DocuPatch is running in $($running.Count) chat(s) (PID $($running.ProcessId -join ', ')). Close them and rerun."
}

# No build servers or reusable MSBuild nodes: nothing stays running after publish.
foreach ($dir in $installDirs) {
    & dotnet publish $projectPath --configuration Release --output $dir --disable-build-servers -nr:false -p:UseAppHost=false --verbosity minimal
    if ($LASTEXITCODE -ne 0) { throw "DocuPatch publish failed (exit $LASTEXITCODE)." }
    Write-Host "Installed: $dir\DocuPatch.dll"
}
