using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace DocuPatch.Engine;

/// <summary>
/// Exports a fill template as a new self-contained folder: template.docx, schema.json, example.json,
/// README.md and generate.py / generate.ps1 runners. No AI or MCP is involved at run time.
/// Requires TemplateInspector.Inspect(string source) returning JSON {fields, schema, example}.
/// </summary>
public static class TemplateExporter
{
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    public static string Export(string source, string output)
    {
        if (string.IsNullOrWhiteSpace(source)) throw new ArgumentException("source is required.", nameof(source));
        if (string.IsNullOrWhiteSpace(output)) throw new ArgumentException("output is required.", nameof(output));

        var sourceFull = Path.GetFullPath(source);
        var outputFull = Path.GetFullPath(output).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!File.Exists(sourceFull)) throw new FileNotFoundException("Template not found: " + sourceFull, sourceFull);
        if (File.Exists(outputFull) || Directory.Exists(outputFull))
            throw new IOException("Output already exists and will not be overwritten: " + outputFull);
        var parent = Path.GetDirectoryName(outputFull);
        if (string.IsNullOrEmpty(parent)) throw new ArgumentException("output must name a folder inside a parent directory.", nameof(output));
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException("Parent folder does not exist: " + parent);

        var inspectJson = TemplateInspector.Inspect(sourceFull);
        using var doc = JsonDocument.Parse(inspectJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("fields", out var fields)
            || !root.TryGetProperty("schema", out var schema)
            || !root.TryGetProperty("example", out var example))
            throw new InvalidOperationException("Template inspection did not return fields, schema and example.");

        var staging = outputFull + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(staging);
            File.Copy(sourceFull, Path.Combine(staging, "template.docx"), overwrite: false);
            File.WriteAllText(Path.Combine(staging, "schema.json"), JsonSerializer.Serialize(schema, Pretty) + "\n", Utf8);
            File.WriteAllText(Path.Combine(staging, "example.json"), JsonSerializer.Serialize(example, Pretty) + "\n", Utf8);
            File.WriteAllText(Path.Combine(staging, "README.md"), BuildReadme(fields), Utf8);
            // No byte order mark: the runners start with a #! line, which must be the file's first bytes.
            File.WriteAllText(Path.Combine(staging, "generate.py"), PythonRunner.ReplaceLineEndings("\n"), Utf8);
            File.WriteAllText(Path.Combine(staging, "generate.ps1"), PowerShellRunner.ReplaceLineEndings("\n"), Utf8);
            MakeExecutable(Path.Combine(staging, "generate.py"));
            MakeExecutable(Path.Combine(staging, "generate.ps1"));

            if (File.Exists(outputFull) || Directory.Exists(outputFull))
                throw new IOException("Output appeared during export and will not be overwritten: " + outputFull);
            Directory.Move(staging, outputFull); // atomic rename on the same volume
        }
        catch
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
        return "Exported template folder: " + outputFull;
    }

    /// <summary>On Unix, lets whoever may read the runner also run it directly (./generate.py).</summary>
    private static void MakeExecutable(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        var mode = File.GetUnixFileMode(path);
        if (mode.HasFlag(UnixFileMode.UserRead)) mode |= UnixFileMode.UserExecute;
        if (mode.HasFlag(UnixFileMode.GroupRead)) mode |= UnixFileMode.GroupExecute;
        if (mode.HasFlag(UnixFileMode.OtherRead)) mode |= UnixFileMode.OtherExecute;
        File.SetUnixFileMode(path, mode);
    }

    private static string BuildReadme(JsonElement fields)
    {
        var sb = new StringBuilder();
        sb.Append(ReadmeHead);
        sb.Append("\n\n## Fields\n\n");
        var names = fields.ValueKind == JsonValueKind.Array
            ? fields.EnumerateArray().Select(FieldLabel).Where(s => s.Length > 0).ToList()
            : new System.Collections.Generic.List<string>();
        if (names.Count == 0) sb.Append("See `schema.json`.\n");
        else foreach (var n in names) sb.Append("- ").Append(n.Replace("\r", " ").Replace("\n", " ")).Append('\n');
        return sb.ToString().ReplaceLineEndings("\n");
    }

    // A field is a plain string, or an object naming itself by "path" (preferred), "name", "key", "field" or "id".
    private static string FieldLabel(JsonElement f)
    {
        if (f.ValueKind == JsonValueKind.String) return f.GetString() ?? "";
        if (f.ValueKind == JsonValueKind.Object)
            foreach (var key in new[] { "path", "name", "key", "field", "id" })
                if (f.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String) return v.GetString() ?? "";
        return "";
    }

    private const string ReadmeHead = """
# Fill template

Fills `template.docx` from a JSON data file using the DocuPatch tool. No AI is involved.

## Files

- `template.docx` - the template (never modified)
- `schema.json` - JSON Schema for the data
- `example.json` - illustrative sample data showing the shape of the input; copy and edit it
- `generate.py` / `generate.ps1` - runners (Python 3, or PowerShell)

## About example.json

`example.json` is illustrative only. It shows which fields exist and what kind of value each
takes; its values are placeholders, not real or checked data. DocuPatch does no arithmetic and no
business validation: it puts the values you supply into the document as given. You supply every
total and any display formatting (currency symbols, dates, decimals) already in the text you want
to see.

## Use

    python3 generate.py data.json output.docx
    pwsh ./generate.ps1 data.json output.docx

On Linux and macOS both runners are executable, so `./generate.py data.json output.docx` works too.
Run from any directory; the folder can be moved anywhere. `output.docx` must not exist yet.
Both runners accept `--help` (prints usage and exits 0).

## Finding DocuPatch

In order: `--docupatch <path>` or `--docupatch=<path>` (before the positional arguments), the
`DOCUPATCH_EXE` environment variable, then `DocuPatch` on PATH. A path ending in `.dll` is run
with `dotnet`.

    python3 generate.py --docupatch /path/to/DocuPatch data.json output.docx

The runner sends one `fill` request to `DocuPatch --direct`. DocuPatch replies with one JSON
document (possibly pretty-printed over many lines); the runner parses all of stdout. It exits
non-zero unless the reply has `"ok": true` and the output file exists, even if the process
exit code is 0.

## Errors and debugging

On failure the runner prints a short message: DocuPatch's error message (which lists every problem
and can name the files involved, such as an output that already exists), the names of any missing
fields, and its suggestion. Stack traces, the full reply and DocuPatch's stderr are printed only
with `--debug` (or `DOCUPATCH_DEBUG=1`); that detail goes to stderr.
""";

    private const string PythonRunner = """"
#!/usr/bin/env python3
"""Fill template.docx from a JSON data file using DocuPatch --direct. No AI or MCP."""
import json
import os
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))

USAGE = """usage: generate.py [--docupatch PATH] [--debug] data.json output.docx

