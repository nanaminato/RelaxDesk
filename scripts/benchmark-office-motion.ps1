param(
    [Parameter(Mandatory)][string]$ViewerApplication,
    [Parameter(Mandatory)][string]$HostAddress,
    [ValidateRange(1,65535)][int]$HostPort = 48200,
    [Parameter(Mandatory)][string]$HostUser,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet(30,60)][int]$FrameRate = 60,
    [ValidateRange(1,10)][int]$Repeats = 2,
    [ValidateSet('h264-hardware','h264-software','h264-444','rgb-full','rgb')][string[]]$Modes = @('h264-hardware','h264-software','h264-444','rgb-full','rgb'),
    [switch]$MeasureViewerResources
)
$ErrorActionPreference = 'Stop'
Import-Module "$PSScriptRoot/RelaxDesk.Benchmark.psm1" -Force
if (![System.Net.IPAddress]::TryParse($HostAddress, [ref]$null)) { throw 'Supply a literal Host IP address' }
if (!$Modes.Count -or @($Modes | Select-Object -Unique).Count -ne $Modes.Count) { throw 'Select distinct bitmap modes' }
$viewer = (Get-Item -LiteralPath $ViewerApplication).FullName
$extension = [IO.Path]::GetExtension($viewer)
if ($extension -notin '.exe','.dll' -or !(Test-Path -LiteralPath $viewer -PathType Leaf)) {
    throw 'Supply the Viewer EXE or DLL'
}
$output = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $output -ErrorAction Stop | Out-Null
Write-BenchmarkManifest -Output $output -Frames 60 -Modes $Modes -Applications @($viewer) -Source remote-host

$results = [Collections.Generic.List[object]]::new()
$size = $null
try {
    for ($round = 1; $round -le $Repeats; $round++) {
        $order = @($Modes)
        if ($round % 2 -eq 0) { [Array]::Reverse($order) }
        foreach ($mode in $order) {
            $name = "$round-$mode"
            $stdout = Join-Path $output "$name.stdout.txt"
            $stderr = Join-Path $output "$name.stderr.txt"
            $start = [Diagnostics.ProcessStartInfo]::new()
            $start.FileName = $viewer
            if ($extension -eq '.dll') {
                $start.FileName = 'dotnet'
                $start.ArgumentList.Add($viewer)
            }
            $start.UseShellExecute = $false
            $start.CreateNoWindow = $true
            $start.RedirectStandardOutput = $true
            $start.RedirectStandardError = $true
            foreach ($argument in '--remote-bitmap-probe',$HostAddress,"$HostPort",$HostUser,$mode,'--office-motion','--steady-state','--fps',"$FrameRate") {
                $start.ArgumentList.Add($argument)
            }

            Write-Host "Sampling $name at $FrameRate FPS"
            $process = $null
            $sample = $null
            $failure = $null
            $resources = $null
            try {
                $deadline = [Diagnostics.Stopwatch]::StartNew()
                $process = [Diagnostics.Process]::Start($start)
                $video = $process.StandardOutput.ReadToEndAsync()
                $errors = $process.StandardError.ReadToEndAsync()
                $resourceError = $null
                if ($MeasureViewerResources) {
                    $resourceFile = "$name.resources.json"
                    $resourcePath = Join-Path $output $resourceFile
                    $resources = [ordered]@{file=$resourceFile; process_id=$process.Id; cpu_intervals=0; gpu_samples=0}
                    try {
                        $starts = @{}
                        $starts[$process.Id] = $process.StartTime.ToUniversalTime().Ticks
                        & "$PSScriptRoot/measure-resources.ps1" -ProcessIds $process.Id -ExpectedProcessStarts $starts `
                            -Seconds 126 -StopWhenProcessId $process.Id -OutputPath $resourcePath | Out-Host
                    } catch { $resourceError = $_.Exception.Message }
                }
                $remaining = [int][Math]::Max(0, 135000 - $deadline.ElapsedMilliseconds)
                $finished = $process.WaitForExit($remaining)
                if (!$finished) { $process.Kill($true); $process.WaitForExit() }
                $log = $video.GetAwaiter().GetResult()
                [IO.File]::WriteAllText($stdout, $log)
                [IO.File]::WriteAllText($stderr, $errors.GetAwaiter().GetResult())
                if (!$finished) { throw 'Viewer did not exit within 135 seconds' }
                if ($process.ExitCode -ne 0) { throw "Viewer exited with code $($process.ExitCode)" }
                $sample = Read-OfficeMotionSample -Log $log -Mode $mode -FrameRate $FrameRate
                if (!$size) { $size = $sample.size }
                if ($sample.size -ne $size) { throw "Bitmap size changed from $size to $($sample.size)" }
                if ($MeasureViewerResources) {
                    if ($resourceError) { throw "Viewer resource collection failed: $resourceError" }
                    $startUtc = [DateTimeOffset]$sample.sample_start_utc
                    $endUtc = [DateTimeOffset]$sample.sample_end_utc
                    foreach ($entry in (Get-Content -LiteralPath $resourcePath -Raw | ConvertFrom-Json)) {
                        $observed = [DateTimeOffset]$entry.Utc
                        if ($observed -lt $startUtc -or $observed -gt $endUtc) { continue }
                        if ($entry.CpuIntervalStartUtc -and [DateTimeOffset]$entry.CpuIntervalStartUtc -ge $startUtc) {
                            $resources.cpu_intervals++
                        }
                        if ($entry.GpuEngines.Count) { $resources.gpu_samples++ }
                    }
                    if (!$resources.cpu_intervals) { throw 'No Viewer CPU intervals fell inside the bitmap sample window' }
                }
            } catch {
                $failure = $_.Exception.Message
            } finally {
                if ($process) {
                    if (!$process.HasExited) { $process.Kill($true) }
                    $process.Dispose()
                }
            }
            $status = if ($failure) { 'FAIL' } else { 'PASS' }
            $results.Add([pscustomobject]@{
                round=$round; mode=$mode; status=$status; error=$failure; sample=$sample
                viewer_resources=$resources
                stdout=[IO.Path]::GetFileName($stdout); stderr=[IO.Path]::GetFileName($stderr)
            })
            if ($failure) { Write-Warning "$name failed. $failure. See $stdout and $stderr" }
        }
    }
} finally {
    $passed = @($results | Where-Object status -eq 'PASS')
    $complete = $passed.Count -eq $Repeats * $Modes.Count
    [pscustomobject]@{
        status=$(if ($complete) { 'PASS' } else { 'INCOMPLETE' }); requested_fps=$FrameRate
        size=$size; requested_runs=$Repeats * $Modes.Count; passed_runs=$passed.Count; runs=$results.ToArray()
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'summary.json') -Encoding utf8
}
if (!$complete) { exit 1 }
Write-Output "PASS $($passed.Count) office-motion samples. Summary at $output/summary.json"
