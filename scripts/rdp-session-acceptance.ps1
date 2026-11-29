# Phase-1 acceptance helper for independent Windows Server sessions.
#
# Runs the RelaxDesk RDP loopback probe as LocalSystem (the probe needs
# WTSQueryUserToken and desktop launch rights) and keeps the result transcript
# for review. It never signs in, logs off, or switches another user's session.
#
# Typical server sequence (all while codexdev keeps the active console):
#   .\rdp-session-acceptance.ps1 -Mode sessions
#   .\rdp-session-acceptance.ps1 -Mode dry -SessionId 4
#   .\rdp-session-acceptance.ps1 -Mode attach -SessionId 4 -KeepAlive
#   ... connect RelaxDesk Viewer, verify desktop, input, clipboard ...
#   .\rdp-session-acceptance.ps1 -Mode stop
param(
    [ValidateSet('sessions', 'dry', 'attach', 'direct', 'stop')][string]$Mode = 'sessions',
    [uint32]$SessionId = 0,
    [uint32]$ConsoleSessionId = 0,
    [string]$OwnerSid = '',
    [string]$ServiceExe = '',
    [string]$HostExe = '',
    [ValidateSet('offscreen', 'hidden')][string]$Placement = 'offscreen',
    [int]$Timeout = 45,
    [switch]$KeepAlive,
    [string]$TaskName = 'RelaxDesk-RdpLoopbackProbe'
)
$ErrorActionPreference = 'Stop'

function Test-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    return (New-Object Security.Principal.WindowsPrincipal($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Resolve-ServiceExe {
    if ($ServiceExe) {
        if (-not (Test-Path -LiteralPath $ServiceExe)) { throw "Service executable not found: $ServiceExe" }
        return (Resolve-Path -LiteralPath $ServiceExe).Path
    }
    $candidates = @(
        (Join-Path $PSScriptRoot 'RelaxDesk.Service.exe'),
        (Join-Path $PSScriptRoot 'Service\RelaxDesk.Service.exe'),
        (Join-Path (Get-Location) 'RelaxDesk.Service.exe'),
        (Join-Path $PSScriptRoot '..\src\RelaxDesk.Service\bin\Release\net11.0-windows\RelaxDesk.Service.exe')
    )
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate)) { return (Resolve-Path -LiteralPath $candidate).Path }
    }
    throw 'RelaxDesk.Service.exe not found. Pass -ServiceExe explicitly.'
}

function Resolve-HostExe($service) {
    if ($HostExe) {
        if (-not (Test-Path -LiteralPath $HostExe)) { throw "Host executable not found: $HostExe" }
        return (Resolve-Path -LiteralPath $HostExe).Path
    }
    $directory = Split-Path -Parent $service
    foreach ($candidate in @(
        (Join-Path $directory 'RelaxDesk.Host.exe'),
        (Join-Path $PSScriptRoot 'Host\RelaxDesk.Host.exe'),
        (Join-Path $PSScriptRoot 'RelaxDesk.Host.exe'),
        (Join-Path $PSScriptRoot '..\src\RelaxDesk.Host\bin\Release\net11.0-windows\RelaxDesk.Host.exe'))) {
        if (Test-Path -LiteralPath $candidate) { return (Resolve-Path -LiteralPath $candidate).Path }
    }
    throw 'RelaxDesk.Host.exe not found. Pass -HostExe explicitly.'
}

function Show-Transcript($path, [int]$waitSeconds) {
    $deadline = (Get-Date).AddSeconds($waitSeconds)
    while ((Get-Date) -lt $deadline) {
        if (Test-Path -LiteralPath $path) {
            $text = Get-Content -LiteralPath $path -Raw
            if ($text -and $text -match 'probe_result|probe_kept_alive') { break }
        }
        Start-Sleep -Milliseconds 500
    }
    if (Test-Path -LiteralPath $path) {
        Write-Host "----- transcript: $path -----"
        Get-Content -LiteralPath $path
        Write-Host '----- end transcript -----'
    } else {
        Write-Host "No transcript yet at $path (the task may still be starting)."
    }
}

