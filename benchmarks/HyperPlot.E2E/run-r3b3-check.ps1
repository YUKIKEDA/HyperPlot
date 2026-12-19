# Issue #712's implementation measurement (design §9 "クランプする軸の端の山"): the scenes the spike did not measure, one axis
# clamping, piles at one corner or one edge, fewer than 4e6 points, and markers other than the circle, with the pile scene
# (PileScene), and the clamped estimate scene of the measurement before the fix (EstimateScene), each run by the
# implementation's head and by main's, in alternated order: odd rounds run the fix first and the scenes in order, even
# rounds main first and the scenes reversed. Each run writes one row a frame next to the output file
# (<output>.<head>.<scene>-r<round>.csv) and the pile scene's exact piles (<output>.<head>.<scene>-r<round>.csv.piles.csv).
# Usage, from PowerShell 7, through tools/queue-run.ps1 (its -Timeout bounds the whole script):
#   pwsh -NoProfile -File benchmarks/HyperPlot.E2E/run-r3b3-check.ps1 -Out <file> -Fix <exe> -Main <exe> -Data <folder>
#     [-Rounds 2] [-ClockMs 200] [-Only <scene names>]
# The "back-" scenes draw a pile view that makes a density and then one whose predicted time is under the threshold, to
# see whether the layer goes back to raw points; they run only when -Only names them.
# The data files are made by the first run in -Data and kept; delete them after.
# Each run is a new process at High priority (the scenes set it), started in this shell, not in a window of its own. The
# GPU clock is read every -ClockMs ms by a background job (<output>.clocks.csv), one nvidia-smi query at a time, until the
# script ends. A run whose sleeps woke too late (benchmarks/Shared/TickTimer.cs, Issue #702) does not count: it is
# counted and run again, two times at most.
param(
    [Parameter(Mandatory)] [string] $Out,
    [Parameter(Mandatory)] [string] $Fix,
    [Parameter(Mandatory)] [string] $Main,
    [Parameter(Mandatory)] [string] $Data,
    [int] $Rounds = 2,
    [int] $ClockMs = 200,
    [string[]] $Only = @()
)

$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$clockLog = "$Out.clocks.csv"
$stop = "$Out.clocks.stop"
$failed = 0
$outRuns = 0
$keptOut = @()

# The scenes: a name, then the arguments after the data folder, with {file} for the frame file.
$scenes = @(
    @('x-1e6', 'pile', '1e6', '{file}', 'forward', 'clamp=x', 'views=edgex,box30', 'diameters=1,6,12'),
    @('x-8e6', 'pile', '8e6', '{file}', 'forward', 'clamp=x', 'views=edgex,box30', 'diameters=1,6,12'),
    @('y-1e6', 'pile', '1e6', '{file}', 'forward', 'clamp=y', 'views=edgey,box30', 'diameters=1,6,12'),
    @('y-8e6', 'pile', '8e6', '{file}', 'forward', 'clamp=y', 'views=edgey,box30', 'diameters=1,6,12'),
    @('one-1e6', 'pile', '1e6', '{file}', 'forward', 'views=corner1,edge1', 'diameters=1,6,12'),
    @('one-2e6', 'pile', '2e6', '{file}', 'forward', 'views=corner1,edge1', 'diameters=1,6,12'),
    @('one-8e6', 'pile', '8e6', '{file}', 'forward', 'views=corner1,edge1', 'diameters=1,6,12'),
    @('few-1e6', 'pile', '1e6', '{file}', 'forward', 'views=corner,edgex,box10,box30', 'diameters=1,6,12'),
    @('few-2e6', 'pile', '2e6', '{file}', 'forward', 'views=corner,edgex,box10,box30', 'diameters=1,6,12'),
    @('square-8e6', 'pile', '8e6', '{file}', 'forward', 'shape=Square', 'views=corner,edgex,box30', 'diameters=4,12'),
    @('cross-8e6', 'pile', '8e6', '{file}', 'forward', 'shape=Cross', 'views=corner,edgex,box30', 'diameters=4,12'),
    @('triangle-8e6', 'pile', '8e6', '{file}', 'forward', 'shape=Triangle', 'views=corner,edgex,box30', 'diameters=4,12'),
    @('diamond-8e6', 'pile', '8e6', '{file}', 'forward', 'shape=Diamond', 'views=corner,edgex,box30', 'diameters=4,12'),
    @('x-shape-8e6', 'pile', '8e6', '{file}', 'forward', 'shape=X', 'views=corner,edgex,box30', 'diameters=4,12'),
    @('estimate-1.6e7', 'estimate', '1.6e7', 'one', '{file}', 'clamp'),
    @('back-square-8e6', 'pile', '8e6', '{file}', 'forward', 'shape=Square', 'views=corner,edgex', 'diameters=4'),
    @('back-cross-8e6', 'pile', '8e6', '{file}', 'forward', 'shape=Cross', 'views=corner,edgex', 'diameters=4'),
    @('back-triangle-8e6', 'pile', '8e6', '{file}', 'forward', 'shape=Triangle', 'views=corner,edgex', 'diameters=4'),
    @('back-diamond-8e6', 'pile', '8e6', '{file}', 'forward', 'shape=Diamond', 'views=corner,edgex', 'diameters=4'),
    @('back-x-shape-8e6', 'pile', '8e6', '{file}', 'forward', 'shape=X', 'views=corner,edgex', 'diameters=4'),
    @('back-one-8e6', 'pile', '8e6', '{file}', 'forward', 'views=corner1,edge1', 'diameters=1,6')
)
$Only = @($Only | ForEach-Object { $_ -split ',' } | Where-Object { $_ })
$scenes = if ($Only.Count -gt 0) { @($scenes | Where-Object { $Only -contains $_[0] }) } else { @($scenes | Where-Object { -not $_[0].StartsWith('back-') }) }

