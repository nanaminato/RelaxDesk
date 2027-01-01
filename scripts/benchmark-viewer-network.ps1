[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$WpfViewer,
    [Parameter(Mandatory)][string]$AvaloniaViewer,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$HostPath = "$PSScriptRoot/../src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.dll",
    [ValidateSet('B','C','outage','files')][string[]]$NetworkProfile = @('B','C','outage','files'),
    [switch]$AvaloniaFirst,
    [switch]$Chart
)
$ErrorActionPreference = 'Stop'
Import-Module "$PSScriptRoot/RelaxDesk.Benchmark.psm1" -Force
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Use a fresh output directory' }
$null = New-Item -ItemType Directory -Path $output
$viewers = @{ wpf=(Resolve-Path -LiteralPath $WpfViewer).Path; avalonia=(Resolve-Path -LiteralPath $AvaloniaViewer).Path }
$fixture = (Resolve-Path -LiteralPath $HostPath).Path
$analyzer = "$PSScriptRoot/analyze_viewer_network.py"
$order = if ($AvaloniaFirst) { 'avalonia','wpf' } else { 'wpf','avalonia' }
$report = [ordered]@{ status='INCONCLUSIVE'; evidenceValid=$false; samples=@(); order=$order
    scripts=@(Get-FileHash -LiteralPath $PSCommandPath,$analyzer)
    mandatoryMissing=@('paired repeatability','Final comparison') }
function Get-WeakHashes {
    foreach ($path in $viewers.wpf,$viewers.avalonia,$fixture) {
        Get-ChildItem -LiteralPath (Split-Path $path) -File -Recurse |
            Where-Object Extension -In '.exe','.dll','.json' | Sort-Object FullName |
            Get-FileHash | Select-Object Path,Hash
    }
}
try {
    $report.chart = [bool]$Chart
    $report.binaries = @(Get-WeakHashes)
    Write-BenchmarkManifest -Output $output -Frames 0 -Modes $NetworkProfile -Applications @($viewers.wpf,$viewers.avalonia,$fixture) -Source 'synthetic-loopback'
    foreach ($profile in $NetworkProfile) {
        foreach ($viewer in $order) {
            $log = Join-Path $output "$profile-$viewer.log"
            $app = $viewers[$viewer]
            $arguments = @('--weak-network',(ConvertTo-BenchmarkArgument $fixture),$profile)
            if ($app -like '*.dll') { $arguments = @((ConvertTo-BenchmarkArgument $app)) + $arguments; $app = 'dotnet' }
            $process = Start-Process $app -ArgumentList $arguments -Environment @{ RELAXDESK_VIEWER_NETWORK_CHART = [string][int][bool]$Chart } -PassThru -WindowStyle Hidden -RedirectStandardOutput $log -RedirectStandardError "$log.err"
            try {
                if (!$process.WaitForExit(165000)) {
                    $process.Kill($true)
                    $report.status = 'FAIL'
                    throw "Viewer timeout $log"
                }
                if ($process.ExitCode -ne 0) {
                    $report.status = 'FAIL'
                    throw "Viewer failed $log.err"
                }
                $json = python $analyzer $log $process.Id
                if ($LASTEXITCODE -ne 0) { throw "Invalid phase evidence $log" }
                $result = $json | ConvertFrom-Json
                if ($result.chart -ne [bool]$Chart -or $result.viewerVariant -cne $viewer -or $result.networkProfile -cne $profile) { throw 'Wrong benchmark identity' }
                $report.samples += @{ result=$result; log=(Get-FileHash -LiteralPath $log).Hash; stderr=(Get-FileHash -LiteralPath "$log.err").Hash; pid=$process.Id }
                if ($result.failures.Count) { $report.status = 'FAIL' }
                Write-Output "$profile $viewer failures=$($result.failures) coverage=$($result.coverage)"
            }
            finally { $process.Dispose() }
        }
    }
    if (Compare-Object $report.binaries @(Get-WeakHashes) -Property Path,Hash) { throw 'Changed binaries' }
    if (Compare-Object $report.scripts @(Get-FileHash -LiteralPath $PSCommandPath,$analyzer) -Property Path,Hash) { throw 'Changed scripts' }
}
catch {
    if ($report.status -ne 'FAIL') { $report.status = 'ERROR' }
    $report.error = $_.Exception.Message
    Write-Warning $report.error
}
finally { $report | ConvertTo-Json -Depth 12 | Set-Content "$output/report.json" }
exit @{FAIL=1;INCONCLUSIVE=2;ERROR=3}[$report.status]
