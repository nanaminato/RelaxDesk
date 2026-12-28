# Use the two same-build Windows DLLs with their native dependencies beside them.
param(
    [Parameter(Mandatory)][string]$Tests,
    [Parameter(Mandatory)][string]$HostDll,
    [ValidateRange(3, 100)][int]$Rounds = 3
)
$ErrorActionPreference = 'Stop'
$Tests = (Resolve-Path -LiteralPath $Tests).Path
$HostDll = (Resolve-Path -LiteralPath $HostDll).Path
$root = Split-Path $PSScriptRoot -Parent
$folder = Join-Path $root "build/relay-comparison-$(Get-Date -Format yyyyMMdd-HHmmss)-$PID"
New-Item -ItemType Directory $folder | Out-Null
Write-Output "Comparison output directory $folder"
$dimensions = $null
$failures = 0
for ($round = 1; $round -le $Rounds; ++$round) {
    foreach ($mode in 'wss','quic') {
        $log = Join-Path $folder "$round-$mode.log"
        & dotnet $Tests "--relay-sample-$mode" $HostDll *> $log
        if ($LASTEXITCODE) {
            ++$failures
            $failure = @{ round = $round; mode = $mode; exit_code = $LASTEXITCODE } | ConvertTo-Json -Compress
            Add-Content -LiteralPath (Join-Path $folder 'samples.jsonl') -Value $failure -Encoding utf8
            Write-Warning "Relay comparison failed, see $log"
            continue
        }
        $rows = @(Select-String -LiteralPath $log -Pattern '^RELAY_SAMPLE ')
        if ($rows.Count -ne 1) { throw "Expected one measurement, see $log" }
        $row = $rows[0].Line.Substring('RELAY_SAMPLE '.Length) | ConvertFrom-Json
        $size = "$($row.Width)x$($row.Height)"
        if (!$dimensions) { $dimensions = $size }
        if ($dimensions -ne $size -or $mode -ne $row.mode -or $row.last_sequence -lt 180) {
            throw "Mismatched sample, see $log"
        }
        $row | Add-Member -NotePropertyName round -NotePropertyValue $round
        $json = $row | ConvertTo-Json -Compress
        Add-Content -LiteralPath (Join-Path $folder 'samples.jsonl') -Value $json -Encoding utf8
        Write-Output $json
    }
}
if ($failures) { throw "$failures incomplete measurements, see $folder" }
