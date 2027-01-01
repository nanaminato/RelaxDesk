[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AvaloniaViewer,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$HostPath = "$PSScriptRoot/../src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.dll",
    [ValidateRange(15,14400)][int]$Seconds = 7200
)
$ErrorActionPreference = 'Stop'
Import-Module "$PSScriptRoot/RelaxDesk.Benchmark.psm1" -Force
$root = (Resolve-Path "$PSScriptRoot/..").Path
$output = [IO.Path]::GetFullPath($OutputDirectory, $root)
if (Test-Path -LiteralPath $output) { throw 'Choose a new soak directory' }
$null = New-Item -ItemType Directory -Path $output
$app = (Resolve-Path -LiteralPath $AvaloniaViewer).Path
$fixture = (Resolve-Path -LiteralPath $HostPath).Path
$log = Join-Path $output 'soak.log'
$process = $null
$report = [ordered]@{
    profile='Soak'; status='ERROR'; expectedSeconds=$Seconds; continuous=$false
    performance='INCONCLUSIVE'; functionalParity='INCONCLUSIVE'; securityRegression='INCONCLUSIVE'
    weakNetwork='INCONCLUSIVE'; stability='INCONCLUSIVE'; releaseRollback='INCONCLUSIVE'
    evidenceValid=$false; wpfDeprecationEligible=$false
    mandatoryMissing=@('resource trend review','Final comparison'); optionalMissing=@('power meter')
    script=(Get-FileHash -LiteralPath $PSCommandPath).Hash
    analyzer=(Get-FileHash -LiteralPath "$PSScriptRoot/analyze_viewer_soak.py").Hash
}
function Get-SoakHashes {
    foreach ($path in $app,$fixture) {
        Get-ChildItem -LiteralPath (Split-Path $path) -File -Recurse |
            Where-Object Extension -In '.exe','.dll','.json' | Sort-Object FullName |
            Get-FileHash | Select-Object Path,Hash
    }
}
try {
    Write-BenchmarkManifest -Output $output -Frames 0 -Modes @('continuous-tcp') -Applications @($app, $fixture) -Source 'synthetic-loopback'
    $report.binaries = @(Get-SoakHashes)
    $arguments = @('--session-soak', (ConvertTo-BenchmarkArgument $fixture), "$Seconds")
    if ($app -like '*.dll') { $arguments = @((ConvertTo-BenchmarkArgument $app)) + $arguments; $app = 'dotnet' }
    $process = Start-Process $app -ArgumentList $arguments -PassThru -WindowStyle Hidden -RedirectStandardOutput $log -RedirectStandardError "$log.err"
    $report.pid = $process.Id
    if (!$process.WaitForExit(($Seconds+90)*1000)) {
        $process.Kill($true)
        $report.status = 'FAIL'
        throw 'Continuous session timed out'
    }
    $report.exitCode = $process.ExitCode
    $rows = @(foreach ($line in Get-Content $log) {
        if ($line.StartsWith('soak_result ')) { $line.Substring(12) | ConvertFrom-Json }
    })
    if ($rows.Count) { $rows | Export-Csv "$output/soak.csv" }
    if ($process.ExitCode -ne 0 -or !(Select-String -LiteralPath $log -Pattern "^PASS continuous desktop soak seconds=$Seconds resources_empty=true$" -Quiet)) {
        $report.status = 'FAIL'
        throw 'Failed session or teardown. Inspect soak.log and soak.log.err'
    }
    if ($rows.Count -lt 3 -or $rows[0].elapsed -gt 1 -or $rows[-1].elapsed -lt $Seconds) {
        throw 'Incomplete duration evidence'
    }
    $previous = $null
    foreach ($row in $rows) {
        if ($row.pid -ne $process.Id -or $row.hostPid -ne $rows[0].hostPid -or $row.hostPid -le 0 -or
            $row.ReadbackBytes -ne 0 -or $row.BitmapFrames -ne 0 -or $row.Renderers -lt 1 -or
            $row.Windows -lt 1 -or $row.Decoders -lt 1 -or $row.Submitted -le 0 -or $row.Submitted -gt $row.Received) {
            throw 'Invalid process or hardware sample'
        }
        if ($previous -and ($row.elapsed -le $previous.elapsed -or ($row.elapsed-$previous.elapsed) -gt 15 -or
            $row.Submitted -le $previous.Submitted)) { throw 'Missing interval or progress' }
        $previous = $row
    }
    if (Compare-Object $report.binaries @(Get-SoakHashes) -Property Path,Hash) { throw 'Binaries changed during soak' }
    $report.elapsed = $rows[-1].elapsed
    $report.samples = $rows.Count
    $report.trends = @{}
    foreach ($metric in 'user','gdi','HandleCount','PrivateMemorySize64','WorkingSet64','hostPrivate','threads','Renderers','Decoders','Windows') {
        $stats = $rows | Measure-Object $metric -Minimum -Maximum
        if ($stats.Count -ne $rows.Count -or $stats.Minimum -le 0) { throw "Missing $metric" }
        $report.trends[$metric] = @{first=$rows[0].$metric; last=$rows[-1].$metric; peak=$stats.Maximum}
    }
    $analysis = python "$PSScriptRoot/analyze_viewer_soak.py" $log
    if ($LASTEXITCODE -ne 0) { throw 'Invalid resource series' }
    $report.resources = $analysis | ConvertFrom-Json
    if ($report.resources.sha256 -ne (Get-FileHash -LiteralPath $log).Hash) { throw 'Changed soak log' }
    $report.continuous = $true
    $report.status = if ($Seconds -ge 7200 -and $report.resources.sufficientDuration -and
        !$report.resources.growthReview.Count) { 'PASS' } else { 'INCONCLUSIVE' }
    if ($Seconds -lt 7200) { $report.mandatoryMissing += 'two-hour duration' }
}
catch {
    if ($report.status -eq 'FAIL') { $report.stability = 'FAIL' }
    $report.error = $_.Exception.Message
    Write-Warning $report.error
}
finally {
    if ($process) { $process.Dispose() }
    $report | ConvertTo-Json -Depth 7 | Set-Content "$output/report.json"
}
exit @{PASS=0;FAIL=1;INCONCLUSIVE=2;ERROR=3}[$report.status]
