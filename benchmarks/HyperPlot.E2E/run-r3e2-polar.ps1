# Row R3e2 (docs/benchmarks/r3e2-polar-points.md): the polar scenes of PolarScene, each scene for each side in turn. A side is
# "label=executable", a build of a commit; a scene is the arguments after "polar", as one string. Odd rounds run the sides
# as given and even rounds reversed, so that each side runs first as often as second.
# Usage, from PowerShell 7, through tools/queue-run.ps1:
#   pwsh -NoProfile -File benchmarks/HyperPlot.E2E/run-r3e2-polar.ps1 -Out <file> -Sides <side>[,<side>]
#     -Scenes '<scene>','<scene>' [-Rounds 2] [-TimeoutSeconds 900] [-ClockMs 25]
# The machine log and the GPU clock log go next to the output file (<output>.machine.log, <output>.clocks.csv). A run whose
# sleeps woke too late (benchmarks/Shared/TickTimer.cs, Issue #702) does not count: it is counted and run again, two times
# at most. Every process starts with no window of its own (System.Diagnostics.Process, CreateNoWindow).
param(
    [Parameter(Mandatory)] [string] $Out,
    [Parameter(Mandatory)] [string[]] $Sides,
    [Parameter(Mandatory)] [string[]] $Scenes,
    [int] $Rounds = 2,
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

Set-Content -Path $Out -Value "# r3e2 polar run (Issue #806), $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), commit $(git -C $repo rev-parse --short HEAD), sides $($Sides -join ' '), clock every $ClockMs ms" -Encoding utf8
$watcher = $null
$clocks = $null
try {
    $watcher = Start-Hidden 'pwsh' @(
        '-NoProfile', '-File', (Join-Path $repo 'benchmarks\HyperPlot.DataPath\watch-machine.ps1'), '-Log', $machineLog, '-Scene', 'HyperPlot.E2E'
    ) $false
    $clocks = Start-Hidden 'nvidia-smi' @(
        '--query-gpu=timestamp,pstate,clocks.gr,clocks.mem,utilization.gpu', '--format=csv', '-lms', "$ClockMs", '-f', $clockLog
    ) $false

    for ($round = 1; $round -le $Rounds; $round++) {
        $sideOrder = if ($round % 2) { $Sides } else { @($Sides[($Sides.Count - 1)..0]) }
        foreach ($scene in $Scenes) {
            foreach ($side in $sideOrder) {
                $label, $head = $side -split '=', 2
                $passed = $false
                for ($again = 0; $again -le 2; $again++) {
                    $name = "polar $scene $label, round $round$(if ($again -gt 0) { ", again $again" })"
                    $lines = Invoke-Once $name $head (@('polar') + ($scene -split ' '))
                    if (-not ($lines -like 'sleep lateness out of bounds*')) {
                        $passed = $true
                        break
                    }

                    $outRuns++
                }

                if (-not $passed) {
                    $keptOut += "polar $scene $label, round $round"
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

    Write-Out "## runs that failed: $failed; runs marked out by their sleep lateness: $outRuns; out in all runs: $(if ($keptOut) { $keptOut -join ', ' } else { 'none' })"
    Write-Out "DONE $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
}

exit $failed