Fill template.docx from a JSON data file using DocuPatch. No AI or MCP.

  data.json        JSON data file (see schema.json and example.json)
  output.docx      file to create; must not exist yet
  --docupatch PATH DocuPatch executable or .dll (also --docupatch=PATH);
                   default: DOCUPATCH_EXE, then DocuPatch on PATH
  --debug          on failure, also print the full reply and DocuPatch stderr
                   to stderr (or set DOCUPATCH_DEBUG=1)
  -h, --help       show this help and exit 0
"""

DEBUG = os.environ.get("DOCUPATCH_DEBUG") == "1"


def debug(text):
    if DEBUG and text:
        sys.stderr.write("debug: " + text + "\n")


def fail(message):
    sys.stderr.write("error: " + message + "\n")
    sys.exit(1)


def parse_reply(text):
    """Parse the whole stdout as one JSON document (BOM safe, may span many lines)."""
    text = text.lstrip("﻿").strip()
    if not text:
        return None
    try:
        return json.loads(text)
    except ValueError:
        pass
    # Fallback: several documents, one per line; use the last that parses.
    for line in reversed([l for l in text.splitlines() if l.strip()]):
        try:
            return json.loads(line)
        except ValueError:
            continue
    return None


def missing_fields(info):
    """Names from the reply's problem list entries of the form "missing: {{name}} needs ..."."""
    found = []
    problems = info.get("problems")
    for problem in problems if isinstance(problems, list) else []:
        if isinstance(problem, str) and problem.startswith("missing: {{"):
            name = problem[len("missing: {{"):].split("}}", 1)[0]
            if name not in found:
                found.append(name)
    return found


def concise_failure(reply):
    info = reply.get("error_info")
    if not isinstance(info, dict):
        info = {}
    message = info.get("message")
    if not isinstance(message, str) or not message.strip():
        message = reply.get("error") if isinstance(reply.get("error"), str) else None
    lines = ["fill failed" + (": " + message.strip() if message else " (DocuPatch reported ok is not true)")]
    missing = missing_fields(info)
    if missing:
        lines.append("missing fields: " + ", ".join(missing))
    suggestion = info.get("suggestion")
    if isinstance(suggestion, str) and suggestion.strip():
        lines.append("suggestion: " + suggestion.strip())
    if not DEBUG:
        lines.append("(rerun with --debug for the full reply)")
    return "\n".join(lines)


