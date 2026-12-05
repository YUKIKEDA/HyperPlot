# Row R3c's measurement (Issue #526, design §9 "散布のヒットテストと選択（行 R3c、Issue #471）"): the hit test and the selection
# scenes of this project on a NativeAOT build. The figures the requirements wait for come first: P-6 (the mouse alone over
# 1e7 selected raw points) and P-5 (the hit test at 1e9 points, uniform, then clustered); then the selection over a density
# whose cells are fills (a lasso over the panel) and over one whose cells have tiles (docs/benchmarks/r3c-hittest.md).
# Usage, from PowerShell 7: pwsh -NoProfile -File benchmarks/HyperPlot.E2E/run-r3c-hittest.ps1 <output file> [-Pilot] [-Only <steps>]
# -Pilot runs every step small (1e7 points, 60 frames, one round) to check the script before the machine is taken.
# -Only runs the named steps alone (selection-points, hittest-uniform, hittest-clustered, hittest-lines-1e6,
# hittest-lines-1e3, points-uniform, points-clustered, selection-fills, selection-tiles). The lines and the points steps are
# the re-measurement of Issue #569 (design §9 "要件 P-5 の `HitMode.X` の測り直し"): the vertical lines of 1e9 points, and
# the CPU path's 131,072 points of row R3a's scene. -Tag names the queue's prefix and the folders (r3c526 by default).
# The machine is shared and no run waits for it to be quiet (.cursor/rules/bench.mdc): each scene prints the cores the other
# processes used. The machine log and the GPU clock log go next to the output file (<output>.machine.log,
# <output>.clocks.csv). The whole run waits for the machine and holds it through tools/queue-run.ps1 (prefix -Tag, label run);
# each step's start, end, and exit code go to the output file, and the first step that fails or passes its time limit stops the
# rest. The data (8 GB a distribution at 1e9, and the index's copy of
# 12 GB while a scene runs) goes under .dev/ and is deleted at the end with the published build.
param(
    [Parameter(Mandatory)] [string] $Out,
    [switch] $Pilot,
    [string[]] $Only = @(),
    [string] $Tag = 'r3c526',
    # Set by the script itself when it runs again inside the queue.
    [switch] $Queued
)

$ErrorActionPreference = 'Stop'
# pwsh -File passes "a,b" as one string.
$Only = @($Only | ForEach-Object { $_ -split ',' } | Where-Object { $_ })
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
# The main checkout's .dev/, also from a worktree under it: the parent of the shared .git folder.
$dev = Join-Path (Split-Path -Parent (Resolve-Path (git -C $repo rev-parse --path-format=absolute --git-common-dir))) '.dev'
$data = Join-Path $dev "$Tag-data"
$publish = Join-Path $dev "$Tag-pub"
$machineLog = "$Out.machine.log"
$clockLog = "$Out.clocks.csv"
$exe = Join-Path $publish 'HyperPlot.E2E.exe'
$stopped = $false
$outRuns = 0
$keptOut = @()

function Write-Out([string] $text) {
    $text | Out-File -FilePath $Out -Append -Encoding utf8
}

# One step: the scene with a time limit. A step that fails, or that is stopped at its limit (no result), stops the steps after it.
# A run whose sleeps woke too late (benchmarks/Shared/TickTimer.cs, Issue #702) does not count: it is counted
# and run again, two times at most.
function Invoke-Step([string] $name, [int] $minutes, [string[]] $arguments) {
    if ($Only.Count -gt 0 -and $name -notin $Only) {
        return
    }

    for ($again = 0; $again -le 2; $again++) {
        if ($script:stopped) {
            Write-Out "=== $name not run: an earlier step stopped the run"
            return
        }

        $lines = Invoke-StepOnce $(if ($again -gt 0) { "$name, again $again" } else { $name }) $minutes $arguments
        if (-not ($lines -like 'sleep lateness out of bounds*')) {
            return
        }

        $script:outRuns++
    }

    # Out in all three runs: named in the last line, apart from the runs that passed when run again.
    $script:keptOut += $name
}

# One run of a step; returns the lines the scene printed.
function Invoke-StepOnce([string] $name, [int] $minutes, [string[]] $arguments) {
    $began = Get-Date
    Write-Out "=== $name started $($began.ToString('HH:mm:ss')): $($arguments -join ' ')"
    $stdout = "$Out.step.out"
    $stderr = "$Out.step.err"
    $process = Start-Process -FilePath $exe -ArgumentList $arguments -NoNewWindow -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    $null = $process.Handle
    $code = 'timeout'
    if ($process.WaitForExit($minutes * 60000)) {
        $code = $process.ExitCode
    }
    else {
        Stop-Process -Id $process.Id -Force
        $process.WaitForExit()
    }

    $lines = @(Get-Content -LiteralPath $stdout, $stderr)
    $lines | Out-File -FilePath $Out -Append -Encoding utf8
    Remove-Item -LiteralPath $stdout, $stderr -Force
    Write-Out "=== $name ended $((Get-Date).ToString('HH:mm:ss')) after $([math]::Round(((Get-Date) - $began).TotalSeconds, 1)) s, exit $code"
    if ("$code" -ne '0') {
        $script:stopped = $true
    }

    return $lines
}

