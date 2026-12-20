# Row R3b5 (docs/benchmarks/r3b5-clock-impl.md): the scene `estimate <data> <count> <one|two> <frame file>`
# (EstimateScene) of spike #784's measurement (docs/benchmarks/r3b5-clock-min-rise.md), for each side in turn: a side is
# "label=executable", a build of the row's branch or of main. Rounds alternate the order as spike #784's did: odd rounds
# the sides as given and two engines then one, even rounds the sides reversed and one engine then two. Each run writes one
# row a frame next to the output file (<output>.<side>.<engines>-r<round>.csv).
# Usage, from PowerShell 7, through tools/queue-run.ps1:
#   pwsh -NoProfile -File benchmarks/HyperPlot.E2E/run-r3b5-clock-impl.ps1 -Out <file> -Sides <side>,<side> -Data <folder>
#     [-Engines two,one] [-FirstRound 1] [-Rounds 3] [-Count 1e9] [-TimeoutSeconds 1200] [-ClockMs 25]
# The data files (8 GB at 1e9 points) are made by the first run in -Data and kept; delete them after. The machine log and
# the GPU clock log go next to the output file (<output>.machine.log, <output>.clocks.csv). A run whose sleeps woke too
# late (benchmarks/Shared/TickTimer.cs, Issue #702) does not count: it is counted and run again, two times at most. Every
# process starts with no window of its own (System.Diagnostics.Process, CreateNoWindow).
param(
    [Parameter(Mandatory)] [string] $Out,
    [Parameter(Mandatory)] [string[]] $Sides,
    [Parameter(Mandatory)] [string] $Data,
    [string[]] $Engines = @('two', 'one'),
    [int] $FirstRound = 1,
    [int] $Rounds = 3,
    [string] $Count = '1e9',
    [int] $TimeoutSeconds = 1200,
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

# Starts a process with no window, its output read in the background when asked for.
function Start-Hidden([string] $file, [string[]] $arguments, [bool] $read) {
    $info = [Diagnostics.ProcessStartInfo]::new($file)
    foreach ($argument in $arguments) {
        $info.ArgumentList.Add($argument)
    }

    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $read
    $info.RedirectStandardError = $read
    return [Diagnostics.Process]::Start($info)
}

# One run; a run that fails or passes its time limit is written and counted (.cursor/rules/bench.mdc).
function Invoke-Once([string] $name, [string] $head, [string[]] $arguments) {
    $began = Get-Date
    Write-Out "=== $name started $($began.ToString('HH:mm:ss')): $head $($arguments -join ' ')"
    $process = Start-Hidden $head $arguments $true
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $code = 'timeout'
    if ($process.WaitForExit($TimeoutSeconds * 1000)) {
        $process.WaitForExit()
        $code = $process.ExitCode
    }
    else {
        $process.Kill($true)
        $process.WaitForExit(10000) | Out-Null
    }

    $lines = @($stdout.Result -split "`r?`n" | Where-Object { $_ -ne '' }) + @($stderr.Result -split "`r?`n" | Where-Object { $_ -ne '' })
    $lines | Out-File -FilePath $Out -Append -Encoding utf8
    Write-Out "=== $name ended $((Get-Date).ToString('HH:mm:ss')) after $([math]::Round(((Get-Date) - $began).TotalSeconds, 1)) s, exit $code"
    if ("$code" -ne '0') {
        $script:failed++
    }

    return $lines
}

Set-Content -Path $Out -Value "# r3b5 clock impl run (Issue #759), $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), commit $(git -C $repo rev-parse --short HEAD), sides $($Sides -join ' '), engines $($Engines -join ' '), clock every $ClockMs ms" -Encoding utf8
$watcher = $null
$clocks = $null
try {
    $watcher = Start-Hidden 'pwsh' @(
        '-NoProfile', '-File', (Join-Path $repo 'benchmarks\HyperPlot.DataPath\watch-machine.ps1'), '-Log', $machineLog, '-Scene', 'HyperPlot.E2E'
    ) $false
    $clocks = Start-Hidden 'nvidia-smi' @(
        '--query-gpu=timestamp,pstate,clocks.gr,clocks.mem,utilization.gpu', '--format=csv', '-lms', "$ClockMs", '-f', $clockLog
    ) $false

    for ($round = $FirstRound; $round -le $Rounds; $round++) {
        $sideOrder = if ($round % 2) { $Sides } else { @($Sides[($Sides.Count - 1)..0]) }
        $engineOrder = if ($round % 2) { $Engines } else { @($Engines[($Engines.Count - 1)..0]) }
        foreach ($side in $sideOrder) {
            $label, $head = $side -split '=', 2
            foreach ($kind in $engineOrder) {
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
    if ($null -ne $watcher) {
        New-Item -ItemType File -Force -Path "$machineLog.stop" | Out-Null
        $watcher.WaitForExit(30000) | Out-Null
    }

    if ($null -ne $clocks -and -not $clocks.HasExited) {
        $clocks.Kill()
        $clocks.WaitForExit(10000) | Out-Null
    }

    Write-Out "## runs that failed: $failed; runs marked out by their sleep lateness: $outRuns; out in all three runs: $(if ($keptOut) { $keptOut -join ', ' } else { 'none' })"
    Write-Out "DONE $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
}

exit $failed
