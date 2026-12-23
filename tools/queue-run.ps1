<#
.SYNOPSIS
    Runs one machine-bound command through the shared queue `.dev/out/queue.log` (.cursor/rules/bench.mdc).

.DESCRIPTION
    Every agent's machine-bound run (a gate, a GPU test, a measurement, a NativeAOT publish) goes through this script, so
    that all of them wait by the same rule:
    - It writes "<Prefix> <Label> wait [check ]pid=<id>/<process start time> HH:mm:ss" first ("check" with -Check), and
      checks every 0.3 s whether it may start. It reads the last 400 lines: a start line with no later exit line for the same prefix and label is an open
      run, and a wait line with no start after it is a waiting run.
    - A run without -Check (a measurement) starts only when no run is open and its wait line is the oldest.
    - A run with -Check (a build, a test run, a publish that is not timed) starts beside at most one other check: no
      measurement is open or waits ahead of it, and the open checks and the checks that wait ahead of it are fewer than 2.
      So a measurement waits only for the runs that came before it.
    - Its start line names its process: "<Prefix> <Label> start pid=<id>/<process start time> [check ]HH:mm:ss". A waiter closes
      an open run whose process is gone with "exit stale", and an open run whose start names no process with
      "exit stale-no-pid": such a start was not written by this script, and only this script writes starts. It closes a
      wait whose process is gone with "exit stale" too, so that a waiter stopped by force does not hold up the others.
    - After it writes its start, it reads the log again, and backs off and waits again when a run is open that it may not
      run beside.
    - It writes "<Prefix> <Label> exit <code> HH:mm:ss" on every path, a failure and a stop included. A run that is
      stopped by force writes nothing; the next waiter closes it as stale.
    Prefix and Label together name one run: two runs at once with the same pair would be read as one, so give each run
    a label of its own.

    The command runs in a new pwsh process (`-NoProfile`), in the caller's current folder and with the caller's
    environment variables, but not the caller's variables or functions: write the values into the block. A cmdlet error
    stops the block ($ErrorActionPreference is Stop). Its result is the script's exit code and goes on the exit line: the
    code of an `exit` in the block, else the last native command's exit code, else 1 when the block threw or stopped on an
    error, else 0.

    The run is bounded in time (.cursor/rules/bench.mdc): when the block is still running after -Timeout, the script
    ends the child process and the processes in its tree, writes "exit timeout", and returns 124. A process that left
    the tree (a grandchild whose parent ended first) is not ended. The time counts from the start line, not from the
    wait. A block that returns 124 itself is told apart only by the exit line.

.EXAMPLE
    ./tools/queue-run.ps1 -Prefix p705 -Label tests -Check -Timeout 00:20:00 -Command { dotnet test --project ... }

.EXAMPLE
    ./tools/queue-run.ps1 -Prefix p705 -Label frames -Timeout 00:05:00 -Command { ./publish/HyperPlot.E2E.exe ... }
#>
param(
    [Parameter(Mandatory)] [ValidatePattern('^\S+$')] [string] $Prefix,
    [Parameter(Mandatory)] [ValidatePattern('^\S+$')] [string] $Label,
    [Parameter(Mandatory)] [scriptblock] $Command,
    [switch] $Check,
    [ValidateScript({ $_ -gt [TimeSpan]::Zero })] [TimeSpan] $Timeout = [TimeSpan]::FromMinutes(60),
    [string] $Log = (
        Join-Path (git -C $PSScriptRoot rev-parse --path-format=absolute --git-common-dir) '..' |
            Join-Path -ChildPath '.dev' | Join-Path -ChildPath 'out' | Join-Path -ChildPath 'queue.log'
    )
)

$ErrorActionPreference = 'Stop'
$Log = [IO.Path]::GetFullPath($Log)
$key = "$Prefix $Label"
$pattern = '^(?<key>\S+ \S+) (?<kind>wait|start|exit)( |$)'
$self = Get-Process -Id $PID
$process = "pid=$PID/$($self.StartTime.ToFileTimeUtc())"
$owner = "$process$(if ($Check) { ' check' })"
$waiter = "$(if ($Check) { 'check ' })$process"
$maxChecks = 2

# Opens the log. A writer lets others read but not write: an append seeks to the end when it opens the file, so of two
# writers at the same instant the second would write over the line of the first. A sharing violation is tried again.
function Open-Log([IO.FileMode] $mode, [IO.FileAccess] $access) {
    $share = if ($access -eq [IO.FileAccess]::Read) { [IO.FileShare]::ReadWrite } else { [IO.FileShare]::Read }
    for ($try = 1; ; $try++) {
        try {
            return [IO.FileStream]::new($Log, $mode, $access, $share -bor [IO.FileShare]::Delete)
        }
        catch [IO.IOException] {
            if ($try -ge 250) {
                throw
            }

            Start-Sleep -Milliseconds 20
        }
    }
}

