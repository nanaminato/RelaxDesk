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

for ($run = 1; $run -le $Samples; $run++) {
    $log = Join-Path $output.FullName ('run-{0:D3}.txt' -f $run)
    & dotnet $tests --relay-direct-control-migration $hostPath 2>&1 | Set-Content -LiteralPath $log -Encoding utf8
    if ($LASTEXITCODE -ne 0) { throw "Run $run failed. See $log" }
    $rows = @(Get-Content -LiteralPath $log | Where-Object { $_.StartsWith($prefix, [StringComparison]::Ordinal) })
    if ($rows.Count -ne 1) { throw "Run $run did not yield one control timing sample. See $log" }
    $row = $rows[0].Substring($prefix.Length) | ConvertFrom-Json
    foreach ($metric in $metrics) {
        $value = $row.$metric
        if (($value -isnot [double] -and $value -isnot [long]) -or ![double]::IsFinite($value) -or $value -le 0) {
            throw "Run $run yielded an invalid $metric sample. See $log"
        }
    }
    $row | Add-Member -NotePropertyName Run -NotePropertyValue $run
    $results.Add($row)
    Write-Host "Completed sample $run of $Samples"
}

$summary = foreach ($metric in $metrics) {
    $sorted = @($results | ForEach-Object { $_.$metric } | Sort-Object)
    [pscustomobject]@{
        Metric = $metric
        Samples = $sorted.Count
        P50Ms = [Math]::Round($sorted[[int][Math]::Ceiling($sorted.Count * 0.50) - 1], 2)
        P95Ms = [Math]::Round($sorted[[int][Math]::Ceiling($sorted.Count * 0.95) - 1], 2)
    }
}
$os = [Environment]::OSVersion.VersionString
[pscustomobject]@{
    Scope = 'Synthetic Host, Relay and SessionClient on Windows loopback'
    OS = $os
    TestsSha256 = (Get-FileHash -LiteralPath $tests -Algorithm SHA256).Hash
    HostApplicationSha256 = (Get-FileHash -LiteralPath $hostPath -Algorithm SHA256).Hash
    Percentile = 'Nearest rank'
    Summary = @($summary)
    Samples = $results.ToArray()
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $output.FullName 'result.json') -Encoding utf8
$summary | Format-Table -AutoSize
