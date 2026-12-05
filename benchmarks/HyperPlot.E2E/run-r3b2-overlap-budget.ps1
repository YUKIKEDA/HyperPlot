# Row R3b2's measurements of the blocks and the blocks in view (Issue #577, design §9 "重なりと予算（行 R3b2、Issue #472）"):
# the points scene of this project on a NativeAOT build, each run at High priority (the scene sets it), with the cores the
# other processes used written beside it and the GPU's clock over its frames at the end (docs/benchmarks/r3b2-overlap-budget.md).
# The sets, in the order a decision waits for them:
#   path    1e7 points in 8 parts, the whole view: whole pages against the blocks in view, alternated (A, B, B, A, A, B)
#   zoom64  1e7 points in 64 parts (blocks of 512), the zoom script: the same two forms, alternated
#   p4      requirement P-4's scenes: 1 and 64 parts whole, 1 and 8 parts zoomed, 6 shapes (uniform and clustered), 3 rounds
#   record  the frames of the zoom script recorded and not drawn, 8 and 64 parts, the two forms alternated: the CPU time of
#           the recording
#   scan    (Issue #600) the time of the scan before the recording, which chooses the drawing: 1e7 points uniform and
#           clustered, 1 and 8 parts, the whole view and the zoom script, drawn, 2 rounds
#   stage   (Issue #600) the frames of the zoom script recorded and not drawn, 1 and 8 parts, against a baseline build
#           (-Baseline, an executable of main that times the same stage, its count of the view), alternated A, B, B, A
#   scan1e9 (Issue #600) the same scan at 1e9 uniform points (about 65,536 resident cells), the density scene's zoom with
#           Auto; its 8 GB of data files go under .dev/r3b2p2-data and are deleted at the end
#   reads   (Issue #603) 1e9 uniform points drawn as points: a tenth of the square filled with its pages and panned, with
#           the index's copy in the page cache and then out of it, and the pool disposed while pages are read; 3 runs
#   m4      (Issue #603) the same with 16 line series of 1e6 points, whose M4 extraction is timed with reads and without;
#           2 runs
#   cells   (Issue #603) 1e9 uniform and clustered points, a still view whose pages are all on the GPU, recorded and not
#           drawn: the time and the bytes of the table of cells, against a baseline build that writes no table
#           (-Baseline), alternated A, B, B, A
#   cap     (Issue #603) 2e8 points in clusters with halos (-CapCount; past 131,072 resident cells), deep zooms into a
#           cluster, with the limit of cells and without it, alternated
#   The data files of reads, m4, cells, and cap go under .dev/r3b2p4-data and are deleted at the end.
#   refit   (Issue #624) the 41 scenes of the switch formula's prototype (Issue #552's sweep 8) and 3 it did not measure,
#           drawn as raw points (Draw = Points), whole view, opacity 0.6; each run then prints what Auto reads over its
#           views (the largest bin from the tiles and the estimate from the resident cells). Rounds -FirstRound to
#           -Rounds (1 to 3 by default), the even rounds in the reverse order; -Only keeps the scenes whose names match a
#           regular expression (.cursor/rules/pace.mdc: one round is read before the rest)
#   full    (Issue #627) 1e9 uniform points drawn as points at the whole view, past the budget: the frames recorded and not
#           drawn once the pages that fit are on the GPU, against a baseline build (-Baseline, the same code with the
#           check of a full frame taken out), alternated A, B, B, A, A, B; its 8 GB of data files go under .dev/r3b2p5-data
#           and are deleted at the end
#   two     (Issue #627) two Auto layers of 150 MiB each, whose sum passes the budget: the switch of one of them to a
#           density and the end of the provisional frames; 3 runs
#   pairraw (Issue #563) two Auto-eligible layers of 8e6 points drawn as raw points (Draw = Points) over one another in one
#           panel: both uniform, both clustered (σ 10), one of each; and each layer alone; 6 DIPs, opacity 0.6, the whole
#           view; each run then prints what Auto reads of each layer and the panel's sum of the predicted times. Rounds
#           -FirstRound to -Rounds, the even rounds in the reverse order; -Only as for refit
#   pair    (Issue #650) the same three pairs drawn with Auto, against a baseline build (-Baseline, an executable of main with
#           this scene, which compares each layer alone), alternated head, main in the odd rounds and main, head in the
#           even ones; -Rounds and -Only as above
#   decide  (Issue #650) the time of the choice over the layers (PointBudget.Decide) on the uniform pair and on 8 uniform
#           layers of 1e6 points over a facet of 6 panels, drawn with Auto; rounds -FirstRound to -Rounds, in turn
#   pairtime (Issue #650) the uniform pair with a DensityThreshold of 2e7, so that the counts' sum (1.6e7) stays under it and
#           the times' sum alone decides, against -Baseline in the same order
#   share   (Issue #674) 4.4e7 uniform points drawn as points at the whole view, past the budget (the share 0.508): the
#           frames recorded and not drawn, against -Baseline (an executable of main, which draws the pages that fit),
#           alternated head, main, main, head, head, main; then the stages of the thinned frame and the hit tests at seeded
#           places, on a cache of 256 MiB (thinned to 1/2) and of 1 GiB (every point), alternated
#   ratio   (Issue #674) the same points drawn on the hardware and panned off the data and back (Issue #567's "edge"
#           script), at the steps of the ratio 2 and of the ratio √2, alternated: the bytes sent, the pages put again, and
#           the frames until the provisional mark goes; ratiodeep: the same with the pan 0.8 of the side deep (a fifth of the
#           view keeps data), so that the share passes the band of the ratio 2 too
#   sway    (Issue #674) 4.5e7 points (the share 0.497 at the whole view), drawn on the hardware, the view moved every frame
#           by 15 % of the side so that the share crosses 1/2: the pages put again with the band of 0.8 and without one
#   The data files of share, ratio, and sway go under .dev/r3b2p6-data and are deleted at the end.
#   back    (Issue #682) ratiodeep's pan at the ratio 2 against -Baseline (an executable of main), alternated head, main,
#           main, head, head, main: the frames until the provisional mark goes after the pan back
#   fill    (Issue #682) 1e9 uniform points drawn as points at the whole view, past the budget (step 1/64): the frames from
#           the index's full snapshot until none is provisional, and the time of the pages' start of a frame, against
#           -Baseline (an executable of main with this scene and the time of that start), alternated head, main, main,
#           head, head, main; its 8 GB of data files go under .dev/r3b2p682-data and are deleted at the end
#   Issue #697 (the seventh part; data under .dev/r3b2p7-data, deleted at the end; -DevRoot names another .dev/):
#   lowclock 1e8 uniform points, Auto, the switch script of row R3b1, each raw-point frame past 16.7 ms held after it;
#            3 runs
#   edge     (Issue #572) a pan that brings a dense tile in at the screen's edge and a sway around the first change, a
#            spot and the clump, Auto, alternated
#   sixdip   uniform points drawn as points at 6 DIPs, whole view, 1e7 to 1.6e7, 3 rounds
#   drawf    4.4e7 uniform points drawn as points past the budget (step 1/2), at 1 and 6 DIPs, alternated
#   least    the same at 1 DIP on budgets of 1,100 KiB (step 1/512) and 768 KiB (under it), alternated
#   mixed    past the budget: 8 parts, two Points layers, a Points layer beside an Auto one, clustered points; 2 rounds
#   backhead Issue #682's pan back at the ratio 2, this build alone, with the reads withdrawn; 3 runs
#   fillhead Issue #682's fill of 1e9 points, this build alone, with the frame of every page timed by stage; 3 runs
#   p3       requirement P-3: 1e9 points with Auto over the zoom script, uniform twice and clustered once
#   level    a zoom across the tile levels and a sway at the first change, clumps of 1e7 (σ 10) and 5e6 (σ 7)
#   autobudget an Auto layer that only the budget switches, moved past the budget at once and by a zoom
#   fmove    a slow pan and a zoom of the Points layer past the budget: f's moves
#   zoom16   1.6e8 points at the middle sixteenth, 8 parts and 1, Points and Auto
#   draws    the points of the filled 1e9-point view (15,625,000, 6 DIPs, opaque) drawn in whole pages; 3 runs
#   cells613 (Issue #613) the resident cells of 1e9 clustered points of the prototype's seed (1)
#   Row R3b2's last items (design §9):
#   switch   the level script of the clump of 1e7 (σ 10), which crosses the switch's threshold: the frames around each
#            change of the drawing; 3 runs
#   opaque   refit's d6-s10 and d6-uniform drawn as raw points at opacities 0.6 and 1; 4 rounds, the even ones reversed
#   Row R3b3 (Issue #730, design §9 "大きさの不ぞろいな部分"), each part's block from its share of the panel's rows:
#   blockshare d6-s10-p6-uneven, d6-s10-p6, d6-s10, and 1e7 uniform points in 8 parts of which one has 12.6 % of the
#            rows, against -Baseline (an executable of main before the fix, with this scene), alternated head, main and
#            main, head
#   rest     U-share, S32, U-big, and U-small (Issue #625's third decision 2), A, B, C, D, D, C, B, A in each round
#   apart    two clumped layers of 5e6 points over one another, the same clump of 1e7 as one layer of 2 parts and of 1, and
#            six clumps apart split into 6 parts and not; the even rounds reversed
# Usage, from PowerShell 7: pwsh -NoProfile -File benchmarks/HyperPlot.E2E/run-r3b2-overlap-budget.ps1 <output file> [sets]
# The machine log and the GPU clock log go next to the output file (<output>.machine.log, <output>.clocks.csv), and so
# does a file of one row a frame for each run (<output>.<run>.csv). The published build goes under .dev/ and is deleted at
# the end.
param(
    [Parameter(Mandatory)] [string] $Out,
    [string[]] $Sets = @('path', 'zoom64', 'p4', 'record'),
    [int] $TimeoutSeconds = 300,
    [string] $Baseline = '',
    [int] $ReadsRuns = 3,
    [string] $CapCount = '2e8',
    [int] $Rounds = 3,
    [int] $FirstRound = 1,
    [string] $Only = '.',
    # The folder under .dev/ the build is published to: runs from two worktrees name their own.
    [string] $PublishName = 'r3b2-pub577',
    # The .dev/ folder of the build and the data files, when not the main checkout's (Issue #697: the worktree's own).
    [string] $DevRoot = ''
)

