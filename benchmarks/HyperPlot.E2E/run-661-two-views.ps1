# The spike of Issue #661: the GPU time of a tick in which two engines on one D3D11 backend draw in turn (ViewsScene).
# Each engine alone and the pairs, rounds -FirstRound to -Rounds, the even rounds in the reverse order; -Only keeps the
# scenes whose names match a regular expression.
# Usage, from PowerShell 7: pwsh -NoProfile -File benchmarks/HyperPlot.E2E/run-661-two-views.ps1 <output file>
# The machine log and the GPU clock log go next to the output file (<output>.machine.log, <output>.clocks.csv). The
# published build goes under .dev/ and is deleted at the end.
param(
    [Parameter(Mandatory)] [string] $Out,
    [int] $TimeoutSeconds = 300,
    [int] $Rounds = 3,
    [int] $FirstRound = 1,
    [string] $Only = '.',
    [string] $PublishName = 's661-pub'
)

$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$dev = Join-Path (Split-Path -Parent (Resolve-Path (git -C $repo rev-parse --path-format=absolute --git-common-dir))) '.dev'
$publish = Join-Path $dev $PublishName
$machineLog = "$Out.machine.log"
$clockLog = "$Out.clocks.csv"
$exe = Join-Path $publish 'HyperPlot.E2E.exe'
$failed = 0
$ran = [System.Collections.Generic.List[object]]::new()

function Write-Out([string] $text) {
    $text | Out-File -FilePath $Out -Append -Encoding utf8
}

# The GPU's clock over a run's measured ticks: the samples of the clock log between the two times of day the scene printed.
function Write-Clocks([string] $name, [string[]] $lines) {
    $line = $lines | Where-Object { $_ -match 'ran (\d\d:\d\d:\d\d\.\d+) to (\d\d:\d\d:\d\d\.\d+)' } | Select-Object -First 1
    if (-not $line -or -not (Test-Path $clockLog)) {
        return
    }

    $null = $line -match 'ran (\d\d:\d\d:\d\d\.\d+) to (\d\d:\d\d:\d\d\.\d+)'
    $from = [TimeSpan]::Parse($Matches[1])
    $to = [TimeSpan]::Parse($Matches[2])
    $clocks = @()
    $states = @{}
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

# One run; a run that fails or passes its time limit is written and counted (.cursor/rules/bench.mdc).
function Invoke-Scene([string] $name, [string[]] $arguments) {
    $began = Get-Date
    Write-Out "=== $name started $($began.ToString('HH:mm:ss')): views $($arguments -join ' ')"
    $stdout = "$Out.run.txt"
    $process = Start-Process -FilePath $exe -ArgumentList (@('views') + $arguments) -NoNewWindow -PassThru `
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
}

Set-Content -Path $Out -Value "# Issue #661 two-view run, $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), commit $(git -C $repo rev-parse --short HEAD)" -Encoding utf8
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

    # name, then each engine's layer.
    $scenes = @(@(
        @('alone-uniform', 'uniform'),
        @('alone-cluster10', 'cluster:10'),
        @('alone-cluster14', 'cluster:14'),
        @('alone-tiny', 'tiny'),
        @('pair-uniform-uniform', 'uniform', 'uniform'),
        @('pair-cluster10-cluster10', 'cluster:10', 'cluster:10'),
        @('pair-uniform-cluster10', 'uniform', 'cluster:10'),
        @('pair-cluster14-cluster14', 'cluster:14', 'cluster:14'),
        @('pair-uniform-tiny', 'uniform', 'tiny')
    ) | Where-Object { $_[0] -match $Only })
    for ($round = $FirstRound; $round -le $Rounds; $round++) {
        $order = if ($round % 2) { 0..($scenes.Count - 1) } else { ($scenes.Count - 1)..0 }
        foreach ($i in $order) {
            $s = $scenes[$i]
            Invoke-Scene "$($s[0]), round $round" ([string[]] $s[1..($s.Count - 1)])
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

    Write-Out '## GPU clock over the measured ticks of each run'
    foreach ($run in $ran) {
        Write-Clocks $run[0] $run[1]
    }

    if (Test-Path $publish) {
        Remove-Item -LiteralPath $publish -Recurse -Force
    }

    Write-Out "## runs that failed: $failed; cleaned up $(Get-Date -Format 'HH:mm:ss')"
    Write-Out "DONE $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
}

exit $failed