def main(argv):
    global DEBUG
    if "-h" in argv or "--help" in argv:
        sys.stdout.write(USAGE)
        sys.exit(0)
    exe = None
    positional = []
    i = 0
    while i < len(argv):
        if argv[i] == "--docupatch":
            if i + 1 >= len(argv):
                fail("--docupatch needs a path")
            exe = argv[i + 1]
            i += 2
        elif argv[i].startswith("--docupatch="):
            exe = argv[i].split("=", 1)[1]
            if not exe:
                fail("--docupatch= needs a path")
            i += 1
        elif argv[i] == "--debug":
            DEBUG = True
            i += 1
        else:
            positional.append(argv[i])
            i += 1
    if len(positional) != 2:
        fail("usage: generate.py [--docupatch PATH] [--debug] data.json output.docx (try --help)")
    data_file = os.path.abspath(positional[0])
    output = os.path.abspath(positional[1])
    template = os.path.join(HERE, "template.docx")
    if not os.path.isfile(data_file):
        fail("data file not found: " + data_file)
    if os.path.exists(output):
        fail("output already exists, not overwriting: " + output)
    exe = exe or os.environ.get("DOCUPATCH_EXE") or "DocuPatch"
    command = [exe, "--direct"]
    if exe.lower().endswith(".dll"):
        command = ["dotnet", exe, "--direct"]

    request = json.dumps({"tool": "fill", "params": {
        "source": template, "data_file": data_file, "output": output}})
    try:
        proc = subprocess.run(command, input=(request + "\n").encode("utf-8"),
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    except OSError as exc:
        debug("start failure: " + str(exc))
        fail("could not start DocuPatch; use --docupatch or DOCUPATCH_EXE")
    stdout = proc.stdout.decode("utf-8-sig", "replace")
    stderr = proc.stderr.decode("utf-8-sig", "replace").strip()
    reply = parse_reply(stdout)
    debug("exit code: " + str(proc.returncode))
    debug("stdout: " + stdout.strip())
    debug("stderr: " + stderr)
    if isinstance(reply, dict) and reply.get("ok") is not True:
        fail(concise_failure(reply))
    if proc.returncode != 0:
        fail("DocuPatch exited " + str(proc.returncode) + (""
             if DEBUG else " (rerun with --debug for details)"))
    if not isinstance(reply, dict):
        fail("DocuPatch gave no JSON reply" + ("" if DEBUG else " (rerun with --debug for details)"))
    if not os.path.isfile(output):
        fail("DocuPatch reported ok but the output file was not created")
    print("Created " + output)


main(sys.argv[1:])
"""";

    private const string PowerShellRunner = """
#!/usr/bin/env pwsh
# Fill template.docx from a JSON data file using DocuPatch --direct. No AI or MCP.
# Usage: ./generate.ps1 [--docupatch PATH] [--debug] data.json output.docx
$ErrorActionPreference = 'Stop'

$usage = @'
usage: generate.ps1 [--docupatch PATH] [--debug] data.json output.docx

Fill template.docx from a JSON data file using DocuPatch. No AI or MCP.

  data.json        JSON data file (see schema.json and example.json)
  output.docx      file to create; must not exist yet
  --docupatch PATH DocuPatch executable or .dll (also --docupatch=PATH);
                   default: DOCUPATCH_EXE, then DocuPatch on PATH
  --debug          on failure, also print the full reply and DocuPatch stderr
                   to stderr (or set DOCUPATCH_DEBUG=1)
  -h, --help       show this help and exit 0
'@

$script:Debug = ($env:DOCUPATCH_DEBUG -eq '1')

function Write-Debug2([string]$Text) {
    if ($script:Debug -and $Text) { [Console]::Error.WriteLine("debug: $Text") }
}

function Fail([string]$Message) {
    [Console]::Error.WriteLine("error: $Message")
    exit 1
}

function Get-Prop($Obj, [string]$Name) {
    if ($Obj -is [System.Management.Automation.PSCustomObject]) {
        $prop = $Obj.PSObject.Properties[$Name]
        if ($null -ne $prop) { return $prop.Value }
    }
    return $null
}

function Get-ConciseFailure($Reply) {
    $info = Get-Prop $Reply 'error_info'
    $message = Get-Prop $info 'message'
    if (-not ($message -is [string]) -or -not $message.Trim()) {
        $message = Get-Prop $Reply 'error'
    }
    if ($message -is [string] -and $message.Trim()) {
        $lines = @("fill failed: $($message.Trim())")
    } else {
        $lines = @('fill failed (DocuPatch reported ok is not true)')
    }
    # Names from the reply's problem list entries of the form "missing: {{name}} needs ...".
    $missing = New-Object 'System.Collections.Generic.List[string]'
    foreach ($problem in @(Get-Prop $info 'problems')) {
        if ($problem -is [string] -and $problem.StartsWith('missing: {{')) {
            $name = ($problem.Substring(11) -split '\}\}')[0]
            if (-not $missing.Contains($name)) { $missing.Add($name) }
        }
    }
    if ($missing.Count -gt 0) { $lines += ('missing fields: ' + ($missing -join ', ')) }
    $suggestion = Get-Prop $info 'suggestion'
    if ($suggestion -is [string] -and $suggestion.Trim()) { $lines += "suggestion: $($suggestion.Trim())" }
    if (-not $script:Debug) { $lines += '(rerun with --debug for the full reply)' }
    return ($lines -join "`n")
}

if (($args -contains '-h') -or ($args -contains '--help')) {
    Write-Output $usage
    exit 0
}

$exe = $null
$positional = @()
$i = 0
while ($i -lt $args.Count) {
    $a = [string]$args[$i]
    if ($a -eq '--docupatch') {
        if ($i + 1 -ge $args.Count) { Fail '--docupatch needs a path' }
        $exe = [string]$args[$i + 1]
        $i += 2
    } elseif ($a.StartsWith('--docupatch=')) {
        $exe = $a.Substring(12)
        if (-not $exe) { Fail '--docupatch= needs a path' }
        $i += 1
    } elseif ($a -eq '--debug') {
        $script:Debug = $true
        $i += 1
    } else {
        $positional += $a
        $i += 1
    }
}
if ($positional.Count -ne 2) { Fail 'usage: generate.ps1 [--docupatch PATH] [--debug] data.json output.docx (try --help)' }

$cwd = (Get-Location).ProviderPath
$dataFile = [System.IO.Path]::GetFullPath($positional[0], $cwd)
$output = [System.IO.Path]::GetFullPath($positional[1], $cwd)
$template = Join-Path $PSScriptRoot 'template.docx'
if (-not (Test-Path -LiteralPath $dataFile -PathType Leaf)) { Fail "data file not found: $dataFile" }
if (Test-Path -LiteralPath $output) { Fail "output already exists, not overwriting: $output" }
if (-not $exe) { $exe = $env:DOCUPATCH_EXE }
if (-not $exe) { $exe = 'DocuPatch' }

$psi = New-Object System.Diagnostics.ProcessStartInfo
if ($exe.ToLowerInvariant().EndsWith('.dll')) {
    $psi.FileName = 'dotnet'
    $psi.ArgumentList.Add($exe)
} else {
    $psi.FileName = $exe
}
$psi.ArgumentList.Add('--direct')
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.UseShellExecute = $false
$psi.StandardInputEncoding = New-Object System.Text.UTF8Encoding($false)
$psi.StandardOutputEncoding = New-Object System.Text.UTF8Encoding($false)
$psi.StandardErrorEncoding = New-Object System.Text.UTF8Encoding($false)

$request = ConvertTo-Json -Compress -Depth 5 -InputObject @{
    tool   = 'fill'
    params = @{ source = $template; data_file = $dataFile; output = $output }
}

try {
    $proc = [System.Diagnostics.Process]::Start($psi)
} catch {
    Write-Debug2 "start failure: $($_.Exception.Message)"
    Fail 'could not start DocuPatch; use --docupatch or DOCUPATCH_EXE'
}
# Read stdout and stderr concurrently so neither pipe can fill and deadlock the child.
$outTask = $proc.StandardOutput.ReadToEndAsync()
$errTask = $proc.StandardError.ReadToEndAsync()
$proc.StandardInput.Write($request + "`n")
$proc.StandardInput.Close()
$proc.WaitForExit()
$stdout = ([string]$outTask.GetAwaiter().GetResult()).TrimStart([char]0xFEFF).Trim()
$stderr = ([string]$errTask.GetAwaiter().GetResult()).TrimStart([char]0xFEFF).Trim()
Write-Debug2 "exit code: $($proc.ExitCode)"
Write-Debug2 "stdout: $stdout"
Write-Debug2 "stderr: $stderr"

# The reply is one JSON document, possibly pretty-printed over many lines: parse all of stdout.
$reply = $null
if ($stdout) {
    try { $reply = $stdout | ConvertFrom-Json -ErrorAction Stop } catch { $reply = $null }
}
$hint = if ($script:Debug) { '' } else { ' (rerun with --debug for details)' }
if ($reply -is [System.Management.Automation.PSCustomObject]) {
    $okProp = $reply.PSObject.Properties['ok']
    if ($null -eq $okProp -or $okProp.Value -isnot [bool] -or $okProp.Value -ne $true) {
        Fail (Get-ConciseFailure $reply)
    }
}
if ($proc.ExitCode -ne 0) { Fail "DocuPatch exited $($proc.ExitCode)$hint" }
if ($reply -isnot [System.Management.Automation.PSCustomObject]) { Fail "DocuPatch gave no JSON reply$hint" }
if (-not (Test-Path -LiteralPath $output -PathType Leaf)) {
    Fail 'DocuPatch reported ok but the output file was not created'
}
Write-Output "Created $output"
""";
}
