# The measurements of rows K1b (Issue #843), K1c (Issue #857), and K1d (Issue #875), design §9 "3D の小さい道（行 K1）", on a NativeAOT build
# (docs/benchmarks/k1-3d.md): the lines and markers recorded straight into a RenderList (depth-3d), and the engine's frames of
# a spec that a drag turns (space-3d). No data file.
# Usage, from PowerShell 7, through tools/queue-run.ps1:
#   ./benchmarks/HyperPlot.E2E/run-k1-3d.ps1 -Out <file> [-Frames 300] [-Only 'depth-3d time line*']
# The end condition: every run below once; no run is added for a result. A run whose sleeps woke too late
# (benchmarks/Shared/TickTimer.cs, Issue #702) does not count: it is counted and run again, two times at most.
# The GPU clock log goes next to the output file (<Out>.clocks.csv), and the machine's load before each run into it.
param(
    [Parameter(Mandatory)] [string] $Out,
    [int] $Frames = 300,
    [string] $Only = '*'
)

$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$publish = Join-Path $repo '.dev\k1-publish'
$exe = Join-Path $publish 'HyperPlot.E2E.exe'
$env:PATH += ';C:\Program Files (x86)\Microsoft Visual Studio\Installer'
Set-Content -Path $Out -Encoding utf8 -Value "# depth 3d, $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), commit $(git -C $repo rev-parse --short HEAD), changed files: $((git -C $repo status --short) -join '; ')"
$time = foreach ($data in 'line walk', 'point uniform') {
    foreach ($size in '1920 1080', '3840 2160') {
        foreach ($mode in 'none', 'write', 'write', 'none') {
            "depth-3d time $data $mode $size 1 $Frames"
        }

        "depth-3d time $data write $size 4 $Frames"
    }
}

# The order of markers a few float steps apart: the prototype's dense knot (Issue #513), then the row's own size.
$order = foreach ($data in 'knot 1000000 10', 'uniform 1000000 4', 'uniform 131072 10', 'walk 131072 10') {
    foreach ($device in 'hardware', 'warp') {
        "depth-3d order $data 1920 1080 4 $device"
    }
}

# Rows K1c and K1d: the engine's frames under a drag that turns the camera, the layers inside the box, cut at a face at every row, and half of the rows outside.
$engine = foreach ($scene in 'line walk 1920 1080 1', 'line walk 1920 1080 4', 'line face 1920 1080 1', 'line half 1920 1080 1', 'point walk 1920 1080 1', 'point walk 1920 1080 4') {
    "space-3d $scene $Frames"
}

# The GPU time of each pass of a line (ADR 0004 "たどっていないもの" 1 and 2), without a depth, tested, and written.
$passes = foreach ($data in 'walk', 'knot') {
    foreach ($mode in 'none', 'test', 'write') {
        "depth-3d passes line $data $mode 1920 1080 1 $Frames"
    }
}

$clocks = $null
$failed = 0
$outRuns = 0
try {
    dotnet publish (Join-Path $repo 'benchmarks\HyperPlot.E2E') -c Release -r win-x64 -o $publish 2>&1 | Out-File -FilePath $Out -Append -Encoding utf8
    if ($LASTEXITCODE -ne 0) {
        throw "publish failed with exit $LASTEXITCODE"
    }

    $clocks = Start-Job { nvidia-smi '--query-gpu=timestamp,clocks.gr,pstate,utilization.gpu' '--format=csv' -lms 200 | Out-File -FilePath "$using:Out.clocks.csv" -Encoding utf8 }
    foreach ($run in @(@($time) + @($order) + @($engine) + @($passes)) -like $Only) {
        for ($again = 0; $again -le 2; $again++) {
            $load = (Get-CimInstance Win32_Processor | Measure-Object -Property LoadPercentage -Average).Average
            "=== $run$(if ($again -gt 0) { ", again $again" }) started $(Get-Date -Format 'HH:mm:ss.fff'), CPU load before $load %" | Out-File -FilePath $Out -Append -Encoding utf8
            $arguments = $run -split ' '
            $lines = @(& $exe @arguments 2>&1 | ForEach-Object { "$_" })
            $code = $LASTEXITCODE
            $lines | Out-File -FilePath $Out -Append -Encoding utf8
            $failed += $code -ne 0 ? 1 : 0
            "=== ended $(Get-Date -Format 'HH:mm:ss.fff'), exit $code" | Out-File -FilePath $Out -Append -Encoding utf8
            if (-not ($lines -like 'sleep lateness out of bounds*')) {
                break
            }

            $outRuns++
        }
    }
}
finally {
    "## runs that failed: $failed; runs marked out by their sleep lateness: $outRuns" | Out-File -FilePath $Out -Append -Encoding utf8
    if ($null -ne $clocks) {
        Stop-Job $clocks
        Remove-Job $clocks -Force
    }

    if (Test-Path $publish) {
        Remove-Item -LiteralPath $publish -Recurse -Force
    }
}

exit $failed
