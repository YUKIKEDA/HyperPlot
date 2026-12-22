# Row R3e4 (docs/benchmarks/r3e4-segment-colors.md): the scenes `segment-colors ...` (SegmentColorsScene) of the lines
# colored one by one, for each side in turn: a side is "label=executable", a NativeAOT build of the row's branch (or of a
# variant of it). Each scene is a space-separated list of the scene's arguments, e.g. "rule number" or "record rule".
# Rounds alternate the order: odd rounds the sides and the scenes as given, even rounds both reversed.
# Usage, from PowerShell 7, through tools/queue-run.ps1 (called with &: pwsh -File binds only the first item of a list):
#   & benchmarks/HyperPlot.E2E/run-r3e4-segment-colors.ps1 -Out <file> -Sides <side>,<side>
#     -Scenes "rule number","rule one" [-Rounds 3] [-TimeoutSeconds 600]
# The machine log goes next to the output file (<output>.machine.log). A run whose sleeps woke too late
# (benchmarks/Shared/TickTimer.cs, Issue #702) does not count: it is counted and run again, two times at most. Every
# process starts with no window of its own (System.Diagnostics.Process, CreateNoWindow).
param(
    [Parameter(Mandatory)] [string] $Out,
    [Parameter(Mandatory)] [string[]] $Sides,
    [Parameter(Mandatory)] [string[]] $Scenes,
    [int] $Rounds = 3,
    [int] $TimeoutSeconds = 600
)

$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$machineLog = "$Out.machine.log"
$failed = 0
$outRuns = 0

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

Set-Content -Path $Out -Value "# r3e4 segment colors run (Issue #810), $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), commit $(git -C $repo rev-parse --short HEAD), sides $($Sides -join ' '), scenes $($Scenes -join ' | '), rounds $Rounds" -Encoding utf8
$watcher = $null
try {
    $watcher = Start-Hidden 'pwsh' @(
        '-NoProfile', '-File', (Join-Path $repo 'benchmarks\HyperPlot.DataPath\watch-machine.ps1'), '-Log', $machineLog, '-Scene', 'HyperPlot.E2E'
    ) $false
    for ($round = 1; $round -le $Rounds; $round++) {
        $sideOrder = if ($round % 2) { $Sides } else { @($Sides[($Sides.Count - 1)..0]) }
        $sceneOrder = if ($round % 2) { $Scenes } else { @($Scenes[($Scenes.Count - 1)..0]) }
        foreach ($scene in $sceneOrder) {
            foreach ($side in $sideOrder) {
                $label, $head = $side -split '=', 2
                $arguments = @('segment-colors') + @($scene -split ' ' | Where-Object { $_ -ne '' })
                for ($again = 0; $again -le 2; $again++) {
                    $name = "$scene $label, round $round$(if ($again -gt 0) { ", again $again" })"
                    $lines = Invoke-Once $name $head $arguments
                    if (-not ($lines -like 'sleep lateness out of bounds*')) {
                        break
                    }

                    $outRuns++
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

    Write-Out "## runs that failed: $failed; runs marked out by their sleep lateness: $outRuns"
    Write-Out "DONE $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
}

exit $failed
