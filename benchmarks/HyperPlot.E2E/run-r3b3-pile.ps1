# Issue #712's spike: the scene `pile <data> <count> <frame file> <forward|reverse>` (PileScene) for each count, in rounds:
# odd rounds take the counts in order and the diameters forward, even rounds the counts reversed and the diameters reversed.
# Each run writes one row a frame next to the output file (<output>.<count>-r<round>.csv) and the exact piles of its views
# (<output>.<count>-r<round>.csv.piles.csv).
# Usage, from PowerShell 7, through tools/queue-run.ps1 (its -Timeout bounds the whole script):
#   pwsh -NoProfile -File benchmarks/HyperPlot.E2E/run-r3b3-pile.ps1 -Out <file> -Head <exe> -Data <folder>
#     [-Rounds 3] [-Counts 4e6,8e6,1.6e7] [-ClockMs 200]
# The data files are made by the first run in -Data and kept; delete them after.
# Each run is a new process at High priority (the scene sets it), started in this shell, not in a window of its own. The
# GPU clock is read every -ClockMs ms by a background job (<output>.clocks.csv), one nvidia-smi query at a time, until the
# script ends. A run whose sleeps woke too late (benchmarks/Shared/TickTimer.cs, Issue #702) does not count: it is
# counted and run again, two times at most.
param(
    [Parameter(Mandatory)] [string] $Out,
    [Parameter(Mandatory)] [string] $Head,
    [Parameter(Mandatory)] [string] $Data,
    [int] $Rounds = 3,
    [string[]] $Counts = @('4e6', '8e6', '1.6e7'),
    [int] $ClockMs = 200
)

$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$clockLog = "$Out.clocks.csv"
$stop = "$Out.clocks.stop"
$failed = 0
$outRuns = 0
$keptOut = @()

function Write-Out([string] $text) {
    $text | Out-File -FilePath $Out -Append -Encoding utf8
}

# One run; a run that fails is written and counted (.cursor/rules/bench.mdc).
function Invoke-Once([string] $name, [string[]] $arguments) {
    $began = Get-Date
    Write-Out "=== $name started $($began.ToString('HH:mm:ss')): $($arguments -join ' ')"
    $lines = @(& $Head @arguments 2>&1 | ForEach-Object { "$_" })
    $code = $LASTEXITCODE
    $lines | Out-File -FilePath $Out -Append -Encoding utf8
    Write-Out "=== $name ended $((Get-Date).ToString('HH:mm:ss')) after $([math]::Round(((Get-Date) - $began).TotalSeconds, 1)) s, exit $code"
    if ("$code" -ne '0') {
        $script:failed++
    }

    return $lines
}

Set-Content -Path $Out -Value "# r3b3 pile run (Issue #712), $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), commit $(git -C $repo rev-parse --short HEAD), head $Head, clock every $ClockMs ms" -Encoding utf8
Remove-Item -LiteralPath $stop -Force -ErrorAction SilentlyContinue
$clocks = $null
try {
    $clocks = Start-Job -ArgumentList $clockLog, $stop, $ClockMs -ScriptBlock {
        param($log, $stopFile, $ms)
        'timestamp, pstate, clocks.gr [MHz], clocks.mem [MHz], utilization.gpu [%]' | Set-Content -Path $log -Encoding utf8
        while (-not (Test-Path -LiteralPath $stopFile)) {
            nvidia-smi --query-gpu=timestamp,pstate,clocks.gr,clocks.mem,utilization.gpu --format=csv,noheader |
                Add-Content -Path $log -Encoding utf8
            Start-Sleep -Milliseconds $ms
        }
    }

    for ($round = 1; $round -le $Rounds; $round++) {
        $order = if ($round % 2) { $Counts } else { @($Counts[($Counts.Count - 1)..0]) }
        $direction = if ($round % 2) { 'forward' } else { 'reverse' }
        foreach ($count in $order) {
            $file = "$Out.$count-r$round.csv"
            $passed = $false
            for ($again = 0; $again -le 2; $again++) {
                $name = "pile $count $direction, round $round$(if ($again -gt 0) { ", again $again" })"
                $lines = Invoke-Once $name @('pile', $Data, $count, $file, $direction)
                if (-not ($lines -like 'sleep lateness out of bounds*')) {
                    $passed = $true
                    break
                }

                $outRuns++
            }

            if (-not $passed) {
                $keptOut += "pile $count, round $round"
            }
        }
    }
}
catch {
    Write-Out "## FAILED: $_"
    $failed++
}
finally {
    if ($null -ne $clocks) {
        New-Item -ItemType File -Force -Path $stop | Out-Null
        Wait-Job -Job $clocks -Timeout 30 | Out-Null
        Remove-Job -Job $clocks -Force
        Remove-Item -LiteralPath $stop -Force -ErrorAction SilentlyContinue
    }

    Write-Out "## runs that failed: $failed; runs marked out by their sleep lateness: $outRuns; out in all three runs: $(if ($keptOut) { $keptOut -join ', ' } else { 'none' })"
    Write-Out "DONE $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
}

exit $failed
