#Requires -Version 7.2
param([switch]$Full)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Build.Windows.ps1"
$root = Split-Path $PSScriptRoot -Parent
$desktop = "$root/build/desktop"
$hostExe = [IO.Path]::GetFullPath("$desktop/HostUi/../Host/RelaxDesk.Host.exe")
$shell = "$desktop/HostUi/RelaxDesk.HostShell.exe"
$viewer = "$desktop/Viewer/RelaxDesk.Viewer.exe"
$fixtures = "$root/build/artifacts/desktop-tests"

function Test-DesktopProgram([string]$Path, [string[]]$Options, [string]$Expected) {
    $result = Invoke-RelaxDeskProcess $Path $Options 100
    Write-Host $result.Output.Trim()
    if ($result.ExitCode -or !$result.Output.Contains($Expected)) {
        throw "Desktop verification failed: $Path $($Options[0]) ($($result.ExitCode))"
    }
}

foreach ($role in 'Host','Viewer') {
    $launcher = "$desktop/Start-RelaxDesk-$role.cmd"
    if ((Get-FileHash $launcher).Hash -ne (Get-FileHash "$root/packaging/Start-$role.cmd").Hash) { throw "Invalid $role launcher." }
    foreach ($asset in 'juice.dll','opus.dll','ffmpeg-shared/avcodec-63.dll','ffmpeg-shared/avutil-61.dll','ffmpeg-shared/swresample-7.dll','ffmpeg-shared/swscale-10.dll') {
        if ((Test-Path -LiteralPath "$desktop/$role/$asset" -PathType Leaf) -ne $Full.IsPresent) { throw "Unexpected media layout: $role/$asset" }
    }
}
if ($Full) {
    foreach ($asset in 'HostUi/juice.dll','ThirdParty/Opus/OPUS-COPYING.txt','ThirdParty/FFmpeg/LICENSE','ThirdParty/libjuice-1.7.6/LICENSE') {
        if (!(Test-Path -LiteralPath "$desktop/$asset" -PathType Leaf)) { throw "Missing $asset" }
    }
    foreach ($exe in $hostExe,$viewer) {
        Test-DesktopProgram $exe @('--ice-runtime-check') 'PASS libjuice loopback gathering'
    }
}
# Existing WPF fixtures only connect over loopback, using a synthetic desktop and isolated test trust.
Test-DesktopProgram $shell @('--password-login-contracts', $hostExe, $fixtures) 'PASS password TLS'
Test-DesktopProgram $viewer @('--statistics-contracts', $hostExe, $fixtures) 'PASS actual WPF statistics/Host/TLS'
