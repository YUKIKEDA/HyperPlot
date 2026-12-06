# Row R3b4's closing measurements (Issue #758, docs/benchmarks/r3b4-shared-gpu.md): requirements R-1, P-3, and P-4 with
# plans that share one backend, the limit of the tick's upload (design §8.4 "1 tick の送り"), and the cost of the cache's
# sharing after FrameTick (PR #737). Sets:
#   engines  `budget engines <1|2> <move|still>` on the head (-Head) and on a build before PR #737 (-Base, an executable
#            of 5a3e753 with this scene's code), alternated head, base in odd rounds and base, head in even ones
#   views    `views auto [marked] ...`: the five pairs of two engines and the figure of two plots of Issue #680, each
#            with no mark and with a mark a tick, odd rounds in this order and even rounds reversed, the head alone
#   upload   `tick upload <data> <count> <pan>` at the pans of -Pans (a share of the view's width a tick), the pans in
#            turn, odd rounds in this order and even rounds reversed, the head alone
#   zoom     `tick zoom <data> <count> <uniform|cluster>`, the distributions in turn, odd rounds uniform first, the head
#            alone
# Usage, from PowerShell 7, through tools/queue-run.ps1:
#   pwsh -NoProfile -File benchmarks/HyperPlot.E2E/run-r3b4-close.ps1 -Out <file> -Head <exe> [-Base <exe>]
#     [-Sets engines,views,upload,zoom] [-Rounds 4] [-Data <folder>] [-UploadCount 1e8] [-Pans 0.02,0.1] [-ZoomCount 1e9]
# The data files of the upload and zoom sets (the density scene's, 800 MB at 1e8 points, 8 GB a distribution at 1e9) are
# made by the first run in -Data and kept; delete them after. A file of one row a tick goes next to the output file for
# each run of these sets (<output>.<run>.csv).
# Each run is a new process at High priority (the scene sets it). The machine log and the GPU clock log go next to the
# output file (<output>.machine.log, <output>.clocks.csv). A run whose sleeps woke too late (benchmarks/Shared/TickTimer.cs,
# Issue #702) does not count: it is counted and run again, two times at most.
param(
    [Parameter(Mandatory)] [string] $Out,
    [Parameter(Mandatory)] [string] $Head,
    [string] $Base = '',
    [string[]] $Sets = @('engines', 'views'),
    [int] $Rounds = 4,
    [int] $TimeoutSeconds = 300,
    [string] $Data = '',
    [string] $UploadCount = '1e8',
    [string[]] $Pans = @('0.02', '0.1'),
    [string] $ZoomCount = '1e9'
)

$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$machineLog = "$Out.machine.log"
$clockLog = "$Out.clocks.csv"
$failed = 0
$outRuns = 0
$keptOut = @()
$ran = [System.Collections.Generic.List[object]]::new()

function Write-Out([string] $text) {
    $text | Out-File -FilePath $Out -Append -Encoding utf8
}

