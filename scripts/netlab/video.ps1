#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Peer,
    [ValidateSet(5,20)][int]$Rate=20,
    [ValidateRange(0,3)][int]$Loss=0,
    [ValidateSet(0,2,5,10)][int]$Window=0,
    [switch]$Adaptive,
    [ValidateRange(0,10)][int]$TailDelay=0,
    [ValidateSet('off','late','burst','mixed')][string]$Event='off',
    [switch]$RetryBusy,
    [ValidateSet(0,3,6)][int]$PredictionRepair=0,
    [switch]$Striped,
    [ValidateSet(0,2,6)][int]$Settle=0,
    [switch]$SampleQuality,
    [switch]$Chart,
    [switch]$RecoveryGuard,
    [ValidateRange(5,1200)][int]$Seconds=14,
    [ValidateRange(100000,10000000)][int]$Bitrate=2000000,
    [string]$GatewayLan, [string]$Tablet, [int]$AdbTransport,
    [string]$OutputDirectory='artifacts/live-video'
)
$ErrorActionPreference='Stop'
$null = New-Item -ItemType Directory -Force -Path $OutputDirectory
$id = [guid]::NewGuid().ToString('N')
$log = Join-Path $OutputDirectory "$id.log"
$variables = @{
    RD_LAB_VIDEO='motion'
    RD_LAB_CAPTURE=(Join-Path (Resolve-Path $OutputDirectory) 'trace')
    RD_VIDEO_WINDOW=if ($Adaptive) { '-1' } else { "$Window" }
    RD_VIDEO_DELAY="$TailDelay"
    RD_VIDEO_EVENT=$Event.ToLowerInvariant()
    RD_VIDEO_RETRY=if ($RetryBusy) { '1' } else { '0' }
    RD_VIDEO_BITRATE="$Bitrate"
    RD_VIDEO_SECONDS="$Seconds"
    RD_VIDEO_FEC="$PredictionRepair"
    RD_VIDEO_STRIPE=if ($Striped) { '1' } else { '0' }
    RD_VIDEO_SETTLE="$Settle"
    RD_VIDEO_QUALITY=if ($Chart) { '2' } elseif ($SampleQuality) { '1' } else { '0' }
    RD_VIDEO_RECOVERY_GUARD=if ($RecoveryGuard) { '1' } else { '0' }
    RD_LAB_LAN=$GatewayLan
    RD_LAB_TABLET=$Tablet
    RD_VIDEO_ADB="$AdbTransport"
}
if (($Tablet -or $GatewayLan -or $AdbTransport) -and !($Tablet -and $GatewayLan -and $AdbTransport -gt 0)) {
    throw 'Specify GatewayLan, Tablet and AdbTransport together'
}
$saved = @{}
if ($Chart -and ($Settle -or $SampleQuality -or $Seconds -gt 90)) { throw 'Use a separate motion chart run of at most 90 seconds' }
if ($Striped -and (!$PredictionRepair -or $TailDelay)) { throw 'Striped requires a parity budget and gateway-only injection' }
if ($Seconds -gt 16 -and $Settle) { throw 'Refinement trace requires a short run' }
if ($Adaptive -and ($Window -or $Settle)) { throw 'Adaptive selects its own window' }
if ($RetryBusy -and ($Tablet -or !($Window -or $Adaptive))) { throw 'Busy retry requires a Windows reorder experiment' }
if ($Event -ne 'off' -and ($TailDelay -or $Settle)) { throw 'Run gateway events separately' }
if ($RecoveryGuard -and $Settle -ne 2) { throw 'Recovery guard requires -Settle 2' }
if ($SampleQuality -and ($Tablet -or !$Settle)) { throw 'Sampling requires Windows and -Settle' }
if ($Settle -and ($PredictionRepair -or $Window -or $TailDelay)) { throw 'Run refinement separately' }
try {
    foreach ($key in $variables.Keys) {
        $saved[$key] = [Environment]::GetEnvironmentVariable($key)
        [Environment]::SetEnvironmentVariable($key,$variables[$key])
    }
    if ($Tablet) {
        & "$PSScriptRoot/run.ps1" -Peer $Peer -Rate $Rate -Port 48358 -Loss $Loss -Command @(
            'python','scripts/netlab/mobile.py') *> $log
    } else {
        & "$PSScriptRoot/paths.ps1" -Peer $Peer -Rates $Rate -Modes DirectQuic -Loss $Loss *> $log
    }
    if ($Settle -and !(Select-String -LiteralPath $log -Pattern '^lab_sample ' -Quiet)) { throw 'No source trace' }
    if ($Chart -and !(Select-String -LiteralPath $log -Pattern '"chartSamples":[1-9]' -Quiet)) { throw 'No chart samples' }
    python "$PSScriptRoot/video.py" $log
    if ($LASTEXITCODE) { throw "Invalid run $log" }
} finally {
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key,$saved[$key]) }
    Write-Verbose "Video session log $log"
}
