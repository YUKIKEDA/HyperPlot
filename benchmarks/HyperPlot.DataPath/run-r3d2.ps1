<#
.SYNOPSIS
    Measures the encodings of a scatter layer's points (docs/benchmarks/r3d2-encoding.md): their time and memory over
    1e8 points in memory, and the build of an index without encodings against the same build of another commit.

.PARAMETER Exe
    The published HyperPlot.DataPath of this commit (NativeAOT, Release).

.PARAMETER Base
    The published HyperPlot.DataPath of the commit to compare the index with, or nothing to leave that part out.

.PARAMETER Temp
    A folder for the points, which are deleted at the end: 0.8 GB, and as much again for the copy of the mapped index.
#>
param(
    [Parameter(Mandatory)] [string] $Exe,
    [string] $Base,
    [Parameter(Mandatory)] [string] $Temp,
    [ValidateSet('uniform', 'clustered')] [string[]] $Distributions = @('uniform', 'clustered'),
    [long] $Points = 100000000,
    [int] $Rounds = 3,
    [switch] $IndexOnly
)

$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $Temp | Out-Null
foreach ($distribution in $Distributions) {
    if (-not $IndexOnly) {
        "# encodings $distribution"
        & $Exe encodings --file - --distribution $distribution --points $Points --temp $Temp
        if ($LASTEXITCODE -ne 0) { throw "The encodings failed: $LASTEXITCODE." }
    }

    if (-not $Base) { continue }
    $file = Join-Path $Temp "points-$distribution"
    try {
        & $Exe generate-points --file $file --distribution $distribution --points $Points
        for ($round = 1; $round -le $Rounds; $round++) {
            # The order of the two builds turns with the round.
            $pair = @(@('base', $Base), @('this', $Exe))
            if ($round % 2 -eq 0) { [array]::Reverse($pair) }
            foreach ($run in $pair) {
                $load = (Get-CimInstance Win32_Processor).LoadPercentage
                "# index $distribution round=$round build=$($run[0]) load_before=$load%"
                & $run[1] spatial --file $file --distribution $distribution --workers 8 --temp $Temp
                if ($LASTEXITCODE -ne 0) { throw "The index failed: $LASTEXITCODE." }
            }
        }
    }
    finally {
        Remove-Item "$file.x", "$file.y" -ErrorAction SilentlyContinue
    }
}
