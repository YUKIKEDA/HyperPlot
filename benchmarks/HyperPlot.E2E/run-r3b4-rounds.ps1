# Row R3b4's measurement of the rounds of a headless render that waits (Issue #694, Issue #742's decision 6, design §9
# "待つヘッドレスの `Render` の回", docs/benchmarks/r3b4-shared-gpu.md): the rounds scene of this project on two NativeAOT
# builds, the code before the change (-Base, a published HyperPlot.E2E.exe of a commit that has the scene) and the change
# (-Head), alternated in a balanced order (base, head in odd rounds; head, base in even ones). Each run is a new process at
# High priority (the scene sets it) and prints the rounds, the wall time of the render, and the cores the other processes
# used.
# Usage, from PowerShell 7, through tools/queue-run.ps1:
#   pwsh -NoProfile -File benchmarks/HyperPlot.E2E/run-r3b4-rounds.ps1 -Head <exe> -Base <exe> -Data <folder> -Out <file>
#     [-Count 1e8] [-Rounds 3]
# The data files (800 MB at 1e8 points) are made in the first run and kept; delete them after.
param(
    [Parameter(Mandatory)] [string] $Head,
    [Parameter(Mandatory)] [string] $Base,
    [Parameter(Mandatory)] [string] $Data,
    [Parameter(Mandatory)] [string] $Out,
    [string] $Count = '1e8',
    [int] $Rounds = 3,
    [int] $TimeoutSeconds = 600
)

$ErrorActionPreference = 'Stop'
$failed = 0

function Write-Out([string] $text) {
    $text | Out-File -FilePath $Out -Append -Encoding utf8
    Write-Host $text
}

function Invoke-Scene([string] $name, [string] $exe, [int] $round) {
    $log = "$Out.$name.$round.txt"
    $process = Start-Process -FilePath $exe -ArgumentList @('rounds', $Data, $Count) -NoNewWindow -PassThru `
        -RedirectStandardOutput $log -RedirectStandardError "$log.err"
    if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
        $process.Kill($true)
        Write-Out "round $round ${name}: timed out after $TimeoutSeconds s"
        return 1
    }

    foreach ($line in Get-Content $log) {
        Write-Out "round $round ${name}: $line"
    }

    foreach ($line in Get-Content "$log.err") {
        Write-Out "round $round ${name} (stderr): $line"
    }

    Remove-Item $log, "$log.err"
    if ($process.ExitCode -ne 0) {
        Write-Out "round $round ${name}: exit $($process.ExitCode)"
        return 1
    }

    return 0
}

Write-Out "r3b4 rounds: $Count points, $Rounds rounds, head $Head, base $Base, $(Get-Date -Format o)"
for ($round = 1; $round -le $Rounds; $round++) {
    $order = if ($round % 2 -eq 1) { @('base', 'head') } else { @('head', 'base') }
    foreach ($name in $order) {
        $exe = if ($name -eq 'head') { $Head } else { $Base }
        $failed += Invoke-Scene $name $exe $round
    }
}

Write-Out "done: $failed failed, $(Get-Date -Format o)"
exit $failed
