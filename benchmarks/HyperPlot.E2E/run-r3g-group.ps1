# Row R3g (docs/benchmarks/r3g-group.md): the scenes `groups <series> <rows a series> <runs|mixed|one|color> [frames]` (GroupScene),
# each run once a round by the NativeAOT head; even rounds take the scenes in reverse.
# Usage, from PowerShell 7, through tools/queue-run.ps1:
#   & benchmarks/HyperPlot.E2E/run-r3g-group.ps1 -Head <HyperPlot.E2E.exe> -Out <file> -Scenes "100 1000 runs","1000 1000 runs"
#     [-Rounds 1]
# Each scene prints the cores the other processes used and the GPU's clock beside its figures. A run whose sleeps woke too late
# (benchmarks/Shared/TickTimer.cs, Issue #702) says so and does not count.
param(
    [Parameter(Mandatory)] [string] $Head,
    [Parameter(Mandatory)] [string] $Out,
    [Parameter(Mandatory)] [string[]] $Scenes,
    [int] $Rounds = 1
)

$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$failed = 0
"# r3g group run (Issue #846), $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), commit $(git -C $repo rev-parse --short HEAD), rounds $Rounds" |
    Set-Content -Path $Out -Encoding utf8
for ($round = 1; $round -le $Rounds; $round++) {
    $order = if ($round % 2) { $Scenes } else { @($Scenes[($Scenes.Count - 1)..0]) }
    foreach ($scene in $order) {
        "=== round $round, $scene, $(Get-Date -Format 'HH:mm:ss')" | Out-File -FilePath $Out -Append -Encoding utf8
        & $Head groups @($scene -split ' ') *>&1 | Out-File -FilePath $Out -Append -Encoding utf8
        if ($LASTEXITCODE -ne 0) {
            "## exit $LASTEXITCODE" | Out-File -FilePath $Out -Append -Encoding utf8
            $failed++
        }
    }
}

exit $failed
