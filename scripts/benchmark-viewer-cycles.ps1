[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AvaloniaViewer,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$HostPath = "$PSScriptRoot/../src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.dll"
)
$ErrorActionPreference = 'Stop'
Import-Module "$PSScriptRoot/RelaxDesk.Benchmark.psm1" -Force
$root = (Resolve-Path "$PSScriptRoot/..").Path
$output = [IO.Path]::GetFullPath($OutputDirectory, $root)
if (Test-Path -LiteralPath $output) { throw 'Choose a new directory for cycle evidence' }
$null = New-Item -ItemType Directory -Path $output
$viewer = (Resolve-Path -LiteralPath $AvaloniaViewer).Path
$fixture = (Resolve-Path -LiteralPath $HostPath).Path
Write-BenchmarkManifest -Output $output -Frames 0 -Modes @('session-cycles') -Applications @($viewer, $fixture)
$log = Join-Path $output 'cycles.log'
$report = [ordered]@{
    status='ERROR'; expected=100; completed=0; stability='INCONCLUSIVE'; wpfDeprecationEligible=$false
    script=(Get-FileHash -LiteralPath $PSCommandPath).Hash
}
$process = $null
try {
    $process = Start-Process $viewer -ArgumentList @('--session-cycles', (ConvertTo-BenchmarkArgument $fixture)) -PassThru -WindowStyle Hidden -RedirectStandardOutput $log -RedirectStandardError "$log.err"
    $report.pid = $process.Id
    if (!$process.WaitForExit(1800000)) {
        $process.Kill($true)
        $report.status = 'FAIL'
        throw 'Viewer failed to complete 100 cycles in 30 minutes'
    }
    $report.exitCode = $process.ExitCode
    $rows = @(foreach ($line in Get-Content $log) {
        if (!$line.StartsWith('cycle_result ')) { continue }
        $row = $line.Substring(13) | ConvertFrom-Json
        if ($row.pid -ne $process.Id -or $row.cycle -ne $report.completed + 1) { throw 'Invalid cycle order or PID' }
        $report.completed++
        $row
    })
    if ($rows.Count) { $rows | Export-Csv "$output/cycles.csv" }
    if ($process.ExitCode -ne 0 -or $rows.Count -ne $report.expected -or
        !(Select-String -LiteralPath $log -Pattern '^PASS 100 fresh connections' -Quiet)) {
        $report.status = 'FAIL'
        throw 'Incomplete cycle test. Inspect cycles.log and cycles.log.err'
    }
    foreach ($row in $rows) {
        if ($row.Empty -ne $true -or $row.Windows -ne 0 -or $row.Renderers -ne 0 -or $row.Frames -ne 0 -or
            $row.Decoders -ne 0 -or $row.Callbacks -ne 0) {
            $report.status = 'FAIL'
            throw "Native resources retained after cycle $($row.cycle)"
        }
    }
    $report.trends = @{}
    foreach ($metric in 'user','gdi','HandleCount','PrivateMemorySize64','WorkingSet64') {
        if (@($rows | Where-Object { $_.$metric -le 0 }).Count) { throw "Missing cycle counter $metric" }
        $first = ($rows[0..9] | Measure-Object $metric -Average).Average
        $last = ($rows[90..99] | Measure-Object $metric -Average).Average
        $report.trends[$metric] = @{firstTenMean=$first; lastTenMean=$last; delta=$last-$first}
    }
    # Native counters are a hard gate. Trend interpretation also requires soak evidence.
    $report.status = 'PASS'
}
catch {
    $report.error = $_.Exception.Message
    Write-Warning $report.error
}
finally {
    if ($process) { $process.Dispose() }
    $report | ConvertTo-Json -Depth 6 | Set-Content "$output/cycles.json"
}
exit @{PASS=0;FAIL=1;ERROR=3}[$report.status]
