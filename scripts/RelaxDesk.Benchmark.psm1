Set-StrictMode -Version Latest

function ConvertTo-BenchmarkArgument([string]$Value) {
    return '"' + [regex]::Replace([regex]::Replace($Value, '(\\*)"', '$1$1\"'), '(\\+)$', '$1$1') + '"'
}

function Get-BenchmarkProcesses {
    param([Parameter(Mandatory)]$Driver, [Parameter(Mandatory)][string]$Log,
          [Parameter(Mandatory)][string[]]$Roles)
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while ($watch.Elapsed.TotalSeconds -lt 5) {
        $records = @{}
        if (Test-Path -LiteralPath $Log) {
            $lines = ([string](Get-Content -LiteralPath $Log -Raw)) -split "`n"
            # A file writer can be between JSON bytes and its newline. Only
            # complete records are evidence; wait for the next poll otherwise.
            for ($lineIndex = 0; $lineIndex -lt $lines.Length - 1; $lineIndex++) {
                $line = $lines[$lineIndex].TrimEnd("`r")
                if (!$line.StartsWith('benchmark_process ')) { continue }
                $entry = $line.Substring(18) | ConvertFrom-Json
                if ($Roles -notcontains $entry.Role -or $entry.ProcessId -le 0 -or $entry.StartedUtcTicks -le 0 -or $records.ContainsKey($entry.Role)) { throw 'Invalid/duplicate benchmark process identity' }
                $records[$entry.Role] = $entry
            }
        }
        if ($records.Count -eq $Roles.Count) {
            foreach ($role in $Roles) {
                $entry = $records[$role]
                $owned = Get-Process -Id $entry.ProcessId -ErrorAction SilentlyContinue
                if (!$owned) { throw 'Benchmark child already exited' }
                try {
                    if ($owned.StartTime.ToUniversalTime().Ticks -ne $entry.StartedUtcTicks) { throw 'Benchmark process identity changed' }
                } finally { $owned.Dispose() }
            }
            return @($Roles | ForEach-Object { $records[$_] })
        }
        if ($Driver.HasExited) { throw 'Benchmark driver exited before reporting live child identities; inspect errors.txt' }
        Start-Sleep -Milliseconds 50
    }
    throw 'Benchmark child identity deadline exceeded; inspect errors.txt'
}

function Write-BenchmarkManifest {
    param([string]$Output, [int]$Frames, [string[]]$Modes, [string[]]$Applications,
          [ValidateSet('synthetic-loopback','remote-host','mixed','synthetic-replay')][string]$Source = 'synthetic-loopback')
    $graphics = @(); $graphicsError = $null
    try { $graphics = @(Get-CimInstance Win32_VideoController -OperationTimeoutSec 2 | Select-Object Name,DriverVersion,CurrentHorizontalResolution,CurrentVerticalResolution,CurrentRefreshRate) }
    catch { $graphicsError = $_.Exception.Message }
    $revision = $null
    try { $revision = (& git -C $PSScriptRoot rev-parse HEAD 2>$null).Trim() } catch { }
    $powerScheme = $null
    try { $powerScheme = (& "$env:SystemRoot/System32/powercfg.exe" /GetActiveScheme 2>$null | Out-String).Trim() } catch { }
    $edition = $null
    try { $edition = (Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -ErrorAction Stop).EditionID } catch { }
    $binaries = @($Applications)
    foreach ($application in $Applications) {
        $binaries += @(Get-ChildItem -LiteralPath (Split-Path $application) -Filter 'RelaxDesk.*.dll' -File | Select-Object -ExpandProperty FullName)
    }
    $binaries = @($binaries | Select-Object -Unique)
    $manifest = [ordered]@{
        SchemaVersion = 1; CollectedUtc = [DateTime]::UtcNow.ToString('O'); Revision = $revision
        Source = $Source; PhysicalAcceptance = 'NOT_TESTED'
        Frames = $Frames; Modes = $Modes; OsVersion = [Environment]::OSVersion.VersionString; WindowsEdition = $edition
        PowerScheme = $powerScheme; LogicalProcessors = [Environment]::ProcessorCount
        Graphics = $graphics; GraphicsQueryError = $graphicsError
        Applications = @(Get-FileHash -LiteralPath $binaries -Algorithm SHA256 | Select-Object Path,Hash)
        CpuUnits = 'percent of all logical processors'; GpuUnits = 'separate driver engine labels; no aggregate'
    }
    ConvertTo-Json -InputObject $manifest -Depth 6 | Set-Content -LiteralPath (Join-Path $Output 'run.json') -Encoding utf8
}

