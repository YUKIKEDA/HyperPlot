# Runs the data-path scenes of row B1 (design §9, docs/benchmarks/b1-data-layer.md) on 1e9 points, three rounds, each pair
# of compared sides in a balanced order (.cursor/rules/bench.mdc). Publish first:
#   dotnet publish benchmarks/HyperPlot.DataPath -c Release -r win-x64 -o .dev/b1-datapath
# Usage: ./benchmarks/HyperPlot.DataPath/run-b1.ps1 -File D:\...\.dev\b1-series.bin
# The file (4 GB) is written by the scenes and deleted at the end.
param(
    [Parameter(Mandatory)] [string] $File,
    [string] $Exe = '.dev/b1-datapath/HyperPlot.DataPath.exe',
    [int] $Rounds = 3
)

$ErrorActionPreference = 'Stop'
$outRuns = 0
$keptOut = @()

# A run of a scene that queries a frame every 16.7 ms. A run whose sleeps woke too late
# (benchmarks/Shared/TickTimer.cs, Issue #702) does not count: it is counted and run again, two times at most.
function Invoke-Paced([scriptblock] $run) {
    for ($again = 0; $again -le 2; $again++) {
        $marked = $false
        & $run | ForEach-Object {
            $marked = $marked -or "$_" -like 'sleep lateness out of bounds*'
            $_
        }
        if (-not $marked) {
            return
        }

        $script:outRuns++
    }

    # Out in all three runs: named in the last line, apart from the runs that passed when run again.
    $script:keptOut += $ExecutionContext.InvokeCommand.ExpandString("$run".Trim())
}

try {
    & $Exe generate --file $File
    & $Exe hash --file $File
    & $Exe generate --file $File
    & $Exe hash --file $File
    for ($round = 1; $round -le $Rounds; $round++) {
        Write-Output "round=$round"
        $buildOrder = if ($round % 2) { @('8', 'default') } else { @('default', '8') }
        foreach ($workers in $buildOrder) {
            if ($workers -eq '8') { & $Exe build --file $File --cold --workers 8 } else { & $Exe build --file $File --cold }
        }

        $viewOrder = if ($round % 2) { @('full', 'zoom') } else { @('zoom', 'full') }
        foreach ($view in $viewOrder) {
            if ($view -eq 'zoom') { Invoke-Paced { & $Exe provisional --file $File --cold --zoom } } else { Invoke-Paced { & $Exe provisional --file $File --cold } }
        }

        $frameOrder = if ($round % 2) { @('m4', 'reads') } else { @('reads', 'm4') }
        foreach ($mode in $frameOrder) {
            if ($mode -eq 'reads') { & $Exe cold-frame --file $File --reads-only } else { & $Exe cold-frame --file $File }
        }
    }
}
finally {
    if (Test-Path $File) {
        Remove-Item $File
    }

    Write-Output "runs marked out by their sleep lateness: $outRuns; out in all three runs: $(if ($keptOut) { $keptOut -join ', ' } else { 'none' })"
}
