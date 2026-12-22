# Spike #517 (row R3d2), throwaway: one set of runs, called inside ./tools/queue-run.ps1. The outputs, the GPU's clock
# (every 200 ms), and the machine's load go under -Out. The generated files go under .dev/s517-data and are deleted.
param([Parameter(Mandatory)] [string] $Set, [string] $Out = 'D:/home/Programs/CSharpProjects/HyperPlot/.dev/out/s517')
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$data = "$root/.dev/s517-datapath/HyperPlot.DataPath.exe"
$e2e = "$root/.dev/s517-e2e/HyperPlot.E2E.exe"
$temp = "$root/.dev/s517-data"
New-Item -ItemType Directory -Force $temp, $Out | Out-Null
$clock = Start-Process nvidia-smi -ArgumentList '--query-gpu=timestamp,clocks.gr,pstate,utilization.gpu', '--format=csv', '-lms', '200' -NoNewWindow -PassThru -RedirectStandardOutput "$Out/$Set.clocks.csv"
$os = Get-CimInstance Win32_OperatingSystem
"free_mb=$([int]($os.FreePhysicalMemory / 1KB)) disk_free_gb=$([int]((Get-PSDrive D).Free / 1GB)) cpu_percent=$((Get-CimInstance Win32_Processor).LoadPercentage) at=$(Get-Date -Format s)" | Tee-Object "$Out/$Set.txt"
try {
    $runs = @(switch -Regex ($Set) {
        '^exact$' { , @($data, 'exact', '--file', '-') }
        '^encode-(uniform|clustered)$' { , @($data, 'encode', '--file', '-', '--points', '100000000', '--distribution', $Matches[1], '--rounds', '3', '--temp', $temp) }
        '^encode-worst$' {
            , @($data, 'encode', '--file', '-', '--points', '70000000', '--rounds', '1', '--temp', $temp)
            , @($data, 'encode', '--file', '-', '--points', '70000000', '--rounds', '1', '--density-split', '1048576', '--temp', $temp)
        }
        '^encode-mapped$' { , @($data, 'encode', '--file', "$temp/points", '--points', '100000000', '--rounds', '2', '--temp', $temp) }
        '^encode-1e9$' { , @($data, 'encode', '--file', "$temp/points", '--points', '1000000000', '--rounds', '1', '--temp', $temp) }
        '^check$' { , @($e2e, 'encoded', '2e5', 'uniform', 'check') }
        '^forms-(uniform|cluster)$' { , @($e2e, 'encoded', '1e7', $Matches[1], 'forms', '1', '180') }
        '^forms-rounds$' { , @($e2e, 'encoded', '1e7', 'uniform', 'forms', '2', '180') }
        '^area-(uniform|cluster)-(\S+)$' { , @($e2e, 'encoded', $Matches[2], $Matches[1], 'area', '1', '90') }
        default { throw "unknown set $Set" }
    })
    foreach ($run in $runs) {
        & $run[0] $run[1..($run.Count - 1)] 2>&1 | Tee-Object -Append "$Out/$Set.txt"
        if ($LASTEXITCODE) { "exit $LASTEXITCODE" | Tee-Object -Append "$Out/$Set.txt"; exit $LASTEXITCODE }
    }
}
finally {
    Stop-Process -Id $clock.Id -ErrorAction SilentlyContinue
    Remove-Item -Recurse -Force $temp -ErrorAction SilentlyContinue
}
