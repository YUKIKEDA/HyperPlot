# Spike Issue #767 (docs/benchmarks/r3b5-clock-scale.md): the scene `estimate <data> <count> <one|two|lead> <frame file>`
# (EstimateScene) of spike #761, for each side in turn: a side is "label=executable=clock", where clock is "off",
# "floor:halving", or "floor:halving:W:cap" (spike #778's trial; the scene reads it from HYPERPLOT_CLOCK; the build of main
# reads nothing). -Engines rise draws spike #778's episodes for the rise of the GPU's clock. Rounds alternate the order:
# odd rounds the sides as given and two engines then one, even rounds the sides reversed and one engine then two. With
# -Screen "label=clock;…", each run draws only the zoom script once for each candidate of the list (HYPERPLOT_CLOCK_LIST),
# the list started one further each round (HYPERPLOT_CLOCK_ROUND). Each run writes one row a frame next to the output
# file (<output>.<side>.<engines>-r<round>.csv, and .<candidate>.csv after it with -Screen).
# Usage, from PowerShell 7, through tools/queue-run.ps1:
#   pwsh -NoProfile -File benchmarks/HyperPlot.E2E/run-r3b5-clock-scale.ps1 -Out <file> -Sides <side>,<side> -Data <folder>
#     [-Engines two,one] [-Screen <list>] [-FirstRound 1] [-Rounds 3] [-Count 1e9] [-TimeoutSeconds 900] [-ClockMs 25]
# The data files (8 GB at 1e9 points) are made by the first run in -Data and kept; delete them after. The machine log and
# the GPU clock log go next to the output file (<output>.machine.log, <output>.clocks.csv). A run whose sleeps woke too
# late (benchmarks/Shared/TickTimer.cs, Issue #702) does not count: it is counted and run again, two times at most.
param(
    [Parameter(Mandatory)] [string] $Out,
    [Parameter(Mandatory)] [string[]] $Sides,
    [Parameter(Mandatory)] [string] $Data,
    [string[]] $Engines = @('two', 'one'),
    [string] $Screen = '',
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
function Invoke-Once([string] $name, [string] $head, [string[]] $arguments) {
    $began = Get-Date
    Write-Out "=== $name started $($began.ToString('HH:mm:ss')): $head $($arguments -join ' ') (HYPERPLOT_CLOCK=$env:HYPERPLOT_CLOCK HYPERPLOT_CLOCK_LIST=$env:HYPERPLOT_CLOCK_LIST HYPERPLOT_CLOCK_ROUND=$env:HYPERPLOT_CLOCK_ROUND)"
    $stdout = "$Out.run.txt"
    $process = Start-Process -FilePath $head -ArgumentList $arguments -NoNewWindow -PassThru `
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

Set-Content -Path $Out -Value "# r3b5 clock scale run (Issues #767 and #778), $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), commit $(git -C $repo rev-parse --short HEAD), sides $($Sides -join ' '), engines $($Engines -join ' '), screen '$Screen', clock every $ClockMs ms" -Encoding utf8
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
        $sideOrder = if ($round % 2) { $Sides } else { @($Sides[($Sides.Count - 1)..0]) }
        $engineOrder = if ($round % 2) { $Engines } else { @($Engines[($Engines.Count - 1)..0]) }
        foreach ($side in $sideOrder) {
            $label, $head, $clock = $side -split '=', 3
            foreach ($kind in $engineOrder) {
                $env:HYPERPLOT_CLOCK = $clock
                $env:HYPERPLOT_CLOCK_LIST = if ($Screen) { $Screen } else { $null }
                $env:HYPERPLOT_CLOCK_ROUND = "$($round - 1)"
                $file = "$Out.$label.$kind-r$round.csv"
                $passed = $false
                for ($again = 0; $again -le 2; $again++) {
                    $name = "estimate $Count $label $kind, round $round$(if ($again -gt 0) { ", again $again" })"
                    $lines = Invoke-Once $name $head @('estimate', $Data, $Count, $kind, $file)
                    if (-not ($lines -like 'sleep lateness out of bounds*')) {
                        $passed = $true
                        break
                    }

                    $outRuns++
                }

                if (-not $passed) {
                    $keptOut += "estimate $Count $label $kind, round $round"
                }
            }
        }
    }
}
catch {
    Write-Out "## FAILED: $_"
    $failed++
}
finally {
    $env:HYPERPLOT_CLOCK = $null
    $env:HYPERPLOT_CLOCK_LIST = $null
    $env:HYPERPLOT_CLOCK_ROUND = $null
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
