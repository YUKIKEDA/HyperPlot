<#
.SYNOPSIS
    SPIKE (row R3e2, Issue #514): runs the polar points prototype's measurements through the shared queue.

.DESCRIPTION
    Publishes benchmarks/HyperPlot.PolarPoints (NativeAOT Release), then, as one queued run each:
    - "check": hypotheses 1, 2, and 4. The accuracy run on the hardware and twice on WARP, the comparison of their centers,
      and the images (uniform and the central blob, 1e5 points, 6 px at 0.6) on the hardware and twice on WARP, compared.
    - "gpu": hypothesis 3. The four scenes of 1e7 points (2 and 6 px, uniform and the blob, opacity 0.6), each method in
      turn, 3 rounds, with the GPU's clock logged every 200 ms beside it.
    Every output goes to <worktree>/.dev/out/514 (gitignored). Each step stops the run at its first failure.
.EXAMPLE
    ./benchmarks/HyperPlot.PolarPoints/run-514.ps1 -Step check
#>
param(
    [ValidateSet('check', 'gpu')] [string] $Step = 'check',
    [string] $Methods = 'cartesian,sincos,turns,table,rotate',
    [int] $Rounds = 3,
    [string] $Name = '514'
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$exe = Join-Path $root '.dev\pp\HyperPlot.PolarPoints.exe'
$out = Join-Path $root ".dev\out\$Name"
New-Item -ItemType Directory -Force $out | Out-Null

$block = {
    param($root, $exe, $out, $step, $methods, $rounds)
    $ErrorActionPreference = 'Stop'
    $env:DOTNET_ROOT = "$env:LOCALAPPDATA\Microsoft\dotnet"
    $env:PATH = "$env:DOTNET_ROOT;$env:PATH;C:\Program Files (x86)\Microsoft Visual Studio\Installer"
    dotnet publish (Join-Path $root 'benchmarks\HyperPlot.PolarPoints') -c Release -r win-x64 -o (Split-Path $exe) *> (Join-Path $out 'publish.txt')
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
    "$(Get-Date -Format HH:mm:ss) published $((Get-Item $exe).LastWriteTime.ToString('HH:mm:ss')) head $(git -C $root rev-parse --short HEAD) dirty $((git -C $root status --porcelain | Measure-Object).Count)" | Add-Content (Join-Path $out 'steps.txt')

    function Invoke-Step([string] $name, [string[]] $arguments) {
        "$(Get-Date -Format HH:mm:ss) $name" | Add-Content (Join-Path $out 'steps.txt')
        & $exe @arguments *> (Join-Path $out "$name.txt")
        if ($LASTEXITCODE) { "$(Get-Date -Format HH:mm:ss) $name exit $LASTEXITCODE" | Add-Content (Join-Path $out 'steps.txt'); exit $LASTEXITCODE }
    }

    if ($step -eq 'check') {
        Invoke-Step 'acc-hw' @('accuracy', (Join-Path $out 'acc-hw'))
        Invoke-Step 'acc-warp1' @('accuracy', (Join-Path $out 'acc-warp1'), '--warp')
        Invoke-Step 'acc-warp2' @('accuracy', (Join-Path $out 'acc-warp2'), '--warp')
        Invoke-Step 'cmp-acc-warp1-warp2' @('compare-centers', (Join-Path $out 'acc-warp1'), (Join-Path $out 'acc-warp2'))
        Invoke-Step 'cmp-acc-warp1-hw' @('compare-centers', (Join-Path $out 'acc-warp1'), (Join-Path $out 'acc-hw'))
        foreach ($dist in 'uniform', 'cluster') {
            $flag = if ($dist -eq 'cluster') { @('--cluster') } else { @() }
            Invoke-Step "img-$dist-hw" (@('image', (Join-Path $out "img-$dist-hw")) + $flag)
            Invoke-Step "img-$dist-warp1" (@('image', (Join-Path $out "img-$dist-warp1"), '--warp') + $flag)
            Invoke-Step "img-$dist-warp2" (@('image', (Join-Path $out "img-$dist-warp2"), '--warp') + $flag)
            Invoke-Step "cmp-img-$dist-warp1-warp2" @('compare-images', (Join-Path $out "img-$dist-warp1"), (Join-Path $out "img-$dist-warp2"))
            Invoke-Step "cmp-img-$dist-warp1-hw" @('compare-images', (Join-Path $out "img-$dist-warp1"), (Join-Path $out "img-$dist-hw"))
        }
        exit 0
    }

    # The GPU's clock and power state beside the runs (.cursor/rules/bench.mdc).
    $info = [Diagnostics.ProcessStartInfo]::new('nvidia-smi', "--query-gpu=timestamp,clocks.gr,pstate,utilization.gpu --format=csv -lms 200 -f `"$(Join-Path $out 'clocks.csv')`"")
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $clocks = [Diagnostics.Process]::Start($info)
    try {
        foreach ($scene in @(@('2', 'uniform'), @('6', 'uniform'), @('2', 'cluster'), @('6', 'cluster'))) {
            $flag = if ($scene[1] -eq 'cluster') { @('--cluster') } else { @() }
            Invoke-Step "run-d$($scene[0])-$($scene[1])" (@('run', '--diameter', $scene[0], '--methods', $methods, '--rounds', "$rounds") + $flag)
        }
    }
    finally {
        Stop-Process -Id $clocks.Id -ErrorAction SilentlyContinue
    }
    exit 0
}

$timeout = if ($Step -eq 'check') { '00:30:00' } else { '01:30:00' }
& (Join-Path $root 'tools\queue-run.ps1') -Prefix s514 -Label "$Step-$Name" -Timeout $timeout -Command ([scriptblock]::Create(
        "& { $block } '$root' '$exe' '$out' '$Step' '$Methods' $Rounds"))
exit $LASTEXITCODE