function Start-SystemProbe($arguments, $transcript, [switch]$WaitForExit) {
    if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) {
        Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
    }
    $action = New-ScheduledTaskAction -Execute $script:service -Argument $arguments
    $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero)
    Register-ScheduledTask -TaskName $TaskName -Action $action -Principal $principal -Settings $settings -Force | Out-Null
    try {
        Start-ScheduledTask -TaskName $TaskName
        Start-Sleep -Seconds 2
        Write-Host "Probe started as LocalSystem. Transcript: $transcript"
        if ($WaitForExit) {
            $deadline = (Get-Date).AddSeconds($Timeout + 30)
            while ((Get-ScheduledTask -TaskName $TaskName).State -in 'Queued','Running') {
                if ((Get-Date) -ge $deadline) { throw "Probe did not exit. Inspect $transcript." }
                Start-Sleep -Milliseconds 500
            }
        }
    } finally {
        Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
    }
}

if (-not (Test-Administrator)) { throw 'Run from an elevated PowerShell window.' }

$service = Resolve-ServiceExe
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$directory = Join-Path $env:ProgramData 'RelaxDesk\rdp'
New-Item -ItemType Directory -Path $directory -Force | Out-Null

switch ($Mode) {
    'sessions' {
        & $service --dump-sessions
    }
    'dry' {
        if ($SessionId -eq 0) { throw '-SessionId is required for -Mode dry.' }
        $transcript = Join-Path $directory "probe-dry-$stamp.log"
        $arguments = "--rdp-loopback-probe --session $SessionId --dry-run --transcript `"$transcript`""
        Start-SystemProbe $arguments $transcript
        Show-Transcript $transcript 60
    }
    { $_ -in 'attach','direct' } {
        if ($SessionId -eq 0) { throw '-SessionId is required for -Mode attach or direct.' }
        $hostExe = Resolve-HostExe $service
        $transcript = Join-Path $directory "probe-$Mode-$stamp.log"
        $arguments = "--rdp-loopback-probe --session $SessionId --host-exe `"$hostExe`" --placement $Placement --timeout $Timeout --transcript `"$transcript`""
        if ($Mode -eq 'direct') {
            if ($ConsoleSessionId -eq 0 -or $OwnerSid -notmatch '^S-1-(\d+-)+\d+$' -or $KeepAlive) {
                throw '-Mode direct requires -ConsoleSessionId and -OwnerSid and does not support -KeepAlive.'
            }
            $existing = Get-CimInstance Win32_Process -Filter "SessionId=$SessionId" |
                Where-Object { $_.Name -in 'RelaxDesk.HostShell.exe','RelaxDesk.Host.exe','mstsc.exe' }
            if ($existing) { throw 'Exit local HostShell, Host and mstsc processes in the target session before the direct probe.' }
            $arguments += " --direct-reconnect-console $ConsoleSessionId --owner-sid $OwnerSid --skip-capabilities"
        }
        if ($KeepAlive) { $arguments = $arguments + ' --keep-alive' }
        Start-SystemProbe $arguments $transcript -WaitForExit:($Mode -eq 'direct')
        if ($KeepAlive) {
            Write-Host 'The target session stays attached while the probe runs. Connect the RelaxDesk Viewer now,'
            Write-Host 'then verify picture, input, clipboard and UAC. Finish with: .\rdp-session-acceptance.ps1 -Mode stop'
        }
        Show-Transcript $transcript ($Timeout + 120)
    }
    'stop' {
        $probes = Get-CimInstance Win32_Process -Filter "Name='RelaxDesk.Service.exe'" |
            Where-Object { $_.CommandLine -like '*--rdp-loopback-probe*' }
        if (-not $probes) { Write-Host 'No RDP loopback probe process is running.'; break }
        foreach ($probe in $probes) {
            Write-Host "Stopping probe pid=$($probe.ProcessId)"
            Stop-Process -Id $probe.ProcessId -Force
        }
    }
}
