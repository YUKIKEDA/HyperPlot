# Row R3d1's measurement (Issue #517, design §9 "散布の色のカテゴリと点ごとの色"): the scene of the composited densities of a
# split layer on a NativeAOT build (docs/benchmarks/r3d1-category-density.md). No data file.
# Usage, from PowerShell 7, through tools/queue-run.ps1:
#   ./benchmarks/HyperPlot.E2E/run-r3d1-category.ps1 -Out <file> [-Categories 8,64] [-Counts 1e7,1e8]
# The GPU clock log goes next to the output file (<Out>.clocks.csv), and the machine's load before each run into it.
param(
    [Parameter(Mandatory)] [string] $Out,
    [int[]] $Categories = @(8, 64),
    [string[]] $Counts = @('1e7', '1e8')
)

$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$publish = Join-Path $repo '.dev\r3d1-publish'
$exe = Join-Path $publish 'HyperPlot.E2E.exe'
$env:PATH += ';C:\Program Files (x86)\Microsoft Visual Studio\Installer'
Set-Content -Path $Out -Encoding utf8 -Value "# category density, $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), commit $(git -C $repo rev-parse --short HEAD), changed files: $((git -C $repo status --short) -join '; ')"
$clocks = $null
$failed = 0
try {
    dotnet publish (Join-Path $repo 'benchmarks\HyperPlot.E2E') -c Release -r win-x64 -o $publish 2>&1 | Out-File -FilePath $Out -Append -Encoding utf8
    if ($LASTEXITCODE -ne 0) {
        throw "publish failed with exit $LASTEXITCODE"
    }

    $clocks = Start-Job { nvidia-smi '--query-gpu=timestamp,clocks.gr,pstate,utilization.gpu' '--format=csv' -lms 500 | Out-File -FilePath "$using:Out.clocks.csv" -Encoding utf8 }
    $runs = foreach ($count in $Counts) { foreach ($k in $Categories) { "$count $k" } }
    $runs = $Counts -contains '1e7' ? $runs : @($runs | Where-Object { $_ -like '*time' })
    foreach ($run in $runs) {
        $load = (Get-CimInstance Win32_Processor | Measure-Object -Property LoadPercentage -Average).Average
        "=== $run started $(Get-Date -Format 'HH:mm:ss'), CPU load before $load %" | Out-File -FilePath $Out -Append -Encoding utf8
        $arguments = $run -split ' '
        & $exe category-density @arguments 2>&1 | ForEach-Object { "$_" } | Out-File -FilePath $Out -Append -Encoding utf8
        $failed += $LASTEXITCODE -ne 0 ? 1 : 0
        "=== ended $(Get-Date -Format 'HH:mm:ss'), exit $LASTEXITCODE" | Out-File -FilePath $Out -Append -Encoding utf8
    }
}
finally {
    if ($null -ne $clocks) {
        Stop-Job $clocks
        Remove-Job $clocks -Force
    }

    if (Test-Path $publish) {
        Remove-Item -LiteralPath $publish -Recurse -Force
    }
}

exit $failed
