param([string]$OutputDirectory = '')
$ErrorActionPreference = 'Stop'
Import-Module "$PSScriptRoot/RelaxDesk.Benchmark.psm1" -Force
if (!$OutputDirectory) { $OutputDirectory = Join-Path (Split-Path $PSScriptRoot -Parent) ('build/benchmark-tools-' + [guid]::NewGuid().ToString('N')) }
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Choose a fresh fixture directory' }
[IO.Directory]::CreateDirectory($OutputDirectory) | Out-Null
$checks = 0
function Check([bool]$Value,[string]$Message) { if (!$Value) { throw $Message }; $script:checks++ }
function Reject([scriptblock]$Action,[string]$Message) { $denied=$false; try { & $Action | Out-Null } catch { $denied=$true }; Check $denied $Message }
Check ((ConvertTo-BenchmarkArgument 'C:\with space\') -eq '"C:\with space\\"') 'Trailing slash argument quoting'
$self = Get-Process -Id $PID
try {
    $entry = [pscustomobject]@{Role='host';ProcessId=$PID;StartedUtcTicks=$self.StartTime.ToUniversalTime().Ticks}
    $log = Join-Path $OutputDirectory 'driver.txt'
    $record = 'benchmark_process ' + ($entry | ConvertTo-Json -Compress)
    [IO.File]::WriteAllText($log,$record + "`n" + 'benchmark_process {incomplete')
    $observed = @(Get-BenchmarkProcesses -Driver $self -Log $log -Roles @('host'))
    Check ($observed.Count -eq 1 -and $observed[0].ProcessId -eq $PID) 'Live identity/partial-line handling'
    [IO.File]::WriteAllText($log,$record + "`n" + $record + "`n")
    Reject { Get-BenchmarkProcesses -Driver $self -Log $log -Roles @('host') } 'Duplicate role accepted'
    $entry.StartedUtcTicks--
    [IO.File]::WriteAllText($log,'benchmark_process ' + ($entry | ConvertTo-Json -Compress) + "`n")
    Reject { Get-BenchmarkProcesses -Driver $self -Log $log -Roles @('host') } 'Reused process identity accepted'
    [IO.File]::WriteAllText($log,"benchmark_process {broken}`n")
    Reject { Get-BenchmarkProcesses -Driver $self -Log $log -Roles @('host') } 'Malformed complete identity accepted'
    $empty = Join-Path $OutputDirectory 'reused.json'
    $starts=@{}; $starts[$PID]=$entry.StartedUtcTicks
    & "$PSScriptRoot/measure-resources.ps1" -ProcessIds @($PID) -ExpectedProcessStarts $starts -Seconds 1 -OutputPath $empty
    Check ((Get-Content -LiteralPath $empty -Raw) -match '^\s*\[\s*\]\s*$') 'Mismatched identity produced samples/invalid empty JSON'
    $one = Join-Path $OutputDirectory 'one.json'
    $starts[$PID]=$self.StartTime.ToUniversalTime().Ticks
    & "$PSScriptRoot/measure-resources.ps1" -ProcessIds @($PID) -ExpectedProcessStarts $starts -Seconds 1 -OutputPath $one
    $text=Get-Content -LiteralPath $one -Raw; $rows=@($text | ConvertFrom-Json)
    Check ($text.TrimStart().StartsWith('[') -and $rows.Count -eq 1) 'Single sample is not an array'
    Check ($null -eq $rows[0].CpuPercent -and $rows[0].WorkingSetBytes -gt 0 -and $rows[0].StartedUtcTicks -eq $starts[$PID]) 'First CPU sample/working set/identity contract'
    Reject { & "$PSScriptRoot/measure-resources.ps1" -ProcessIds @($PID,$PID) -Seconds 1 -OutputPath $one } 'Duplicate PID accepted'
} finally { $self.Dispose() }

$adaptiveLog = Join-Path $OutputDirectory 'adaptive-reconnect.log'
$attempt = '0123456789abcdef0123456789abcdef'
@"
I RelaxDesk: first_frame_presented correlation_id=$attempt after_connect_ms=431 attempt_ms=2871 reconnect=True video_path=DirectTcp control_path=DirectTcp
I RelaxDesk: adaptive_path correlation_id=$attempt after_connect_ms=6007 video_path=DirectQuic control_path=DirectTcp
"@ | Set-Content -LiteralPath $adaptiveLog -Encoding utf8
$adaptiveJson = & python "$PSScriptRoot/summarize-adaptive-first-frames.py" $adaptiveLog $adaptiveLog
Check ($LASTEXITCODE -eq 0) 'Adaptive reconnect log could not be summarized'
$adaptive = $adaptiveJson | ConvertFrom-Json
$transitions = @($adaptive.groups[0].observed_path_changes)
Check ($adaptive.groups[0].reconnect -and $adaptive.duplicate_records -eq 2 -and $transitions.Count -eq 1) 'Duplicate exports or missing path transition'
$transition = $transitions[0]
Check ($transition.channel -eq 'video' -and $transition.from -eq 'DirectTcp' -and $transition.to -eq 'DirectQuic' -and $transition.count -eq 1 -and $transition.observed_after_connect_ms.p50 -eq 6007) 'Incorrect transition from the reconnect first-frame path'

$motion = @(
    'bitmap_probe_rate requested_fps=60 negotiated_fps=60 target_bitrate=8000000'
    'bitmap_remote_motion marker_first=3900 marker_last=1663 matched=1780 unobserved_markers=79 repeated_submissions=3 pre_marker_submissions=2'
    'bitmap_probe_window warmup_frames=160 warmup_s=3.001 sample_s=30.000 sample_start_utc=2026-12-07T05:00:00.0000000+00:00 sample_end_utc=2026-12-07T05:00:30.0000000+00:00'
    'bitmap_probe codec=H264 transport=TCP/TLS size=2560x1440 frames=1620 fps=54.00 hardware_encode_frames=1620 hardware_decode_frames=1620 display_generation=1 video_generation=1 submitted_application_bytes=30000000'
    'PASS WPF renderer=cpu-or-fallback received_frames=1782 native_live_resources=0'
)
$motion += foreach ($stage in 'host_capture','host_encode','decode','bitmap_submit','decode_to_submit','receive_to_submit','submit_interval') {
    "bitmap_probe_stage stage=$stage samples=1620 p50_ms=3.14 p95_ms=6.28"
}
$log = $motion -join "`r`n"
$motionSample = Read-OfficeMotionSample -Log $log -Mode h264-hardware -FrameRate 60
Check ($motionSample.frames -eq 1620 -and $motionSample.application_mbps -eq 8 -and $motionSample.stages.host_encode.p95_ms -eq 6.28 -and
    $motionSample.size -eq '2560x1440' -and $motionSample.unobserved_markers -eq 79 -and
    $motionSample.sample_start_utc -ceq '2026-12-07T05:00:00.0000000+00:00' -and
    $motionSample.sample_end_utc -ceq '2026-12-07T05:00:30.0000000+00:00') 'Incorrect steady-state motion sample'
Reject { Read-OfficeMotionSample -Log ($log.Replace('negotiated_fps=60','negotiated_fps=30')) -Mode h264-hardware -FrameRate 60 } 'Mismatched frame rate accepted'
Reject { Read-OfficeMotionSample -Log ($log.Replace('matched=1780','matched=1779')) -Mode h264-hardware -FrameRate 60 } 'Incomplete marker sample accepted'
Reject { Read-OfficeMotionSample -Log ($log.Replace('sample_s=30.000','sample_s=29.999')) -Mode h264-hardware -FrameRate 60 } 'Short measurement accepted'
Reject { Read-OfficeMotionSample -Log ($log.Replace('05:00:30.0000000','05:01:00.0000000')) -Mode h264-hardware -FrameRate 60 } 'Mismatched UTC window accepted'
Reject { Read-OfficeMotionSample -Log ($log.Replace('T05:00:','T13:00:').Replace('+00:00','+08:00')) -Mode h264-hardware -FrameRate 60 } 'Non-UTC window accepted'
Reject { Read-OfficeMotionSample -Log $log -Mode h264-software -FrameRate 60 } 'Wrong encoder path accepted'
Reject { Read-OfficeMotionSample -Log ($log.Replace('stage=decode samples=1620','stage=decode samples=1619')) -Mode h264-hardware -FrameRate 60 } 'Incomplete timing stage accepted'
Reject { Read-OfficeMotionSample -Log ($log + "`n" + $motion[3]) -Mode h264-hardware -FrameRate 60 } 'Duplicate bitmap sample accepted'
$chromaLog = $log.Replace('codec=H264 ', 'codec=H264444 ').Replace('hardware_encode_frames=1620','hardware_encode_frames=0') + "`nbitmap_probe_444 six_threads=True"
Check ((Read-OfficeMotionSample -Log $chromaLog -Mode h264-444 -FrameRate 60).six_threads) 'Missing negotiated six-thread evidence'
$rgbLog = $log.Replace('codec=H264 ', 'codec=DeflateBgra ').Replace('hardware_encode_frames=1620','hardware_encode_frames=0') + "`nbitmap_probe_rgb full=1 tiles=9 delta=1610"
Check ((Read-OfficeMotionSample -Log $rgbLog -Mode rgb -FrameRate 60).rgb.delta -eq 1610) 'Missing RGB delta counts'
Reject { Read-OfficeMotionSample -Log $rgbLog -Mode rgb-full -FrameRate 60 } 'Delta frames accepted in full-frame RGB mode'
Write-Output "PASS $checks benchmark and adaptive summary contracts; no desktop or input exercised; fixtures=$OutputDirectory"