# Appends one line.
function Write-Line([string] $lineKey, [string] $kind, [string] $rest = '') {
    $time = Get-Date -Format HH:mm:ss
    $bytes = [Text.Encoding]::UTF8.GetBytes("$lineKey $kind $(if ($rest) { "$rest " })$time" + [Environment]::NewLine)
    $stream = Open-Log Append Write
    try {
        $stream.Write($bytes, 0, $bytes.Length)
    }
    finally {
        $stream.Dispose()
    }
}

# Whether the process that a wait or a start line names still runs: the same id with the same start time, so that a reused
# id does not keep a dead run open. Null when the line names none.
function Test-Owner([string] $line) {
    if ($line -notmatch '^\S+ \S+ (wait|wait check|start) pid=(?<id>\d+)/(?<started>\d+) ') {
        return $null
    }

    $process = Get-Process -Id ([int] $Matches.id) -ErrorAction SilentlyContinue
    $null -ne $process -and $process.StartTime.ToFileTimeUtc() -eq [long] $Matches.started
}

# Whether a wait or a start line is a check's: by the mark's place after the kind, since a label can be "check" too.
function Test-CheckLine([string] $line) {
    $line -match '^\S+ \S+ (wait|start pid=\S+) check '
}

# The runs open, and the runs waiting in the order written, over the last 400 lines; Checks holds the keys of the waiting
# runs that are checks, and WaitLines the last wait line of each key.
function Read-Queue {
    $stream = Open-Log Open Read
    try {
        $reader = [IO.StreamReader]::new($stream)
        $lines = $reader.ReadToEnd() -split '\r?\n' | Where-Object { $_ }
    }
    finally {
        $stream.Dispose()
    }

    $lines = @($lines)[[Math]::Max(0, $lines.Count - 400)..($lines.Count - 1)]
    $open = [Collections.Generic.Dictionary[string, string]]::new()
    $waiting = [Collections.Generic.List[string]]::new()
    $checks = [Collections.Generic.HashSet[string]]::new()
    $waitLines = [Collections.Generic.Dictionary[string, string]]::new()
    foreach ($line in $lines) {
        if ($line -notmatch $pattern) { continue }
        $k = $Matches.key
        switch ($Matches.kind) {
            'wait' {
                if (-not $waiting.Contains($k)) { $waiting.Add($k) }
                $waitLines[$k] = $line
                if (Test-CheckLine $line) { [void] $checks.Add($k) } else { [void] $checks.Remove($k) }
            }
            'start' { $open[$k] = $line; [void] $waiting.Remove($k) }
            # An exit also ends a wait: a waiter that was stopped before it started writes "exit not-started".
            'exit' { [void] $open.Remove($k); [void] $waiting.Remove($k) }
        }
    }

    [pscustomobject] @{ Open = $open; Waiting = $waiting; Checks = $checks; WaitLines = $waitLines }
}

# Whether this run may be open beside the other open runs: a measurement beside none, a check beside fewer than the
# limit, all of them checks. Ahead is the number of checks that wait ahead of it and take a place first.
function Test-Beside($queue, [int] $ahead = 0) {
    $others = @($queue.Open.Keys | Where-Object { $_ -ne $key })
    if (-not $Check) {
        return $others.Count -eq 0
    }

    $measurements = @($others | Where-Object { -not (Test-CheckLine $queue.Open[$_]) })
    $measurements.Count -eq 0 -and $others.Count + $ahead -lt $maxChecks
}

# Whether it is this run's turn: a measurement is the oldest waiting run, a check has only checks ahead of it.
function Test-Turn($queue) {
    $ahead = $queue.Waiting.IndexOf($key)
    if ($ahead -lt 0 -or (-not $Check -and $ahead -gt 0)) {
        return $false
    }

    for ($i = 0; $i -lt $ahead; $i++) {
        if (-not $queue.Checks.Contains($queue.Waiting[$i])) {
            return $false
        }
    }

    Test-Beside $queue $ahead
}

