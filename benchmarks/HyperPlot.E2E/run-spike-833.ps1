# Issue #833's spike: the scenes `rect-fill ...` (RectFillScene) one after another, odd rounds in the order given, even
# rounds reversed. Usage, from PowerShell 7, through tools/queue-run.ps1:
#   & benchmarks/HyperPlot.E2E/run-spike-833.ps1 -Head <HyperPlot.E2E.exe> -Out <file> -Scenes "rect number opaque 1024 1",...
#     [-Rounds 1] [-Seconds 5]
# It stops at the first run that fails or passes 40 s (a lost device among them). A run whose sleeps woke too late (Issue
# #702) is run again, two times at most. Every process starts with no window of its own.
param(
    [Parameter(Mandatory)] [string] $Head,
    [Parameter(Mandatory)] [string] $Out,
    [Parameter(Mandatory)] [string[]] $Scenes,
    [int[]] $Rounds = @(1),
    [int] $Seconds = 5
)

$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..\..')
Add-Content $Out "# $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') commit $(git -C $repo rev-parse --short HEAD) head $Head"
foreach ($round in $Rounds) {
    $order = if ($round % 2) { $Scenes } else { @($Scenes[($Scenes.Count - 1)..0]) }
    foreach ($scene in $order) {
        for ($again = 0; $again -le 2; $again++) {
            $info = [Diagnostics.ProcessStartInfo]::new($Head)
            foreach ($argument in @('rect-fill') + @($scene -split ' ') + @("$Seconds")) { $info.ArgumentList.Add($argument) }
            $info.UseShellExecute = $false
            $info.CreateNoWindow = $true
            $info.RedirectStandardOutput = $true
            $info.RedirectStandardError = $true
            $began = Get-Date
            $process = [Diagnostics.Process]::Start($info)
            $stdout = $process.StandardOutput.ReadToEndAsync()
            $stderr = $process.StandardError.ReadToEndAsync()
            $code = 'timeout'
            if ($process.WaitForExit(40000)) { $code = $process.ExitCode } else { $process.Kill($true) }
            $text = "$($stdout.Result)$($stderr.Result)".TrimEnd()
            $line = "=== round $round$(if ($again) { " again $again" }): $scene, $($began.ToString('HH:mm:ss')), $([math]::Round(((Get-Date) - $began).TotalSeconds, 1)) s, exit $code`n$text"
            Add-Content $Out $line
            Write-Output $line
            if ("$code" -ne '0') { exit 1 }
            if ($text -notlike '*sleep lateness out of bounds*') { break }
        }
    }
}

Add-Content $Out "DONE $(Get-Date -Format 'HH:mm:ss')"
exit 0
