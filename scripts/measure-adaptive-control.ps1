param(
    [Parameter(Mandatory)][string]$TestsDll,
    [Parameter(Mandatory)][string]$HostApplication,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateRange(1, 100)][int]$Samples = 30
)

$ErrorActionPreference = 'Stop'
$tests = (Resolve-Path -LiteralPath $TestsDll).Path
$hostPath = (Resolve-Path -LiteralPath $HostApplication).Path
$output = New-Item -Path $OutputDirectory -ItemType Directory
$results = [System.Collections.Generic.List[object]]::new()
$metrics = 'ApprovalToFirstFrameMs', 'FirstFrameToDirectControlMs', 'DirectCutToRelayPongMs'
$prefix = 'ADAPTIVE_CONTROL_SAMPLE '
$baseline = 'relay-control'
$migration = 'direct-control-migration'
$testCommands = @{
    $baseline = '--relay-direct-control-baseline'
    $migration = '--relay-direct-control-migration'
}

function Measure-Control([int]$run, [string]$scenario) {
    $log = Join-Path $output.FullName ('run-{0:D3}-{1}.txt' -f $run, $scenario)
    & dotnet $tests $testCommands[$scenario] $hostPath 2>&1 | Set-Content -LiteralPath $log -Encoding utf8
    if ($LASTEXITCODE -ne 0) { throw "Run $run failed. See $log" }
    $rows = @(Get-Content -LiteralPath $log | Where-Object { $_.StartsWith($prefix, [StringComparison]::Ordinal) })
    if ($rows.Count -ne 1) { throw "Run $run did not yield one control timing sample. See $log" }
    $row = $rows[0].Substring($prefix.Length) | ConvertFrom-Json
    if ($row.Scenario -cne $scenario) { throw "Unexpected scenario. See $log" }
    foreach ($metric in $metrics) {
        $value = $row.$metric
        if ($scenario -eq $baseline -and $metric -ne 'ApprovalToFirstFrameMs') {
            if ($null -ne $value) { throw "Baseline unexpectedly reports $metric. See $log" }
            continue
        }
        if (($value -isnot [double] -and $value -isnot [long]) -or ![double]::IsFinite($value) -or $value -le 0) {
            throw "Run $run yielded an invalid $metric sample. See $log"
        }
    }
    $row | Add-Member -NotePropertyName Run -NotePropertyValue $run
    return $row
}

$deltas = [System.Collections.Generic.List[object]]::new()
for ($run = 1; $run -le $Samples; $run++) {
    $order = if ($run % 2 -eq 1) { $baseline, $migration } else { $migration, $baseline }
    $pair = @{}
    foreach ($scenario in $order) {
        $pair[$scenario] = Measure-Control $run $scenario
        $results.Add($pair[$scenario])
    }
    $deltas.Add([pscustomobject]@{
        Run = $run
        ApprovalToFirstFrameMs = $pair[$migration].ApprovalToFirstFrameMs - $pair[$baseline].ApprovalToFirstFrameMs
    })
    Write-Host "Completed pair $run of $Samples"
}

function Summarize([string]$scenario, [string]$metric, [object[]]$rows) {
    $sorted = @($rows | ForEach-Object { $_.$metric } | Sort-Object)
    [pscustomobject]@{
        Scenario = $scenario
        Metric = $metric
        Samples = $sorted.Count
        P50Ms = [Math]::Round($sorted[[int][Math]::Ceiling($sorted.Count * 0.50) - 1], 2)
        P95Ms = [Math]::Round($sorted[[int][Math]::Ceiling($sorted.Count * 0.95) - 1], 2)
    }
}
$summary = @(
    Summarize $baseline 'ApprovalToFirstFrameMs' @($results | Where-Object Scenario -CEQ $baseline)
    $migrationRows = @($results | Where-Object Scenario -CEQ $migration)
    foreach ($metric in $metrics) { Summarize $migration $metric $migrationRows }
    Summarize 'paired-migration-minus-baseline' 'ApprovalToFirstFrameMs' $deltas.ToArray()
)
$os = [Environment]::OSVersion.VersionString
[pscustomobject]@{
    Scope = 'Synthetic Host, Relay and SessionClient on Windows loopback'
    OS = $os
    TestsSha256 = (Get-FileHash -LiteralPath $tests -Algorithm SHA256).Hash
    HostApplicationSha256 = (Get-FileHash -LiteralPath $hostPath -Algorithm SHA256).Hash
    Percentile = 'Nearest rank'
    Summary = @($summary)
    Samples = $results.ToArray()
    PairedFirstFrameDeltas = $deltas.ToArray()
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $output.FullName 'result.json') -Encoding utf8
$summary | Format-Table -AutoSize