# Closes the open runs of others whose process is gone or whose start names none, and the waits of others whose process is
# gone, and returns the queue without them.
function Close-Stale($queue) {
    foreach ($k in @($queue.Open.Keys)) {
        if ($k -eq $key) { continue }
        $alive = Test-Owner $queue.Open[$k]
        if ($null -eq $alive) {
            Write-Line $k 'exit' "stale-no-pid closed-by=$key"
            [void] $queue.Open.Remove($k)
        }
        elseif (-not $alive) {
            Write-Line $k 'exit' "stale closed-by=$key"
            [void] $queue.Open.Remove($k)
        }
    }

    foreach ($k in @($queue.Waiting)) {
        if ($k -ne $key -and $false -eq (Test-Owner $queue.WaitLines[$k])) {
            Write-Line $k 'exit' "stale closed-by=$key"
            [void] $queue.Waiting.Remove($k)
        }
    }

    $queue
}

New-Item -ItemType Directory -Force (Split-Path $Log) | Out-Null
if (-not (Test-Path $Log)) { New-Item -ItemType File $Log | Out-Null }

$started = $false
$timedOut = $false
$code = $null
try {
    Write-Line $key 'wait' $waiter
    while (-not $started) {
        $queue = Close-Stale (Read-Queue)
        if (Test-Turn $queue) {
            Write-Line $key 'start' $owner
            Start-Sleep -Milliseconds 300
            if (-not (Test-Beside (Read-Queue))) {
                # A run that this one may not run beside started at the same instant: back off and wait again.
                Write-Line $key 'exit' 'backoff'
                Write-Line $key 'wait' $waiter
                continue
            }

            $started = $true
            break
        }

        if (-not $queue.Waiting.Contains($key)) {
            # The wait line is no longer among the lines read: without a new one, this run would never have its turn.
            Write-Line $key 'wait' $waiter
        }

        Start-Sleep -Milliseconds 300
    }

    # The block runs in a child process, so that an `exit` in it ends the child with its code instead of this script.
    $location = (Get-Location).ProviderPath.Replace("'", "''")
    # The child writes its id to a file, so that a watch on another thread can end it and its tree at the time limit;
    # the block's output still streams through this script, which a caller may redirect.
    $pidFile = Join-Path ([IO.Path]::GetTempPath()) "queue-run-$PID-$([Guid]::NewGuid().ToString('N')).pid"
    $flagFile = "$pidFile.timeout"
    $body = @"
Set-Content -LiteralPath '$($pidFile.Replace("'", "''"))' -Value `$PID
Set-Location -LiteralPath '$location'
`$ErrorActionPreference = 'Stop'
`$global:LASTEXITCODE = 0
& {
$Command
}
`$ok = `$?
`$code = `$global:LASTEXITCODE
if (`$code -eq 0 -and -not `$ok) { `$code = 1 }
exit `$code
"@
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($body))
    $pwsh = Join-Path $PSHOME 'pwsh'
    $watch = Start-ThreadJob -ArgumentList $pidFile, $flagFile, $Timeout -ScriptBlock {
        param($pidFile, $flagFile, $limit)
        $end = [DateTime]::UtcNow + $limit
        while ([DateTime]::UtcNow -lt $end) {
            Start-Sleep -Milliseconds 500
        }

        # The child may still be writing its id at this instant: read it until it is a number, for a few seconds.
        $id = 0
        for ($try = 0; $try -lt 20 -and $id -le 0; $try++) {
            if (Test-Path -LiteralPath $pidFile) {
                [void] [int]::TryParse((Get-Content -LiteralPath $pidFile -Raw), [ref] $id)
            }

            if ($id -le 0) {
                Start-Sleep -Milliseconds 250
            }
        }

        if ($id -gt 0) {
            $child = Get-Process -Id $id -ErrorAction SilentlyContinue
            if ($child) {
                Set-Content -LiteralPath $flagFile -Value 1
                $child.Kill($true)
            }
        }
    }
    try {
        & $pwsh -NoProfile -NonInteractive -OutputFormat Text -EncodedCommand $encoded
        $code = $LASTEXITCODE
    }
    finally {
        Remove-Job $watch -Force
        if (Test-Path -LiteralPath $flagFile) {
            $timedOut = $true
            $code = 124
            Write-Warning "$key ran past its time limit of $Timeout and was ended with every process it started."
        }

        Remove-Item -LiteralPath $pidFile, $flagFile -ErrorAction SilentlyContinue
    }
}
catch {
    Write-Error $_ -ErrorAction Continue
    $code = 1
}
finally {
    if ($started) {
        Write-Line $key 'exit' "$(if ($timedOut) { 'timeout' } elseif ($null -eq $code) { 'stopped' } else { $code })"
    }
    else {
        Write-Line $key 'exit' 'not-started'
    }
}

exit $code
