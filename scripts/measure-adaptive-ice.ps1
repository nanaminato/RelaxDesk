param(
    [Parameter(Mandatory)][string]$TestsDll,
    [Parameter(Mandatory)][string]$HostDll,
    [Parameter(Mandatory)][string]$IceLibrary,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateRange(1, 100)][int]$Samples = 30
)

$ErrorActionPreference = 'Stop'
$tests = (Resolve-Path -LiteralPath $TestsDll).Path
$hostApplication = (Resolve-Path -LiteralPath $HostDll).Path
$nativeIce = (Resolve-Path -LiteralPath $IceLibrary).Path
$inputs = [ordered]@{
    TestsSha256 = (Get-FileHash -LiteralPath $tests -Algorithm SHA256).Hash
    HostApplicationSha256 = (Get-FileHash -LiteralPath $hostApplication -Algorithm SHA256).Hash
    IceLibrarySha256 = (Get-FileHash -LiteralPath $nativeIce -Algorithm SHA256).Hash
}
$output = New-Item -Path $OutputDirectory -ItemType Directory -Force
$previousIce = $env:RELAXDESK_ICE_LIBRARY
$env:RELAXDESK_ICE_LIBRARY = $nativeIce
$scenarios = 'background-upgrade', 'tcp-reconnect', 'nomination-rejected'
$results = [System.Collections.Generic.List[object]]::new()

try {
    for ($run = 1; $run -le $Samples; $run++) {
        $log = Join-Path $output.FullName ('run-{0:D3}.txt' -f $run)
        & dotnet $tests --relay-background-ice $hostApplication 2>&1 | Set-Content -LiteralPath $log -Encoding utf8
        if ($LASTEXITCODE -ne 0) { throw "Run $run failed. See $log" }
        $rows = @(Get-Content -LiteralPath $log | Where-Object { $_.StartsWith('ADAPTIVE_SAMPLE ') } |
            ForEach-Object { $_.Substring('ADAPTIVE_SAMPLE '.Length) | ConvertFrom-Json })
        if ($rows.Count -ne $scenarios.Count) { throw "Run $run yielded an unexpected sample count. See $log" }
        foreach ($scenario in $scenarios) {
            $match = @($rows | Where-Object Scenario -CEQ $scenario)
            if ($match.Count -ne 1) { throw "Run $run did not yield one $scenario sample. See $log" }
            $row = $match[0]
            foreach ($metric in 'ApprovalToFirstFrameMs', 'FirstFrameToUpgradeMs', 'CutToFallbackMs') {
                $value = $row.$metric
                $required = $metric -eq 'ApprovalToFirstFrameMs' -or $scenario -ne 'nomination-rejected'
                if ($required -and ($null -eq $value -or ![double]::IsFinite($value) -or $value -le 0) -or
                    !$required -and $null -ne $value) {
                    throw "Run $run included an invalid $scenario/$metric sample. See $log"
                }
            }
            foreach ($metric in 'RelayVideoBytesAtUpgrade', 'RelayVideoBytesDuringUpgrade') {
                $value = $row.$metric
                if ($scenario -eq 'nomination-rejected') {
                    if ($null -ne $value) { throw "Run $run unexpectedly measured $scenario/$metric. See $log" }
                } elseif (($value -isnot [int] -and $value -isnot [long]) -or $value -lt 0) {
                    throw "Run $run included an invalid $scenario/$metric sample. See $log"
                }
            }
            $row | Add-Member -NotePropertyName Run -NotePropertyValue $run
            $results.Add($row)
        }
        Write-Host "Completed sample $run of $Samples"
    }
}
finally {
    $env:RELAXDESK_ICE_LIBRARY = $previousIce
}

function Get-Percentile([double[]]$Sorted, [double]$Fraction) {
    return [Math]::Round($Sorted[[int][Math]::Ceiling($Sorted.Count * $Fraction) - 1], 2)
}

$summary = foreach ($scenario in $scenarios) {
    $rows = $results | Where-Object Scenario -CEQ $scenario
    foreach ($metric in 'ApprovalToFirstFrameMs', 'FirstFrameToUpgradeMs', 'CutToFallbackMs') {
        $values = @($rows | ForEach-Object { $_.$metric } | Where-Object { $null -ne $_ } | Sort-Object)
        if ($values.Count -eq 0) { continue }
        [pscustomobject]@{
            Scenario = $scenario
            Metric = $metric
            Samples = $values.Count
            P50Ms = Get-Percentile $values 0.50
            P95Ms = Get-Percentile $values 0.95
        }
    }
}
$relaySummary = foreach ($scenario in $scenarios) {
    $rows = @($results | Where-Object { $_.Scenario -ceq $scenario -and $null -ne $_.RelayVideoBytesDuringUpgrade })
    if ($rows.Count -eq 0) { continue }
    $before = @($rows.RelayVideoBytesAtUpgrade | Sort-Object)
    $after = @($rows.RelayVideoBytesDuringUpgrade | Sort-Object)
    [pscustomobject]@{
        Scenario = $scenario
        Samples = $rows.Count
        P50BytesAtUpgrade = Get-Percentile $before 0.50
        P95BytesAtUpgrade = Get-Percentile $before 0.95
        P50BytesAfterUpgrade = Get-Percentile $after 0.50
        P95BytesAfterUpgrade = Get-Percentile $after 0.95
        ZeroByteWindows = @($after | Where-Object { $_ -eq 0 }).Count
        ViewerFallbackReasons = @($rows | Group-Object ViewerFallbackReason | Select-Object Name, Count)
        HostFallbackReasons = @($rows | Group-Object HostFallbackReason | Select-Object Name, Count)
    }
}
[pscustomobject]@{
    Scope = 'Synthetic Windows loopback; frame received by SessionClient'
    OS = [Environment]::OSVersion.VersionString
    Inputs = $inputs
    Percentile = 'Nearest rank'
    Summary = @($summary)
    RelaySummary = @($relaySummary)
    Samples = $results.ToArray()
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $output.FullName 'result.json') -Encoding utf8
$summary | Format-Table -AutoSize