function Read-OfficeMotionSample {
    param([string]$Log, [string]$Mode, [int]$FrameRate)

    function Read-Line([string]$Pattern, [string]$Label) {
        $lines = [regex]::Matches($Log, "(?m)^$Pattern\r?$")
        if ($lines.Count -ne 1) { throw "Expected one $Label record, found $($lines.Count)" }
        return $lines[0].Groups
    }

    $null = Read-Line 'PASS WPF .* native_live_resources=0' 'WPF completion'
    $rate = Read-Line 'bitmap_probe_rate requested_fps=(\d+) negotiated_fps=(\d+) target_bitrate=(\d+)' 'frame rate'
    if ([int]$rate[1].Value -ne $FrameRate -or [int]$rate[2].Value -ne $FrameRate) {
        throw "Requested $FrameRate FPS, negotiated $($rate[2].Value) FPS"
    }
    $window = Read-Line 'bitmap_probe_window warmup_frames=(\d+) warmup_s=(\d+\.\d{3}) sample_s=(\d+\.\d{3}) sample_start_utc=(\S+) sample_end_utc=(\S+)' 'steady-state window'
    $motion = Read-Line 'bitmap_remote_motion marker_first=([1-9]\d*) marker_last=([1-9]\d*) matched=(\d+) unobserved_markers=(\d+) repeated_submissions=(\d+) pre_marker_submissions=(\d+)' 'remote motion'
    $sample = Read-Line 'bitmap_probe codec=(\S+) transport=TCP/TLS size=([1-9]\d*x[1-9]\d*) frames=(\d+) fps=(\d+\.\d{2}) hardware_encode_frames=(\d+) hardware_decode_frames=(\d+) display_generation=\d+ video_generation=\d+ submitted_application_bytes=([1-9]\d*)' 'bitmap sample'
    $frames = [int]$sample[3].Value
    $warmupFrames = [int]$window[1].Value
    $seconds = [double]$window[3].Value
    $culture = [Globalization.CultureInfo]::InvariantCulture
    $startUtc = [DateTimeOffset]::ParseExact($window[4].Value, 'O', $culture)
    $endUtc = [DateTimeOffset]::ParseExact($window[5].Value, 'O', $culture)
    if ($warmupFrames -lt 5 -or [double]$window[2].Value -lt 3 -or $seconds -lt 30 -or
        $frames -lt 60 -or [int]$motion[3].Value -ne $warmupFrames + $frames -or
        $startUtc.Offset -ne [TimeSpan]::Zero -or $endUtc.Offset -ne [TimeSpan]::Zero -or
        [Math]::Abs(($endUtc - $startUtc).TotalSeconds - $seconds) -gt 0.001) {
        throw 'Incomplete steady-state window or mismatched motion marker count'
    }
    $codec = switch ($Mode) {
        'h264-444' { 'H264444' }
        { $_ -in 'rgb','rgb-full' } { 'DeflateBgra' }
        default { 'H264' }
    }
    $hardwareFrames = [int]$sample[5].Value
    if ($sample[1].Value -cne $codec -or ($Mode -eq 'h264-hardware' -and $hardwareFrames -ne $frames) -or
        ($Mode -ne 'h264-hardware' -and $hardwareFrames -ne 0)) {
        throw "Unexpected codec or encoder path for $Mode"
    }

    $stages = [ordered]@{}
    foreach ($stage in 'host_capture','host_encode','decode','bitmap_submit','decode_to_submit','receive_to_submit','submit_interval') {
        $timing = Read-Line "bitmap_probe_stage stage=$stage samples=(\d+) p50_ms=(\d+\.\d{2}) p95_ms=(\d+\.\d{2})" $stage
        if ([int]$timing[1].Value -ne $frames) { throw "$stage sample count differs from the submitted frame count" }
        $stages[$stage] = [ordered]@{p50_ms=[double]$timing[2].Value; p95_ms=[double]$timing[3].Value}
    }
    $sixThreads = $null
    if ($codec -eq 'H264444') {
        $chroma = Read-Line 'bitmap_probe_444 six_threads=(True|False)' '4:4:4 thread negotiation'
        $sixThreads = $chroma[1].Value -ceq 'True'
    }
    $rgb = $null
    if ($codec -eq 'DeflateBgra') {
        $mix = Read-Line 'bitmap_probe_rgb full=(\d+) tiles=(\d+) delta=(\d+)' 'RGB frame mix'
        $rgb = [ordered]@{full=[int]$mix[1].Value; tiles=[int]$mix[2].Value; delta=[int]$mix[3].Value}
        if ($rgb.full + $rgb.tiles + $rgb.delta -ne $frames -or ($Mode -eq 'rgb-full' -and $rgb.full -ne $frames)) {
            throw 'RGB frame mix differs from the requested path or submitted frame count'
        }
    }
    $bytes = [long]$sample[7].Value
    return [pscustomobject]@{
        codec=$codec; size=$sample[2].Value; negotiated_fps=$FrameRate; target_bitrate=[int]$rate[3].Value
        warmup_frames=$warmupFrames; warmup_s=[double]$window[2].Value; sample_s=$seconds
        sample_start_utc=$window[4].Value; sample_end_utc=$window[5].Value
        frames=$frames; fps=[double]$sample[4].Value; application_bytes=$bytes; application_mbps=[Math]::Round($bytes * 8 / $seconds / 1e6, 3)
        hardware_encode_frames=$hardwareFrames; hardware_decode_frames=[int]$sample[6].Value
        unobserved_markers=[int]$motion[4].Value; repeated_submissions=[int]$motion[5].Value
        pre_marker_submissions=[int]$motion[6].Value; six_threads=$sixThreads; rgb=$rgb; stages=$stages
    }
}

Export-ModuleMember -Function ConvertTo-BenchmarkArgument,Get-BenchmarkProcesses,Write-BenchmarkManifest,Read-OfficeMotionSample
