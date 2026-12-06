# Spike Issue #761 (docs/benchmarks/r3b4-p3-estimate.md): the scene `estimate <data> <count> <one|two> <frame file>`
# (EstimateScene) with two engines and with one, alternated: odd rounds two then one, even rounds one then two. Each run
# writes one row a frame next to the output file (<output>.<two|one>-r<round>.csv).
# Usage, from PowerShell 7, through tools/queue-run.ps1:
#   pwsh -NoProfile -File benchmarks/HyperPlot.E2E/run-r3b4-p3-estimate.ps1 -Out <file> -Head <exe> -Data <folder>
#     [-FirstRound 1] [-Rounds 3] [-Count 1e9] [-TimeoutSeconds 900] [-ClockMs 25]
# -FirstRound runs the rounds from it to -Rounds, so that a first round read alone is followed by the rest.
# The data files (8 GB at 1e9 points) are made by the first run in -Data and kept; delete them after.
# Each run is a new process at High priority (the scene sets it). The machine log and the GPU clock log go next to the
# output file (<output>.machine.log, <output>.clocks.csv); the clock is sampled every -ClockMs ms, so that each frame's
# clock can be read from the sample nearest its time of day. A run whose sleeps woke too late
# (benchmarks/Shared/TickTimer.cs, Issue #702) does not count: it is counted and run again, two times at most.
param(
    [Parameter(Mandatory)] [string] $Out,
    [Parameter(Mandatory)] [string] $Head,
    [Parameter(Mandatory)] [string] $Data,
    [int] $FirstRound = 1,
    [int] $Rounds = 3,
    [string] $Count = '1e9',
    [int] $TimeoutSeconds = 900,
    [int] $ClockMs = 25
)

$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$machineLog = "$Out.machine.log"
$clockLog = "$Out.clocks.csv"
$failed = 0
$outRuns = 0
$keptOut = @()

function Write-Out([string] $text) {
    $text | Out-File -FilePath $Out -Append -Encoding utf8
}

# One run; a run that fails or passes its time limit is written and counted (.cursor/rules/bench.mdc).
function Invoke-Once([string] $name, [string[]] $arguments) {
    $began = Get-Date
    Write-Out "=== $name started $($began.ToString('HH:mm:ss')): $($arguments -join ' ')"
    $stdout = "$Out.run.txt"
    $process = Start-Process -FilePath $Head -ArgumentList $arguments -NoNewWindow -PassThru `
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
    Remove-Item -LiteralPath $stdout, "$Out.run.err.txt" -Force
    Write-Out "=== $name ended $((Get-Date).ToString('HH:mm:ss')) after $([math]::Round(((Get-Date) - $began).TotalSeconds, 1)) s, exit $code"
    if ("$code" -ne '0') {
        $script:failed++
    }

    return $lines
}

Set-Content -Path $Out -Value "# r3b4 P-3 estimate run (Issue #761), $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), commit $(git -C $repo rev-parse --short HEAD), head $Head, clock every $ClockMs ms" -Encoding utf8
$watcher = $null
$clocks = $null
try {
    $watcher = Start-Process pwsh -WindowStyle Hidden -PassThru -ArgumentList @(
        '-NoProfile', '-File', (Join-Path $repo 'benchmarks\HyperPlot.DataPath\watch-machine.ps1'), '-Log', $machineLog, '-Scene', 'HyperPlot.E2E'
    )
    $clocks = Start-Process nvidia-smi -WindowStyle Hidden -PassThru -ArgumentList @(
        '--query-gpu=timestamp,pstate,clocks.gr,clocks.mem,utilization.gpu', '--format=csv', '-lms', "$ClockMs", '-f', $clockLog
    )

    for ($round = $FirstRound; $round -le $Rounds; $round++) {
        $order = if ($round % 2) { @('two', 'one') } else { @('one', 'two') }
        foreach ($engines in $order) {
            $file = "$Out.$engines-r$round.csv"
            $passed = $false
            for ($again = 0; $again -le 2; $again++) {
                $name = "estimate $Count $engines, round $round$(if ($again -gt 0) { ", again $again" })"
                $lines = Invoke-Once $name @('estimate', $Data, $Count, $engines, $file)
                if (-not ($lines -like 'sleep lateness out of bounds*')) {
                    $passed = $true
                    break
                }

                $outRuns++
            }

            # Out in all three runs: named in the last line, apart from the runs that passed when run again.
            if (-not $passed) {
                $keptOut += "estimate $Count $engines, round $round"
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

    Write-Out "## runs that failed: $failed; runs marked out by their sleep lateness: $outRuns; out in all three runs: $(if ($keptOut) { $keptOut -join ', ' } else { 'none' })"
    Write-Out "DONE $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
}

exit $failed
