param([int]$Frames = 120, [string]$OutputDirectory = 'benchmarks/latest-renderers', [string]$PackageRoot = '', [string]$ArtifactsDirectory = '',
      [ValidateSet('deflate','software','hardware-cpu','gpu','desktop-gpu-udp','desktop-gpu-auto-recovery','cpu-idle-long')][string[]]$Modes = @('deflate','software','hardware-cpu','gpu'),
      [string]$ViewerPath, [string]$HostPath, [string]$SmokePath,
      [string]$CaptureHostAddress, [ValidateRange(1,65535)][int]$CaptureHostPort = 48200, [string]$CaptureHostUser)
$ErrorActionPreference = 'Stop'
Import-Module "$PSScriptRoot/RelaxDesk.Benchmark.psm1" -Force
if ($ArtifactsDirectory -and $PackageRoot) { throw 'Choose an artifacts directory or a package root' }
if (!$Modes.Count -or @($Modes | Select-Object -Unique).Count -ne $Modes.Count) { throw 'Choose distinct renderer modes' }
if ($Frames -lt 60 -or $Frames -gt 1800) { throw 'Frames must be 60..1800' }
$remoteModes = @('desktop-gpu-udp','desktop-gpu-auto-recovery')
$remoteCount = @($Modes | Where-Object { $_ -in $remoteModes }).Count
if ($remoteCount -and (!$CaptureHostAddress -or !$CaptureHostUser)) {
    throw 'Desktop GPU modes require CaptureHostAddress and CaptureHostUser for an already sharing Host.'
}
$root = Split-Path $PSScriptRoot -Parent
if ($PackageRoot) { $root = [IO.Path]::GetFullPath($PackageRoot) }
$output = [IO.Path]::GetFullPath((Join-Path $root $OutputDirectory))
if (Test-Path -LiteralPath $output) { throw 'Choose a new output directory; prior evidence is retained' }
$hostDll = Join-Path $root 'src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.dll'
$viewerDll = Join-Path $root 'src/RelaxDesk.Viewer/bin/Release/net11.0-windows/RelaxDesk.Viewer.dll'
$smokeDll = Join-Path $root 'src/RelaxDesk.Smoke/bin/Release/net11.0-windows/RelaxDesk.Smoke.dll'
if ($ArtifactsDirectory) {
    $artifacts = [IO.Path]::GetFullPath((Join-Path $root $ArtifactsDirectory))
    $hostDll = Join-Path $artifacts 'bin/RelaxDesk.Host/release/RelaxDesk.Host.dll'
    $viewerDll = Join-Path $artifacts 'bin/RelaxDesk.Viewer/release/RelaxDesk.Viewer.dll'
    $smokeDll = Join-Path $artifacts 'bin/RelaxDesk.Smoke/release/RelaxDesk.Smoke.dll'
}
if ($PackageRoot) {
    $hostDll = Join-Path $root 'Host/RelaxDesk.Host.exe'; $viewerDll = Join-Path $root 'Viewer/RelaxDesk.Viewer.exe'
    $smokeDll = Join-Path $root 'Tools/Smoke/RelaxDesk.Smoke.exe'
}
if ($ViewerPath) { $viewerDll = (Resolve-Path -LiteralPath $ViewerPath).Path }
if ($HostPath) { $hostDll = (Resolve-Path -LiteralPath $HostPath).Path }
if ($SmokePath) { $smokeDll = (Resolve-Path -LiteralPath $SmokePath).Path }
$desktop = [IO.Path]::GetFileNameWithoutExtension($viewerDll) -eq 'RelaxDesk.Viewer.Desktop'
if ($desktop -and @($Modes | Where-Object { $_ -ne 'gpu' }).Count) { throw 'Avalonia supports only synthetic GPU samples at present' }
$applications = @($viewerDll)
if ($remoteCount -lt $Modes.Count) { $applications += @($smokeDll,$hostDll) }
foreach ($application in $applications) { if (!(Test-Path -LiteralPath $application -PathType Leaf)) { throw "Missing benchmark application: $application" } }
[IO.Directory]::CreateDirectory($output) | Out-Null
$source = if (!$remoteCount) {'synthetic-loopback'} elseif ($remoteCount -eq $Modes.Count) {'remote-host'} else {'mixed'}
Write-BenchmarkManifest -Output $output -Frames $Frames -Modes $Modes -Applications $applications -Source $source
foreach ($mode in $Modes) {
    $directory = Join-Path $output $mode
    [IO.Directory]::CreateDirectory($directory) | Out-Null
    $remote = $mode -in $remoteModes
    $timedSample = $remote -or $mode -eq 'cpu-idle-long'
    $arguments = if ($remote) {
        $transport = if ($mode -eq 'desktop-gpu-udp') {'udp'} else {'auto-recovery'}
        @($viewerDll,'--remote-gpu-probe',$CaptureHostAddress,"$CaptureHostPort",$CaptureHostUser,$transport)
    }
    elseif ($timedSample) { @($smokeDll,$hostDll,'--wpf',$viewerDll,$mode) }
        else { @($smokeDll,$hostDll,'--wpf-budget',$viewerDll,$mode,"$Frames") }
    $executable = 'dotnet'
    if ($arguments[0] -like '*.exe') { $executable = $arguments[0]; $arguments = $arguments[1..($arguments.Count-1)] }
    $quoted = @($arguments | ForEach-Object { ConvertTo-BenchmarkArgument $_ })
    $driver = Start-Process $executable -ArgumentList $quoted -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $directory 'video.txt') -RedirectStandardError (Join-Path $directory 'errors.txt')
    $completed = $false
    try {
        $null = $driver.Handle
        $children = if ($remote) {
            @([pscustomobject]@{Role='viewer';ProcessId=$driver.Id;StartedUtcTicks=$driver.StartTime.ToUniversalTime().Ticks})
        } else {
            @(Get-BenchmarkProcesses -Driver $driver -Log (Join-Path $directory 'video.txt') -Roles @('host','viewer'))
        }
        $children = @($children)
        ConvertTo-Json -InputObject $children -Depth 4 | Set-Content -LiteralPath (Join-Path $directory 'processes.json') -Encoding utf8
        $starts = @{}; foreach ($entry in $children) { $starts[[int]$entry.ProcessId] = [long]$entry.StartedUtcTicks }
        $sampleSeconds = if ($remote) { 105 } else { [Math]::Max(30, $Frames / 10 + 15) }
        & "$PSScriptRoot/measure-resources.ps1" -ProcessIds @($children.ProcessId) -ExpectedProcessStarts $starts -Seconds $sampleSeconds -StopWhenProcessId $driver.Id -OutputPath (Join-Path $directory 'resources.json')
        if (!$driver.WaitForExit(5000)) { throw 'Benchmark did not exit within its bounded sample window' }
        if ($null -eq $driver.ExitCode -or $driver.ExitCode -ne 0) { throw "Renderer benchmark failed or exit code unavailable: $mode; inspect $directory" }
        if ($remote -and !(Select-String -LiteralPath (Join-Path $directory 'video.txt') -Pattern '^PASS WPF ' -Quiet)) {
            throw "Renderer benchmark lacks GPU presentation evidence: $mode; inspect $directory"
        }
        if ($desktop) {
            $data = @(Get-Content (Join-Path $directory 'video.txt') | Where-Object { $_.StartsWith('viewer_result ') })
            if ($data.Count -ne 1) { throw 'Missing or duplicate viewer result' }
            $result = $data[0].Substring(14) | ConvertFrom-Json
            $viewerProcess = $children | Where-Object Role -eq 'viewer'
            if ($result.client -ne 'avalonia' -or $result.pid -ne $viewerProcess.ProcessId -or $result.scenario -ne $mode -or
                $result.renderer -ne 'd3d11' -or $result.received -ne $Frames -or $result.submitted -lt $Frames * .9 -or $result.submitted -gt $Frames) {
                throw 'Invalid Avalonia presentation evidence'
            }
        }
        $completed = $true
        if ($timedSample) { Write-Output "PASS renderer benchmark mode=$mode timed_sample=true" }
        else { Write-Output "PASS renderer benchmark mode=$mode received_media_budget=$Frames" }
    }
    finally {
        [pscustomobject]@{Status=$(if($completed){'PASS'}else{'FAIL'});ExitCode=$(if($driver.HasExited){$driver.ExitCode}else{$null});Source=$(if($remote){'remote-host'}else{'synthetic-loopback'})} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $directory 'result.json') -Encoding utf8
        if (!$driver.HasExited) { & taskkill.exe /PID $driver.Id /T /F | Out-Null }; $driver.Dispose()
    }
}
