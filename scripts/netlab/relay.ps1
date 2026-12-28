# One network condition at a time. Both endpoints and the Relay stay on Windows.
# The selected leg is routed through the existing N90 private paired TCP/UDP worker.
param(
    [Parameter(Mandatory)][string]$Tests,
    [Parameter(Mandatory)][string]$HostDll,
    [Parameter(Mandatory)][string]$Peer,
    [Parameter(Mandatory)][ValidateRange(90, 86400)][int]$LimitSeconds,
    [string]$Lab = 'D:/RelaxNetLab',
    [ValidateSet(1,2,5,20,100,500)][int]$Rate = 100,
    [ValidateRange(0,60)][int]$Delay = 20,
    [ValidateRange(0,30)][int]$Jitter = 0,
    [ValidateSet(0,1,3,5)][int]$Loss = 1,
    [ValidateRange(48000,49000)][int]$Port = 48347,
    [ValidateRange(3,100)][int]$Rounds = 3
)
$ErrorActionPreference = 'Stop'
if ($Jitter -gt $Delay) { throw "Jitter cannot exceed delay" }
if ($env:RD_LAB_TABLET -or $env:RD_LAB_LAN -or $env:RD_LAB_CAPTURE -or $env:RD_LAB_VIDEO -or $env:RD_VIDEO_EVENT) {
    throw 'Use a clean NetLab environment for Relay comparisons'
}
$Tests = (Resolve-Path -LiteralPath $Tests).Path
$HostDll = (Resolve-Path -LiteralPath $HostDll).Path
$config = Import-Clixml (Join-Path $Lab '.gateway.local.xml')
$entry = Join-Path $PSScriptRoot 'runner.py'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$folder = Join-Path $root "build/relay-lab-$(Get-Date -Format yyyyMMdd-HHmmss)-$PID"
New-Item -ItemType Directory $folder | Out-Null
Write-Output "Relay lab output $folder"
$OutputEncoding = [Text.UTF8Encoding]::new($false)
$clock = [Diagnostics.Stopwatch]::StartNew()
$previousLimit = $env:RD_RELAY_LAB_END
$previousJitter = $env:RD_RELAY_LAB_JITTER
$failures = 0
try {
    $env:RD_RELAY_LAB_END = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds() + $LimitSeconds
    $env:RD_RELAY_LAB_JITTER = $Jitter
    foreach ($round in 1..$Rounds) {
        $sides = if ($round % 2) { 'host','viewer' } else { 'viewer','host' }
        $modes = if ($round % 2) { 'wss','quic' } else { 'quic','wss' }
        foreach ($side in $sides) {
            foreach ($mode in $modes) {
                # Worker hard limit 55 s, stop timeout 2 s. Check again on SSH setup.
                if ($clock.Elapsed.TotalSeconds + 72 -ge $LimitSeconds) { throw 'Session limit approaching, no further workers started' }
                $log = Join-Path $folder "$round-$side-$mode.log"
                $arguments = @($entry, $Lab, $config.Hosts[1], $config.User, $Peer, $Port, $Rate, $Delay, $Loss,
                    'dotnet', $Tests, "--relay-lab-$mode", $HostDll, $side)
                [Net.NetworkCredential]::new('',$config.Secret).Password | python @arguments *> $log
                $exitCode = $LASTEXITCODE
                $lines = Get-Content -LiteralPath $log
                $cleanup = @($lines | Where-Object { $_ -match '^\{"packetCleanup": true\}$' })
                if ($cleanup.Count -ne 1) { throw "No confirmed cleanup. Stopping after $log" }
                $counts = @($lines | Where-Object { $_ -match '^\{.*"hopUpPackets"' })
                if ($counts.Count -ne 1) { throw "Cannot verify traffic on $log" }
                $hop = $counts[0] | ConvertFrom-Json
                $samples = @($lines | Where-Object { $_ -match '^RELAY_SAMPLE ' })
                $leg = @($lines | Where-Object { $_ -match "^RELAY_LEG side=$side " })
                $row = [ordered]@{round=$round; side=$side; mode=$mode; rate_mbps=$Rate; delay_ms=$Delay;
                    jitter_ms=$Jitter; loss_pct=$Loss; up=$hop.hopUpPackets; down=$hop.hopDownPackets;
                    up_drops=$hop.hopUpDrops; down_drops=$hop.hopDownDrops; tcp=$hop.tcp; udp=$hop.udp; exit_code=$exitCode}
                if ($exitCode -eq 0 -and $samples.Count -eq 1 -and $leg.Count -eq 1 -and
                    $hop.tcp -ge 2 -and $hop.hopUpPackets -gt 0 -and $hop.hopDownPackets -gt 0 -and
                    (($mode -eq 'quic' -and $hop.udp -gt 0) -or ($mode -eq 'wss' -and $hop.udp -eq 0))) {
                    $sample = $samples[0].Substring('RELAY_SAMPLE '.Length) | ConvertFrom-Json
                    if ($sample.mode -ne $mode -or $sample.last_sequence -lt 180) { throw 'Mismatched Relay sample' }
                    $row.sample = $sample
                } else { ++$failures }
                $json = $row | ConvertTo-Json -Depth 6 -Compress
                Add-Content -LiteralPath (Join-Path $folder 'samples.jsonl') -Value $json -Encoding utf8
                Write-Output "$([int]$clock.Elapsed.TotalSeconds)s round=$round side=$side mode=$mode exit=$exitCode cleanup=ok"
            }
        }
    }
} finally {
    $env:RD_RELAY_LAB_END = $previousLimit
    $env:RD_RELAY_LAB_JITTER = $previousJitter
}
if ($failures) { throw "$failures missing or failed samples. See $folder" }