$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
# The main checkout's .dev/, also from a worktree under it: the parent of the shared .git folder.
$dev = if ($DevRoot) { $DevRoot } else { Join-Path (Split-Path -Parent (Resolve-Path (git -C $repo rev-parse --path-format=absolute --git-common-dir))) '.dev' }
$publish = Join-Path $dev $PublishName
$machineLog = "$Out.machine.log"
$clockLog = "$Out.clocks.csv"
$exe = Join-Path $publish 'HyperPlot.E2E.exe'
$failed = 0
$outRuns = 0
$keptOut = @()
$ran = [System.Collections.Generic.List[object]]::new()

function Write-Out([string] $text) {
    $text | Out-File -FilePath $Out -Append -Encoding utf8
}

# The GPU's clock over a run's frames: the samples of the clock log between the two times of day the scene printed.
# Written after the last run: nvidia-smi writes its log some seconds late.
function Write-Clocks([string] $name, [string[]] $lines) {
    $ran = $lines | Where-Object { $_ -match 'ran (\d\d:\d\d:\d\d\.\d+) to (\d\d:\d\d:\d\d\.\d+)' } | Select-Object -First 1
    if (-not $ran -or -not (Test-Path $clockLog)) {
        return
    }

    $null = $ran -match 'ran (\d\d:\d\d:\d\d\.\d+) to (\d\d:\d\d:\d\d\.\d+)'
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

# One run of the scene. A run whose sleeps woke too late (benchmarks/Shared/TickTimer.cs, Issue #702) does not
# count: it is counted and run again, two times at most.
function Invoke-Scene([string] $name, [string[]] $arguments, [string] $program = $exe, [string] $scene = 'points') {
    for ($again = 0; $again -le 2; $again++) {
        $lines = Invoke-SceneOnce $(if ($again -gt 0) { "$name, again $again" } else { $name }) $arguments $program $scene
        if (-not ($lines -like 'sleep lateness out of bounds*')) {
            return
        }

        $script:outRuns++
    }

    # Out in all three runs: named in the last line, apart from the runs that passed when run again.
    $script:keptOut += $name
}

# One run of the scene; a run that fails or passes its time limit is written and counted, and the next runs
# (.cursor/rules/bench.mdc). Returns the lines the run printed.
function Invoke-SceneOnce([string] $name, [string[]] $arguments, [string] $program, [string] $scene) {
    $began = Get-Date
    Write-Out "=== $name started $($began.ToString('HH:mm:ss')): $scene $($arguments -join ' ')"
    $stdout = "$Out.run.txt"
    # One row a frame, next to the output file: the frame's times, its runs and points, and its allocations by stage.
    $frames = "$Out.$($name -replace '[^A-Za-z0-9]+', '-').csv"
    # The points scene takes the file after its first 11 arguments; a run that passes more names the file itself.
    $process = Start-Process -FilePath $program -ArgumentList (@($scene) + $arguments + $(if ($scene -eq 'points' -and $arguments.Count -le 11) { @($frames) } else { @() })) -NoNewWindow -PassThru `
        -RedirectStandardOutput $stdout -RedirectStandardError "$Out.run.err.txt"
    $code = 'timeout'
    if ($process.WaitForExit($TimeoutSeconds * 1000)) {
        $process.WaitForExit()
        $code = $process.ExitCode
    }
    else {
        Stop-Process -Id $process.Id -Force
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

# 1e7 points, discs of 6 DIPs at an opacity of 0.6, 600 frames after the warm-up.
function Get-Arguments([string] $distribution, [int] $categories, [string] $view, [string] $channel, [string] $form, [string] $frames) {
    @('10000000', '6', '0.6', $distribution, '600', "$categories", $view, $channel, 'Circle', $form, $frames)
}

Set-Content -Path $Out -Value "# r3b2 run (Issues #577, #600, #603, #624, #627, #563, #650, #674, and #682), $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), commit $(git -C $repo rev-parse --short HEAD), sets $($Sets -join ' ')" -Encoding utf8
$watcher = $null
$clocks = $null
try {
    $env:PATH += ';C:\Program Files (x86)\Microsoft Visual Studio\Installer'
    $publishFrom = Get-Date
    Write-Out '## publish'
    dotnet publish (Join-Path $repo 'benchmarks\HyperPlot.E2E') -c Release -r win-x64 -o $publish 2>&1 |
        ForEach-Object { "$_" } | Out-File -FilePath $Out -Append -Encoding utf8
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $exe) -or (Get-Item $exe).LastWriteTime -lt $publishFrom) {
        throw "publish failed with exit $LASTEXITCODE, or the executable is older than this run"
    }

    Write-Out "## executable $((Get-Item $exe).Length) bytes"
    $watcher = Start-Process pwsh -WindowStyle Hidden -PassThru -ArgumentList @(
        '-NoProfile', '-File', (Join-Path $repo 'benchmarks\HyperPlot.DataPath\watch-machine.ps1'), '-Log', $machineLog, '-Scene', 'HyperPlot.E2E'
    )
    $clocks = Start-Process nvidia-smi -WindowStyle Hidden -PassThru -ArgumentList @(
        '--query-gpu=timestamp,clocks.gr,pstate', '--format=csv', '-lms', '200', '-f', $clockLog
    )

    if ($Sets -contains 'path') {
        $round = 0
        foreach ($form in @('pages', 'blocks', 'blocks', 'pages', 'pages', 'blocks')) {
            $round++
            Invoke-Scene "path 8 parts whole $form, run $round" (Get-Arguments 'uniform' 8 'whole' 'color' $form 'draw')
        }
    }

    if ($Sets -contains 'zoom64') {
        $round = 0
        foreach ($form in @('blocks', 'pages', 'pages', 'blocks', 'blocks', 'pages')) {
            $round++
            Invoke-Scene "zoom 64 parts $form, run $round" (Get-Arguments 'uniform' 64 'zoom' 'color' $form 'draw')
        }
    }

    if ($Sets -contains 'p4') {
        $scenes = @(
            @('1 part whole', 'uniform', 0, 'whole', 'color'),
            @('64 parts whole', 'uniform', 64, 'whole', 'color'),
            @('1 part zoom', 'uniform', 0, 'zoom', 'color'),
            @('8 parts zoom', 'uniform', 8, 'zoom', 'color'),
            @('6 shapes uniform whole', 'uniform', 6, 'whole', 'shape'),
            @('6 shapes cluster whole', 'cluster', 6, 'whole', 'shape')
        )
        for ($round = 1; $round -le 3; $round++) {
            $order = if ($round % 2) { 0..5 } else { 5..0 }
            foreach ($i in $order) {
                $scene = $scenes[$i]
                Invoke-Scene "p4 $($scene[0]), round $round" (Get-Arguments $scene[1] $scene[2] $scene[3] $scene[4] 'blocks' 'draw')
            }
        }
    }

    if ($Sets -contains 'scan') {
        $scenes = @(
            @('1 part whole uniform', 'uniform', 0, 'whole'),
            @('1 part whole cluster', 'cluster', 0, 'whole'),
            @('8 parts whole uniform', 'uniform', 8, 'whole'),
            @('8 parts whole cluster', 'cluster', 8, 'whole'),
            @('1 part zoom uniform', 'uniform', 0, 'zoom'),
            @('1 part zoom cluster', 'cluster', 0, 'zoom'),
            @('8 parts zoom uniform', 'uniform', 8, 'zoom'),
            @('8 parts zoom cluster', 'cluster', 8, 'zoom')
        )
        for ($round = 1; $round -le 2; $round++) {
            $order = if ($round % 2) { 0..7 } else { 7..0 }
            foreach ($i in $order) {
                $scene = $scenes[$i]
                Invoke-Scene "scan $($scene[0]), round $round" (Get-Arguments $scene[1] $scene[2] $scene[3] 'color' 'blocks' 'draw')
            }
        }
    }

    if ($Sets -contains 'stage') {
        if (-not (Test-Path $Baseline)) {
            throw "the stage set needs -Baseline, an executable of main that times its count of the view"
        }

        foreach ($categories in @(0, 8)) {
            $round = 0
            foreach ($side in @('head', 'main', 'main', 'head', 'head', 'main', 'main', 'head')) {
                $round++
                $program = if ($side -eq 'head') { $exe } else { $Baseline }
                Invoke-Scene "stage $categories parts zoom $side, run $round" (Get-Arguments 'uniform' $categories 'zoom' 'color' 'blocks' 'record') $program
            }
        }
    }

    if ($Sets -contains 'scan1e9') {
        $data = Join-Path $dev 'r3b2p2-data'
        New-Item -ItemType Directory -Force -Path $data | Out-Null
        try {
            Invoke-Scene 'scan 1e9 uniform zoom auto' @($data, '1e9', 'uniform', 'zoom', '600', 'auto') $exe 'density'
        }
        finally {
            Remove-Item -LiteralPath $data -Recurse -Force
        }
    }

    $data4 = Join-Path $dev 'r3b2p4-data'
    if ($Sets | Where-Object { $_ -in @('reads', 'm4', 'cells', 'cap') }) {
        New-Item -ItemType Directory -Force -Path $data4 | Out-Null
    }

    try {
        if ($Sets -contains 'reads') {
            for ($round = 1; $round -le $ReadsRuns; $round++) {
                Invoke-Scene "reads 1e9 uniform, run $round" @('fill', $data4, '1e9', 'uniform') $exe 'reads'
            }
        }

        if ($Sets -contains 'm4') {
            for ($round = 1; $round -le 2; $round++) {
                Invoke-Scene "m4 1e9 uniform, run $round" @('m4', $data4, '1e9', 'uniform') $exe 'reads'
            }
        }

        if ($Sets -contains 'cells') {
            if (-not (Test-Path $Baseline)) {
                throw "the cells set needs -Baseline, an executable that writes no table of cells"
            }

            foreach ($distribution in @('uniform', 'cluster')) {
                $round = 0
                foreach ($side in @('head', 'base', 'base', 'head')) {
                    $round++
                    $program = if ($side -eq 'head') { $exe } else { $Baseline }
                    Invoke-Scene "cells 1e9 $distribution $side, run $round" @('cells', $data4, '1e9', $distribution) $program 'reads'
                }
            }
        }

        if ($Sets -contains 'cap') {
            $round = 0
            foreach ($limit in @('capped', 'free', 'free', 'capped')) {
                $round++
                Invoke-Scene "cap $CapCount $limit, run $round" @('cap', $data4, $CapCount, $limit) $exe 'reads'
            }
        }
    }
    finally {
        if (Test-Path $data4) {
            Remove-Item -LiteralPath $data4 -Recurse -Force
        }
    }

    if ($Sets -contains 'full') {
        if (-not (Test-Path $Baseline)) {
            throw "the full set needs -Baseline, an executable without the check of a full frame"
        }

        $data5 = Join-Path $dev 'r3b2p5-data'
        New-Item -ItemType Directory -Force -Path $data5 | Out-Null
        try {
            $round = 0
            foreach ($side in @('head', 'base', 'base', 'head', 'head', 'base')) {
                $round++
                $program = if ($side -eq 'head') { $exe } else { $Baseline }
                Invoke-Scene "full 1e9 uniform $side, run $round" @('full', $data5, '1e9', "$Out.full-$side-r$round.csv") $program 'budget'
            }
        }
        finally {
            Remove-Item -LiteralPath $data5 -Recurse -Force
        }
    }

    # Issue #674: the data files of the share, ratio, and sway sets, deleted at the end.
    $data6 = Join-Path $dev 'r3b2p6-data'
    if ($Sets -contains 'share') {
        if (-not (Test-Path $Baseline)) {
            throw "the share set needs -Baseline, an executable of main"
        }

        New-Item -ItemType Directory -Force -Path $data6 | Out-Null
        $round = 0
        foreach ($side in @('head', 'main', 'main', 'head', 'head', 'main')) {
            $round++
            $program = if ($side -eq 'head') { $exe } else { $Baseline }
            Invoke-Scene "share full 4.4e7 $side, run $round" @('full', $data6, '4.4e7', "$Out.share-full-$side-r$round.csv") $program 'budget'
        }

        $round = 0
        foreach ($budget in @('256', '1024', '1024', '256', '256', '1024')) {
            $round++
            Invoke-Scene "share still 4.4e7 budget $budget MiB, run $round" @('still', $data6, '4.4e7', $budget, "$Out.share-still-$budget-r$round.csv") $exe 'share'
        }
    }

    if ($Sets -contains 'ratio') {
        New-Item -ItemType Directory -Force -Path $data6 | Out-Null
        $round = 0
        foreach ($perHalving in @('1', '2', '2', '1', '1', '2')) {
            $round++
            Invoke-Scene "ratio pan 4.4e7 steps a halving $perHalving, run $round" @('pan', $data6, '4.4e7', $perHalving, '0.8', "$Out.ratio-$perHalving-r$round.csv") $exe 'share'
        }
    }

    if ($Sets -contains 'ratiodeep') {
        New-Item -ItemType Directory -Force -Path $data6 | Out-Null
        $round = 0
        foreach ($perHalving in @('1', '2', '2', '1', '1', '2')) {
            $round++
            Invoke-Scene "ratio deep pan 4.4e7 steps a halving $perHalving, run $round" @('pan', $data6, '4.4e7', $perHalving, '0.8', "$Out.ratiodeep-$perHalving-r$round.csv", '0.8') $exe 'share'
        }
    }

    if ($Sets -contains 'back') {
        if (-not (Test-Path $Baseline)) {
            throw "the back set needs -Baseline, an executable of main"
        }

        New-Item -ItemType Directory -Force -Path $data6 | Out-Null
        $round = 0
        foreach ($side in @('head', 'main', 'main', 'head', 'head', 'main')) {
            $round++
            $program = if ($side -eq 'head') { $exe } else { $Baseline }
            Invoke-Scene "back deep pan 4.4e7 $side, run $round" @('pan', $data6, '4.4e7', '1', '0.8', "$Out.back-$side-r$round.csv", '0.8') $program 'share'
        }
    }

    if ($Sets -contains 'sway') {
        New-Item -ItemType Directory -Force -Path $data6 | Out-Null
        $round = 0
        foreach ($band in @('0.8', '1', '1', '0.8', '0.8', '1')) {
            $round++
            Invoke-Scene "sway 4.5e7 band $band, run $round" @('sway', $data6, '4.5e7', '1', $band, "$Out.sway-$band-r$round.csv") $exe 'share'
        }
    }

    if (Test-Path $data6) {
        Remove-Item -LiteralPath $data6 -Recurse -Force
    }

    if ($Sets -contains 'fill') {
        if (-not (Test-Path $Baseline)) {
            throw "the fill set needs -Baseline, an executable of main with the fill scene"
        }

        $data682 = Join-Path $dev 'r3b2p682-data'
        New-Item -ItemType Directory -Force -Path $data682 | Out-Null
        try {
            $round = 0
            foreach ($side in @('head', 'main', 'main', 'head', 'head', 'main')) {
                $round++
                $program = if ($side -eq 'head') { $exe } else { $Baseline }
                Invoke-Scene "fill 1e9 uniform $side, run $round" @('fill', $data682, '1e9', "$Out.fill-$side-r$round.csv") $program 'budget'
            }
        }
        finally {
            Remove-Item -LiteralPath $data682 -Recurse -Force
        }
    }

    # Issue #697: the seventh part's sets. Their data files go under .dev/r3b2p7-data and are deleted at the end.
    $data7 = Join-Path $dev 'r3b2p7-data'
    if ($Sets | Where-Object { $_ -in @('lowclock', 'drawf', 'least', 'mixed', 'backhead', 'fillhead', 'p3', 'cells613', 'autobudget', 'fmove', 'zoom16') }) {
        New-Item -ItemType Directory -Force -Path $data7 | Out-Null
    }

    try {
        if ($Sets -contains 'lowclock') {
            # The low-clock frames of row R3b1 (design §9): 1e8 uniform points with Auto over the switch script, each raw-point
            # frame past 16.7 ms then held until the clock rises; 3 runs.
            for ($round = 1; $round -le 3; $round++) {
                Invoke-Scene "lowclock 1e8 uniform switch, run $round" @($data7, '1e8', 'uniform', 'switch', '600', 'auto', "$Out.lowclock-r$round.csv") $exe 'density'
            }
        }

        if ($Sets -contains 'edge') {
            # Issue #572: the dense tile at the screen's edge, a spot and the clump, Auto, alternated.
            $round = 0
            foreach ($distribution in @('spot', 'cluster', 'cluster', 'spot')) {
                $round++
                Invoke-Scene "edge $distribution, run $round" @('10000000', '6', '0.6', $distribution, '600', '0', 'edge', 'color', 'Circle', 'blocks', 'draw')
            }
        }

        if ($Sets -contains 'sixdip') {
            # The uniform points drawn as points at 6 DIPs, whole view, by their count: the most that fits 16.7 ms; 3 rounds.
            $counts = @('10000000', '12000000', '14000000', '16000000')
            for ($round = 1; $round -le 3; $round++) {
                $order = if ($round % 2) { 0..3 } else { 3..0 }
                foreach ($i in $order) {
                    [string[]] $arguments = @(
                        $counts[$i], '6', '0.6', 'uniform', '600', '0', 'whole', 'color', 'Circle', 'blocks', 'draw',
                        "$Out.sixdip-$($counts[$i])-r$round.csv", 'none', '10', '0', 'points', 'even'
                    )
                    Invoke-Scene "sixdip $($counts[$i]), round $round" $arguments
                }
            }
        }

        if ($Sets -contains 'drawf') {
            # The Points layer past the budget (4.4e7 points, step 1/2) drawn at 1 and 6 DIPs, alternated.
            $round = 0
            foreach ($diameter in @('1', '6', '6', '1', '1', '6')) {
                $round++
                Invoke-Scene "drawf 4.4e7 $diameter DIP, run $round" @('draw', $data7, '4.4e7', $diameter, '0', 'one', 'uniform', "$Out.drawf-$diameter-r$round.csv") $exe 'share'
            }
        }

        if ($Sets -contains 'least') {
            # The least step: a budget of 1,100 KiB (the share 0.00213, step 1/512) and of 768 KiB (0.00149, under it), alternated.
            $round = 0
            foreach ($budget in @('1100', '768', '768', '1100')) {
                $round++
                Invoke-Scene "least 4.4e7 budget $budget KiB, run $round" @('draw', $data7, '4.4e7', '1', $budget, 'one', 'uniform', "$Out.least-$budget-r$round.csv") $exe 'share'
            }
        }

        if ($Sets -contains 'mixed') {
            # Split and several layers past the budget: 8 parts, two Points layers, a Points layer beside an Auto one, and
            # the clustered points; 2 rounds, the second in the reverse order.
            $cases = @(@('parts8', 'uniform'), @('two', 'uniform'), @('auto', 'uniform'), @('one', 'clustered'))
            for ($round = 1; $round -le 2; $round++) {
                $order = if ($round % 2) { 0..3 } else { 3..0 }
                foreach ($i in $order) {
                    $c = $cases[$i]
                    Invoke-Scene "mixed $($c[0]) $($c[1]), round $round" @('draw', $data7, '4.4e7', '1', '0', $c[0], $c[1], "$Out.mixed-$($c[0])-$($c[1])-r$round.csv") $exe 'share'
                }
            }
        }

        if ($Sets -contains 'backhead') {
            # Issue #682's pan back at the ratio 2, this build alone: the reads withdrawn; 3 runs.
            for ($round = 1; $round -le 3; $round++) {
                Invoke-Scene "backhead deep pan 4.4e7, run $round" @('pan', $data7, '4.4e7', '1', '0.8', "$Out.backhead-r$round.csv", '0.8') $exe 'share'
            }
        }

        if ($Sets -contains 'fillhead') {
            # Issue #682's fill of 1e9 points, this build alone: the frames while filling and the filled frame's stages; 3 runs.
            for ($round = 1; $round -le 3; $round++) {
                Invoke-Scene "fillhead 1e9 uniform, run $round" @('fill', $data7, '1e9', "$Out.fillhead-r$round.csv") $exe 'budget'
            }
        }

        if ($Sets -contains 'p3') {
            # Requirement P-3: 1e9 points with Auto over the zoom script, uniform twice and clustered once (whose first
            # display also prints the resident cells of the product's seed, Issue #613).
            foreach ($run in @(@('uniform', 1), @('cluster', 1), @('uniform', 2))) {
                Invoke-Scene "p3 1e9 $($run[0]) zoom auto, run $($run[1])" @($data7, '1e9', $run[0], 'zoom', '600', 'auto', "$Out.p3-$($run[0])-r$($run[1]).csv") $exe 'density'
            }
        }

        if ($Sets -contains 'level') {
            # Design §9 "水準の境の前後の予測時間": a zoom across the tile levels and a sway around the first level change, the
            # clump of 1e7 points (σ 10) and of 5e6 points (σ 7), Auto, alternated.
            $round = 0
            foreach ($case in @(@('10000000', '10'), @('5000000', '7'), @('5000000', '7'), @('10000000', '10'))) {
                $round++
                [string[]] $arguments = @(
                    $case[0], '6', '0.6', 'cluster', '600', '0', 'level', 'color', 'Circle', 'blocks', 'draw',
                    "$Out.level-$($case[0])-r$round.csv", 'none', $case[1]
                )
                Invoke-Scene "level $($case[0]) sigma $($case[1]), run $round" $arguments
            }
        }

        if ($Sets -contains 'switch') {
            # Design §9 "切り替えの動き": the level script of the clump of 1e7 points (σ 10), whose predicted time crosses the
            # threshold (14.1 ms): it changes to density at a side of 46.93 and back to raw points at 31.25 (the scene prints
            # the right edge, 50 + side / 2). The frames around each change of the drawing; 3 runs.
            for ($round = 1; $round -le 3; $round++) {
                [string[]] $arguments = @(
                    '10000000', '6', '0.6', 'cluster', '600', '0', 'level', 'color', 'Circle', 'blocks', 'draw',
                    "$Out.switch-r$round.csv", 'none', '10'
                )
                Invoke-Scene "switch 10000000 sigma 10, run $round" $arguments
            }
        }

        if ($Sets -contains 'opaque') {
            # Design §9 "不透明な層": refit's d6-s10 and d6-uniform drawn as raw points at opacities 0.6 and 1, nothing else
            # changed; 4 rounds, the even ones in the reverse order, so that each opacity runs first as often as second.
            $cases = @(@('d6-s10', 'cluster', '0.6'), @('d6-s10', 'cluster', '1'), @('d6-uniform', 'uniform', '1'), @('d6-uniform', 'uniform', '0.6'))
            for ($round = 1; $round -le 4; $round++) {
                $order = if ($round % 2) { 0..3 } else { 3..0 }
                foreach ($i in $order) {
                    $c = $cases[$i]
                    [string[]] $arguments = @(
                        '10000000', '6', $c[2], $c[1], '600', '0', 'whole', 'color', 'Circle', 'blocks', 'draw',
                        "$Out.opaque-$($c[0])-$($c[2])-r$round.csv", 'none', '10', '0', 'points', 'even'
                    )
                    Invoke-Scene "opaque $($c[0]) opacity $($c[2]), round $round" $arguments
                }
            }
        }

        if ($Sets -contains 'autobudget') {
            # Design §9 "`Auto` の層が予算を超えたとき": an Auto layer that only the budget switches, moved past it at once
            # and by a zoom, alternated.
            $round = 0
            foreach ($form in @('jump', 'zoom', 'zoom', 'jump')) {
                $round++
                Invoke-Scene "autobudget 4.4e7 $form, run $round" @('autobudget', $data7, '4.4e7', $form, "$Out.autobudget-$form-r$round.csv") $exe 'share'
            }
        }

        if ($Sets -contains 'fmove') {
            # Design §9 "f の動き方": a slow pan off the data and back, and a zoom into the middle sixteenth and out, alternated.
            $round = 0
            foreach ($kind in @('slow', 'zoomf', 'zoomf', 'slow', 'slow', 'zoomf')) {
                $round++
                Invoke-Scene "fmove 4.4e7 $kind, run $round" @($kind, $data7, '4.4e7', '1', '0.8', "$Out.fmove-$kind-r$round.csv", '0.6') $exe 'share'
            }
        }

        if ($Sets -contains 'zoom16') {
            # Design §9 "拡大した分けた層": 1.6e8 points at the middle sixteenth, 6 DIPs, 8 parts and 1, Points and Auto; 2 rounds.
            $cases = @(@('parts8', 'points'), @('parts8', 'auto'), @('one', 'points'), @('one', 'auto'))
            for ($round = 1; $round -le 2; $round++) {
                $order = if ($round % 2) { 0..3 } else { 3..0 }
                foreach ($i in $order) {
                    $c = $cases[$i]
                    Invoke-Scene "zoom16 1.6e8 $($c[0]) $($c[1]), round $round" @('draw', $data7, '1.6e8', '6', '0', $c[0], 'uniform', "$Out.zoom16-$($c[0])-$($c[1])-r$round.csv", 'center16', $c[1]) $exe 'share'
                }
            }
        }

        if ($Sets -contains 'draws') {
            # The points the filled 1e9-point view draws (15,625,000 at step 1/64, 6 DIPs, opaque) in 239 pages of every
            # point instead of 15,259 pages of 1,024: the GPU time of the draw calls apart from that of the points; 3 runs.
            for ($round = 1; $round -le 3; $round++) {
                [string[]] $arguments = @(
                    '15625000', '6', '1', 'uniform', '600', '0', 'whole', 'color', 'Circle', 'blocks', 'draw',
                    "$Out.draws-r$round.csv", 'none', '10', '0', 'points', 'even'
                )
                Invoke-Scene "draws 15625000, run $round" $arguments
            }
        }

        if ($Sets -contains 'cells613') {
            # Issue #613: the resident cells of the prototype's clustered data (generate-points' seed 1) with this index.
            # The mode "first" writes no file of frames; the name only holds the seed's place (an empty argument is dropped).
            Invoke-Scene 'cells613 1e9 cluster seed 1' @($data7, '1e9', 'cluster', 'first', '600', 'auto', "$Out.cells613.csv", '1') $exe 'density'
        }
    }
    finally {
        if (Test-Path $data7) {
            Remove-Item -LiteralPath $data7 -Recurse -Force
        }
    }

    if ($Sets -contains 'two') {
        for ($round = 1; $round -le 3; $round++) {
            Invoke-Scene "two 150 MiB Auto layers, run $round" @('two') $exe 'budget'
        }
    }

    if ($Sets -contains 'refit') {
        # name, points, diameter in DIPs, σ of the clump (0: uniform), categories, facet panels, how the rows fall into the
        # categories. The first 41 are Issue #552's sweep 8, in the order of its table (design §5.5.2 "41 場面"); the last 3
        # are the ones the prototype did not measure (Issue #624's Scope).
        $scenes = @(
            @('d1-uniform', 10000000, 1, 0, 0, 0, 'even'),
            @('d1-s10-p6', 10000000, 1, 10, 6, 0, 'even'),
            @('d1-s10', 10000000, 1, 10, 0, 0, 'even'),
            @('d6-n5e6-s8.49', 5000000, 6, 8.49, 0, 0, 'even'),
            @('d10-n5e6', 5000000, 10, 0, 0, 0, 'even'),
            @('d6-uniform-p8', 10000000, 6, 0, 8, 0, 'even'),
            @('d6-n5e6-s7', 5000000, 6, 7, 0, 0, 'even'),
            @('d6-n5e6-s6', 5000000, 6, 6, 0, 0, 'even'),
            @('d6-uniform', 10000000, 6, 0, 0, 0, 'even'),
            @('d12-n5e6', 5000000, 12, 0, 0, 0, 'even'),
            @('d6-n5e6-s5', 5000000, 6, 5, 0, 0, 'even'),
            @('d6-uniform-facet6', 10000000, 6, 0, 0, 6, 'even'),
            @('d4-s9', 10000000, 4, 9, 0, 0, 'even'),
            @('d4-s8', 10000000, 4, 8, 0, 0, 'even'),
            @('d6-s10-p8', 10000000, 6, 10, 8, 0, 'even'),
            @('d4-s7.5', 10000000, 4, 7.5, 0, 0, 'even'),
            @('d6-n7.5e6-s10', 7500000, 6, 10, 0, 0, 'even'),
            @('d4-s7', 10000000, 4, 7, 0, 0, 'even'),
            @('d6-s10-p6', 10000000, 6, 10, 6, 0, 'even'),
            @('d4-s6.5', 10000000, 4, 6.5, 0, 0, 'even'),
            @('d10-n7.5e6', 7500000, 10, 0, 0, 0, 'even'),
            @('d6-s18', 10000000, 6, 18, 0, 0, 'even'),
            @('d6-n7.5e6-s8', 7500000, 6, 8, 0, 0, 'even'),
            @('d8-uniform', 10000000, 8, 0, 0, 0, 'even'),
            @('d6-s16', 10000000, 6, 16, 0, 0, 'even'),
            @('d8-s30', 10000000, 8, 30, 0, 0, 'even'),
            @('d6-s14', 10000000, 6, 14, 0, 0, 'even'),
            @('d6-s10-p2', 10000000, 6, 10, 2, 0, 'even'),
            @('d6-s13', 10000000, 6, 13, 0, 0, 'even'),
            @('d6-s12.5', 10000000, 6, 12.5, 0, 0, 'even'),
            @('d8-s26', 10000000, 8, 26, 0, 0, 'even'),
            @('d6-s12', 10000000, 6, 12, 0, 0, 'even'),
            @('d6-s11', 10000000, 6, 11, 0, 0, 'even'),
            @('d12-n7.5e6', 7500000, 12, 0, 0, 0, 'even'),
            @('d6-s10', 10000000, 6, 10, 0, 0, 'even'),
            @('d8-s22', 10000000, 8, 22, 0, 0, 'even'),
            @('d10-n1e7', 10000000, 10, 0, 0, 0, 'even'),
            @('d8-s20', 10000000, 8, 20, 0, 0, 'even'),
            @('d8-s18', 10000000, 8, 18, 0, 0, 'even'),
            @('d8-s16', 10000000, 8, 16, 0, 0, 'even'),
            @('d12-n1e7', 10000000, 12, 0, 0, 0, 'even'),
            @('d6-s10-p6-uneven', 10000000, 6, 10, 6, 0, 'uneven'),
            @('d16-n5e6', 5000000, 16, 0, 0, 0, 'even'),
            @('d12-n2.5e6-s5', 2500000, 12, 5, 0, 0, 'even')
        )
        # A list, not a pipeline: one scene left would come out of a pipeline as its own array of fields.
        $kept = [System.Collections.Generic.List[object]]::new()
        foreach ($s in $scenes) {
            if ($s[0] -match $Only) {
                $kept.Add($s)
            }
        }

        $scenes = $kept
        for ($round = $FirstRound; $round -le $Rounds; $round++) {
            $order = if ($round % 2) { 0..($scenes.Count - 1) } else { ($scenes.Count - 1)..0 }
            foreach ($i in $order) {
                $s = $scenes[$i]
                $distribution = if ($s[3] -eq 0) { 'uniform' } else { 'cluster' }
                $sigma = if ($s[3] -eq 0) { 10 } else { $s[3] }
                [string[]] $arguments = @(
                    "$($s[1])", "$($s[2])", '0.6', $distribution, '600', "$($s[4])", 'whole', 'color', 'Circle', 'blocks', 'draw',
                    "$Out.refit-$($s[0] -replace '[^A-Za-z0-9]+', '-')-r$round.csv", 'none', "$sigma", "$($s[5])", 'points', $s[6]
                )
                Invoke-Scene "refit $($s[0]), round $round" $arguments
            }
        }
    }

    # Issue #563 and #650: name, the first layer's distribution, the second's ("none": the first alone).
    $pairs = @(
        @('alone-uniform', 'uniform', 'none'),
        @('alone-cluster', 'cluster', 'none'),
        @('pair-uniform-uniform', 'uniform', 'uniform'),
        @('pair-cluster-cluster', 'cluster', 'cluster'),
        @('pair-uniform-cluster', 'uniform', 'cluster')
    )
    function Get-Pair([string[]] $pair, [string] $drawing, [string] $file, [string] $threshold = '10000000') {
        @(
            '8000000', '6', '0.6', $pair[1], '600', '0', 'whole', 'color', 'Circle', 'blocks', 'draw',
            $file, 'none', '10', '0', $drawing, 'even', $pair[2], $threshold
        )
    }

    if ($Sets -contains 'pairraw') {
        $kept = [System.Collections.Generic.List[object]]::new()
        foreach ($s in $pairs) {
            if ($s[0] -match $Only) {
                $kept.Add($s)
            }
        }

        for ($round = $FirstRound; $round -le $Rounds; $round++) {
            $order = if ($round % 2) { 0..($kept.Count - 1) } else { ($kept.Count - 1)..0 }
            foreach ($i in $order) {
                $s = $kept[$i]
                Invoke-Scene "pair $($s[0]), round $round" (Get-Pair $s 'points' "$Out.pair-$($s[0])-r$round.csv")
            }
        }
    }

    if ($Sets -contains 'decide') {
        # name, points a layer, layers, facet panels.
        $cases = @(@('pair', '8000000', '2', '0'), @('8 layers 6 panels', '1000000', '8', '6'))
        for ($round = $FirstRound; $round -le $Rounds; $round++) {
            $order = if ($round % 2) { 0..1 } else { 1..0 }
            foreach ($i in $order) {
                $c = $cases[$i]
                [string[]] $arguments = @(
                    $c[1], '6', '0.6', 'uniform', '600', '0', 'whole', 'color', 'Circle', 'blocks', 'draw',
                    "$Out.decide-$($c[0] -replace '[^A-Za-z0-9]+', '-')-r$round.csv", 'none', '10', $c[3], 'auto', 'even', 'uniform', '10000000', $c[2]
                )
                Invoke-Scene "decide $($c[0]), round $round" $arguments
            }
        }
    }

    if ($Sets -contains 'pairtime') {
        if (-not (Test-Path $Baseline)) {
            throw "the pairtime set needs -Baseline, an executable of main with this scene"
        }

        $s = $pairs[2]
        for ($round = $FirstRound; $round -le $Rounds; $round++) {
            $sides = if ($round % 2) { @('head', 'main') } else { @('main', 'head') }
            foreach ($side in $sides) {
                $program = if ($side -eq 'head') { $exe } else { $Baseline }
                Invoke-Scene "auto2e7 $($s[0]) $side, round $round" (Get-Pair $s 'auto' "$Out.auto2e7-$($s[0])-$side-r$round.csv" '20000000') $program
            }
        }
    }

    if ($Sets -contains 'pair') {
        if (-not (Test-Path $Baseline)) {
            throw "the pair set needs -Baseline, an executable of main with this scene"
        }

        $kept = [System.Collections.Generic.List[object]]::new()
        foreach ($s in $pairs) {
            if ($s[0] -like 'pair-*' -and $s[0] -match $Only) {
                $kept.Add($s)
            }
        }

        for ($round = $FirstRound; $round -le $Rounds; $round++) {
            $sides = if ($round % 2) { @('head', 'main') } else { @('main', 'head') }
            foreach ($s in $kept) {
                foreach ($side in $sides) {
                    $program = if ($side -eq 'head') { $exe } else { $Baseline }
                    Invoke-Scene "auto $($s[0]) $side, round $round" (Get-Pair $s 'auto' "$Out.auto-$($s[0])-$side-r$round.csv") $program
                }
            }
        }
    }

    # Row R3b3 (Issue #730, design §9 "大きさの不ぞろいな部分"): 1e7 points of 6 DIPs at an opacity of 0.6, the whole view,
    # drawn as raw points (Draw = Points), each run printing its parts' blocks and what Auto reads (the predicted time).
    function Get-Share([string] $count, [string] $distribution, [string] $categories, [string] $rows, [string] $file, [string] $sigma = '10', [string] $second = 'none') {
        [string[]] $arguments = @(
            $count, '6', '0.6', $distribution, '600', $categories, 'whole', 'color', 'Circle', 'blocks', 'draw',
            $file, 'none', $sigma, '0', 'points', $rows, $second
        )
        $arguments
    }

    if ($Sets -contains 'blockshare') {
        # Decision 3: the uneven 6 parts against main before the fix (-Baseline, an executable of main with this scene),
        # with the even 6 parts and the one part as controls, and the 8 parts of which one has 12.6 % of the rows; head and
        # main alternated, in the order head, main in the odd rounds and main, head in the even ones.
        if (-not (Test-Path $Baseline)) {
            throw "the blockshare set needs -Baseline, an executable of main with this scene"
        }

        $scenes = @(
            @('d6-s10-p6-uneven', 'cluster', '6', 'uneven'),
            @('d6-s10-p6', 'cluster', '6', 'even'),
            @('d6-s10', 'cluster', '0', 'even'),
            @('d6-uniform-p8-share126', 'uniform', '8', 'share126')
        )
        for ($round = $FirstRound; $round -le $Rounds; $round++) {
            $order = if ($round % 2) { 0..3 } else { 3..0 }
            $sides = if ($round % 2) { @('head', 'main') } else { @('main', 'head') }
            foreach ($i in $order) {
                $s = $scenes[$i]
                foreach ($side in $sides) {
                    $program = if ($side -eq 'head') { $exe } else { $Baseline }
                    $file = "$Out.blockshare-$($s[0])-$side-r$round.csv"
                    Invoke-Scene "blockshare $($s[0]) $side, round $round" (Get-Share '10000000' $s[1] $s[2] $s[3] $file) $program
                }
            }
        }
    }

    if ($Sets -contains 'rest') {
        # Decision 2: U-share, S32, U-big (the uneven layer's 9e6 rows of its first part alone), and U-small (the uneven
        # layer with the first part's points moved off the view: its small parts draw alone with blocks of 1,024),
        # alternated A, B, C, D, D, C, B, A in every round.
        $scenes = @(
            @('U-share', 'cluster', '6', 'uneven'),
            @('S32', 'cluster', '0', 'even'),
            @('U-big', 'cluster', '0', 'uneven-big'),
            @('U-small', 'cluster', '6', 'uneven-small')
        )
        for ($round = $FirstRound; $round -le $Rounds; $round++) {
            $run = 0
            foreach ($i in @(0, 1, 2, 3, 3, 2, 1, 0)) {
                $run++
                $s = $scenes[$i]
                $file = "$Out.rest-$($s[0])-r$round-$run.csv"
                Invoke-Scene "rest $($s[0]), round $round, run $run" (Get-Share '10000000' $s[1] $s[2] $s[3] $file)
            }
        }
    }

    if ($Sets -contains 'apart') {
        # Decision 4: two layers of 5e6 clumped points over one another in one panel (a part each, blocks of 32,768),
        # against the same clump of 1e7 as one layer of 2 parts (16,384) and of 1 part (32,768); and 1e7 points in six
        # clumps of σ 5 apart on the screen, split by the clumps into 6 parts (8,192) and not split (32,768). The even
        # rounds in the reverse order.
        $scenes = @(
            @('pair-s10', '5000000', 'cluster', '0', '10', 'cluster'),
            @('d6-s10-p2', '10000000', 'cluster', '2', '10', 'none'),
            @('d6-s10', '10000000', 'cluster', '0', '10', 'none'),
            @('far-s5-p6', '10000000', 'far', '6', '5', 'none'),
            @('far-s5', '10000000', 'far', '0', '5', 'none')
        )
        for ($round = $FirstRound; $round -le $Rounds; $round++) {
            $order = if ($round % 2) { 0..4 } else { 4..0 }
            foreach ($i in $order) {
                $s = $scenes[$i]
                $file = "$Out.apart-$($s[0])-r$round.csv"
                Invoke-Scene "apart $($s[0]), round $round" (Get-Share $s[1] $s[2] $s[3] 'even' $file $s[4] $s[5])
            }
        }
    }

    if ($Sets -contains 'record') {
        foreach ($categories in @(8, 64)) {
            $round = 0
            foreach ($form in @('blocks', 'pages', 'pages', 'blocks')) {
                $round++
                Invoke-Scene "record $categories parts zoom $form, run $round" (Get-Arguments 'uniform' $categories 'zoom' 'color' $form 'record')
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

    Write-Out '## GPU clock over the frames of each run'
    foreach ($run in $ran) {
        Write-Clocks $run[0] $run[1]
    }

    if (Test-Path $publish) {
        Remove-Item -LiteralPath $publish -Recurse -Force
    }

    Write-Out "## runs that failed: $failed; runs marked out by their sleep lateness: $outRuns; out in all three runs: $(if ($keptOut) { $keptOut -join ', ' } else { 'none' }); cleaned up $(Get-Date -Format 'HH:mm:ss'); left: $(@($publish) | Where-Object { Test-Path $_ } | Join-String -Separator ', ')"
    Write-Out "DONE $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
}

exit $failed
