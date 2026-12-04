<#
.SYNOPSIS
    Runs one machine-bound command through the shared queue `.dev/out/queue.log` (.cursor/rules/bench.mdc).

.DESCRIPTION
    Every agent's machine-bound run (a gate, a GPU test, a measurement, a NativeAOT publish) goes through this script, so
    that all of them wait by the same rule:
    - It writes "<Prefix> <Label> wait HH:mm:ss" first.
    - It starts only when no run is open among the last 400 lines (a start line with no later exit line for the same
      prefix and label) and its wait line is the oldest wait line with no start after it. It checks every 0.3 s.
    - After it writes its start, it backs off and waits again when another run's start landed in the same second.
    - It writes "<Prefix> <Label> exit <code> HH:mm:ss" on every path, a failure and a stop included.
    The command's result is the script's exit code: the last native command's exit code, or 1 when the command throws. The
    command must not call `exit`, which would leave this script with its code lost; the exit line then says so.

.EXAMPLE
    ./tools/queue-run.ps1 -Prefix p705 -Label gate -Command { ./build.ps1 }
#>
param(
    [Parameter(Mandatory)] [ValidatePattern('^\S+$')] [string] $Prefix,
    [Parameter(Mandatory)] [ValidatePattern('^\S+$')] [string] $Label,
    [Parameter(Mandatory)] [scriptblock] $Command,
    [string] $Log = (Join-Path (git -C $PSScriptRoot rev-parse --path-format=absolute --git-common-dir) '..\.dev\out\queue.log')
)

$ErrorActionPreference = 'Stop'
$Log = [IO.Path]::GetFullPath($Log)
$key = "$Prefix $Label"
$pattern = '^(?<key>\S+ \S+) (?<kind>wait|start|exit)( |$)'

function Write-Line([string] $kind, [string] $rest = '') {
    $line = "$key $kind $(if ($rest) { "$rest " })$(Get-Date -Format HH:mm:ss)"
    [IO.File]::AppendAllText($Log, $line + [Environment]::NewLine)
}

# The runs open, and the wait lines with no start after them in the order written, over the last 400 lines.
function Read-Queue {
    $lines = [IO.File]::ReadAllLines($Log)
    $lines = $lines[[Math]::Max(0, $lines.Length - 400)..($lines.Length - 1)]
    $open = [Collections.Generic.Dictionary[string, int]]::new()
    $waiting = [Collections.Generic.List[string]]::new()
    for ($i = 0; $i -lt $lines.Length; $i++) {
        if ($lines[$i] -notmatch $pattern) { continue }
        $k = $Matches.key
        switch ($Matches.kind) {
            'wait' { if (-not $waiting.Contains($k)) { $waiting.Add($k) } }
            'start' { $open[$k] = $i; [void] $waiting.Remove($k) }
            # An exit also ends a wait: a waiter that was stopped before it started writes "exit not-started".
            'exit' { [void] $open.Remove($k); [void] $waiting.Remove($k) }
        }
    }
    [pscustomobject] @{ Open = $open; Waiting = $waiting; Lines = $lines }
}

New-Item -ItemType Directory -Force (Split-Path $Log) | Out-Null
if (-not (Test-Path $Log)) { New-Item -ItemType File $Log | Out-Null }

$started = $false
$code = -1
try {
    Write-Line 'wait'
    while (-not $started) {
        $queue = Read-Queue
        if ($queue.Open.Count -eq 0 -and $queue.Waiting.Count -gt 0 -and $queue.Waiting[0] -eq $key) {
            Write-Line 'start'
            $second = Get-Date -Format HH:mm:ss
            Start-Sleep -Milliseconds 300
            $queue = Read-Queue
            $others = $queue.Open.Keys | Where-Object { $_ -ne $key -and $queue.Lines[$queue.Open[$_]] -like "* $second" }
            if ($others) {
                # Another run started in the same second: this one backs off and waits again.
                Write-Line 'exit' 'backoff'
                Write-Line 'wait'
                continue
            }

            $started = $true
            break
        }

        Start-Sleep -Milliseconds 300
    }

    # A command that calls `exit` leaves this script at once and its code is lost (PowerShell passes on neither the code nor
    # the exit), so the command must not call `exit`: its result is the last native command's exit code, or 1 when it throws.
    $global:LASTEXITCODE = 0
    $code = $null
    & $Command
    $code = if ($?) { $LASTEXITCODE } else { 1 }
}
catch {
    Write-Error $_ -ErrorAction Continue
    $code = 1
}
finally {
    if ($started) {
        if ($null -eq $code) {
            Write-Line 'exit' 'unknown-the-command-called-exit'
        }
        else {
            Write-Line 'exit' "$code"
        }
    }
    else {
        Write-Line 'exit' 'not-started'
    }
}

exit $code
