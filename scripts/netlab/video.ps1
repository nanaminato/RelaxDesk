#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Peer,
    [ValidateSet(1,5,20,100)][int]$Rate=20,
    [ValidateRange(0,5)][int]$Loss=0,
    [ValidateRange(0,60)][int]$Delay=10,
    [switch]$ExtraUdpDelay30,
    [switch]$Usb,
    [switch]$AutoPath,
    [switch]$HoldLargeKeys,
    [switch]$HoldPrediction,
    [switch]$HoldRecoveryKey,
    [switch]$LegacyKeyQueue,
    [ValidateSet(0,1800,3600,7200,65535)][int]$LabGopFrames=0,
    [ValidateSet('long','vertical')][string]$LabQsv,
    [switch]$EncoderLab,
    [ValidateSet('d3d11','dynamic','vpl')][string]$IntelEncoder,
    [ValidateSet('A','B','B2','C','C10','D','E1','E2','E3','F','R10','R5','T','L','LT','Q','G120')][string]$BlurGroup,
    [ValidateSet('S','M')][string]$BlurScene='M',
    [ValidateSet(0,2,5,10)][int]$Window=0,
    [switch]$Adaptive,
    [ValidateRange(0,10)][int]$TailDelay=0,
    [ValidateSet('off','late','burst','mixed','refresh','weak')][string]$Event='off',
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
if ($BlurGroup -in 'Q','G120' -and ($EncoderLab -or !$Usb -or !$AutoPath -or $Seconds -lt 22)) {
    throw 'Use the standard video session and an automatic USB run of at least 22 seconds'
}
if ($IntelEncoder -and $BlurGroup -ne 'Q') { throw 'Intel GPU comparisons require group Q' }
if ($EncoderLab -and (!$Usb -or !$BlurGroup)) { throw 'Encoder lab requires the synthetic tablet USB fixture' }
if (($LabGopFrames -or $LabQsv) -and !$EncoderLab) { throw 'Use -EncoderLab with the isolated Host' }
if ($BlurGroup -in 'L','LT' -and ($Event -ne 'off' -or $Rate -ne 100 -or $Loss -or $Delay -or $Seconds -lt 22)) {
    throw 'Recovery loss requires at least 22 seconds on a clean 100 Mbps link'
}
if ($BlurGroup -in 'T','L','LT' -and (!$Usb -or !$AutoPath -or $BlurScene -ne 'M' -or $LegacyKeyQueue)) {
    throw 'Retry and recovery loss tests require the USB automatic motion fixture'
}
if ($LabGopFrames -and (!$Usb -or $BlurGroup -notin 'A','T','L','LT' -or $BlurScene -ne 'M')) {
    throw 'Long GOP requires synthetic USB motion A, T, L or LT'
}
if ($LabQsv -and (!$Usb -or $BlurGroup -notin 'A','T','L','LT' -or $BlurScene -ne 'M' -or $LabGopFrames)) {
    throw 'QSV requires synthetic USB motion A, T, L or LT without an MFT override'
}
if ($Usb) {
    if (!$BlurGroup -or $Tablet -or $GatewayLan -or $AdbTransport -le 0) { throw 'USB requires a blur group and AdbTransport only' }
    $Tablet = 'usb'
} elseif ($AutoPath -or $Tablet -eq 'usb') { throw 'Use -Usb for the automatic path lab' }
if ($HoldRecoveryKey -and (!$AutoPath -or $Event -ne 'weak')) {
    throw 'A recovery key hold requires an automatic path with a timed weak interval'
}
if ($AutoPath -and ($HoldLargeKeys -or $HoldPrediction)) { throw 'Sender holds require the isolated UDP profile' }
if (($HoldLargeKeys -or $HoldPrediction -or $LegacyKeyQueue) -and (!$BlurGroup -or $BlurScene -ne 'M')) {
    throw 'Key queue tests require a synthetic tablet motion run'
}
if ($HoldLargeKeys -and $HoldPrediction) { throw 'Use one sender stall scenario at a time' }
if (($HoldLargeKeys -or $HoldPrediction) -and ($Event -ne 'off' -or $Seconds -lt 22)) {
    throw 'Use isolated sender stalls with at least 22 measured seconds'
}
if ($ExtraUdpDelay30 -and (!$BlurGroup -or $Rate -ne 5 -or $Loss -ne 5 -or $Delay -ne 60)) {
    throw 'Extra UDP delay is only for tablet blur runs at 5 Mbps, 60 ms each way, 5% loss'
}
if ($Event -in 'refresh','weak' -and (!$BlurGroup -or $BlurScene -ne 'M' -or $Seconds -lt 22)) {
    throw 'Timed events require a moving tablet blur run of at least 22 seconds'
}
if ($BlurGroup) {
    if (!$Tablet -or $Chart -or $Settle -or $Window -or $Adaptive -or $TailDelay -or $Event -notin 'off','refresh','weak' -or
        $PredictionRepair -or $Seconds -gt 120 -or $PSBoundParameters.ContainsKey('Bitrate')) {
        throw 'Blur runs require a tablet and a single preset of at most 120 s'
    }
    $BlurGroup = $BlurGroup.ToUpperInvariant()
    if (($BlurScene -eq 'S' -and ($BlurGroup -notin 'A','B','B2','F' -or $Seconds -le 16)) -or
        ($BlurScene -eq 'M' -and $BlurGroup -in 'B','B2','F')) {
        throw 'Use A/B/B2/F with S after warmup, or A/C/C10/D/E1/E2/E3/R10/R5/T/L/LT/Q/G120 with M'
    }
    $target = switch ($BlurGroup) {
        'D' { 40000000 }
        'R10' { 10000000 }
        'R5' { 5000000 }
        default { 20000000 }
    }
}
$variables = @{
    RELAXDESK_INTEL_ENCODER=if ($IntelEncoder) { $IntelEncoder.ToLowerInvariant() } else { $null }
    RD_VIDEO_ENCODER_LAB=if ($EncoderLab) { '1' } else { $null }
    RD_VIDEO_LAB_GOP=if ($LabGopFrames) { "$LabGopFrames" } else { $null }
    RD_VIDEO_LAB_QSV=if ($LabQsv) { $LabQsv.ToLowerInvariant() } else { $null }
    RD_VIDEO_BLUR_SCENE=if ($BlurGroup) { $BlurScene.ToUpperInvariant() } else { $null }
    RD_VIDEO_BLUR=$BlurGroup
    RD_VIDEO_RECOVERY_HOLD=if ($HoldRecoveryKey) { '1' } else { '0' }
    RD_VIDEO_PREDICTION_HOLD=if ($HoldPrediction) { '1' } else { '0' }
    RD_VIDEO_KEY_HOLD=if ($HoldLargeKeys) { '1' } else { '0' }
    RD_VIDEO_LEGACY_QUEUE=if ($LegacyKeyQueue) { '1' } else { '0' }
    RD_VIDEO_UDP_EXTRA=if ($ExtraUdpDelay30) { '30' } else { '0' }
    RD_LAB_VIDEO='motion'
    RD_LAB_CAPTURE=(Join-Path (Resolve-Path $OutputDirectory) 'trace')
    RD_VIDEO_WINDOW=if ($Adaptive) { '-1' } else { "$Window" }
    RD_VIDEO_DELAY="$TailDelay"
    RD_VIDEO_EVENT=$Event.ToLowerInvariant()
    RD_VIDEO_RETRY=if ($RetryBusy) { '1' } else { '0' }
    RD_VIDEO_BITRATE=if ($BlurGroup) { "$target" } else { "$Bitrate" }
    RD_VIDEO_SECONDS="$Seconds"
    RD_VIDEO_FEC="$PredictionRepair"
    RD_VIDEO_STRIPE=if ($Striped) { '1' } else { '0' }
    RD_VIDEO_SETTLE="$Settle"
    RD_VIDEO_QUALITY=if ($Chart) { '2' } elseif ($SampleQuality) { '1' } else { '0' }
    RD_VIDEO_RECOVERY_GUARD=if ($RecoveryGuard) { '1' } else { '0' }
    RD_VIDEO_AUTO=if ($AutoPath) { '1' } else { '0' }
    RD_LAB_LAN=$GatewayLan
    RD_LAB_TABLET=$Tablet
    RD_VIDEO_ADB="$AdbTransport"
}
if (!$Usb -and ($Tablet -or $GatewayLan -or $AdbTransport) -and !($Tablet -and $GatewayLan -and $AdbTransport -gt 0)) {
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
        & "$PSScriptRoot/run.ps1" -Peer $Peer -Rate $Rate -Port 48358 -Delay $Delay -Loss $Loss -Command @(
            'python','scripts/netlab/mobile.py') *> $log
    } else {
        & "$PSScriptRoot/paths.ps1" -Peer $Peer -Rates $Rate -Modes DirectQuic -Delay $Delay -Loss $Loss *> $log
    }
    if ($Settle -and !(Select-String -LiteralPath $log -Pattern '^lab_sample ' -Quiet)) { throw 'No source trace' }
    if ($Chart -and !(Select-String -LiteralPath $log -Pattern '"chartSamples":[1-9]' -Quiet)) { throw 'No chart samples' }
    if ($BlurGroup -and !(Select-String -LiteralPath $log -Pattern '"surfaceSamples":\[\[' -Quiet)) {
        throw 'No decoded Surface samples'
    }
    if ($BlurGroup -in 'T','L','LT' -and !(Select-String -LiteralPath $log -SimpleMatch '"retryGuard":"stripe"' -Quiet)) {
        throw 'Update the tablet VideoLab APK for the retry experiment'
    }
    $expectedGop = if ($BlurGroup -eq 'G120') { 7200 } else { $LabGopFrames }
    $expectedQsv = if ($BlurGroup -eq 'Q') { 'vertical' } else { $LabQsv }
    if ($expectedGop) {
        $configs = @(Select-String -LiteralPath $log -Pattern '^lab_blur encoder_rate_control ')
        if (!$configs.Count -or ($configs.Line -notmatch " gop_frames=$expectedGop ")) {
            throw "Unconfirmed GOP $expectedGop. Check the Host build, driver and encoder resets."
        }
    }
    if ($expectedQsv) {
        $configs = @(Select-String -LiteralPath $log -Pattern '^lab_blur encoder_rate_control ')
        $backend = if ($IntelEncoder -eq 'vpl') { 'oneVPL-h264' }
                   elseif ($IntelEncoder) { "FFmpeg-h264_qsv-$IntelEncoder" }
                   else { "FFmpeg-h264_qsv-$expectedQsv" }
        if (!$configs.Count -or ($configs.Line -notmatch " encoder=$backend ")) {
            throw 'Unconfirmed QSV backend. Check the FFmpeg runtime, Host and encoder resets.'
        }
        if ($expectedQsv -eq 'vertical' -and $Seconds -ge 22 -and
            !(Select-String -LiteralPath $log -Pattern '^lab_blur avc \d+ bootstrap=0 recovery=\d+' -Quiet)) {
            throw 'No AVC recovery-point SEI found in the vertical refresh run'
        }
    }
    if ($HoldLargeKeys -and @(Select-String -LiteralPath $log -Pattern '^lab_blur hold ').Count -ne 2) {
        throw 'Incomplete sender stalls'
    }
    if ($HoldRecoveryKey -and @(Select-String -LiteralPath $log -Pattern '^lab_blur hold ').Count -ne 1) {
        throw 'QUIC recovery key was not exercised'
    }
    if ($HoldPrediction) {
        $stall = Select-String -LiteralPath $log -Pattern '^lab_blur prediction_hold (\d+) '
        if (!$stall -or !(Select-String -LiteralPath $log -Pattern "^lab_blur deadline $($stall.Matches[0].Groups[1].Value) " -Quiet)) {
            throw 'Missing prediction write deadline'
        }
    }
    if ($LegacyKeyQueue -and (Select-String -LiteralPath $log -Pattern '^lab_blur gate ' -Quiet)) {
        throw 'Unexpected write barrier in the baseline'
    }
    if ($HoldLargeKeys -and !$LegacyKeyQueue -and !(Select-String -LiteralPath $log -Pattern '^lab_blur gate ' -Quiet)) {
        throw 'No sender backpressure observed'
    }
    python "$PSScriptRoot/video.py" $log
    if ($LASTEXITCODE) { throw "Invalid run $log" }
    if ($AutoPath) {
        python "$PSScriptRoot/blur.py" $log | Out-Null
        if ($LASTEXITCODE) { throw "Invalid Host and Viewer route history $log" }
    }
} finally {
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key,$saved[$key]) }
    Write-Verbose "Video session log $log"
}