function Write-Out([string] $text) {
    $text | Out-File -FilePath $Out -Append -Encoding utf8
}

# One run; a run that fails is written and counted (.cursor/rules/bench.mdc).
function Invoke-Once([string] $name, [string] $exe, [string[]] $arguments) {
    $began = Get-Date
    Write-Out "=== $name started $($began.ToString('HH:mm:ss')): $exe $($arguments -join ' ')"
    $lines = @(& $exe @arguments 2>&1 | ForEach-Object { "$_" })
    $code = $LASTEXITCODE
    $lines | Out-File -FilePath $Out -Append -Encoding utf8
    Write-Out "=== $name ended $((Get-Date).ToString('HH:mm:ss')) after $([math]::Round(((Get-Date) - $began).TotalSeconds, 1)) s, exit $code"
    if ("$code" -ne '0') {
        $script:failed++
    }

    return $lines
}

Set-Content -Path $Out -Value "# r3b3 check run (Issue #712), $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), commit $(git -C $repo rev-parse --short HEAD), fix $Fix, main $Main, clock every $ClockMs ms" -Encoding utf8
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
        $order = if ($round % 2) { $scenes } else { @($scenes[($scenes.Count - 1)..0]) }
        $heads = if ($round % 2) { @(@('fix', $Fix), @('main', $Main)) } else { @(@('main', $Main), @('fix', $Fix)) }
        foreach ($scene in $order) {
            foreach ($head in $heads) {
                $file = "$Out.$($head[0]).$($scene[0])-r$round.csv"
                $arguments = @($scene[1], $Data) + @($scene[2..($scene.Count - 1)] | ForEach-Object { $_ -replace '\{file\}', $file })
                $passed = $false
                for ($again = 0; $again -le 2; $again++) {
                    $name = "$($head[0]) $($scene[0]), round $round$(if ($again -gt 0) { ", again $again" })"
                    $lines = Invoke-Once $name $head[1] $arguments
                    if (-not ($lines -like 'sleep lateness out of bounds*')) {
                        $passed = $true
                        break
                    }

                    $outRuns++
                }

                if (-not $passed) {
                    $keptOut += "$($head[0]) $($scene[0]), round $round"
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
    if ($null -ne $clocks) {
        New-Item -ItemType File -Force -Path $stop | Out-Null
        Wait-Job -Job $clocks -Timeout 30 | Out-Null
        Remove-Job -Job $clocks -Force
        Remove-Item -LiteralPath $stop -Force -ErrorAction SilentlyContinue
    }

    Write-Out "## runs that failed: $failed; runs marked out by their sleep lateness: $outRuns; out in every attempt: $(if ($keptOut) { $keptOut -join ', ' } else { 'none' })"
    Write-Out "DONE $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
}

exit $failed
