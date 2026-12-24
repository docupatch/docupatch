# Build the working copy before starting the stdio MCP server.
# Compatible with Windows PowerShell 5.1 and PowerShell 7.
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$runRoot = Join-Path $repoRoot ('dist\dev\' + [guid]::NewGuid().ToString('N'))
$serverRoot = Join-Path $runRoot 'server'
$buildRoot = Join-Path $runRoot 'build'
$projectPath = Join-Path $repoRoot 'DocuPatch\DocuPatch.csproj'
$exitCode = 1
$server = $null
$build = $null

try {
    Add-Type -TypeDefinition @'
using System.IO;
using System.Threading.Tasks;
public static class DocuPatchDevStreams
{
    public static async Task CopyAsync(Stream source, Stream destination)
    {
        var buffer = new byte[8192];
        int count;
        while ((count = await source.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) != 0)
        {
            await destination.WriteAsync(buffer, 0, count).ConfigureAwait(false);
            await destination.FlushAsync().ConfigureAwait(false);
        }
    }
}
'@
    $dotnetPath = (Get-Command dotnet.exe -CommandType Application -ErrorAction Stop).Source
    [void][System.IO.Directory]::CreateDirectory($runRoot)

    $buildInfo = [System.Diagnostics.ProcessStartInfo]::new()
    $buildInfo.FileName = $dotnetPath
    $buildInfo.Arguments = 'build "{0}" --configuration Release --artifacts-path "{1}" --output "{2}" --disable-build-servers -m:1 -nr:false -p:UseAppHost=false --verbosity minimal' -f $projectPath, $buildRoot, $serverRoot
    $buildInfo.WorkingDirectory = $repoRoot
    $buildInfo.UseShellExecute = $false
    $buildInfo.CreateNoWindow = $true
    # Never let the build consume MCP input or write non-protocol text to stdout.
    $buildInfo.RedirectStandardInput = $true
    $buildInfo.RedirectStandardOutput = $true
    $buildInfo.RedirectStandardError = $true
    $build = [System.Diagnostics.Process]::Start($buildInfo)
    $build.StandardInput.Close()
    $buildOutput = $build.StandardOutput.ReadToEndAsync()
    $buildErrors = $build.StandardError.ReadToEndAsync()
    $build.WaitForExit()
    [Console]::Error.Write($buildOutput.GetAwaiter().GetResult())
    [Console]::Error.Write($buildErrors.GetAwaiter().GetResult())
    if ($build.ExitCode -ne 0) {
        throw "DocuPatch development build failed (exit $($build.ExitCode)); server was not started."
    }

    $serverInfo = [System.Diagnostics.ProcessStartInfo]::new()
    $serverInfo.FileName = $dotnetPath
    $serverInfo.Arguments = '"{0}"' -f (Join-Path $serverRoot 'DocuPatch.dll')
    $serverInfo.WorkingDirectory = $repoRoot
    $serverInfo.UseShellExecute = $false
    $serverInfo.CreateNoWindow = $true
    $serverInfo.RedirectStandardInput = $true
    $serverInfo.RedirectStandardOutput = $true
    $serverInfo.RedirectStandardError = $true
    $server = [System.Diagnostics.Process]::Start($serverInfo)
    # Copy raw bytes rather than PowerShell pipeline objects or inherited console
    # handles (which do not reliably carry redirected input in Windows PowerShell).
    # Flush every chunk: pipe buffers must not delay small JSON-RPC messages.
    $inputCopy = [DocuPatchDevStreams]::CopyAsync([Console]::OpenStandardInput(), $server.StandardInput.BaseStream)
    $outputCopy = [DocuPatchDevStreams]::CopyAsync($server.StandardOutput.BaseStream, [Console]::OpenStandardOutput())
    $errorCopy = [DocuPatchDevStreams]::CopyAsync($server.StandardError.BaseStream, [Console]::OpenStandardError())
    $inputClosed = $false
    while (-not $server.WaitForExit(200)) {
        if (-not $inputClosed -and $inputCopy.IsCompleted) {
            $server.StandardInput.Close()
            $inputClosed = $true
        }
    }
    $outputCopy.GetAwaiter().GetResult()
    $errorCopy.GetAwaiter().GetResult()
    $exitCode = $server.ExitCode
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
} finally {
    if ($server) {
        if (-not $server.HasExited) { $server.Kill(); $server.WaitForExit() }
        $server.Dispose()
    }
    if ($build) {
        if (-not $build.HasExited) { $build.Kill(); $build.WaitForExit() }
        $build.Dispose()
    }
    # This invocation only removes its own generated directory inside dist/dev.
    $devRoot = [System.IO.Path]::GetFullPath((Join-Path $repoRoot 'dist\dev')) + [System.IO.Path]::DirectorySeparatorChar
    $resolvedRunRoot = [System.IO.Path]::GetFullPath($runRoot)
    if ($resolvedRunRoot.StartsWith($devRoot, [System.StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $resolvedRunRoot)) {
        try {
            Remove-Item -LiteralPath $resolvedRunRoot -Recurse -Force -ErrorAction Stop
        } catch {
            [Console]::Error.WriteLine("Could not clean development build directory: $resolvedRunRoot. $($_.Exception.Message)")
        }
    }
}
exit $exitCode
