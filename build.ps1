# Local verification gate. Hosted CI (.github/workflows/ci.yml) runs the same steps.
# Usage: ./build.ps1 [-Configuration Release|Debug]
# Without -Configuration it runs both, which is the gate; CI's Windows jobs run one each (Issue #831).
# Exits non-zero on the first failure.
param(
    [ValidateSet("Release", "Debug")]
    [string[]] $Configuration = @("Release", "Debug")
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

function Invoke-Step([string] $name, [scriptblock] $command) {
    Write-Host "==> $name"
    & $command
    if ($LASTEXITCODE -ne 0) {
        Write-Error "$name failed with exit code $LASTEXITCODE."
        exit $LASTEXITCODE
    }
}

$solution = "HyperPlot.slnx"

Invoke-Step "Restore local tools" { dotnet tool restore }
Invoke-Step "Check format (CSharpier)" { dotnet csharpier check . }
Invoke-Step "Restore" { dotnet restore $solution }

# Test projects follow the tests/*.Tests naming (docs/conventions.md). Before the first one exists, there is nothing to run.
# A project whose target framework is Windows-only (net10.0-windows: the D3D11 backend, the WPF adapter) runs on Windows
# only; the merge gate is Windows.
$testProjects = @(Get-ChildItem -Path tests -Recurse -Filter *.Tests.csproj -ErrorAction SilentlyContinue)

# Release is what ships. Debug runs the checks that only exist there (Invariant.Fail throws instead of ending the process).
foreach ($current in $Configuration) {
    Invoke-Step "Build $current (warnings are errors)" { dotnet build $solution --no-restore -c $current }

    foreach ($project in $testProjects) {
        if (-not $IsWindows -and (Select-String -Path $project.FullName -Pattern '<TargetFramework>[^<]*-windows' -Quiet)) {
            Write-Host "==> Skip $($project.BaseName) (Windows only)"
            continue
        }

        # A test process with no test ending for 8 minutes is dumped and stopped, before the CI job's 60 minutes: the dump and
        # the tests that were running are in TestResults (Issue #260). The longest test takes under 5 minutes in Debug.
        $results = Join-Path $PSScriptRoot "TestResults/$($project.BaseName)-$current"

        # The WPF tests print what WPF's Rendering events brought (RenderingMarkTests, Issue #747). A passing test's output is
        # shown only in the detailed output, which also lists each test, so the other projects keep the short one.
        $output = if ($project.BaseName -eq "HyperPlot.Wpf.Tests") { @("--output", "detailed") } else { @() }
        Invoke-Step "Test $($project.BaseName) ($current)" {
            dotnet test --project $project.FullName --no-build -c $current --results-directory $results --hangdump --hangdump-timeout 8m --hangdump-type Heap @output
        }
    }
}

Write-Host "build.ps1 completed successfully."