# The GPU's clock over a run's ticks: the samples of the clock log between the two times of day the scene printed.
function Write-Clocks([string] $name, [string[]] $lines) {
    $line = $lines | Where-Object { $_ -match 'ran (\d\d:\d\d:\d\d\.\d+) to (\d\d:\d\d:\d\d\.\d+)' } | Select-Object -First 1
    if (-not $line -or -not (Test-Path $clockLog)) {
        return
    }

    $null = $line -match 'ran (\d\d:\d\d:\d\d\.\d+) to (\d\d:\d\d:\d\d\.\d+)'
    $from = [TimeSpan]::Parse($Matches[1])
    $to = [TimeSpan]::Parse($Matches[2])
    $clocks = @()
    $states = @{}
    # nvidia-smi holds the log open for writing: read it shared.
    $stream = [IO.FileStream]::new($clockLog, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
    $reader = [IO.StreamReader]::new($stream)
    $rows = $reader.ReadToEnd() -split "`n"
    $reader.Dispose()
    foreach ($row in $rows) {
        if ($row -match '^\d+/\d+/\d+ (\d\d:\d\d:\d\d\.\d+), (\d+) MHz, (P\d+)') {
            $at = [TimeSpan]::Parse($Matches[1])
            if ($at -ge $from -and $at -le $to) {
                $clocks += [int] $Matches[2]
                $states[$Matches[3]] = 1 + [int] $states[$Matches[3]]
            }
        }
    }

    if ($clocks.Count -gt 0) {
        $sorted = $clocks | Sort-Object
        $shares = ($states.Keys | Sort-Object | ForEach-Object { "$_=$($states[$_])" }) -join ' '
        Write-Out "gpu_clock $($name): samples=$($clocks.Count) min=$($sorted[0]) p50=$($sorted[[int][math]::Floor($sorted.Count / 2)]) max=$($sorted[-1]) MHz; $shares"
    }
}

# One run of a scene; a run whose sleeps woke too late is counted and run again, two times at most.
function Invoke-Scene([string] $name, [string] $program, [string[]] $arguments) {
    for ($again = 0; $again -le 2; $again++) {
        $lines = Invoke-SceneOnce $(if ($again -gt 0) { "$name, again $again" } else { $name }) $program $arguments
        if (-not ($lines -like 'sleep lateness out of bounds*')) {
            return
        }

        $script:outRuns++
    }

    # Out in all three runs: named in the last line, apart from the runs that passed when run again.
    $script:keptOut += $name
}

# One run; a run that fails or passes its time limit is written and counted, and the next runs (.cursor/rules/bench.mdc).
function Invoke-SceneOnce([string] $name, [string] $program, [string[]] $arguments) {
    $began = Get-Date
    Write-Out "=== $name started $($began.ToString('HH:mm:ss')): $($arguments -join ' ')"
    $stdout = "$Out.run.txt"
    $process = Start-Process -FilePath $program -ArgumentList $arguments -NoNewWindow -PassThru `
        -RedirectStandardOutput $stdout -RedirectStandardError "$Out.run.err.txt"
    $code = 'timeout'
    if ($process.WaitForExit($TimeoutSeconds * 1000)) {
        $process.WaitForExit()
        $code = $process.ExitCode
    }
    else {
        Stop-Process -Id $process.Id -Force
        $process.WaitForExit(10000) | Out-Null
    }

    $lines = @([IO.File]::ReadAllLines($stdout)) + @([IO.File]::ReadAllLines("$Out.run.err.txt"))
    $lines | Out-File -FilePath $Out -Append -Encoding utf8
    $script:ran.Add(@($name, $lines))
    Remove-Item -LiteralPath $stdout, "$Out.run.err.txt" -Force
    Write-Out "=== $name ended $((Get-Date).ToString('HH:mm:ss')) after $([math]::Round(((Get-Date) - $began).TotalSeconds, 1)) s, exit $code"
    if ("$code" -ne '0') {
        $script:failed++
    }

    return $lines
}

Set-Content -Path $Out -Value "# r3b4 closing run (Issue #758), $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), commit $(git -C $repo rev-parse --short HEAD), sets $($Sets -join ' '), head $Head, base $Base" -Encoding utf8
$watcher = $null
$clocks = $null
try {
    $watcher = Start-Process pwsh -WindowStyle Hidden -PassThru -ArgumentList @(
        '-NoProfile', '-File', (Join-Path $repo 'benchmarks\HyperPlot.DataPath\watch-machine.ps1'), '-Log', $machineLog, '-Scene', 'HyperPlot.E2E'
    )
    $clocks = Start-Process nvidia-smi -WindowStyle Hidden -PassThru -ArgumentList @(
        '--query-gpu=timestamp,clocks.gr,pstate', '--format=csv', '-lms', '200', '-f', $clockLog
    )

    if ($Sets -contains 'engines') {
        if (-not $Base) {
            throw 'the engines set needs -Base'
        }

        $scenes = @(@('1', 'move'), @('1', 'still'), @('2', 'move'), @('2', 'still'))
        for ($round = 1; $round -le $Rounds; $round++) {
            $order = if ($round % 2) { @('head', 'base') } else { @('base', 'head') }
            foreach ($scene in $scenes) {
                foreach ($side in $order) {
                    $program = if ($side -eq 'head') { $Head } else { $Base }
                    Invoke-Scene "engines $($scene[0]) $($scene[1]) $side, round $round" $program @('budget', 'engines', $scene[0], $scene[1])
                }
            }
        }
    }

    if ($Sets -contains 'views') {
        $scenes = @(
            @('uniform', 'uniform'),
            @('cluster:10', 'cluster:10'),
            @('uniform', 'cluster:10'),
            @('cluster:14', 'cluster:14'),
            @('uniform', 'tiny'),
            @('figure', 'uniform', 'uniform')
        )
        for ($round = 1; $round -le $Rounds; $round++) {
            $order = if ($round % 2) { 0..($scenes.Count - 1) } else { ($scenes.Count - 1)..0 }
            $marks = if ($round % 2) { @($false, $true) } else { @($true, $false) }
            foreach ($i in $order) {
                foreach ($marked in $marks) {
                    [string[]] $arguments = @('views', 'auto') + $(if ($marked) { @('marked') } else { @() }) + $scenes[$i]
                    Invoke-Scene "views $($arguments[1..($arguments.Count - 1)] -join ' '), round $round" $Head $arguments
                }
            }
        }
    }

    if (($Sets -contains 'upload' -or $Sets -contains 'zoom') -and -not $Data) {
        throw 'the upload and zoom sets need -Data'
    }

    if ($Sets -contains 'upload') {
        for ($round = 1; $round -le $Rounds; $round++) {
            $order = if ($round % 2) { $Pans } else { $Pans[($Pans.Count - 1)..0] }
            foreach ($pan in $order) {
                $file = "$Out.upload-$($pan -replace '[^0-9]', '')-r$round.csv"
                Invoke-Scene "upload $UploadCount pan $pan, round $round" $Head @('tick', 'upload', $Data, $UploadCount, $pan, $file)
            }
        }
    }

    if ($Sets -contains 'zoom') {
        for ($round = 1; $round -le $Rounds; $round++) {
            $order = if ($round % 2) { @('uniform', 'cluster') } else { @('cluster', 'uniform') }
            foreach ($distribution in $order) {
                $file = "$Out.zoom-$distribution-r$round.csv"
                Invoke-Scene "zoom $ZoomCount $distribution, round $round" $Head @('tick', 'zoom', $Data, $ZoomCount, $distribution, $file)
            }
        }
    }
}
catch {
    Write-Out "## FAILED: $_"
    $failed++
}
finally {
    if ($null -ne $watcher) {
        New-Item -ItemType File -Force -Path "$machineLog.stop" | Out-Null
        $watcher.WaitForExit(30000) | Out-Null
    }

    if ($null -ne $clocks -and -not $clocks.HasExited) {
        Stop-Process -Id $clocks.Id -Force
        $clocks.WaitForExit(10000) | Out-Null
    }

    Write-Out '## GPU clock over the ticks of each run'
    foreach ($run in $ran) {
        Write-Clocks $run[0] $run[1]
    }

    Write-Out "## runs that failed: $failed; runs marked out by their sleep lateness: $outRuns; out in all three runs: $(if ($keptOut) { $keptOut -join ', ' } else { 'none' })"
    Write-Out "DONE $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
}

exit $failed