# The run takes the machine through the shared queue, as one run: it starts this script again inside the queue.
if (-not $Queued) {
    $quote = { "'" + "$args".Replace("'", "''") + "'" }
    $again = "& pwsh -NoProfile -File $(& $quote $PSCommandPath) -Out $(& $quote ([IO.Path]::GetFullPath($Out))) -Tag $(& $quote $Tag) -Queued"
    if ($Pilot) { $again += ' -Pilot' }
    if ($Only.Count -gt 0) { $again += " -Only $(& $quote ($Only -join ','))" }
    & (Join-Path $repo 'tools\queue-run.ps1') -Prefix $Tag -Label run -Command ([scriptblock]::Create($again))
    exit $LASTEXITCODE
}
Set-Content -Path $Out -Value "# hit test and selection run (Issue #526), $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), commit $(git -C $repo rev-parse --short HEAD), pilot $($Pilot.IsPresent)" -Encoding utf8
$watcher = $null
$clocks = $null
try {
    # No executable of an earlier build stays to be measured when this publish fails.
    if (Test-Path $publish) {
        Remove-Item -LiteralPath $publish -Recurse -Force
    }

    $env:PATH += ';C:\Program Files (x86)\Microsoft Visual Studio\Installer'
    Write-Out '## publish'
    dotnet publish (Join-Path $repo 'benchmarks\HyperPlot.E2E') -c Release -r win-x64 -o $publish 2>&1 |
        ForEach-Object { "$_" } | Out-File -FilePath $Out -Append -Encoding utf8
    $published = $LASTEXITCODE
    if ($published -ne 0 -or -not (Test-Path $exe)) {
        throw "publish failed with exit $published"
    }

    Write-Out "## executable $((Get-Item $exe).Length) bytes, written $((Get-Item $exe).LastWriteTime.ToString('HH:mm:ss'))"
    New-Item -ItemType Directory -Force -Path $data | Out-Null
    $watcher = Start-Process pwsh -WindowStyle Hidden -PassThru -ArgumentList @(
        '-NoProfile', '-File', (Join-Path $repo 'benchmarks\HyperPlot.DataPath\watch-machine.ps1'), '-Log', $machineLog, '-Scene', 'HyperPlot.E2E'
    )
    $clocks = Start-Process nvidia-smi -WindowStyle Hidden -PassThru -ArgumentList @(
        '--query-gpu=timestamp,clocks.gr,pstate', '--format=csv', '-lms', '200', '-f', $clockLog
    )

    $many = $Pilot ? '1e7' : '1e9'
    $frames = $Pilot ? '60' : '300'
    $rounds = $Pilot ? '1' : '3'
    Invoke-Step 'selection-points' 10 @('selection', '1e7', 'points', $frames, $rounds)
    Invoke-Step 'hittest-uniform' 25 @('hittest', $data, $many, 'uniform')
    Invoke-Step 'hittest-clustered' 40 @('hittest', $data, $many, 'cluster', '6')
    Invoke-Step 'hittest-lines-1e6' 25 @('hittest-lines', $data, $many, ($Pilot ? '1e4' : '1e6'))
    Invoke-Step 'hittest-lines-1e3' 25 @('hittest-lines', $data, $many, ($Pilot ? '1e1' : '1e3'))
    Invoke-Step 'points-uniform' 5 @('points', '131072', '6', '1', 'uniform', ($Pilot ? '60' : '600'))
    Invoke-Step 'points-clustered' 5 @('points', '131072', '6', '0.6', 'cluster', ($Pilot ? '60' : '600'))
    Invoke-Step 'selection-fills' 5 @('selection', '200000', 'density', $frames, $rounds)
    Invoke-Step 'selection-tiles' 5 @('selection', '1000000', 'density', $frames, $rounds)
}
catch {
    Write-Out "## FAILED: $_"
    $stopped = $true
}
finally {
    if ($null -ne $watcher) {
        New-Item -ItemType File -Force -Path "$machineLog.stop" | Out-Null
        $watcher.WaitForExit(30000) | Out-Null
    }

    if ($null -ne $clocks -and -not $clocks.HasExited) {
        Stop-Process -Id $clocks.Id -Force
    }

    foreach ($folder in @($data, $publish)) {
        if (Test-Path $folder) {
            Remove-Item -LiteralPath $folder -Recurse -Force
        }
    }

    Write-Out "## stopped early: $stopped; runs marked out by their sleep lateness: $outRuns; out in all three runs: $(if ($keptOut) { $keptOut -join ', ' } else { 'none' }); cleaned up $(Get-Date -Format 'HH:mm:ss'); left: $(@($data, $publish) | Where-Object { Test-Path $_ } | Join-String -Separator ', ')"
    Write-Out "DONE $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
}
