# Builds a standalone diagnostic bundle for the RDP loopback validation.
#
# It reuses the runtime files of an already packaged self-contained Host role
# bundle (so the target server needs neither .NET nor the RelaxDesk installer)
# and replaces only the RelaxDesk assemblies with the current build. The result
# is NOT a release installer and is not registered as a Windows service; the
# probe runs as one scheduled task and touches only the selected session.
param(
    [string]$BaseBundle = '',
    [string]$OutputDirectory = '',
    [string]$NativeDll = 'build/native-roles/Release/RelaxDesk.Native.dll'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Push-Location $root
try {
    $revision = & git rev-parse HEAD
    if ($LASTEXITCODE) { throw 'Source revision unavailable' }
    if (@(& git status --porcelain).Count) { throw 'Probe bundle requires committed, clean source' }

    if (-not $BaseBundle) {
        $candidate = Get-ChildItem build -Directory -Filter '*-roles' |
            Sort-Object LastWriteTime -Descending |
            ForEach-Object { Join-Path $_.FullName 'RelaxDesk-Host-win-x64' } |
            Where-Object { (Test-Path -LiteralPath (Join-Path $_ 'Host\RelaxDesk.Host.exe')) -and (Test-Path -LiteralPath (Join-Path $_ 'Service\RelaxDesk.Service.exe')) } |
            Select-Object -First 1
        if (-not $candidate) { throw 'No packaged Host role bundle found. Run scripts/package-roles.ps1 first or pass -BaseBundle.' }
        $BaseBundle = $candidate
    }
    $base = (Resolve-Path -LiteralPath $BaseBundle).Path
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    if (-not $OutputDirectory) { $OutputDirectory = "build/rdp-probe-$stamp" }
    $output = [IO.Path]::GetFullPath((Join-Path $root $OutputDirectory))
    if (-not $output.StartsWith((Join-Path $root 'build') + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Probe output must be a fresh directory inside repository/build'
    }
    if (Test-Path -LiteralPath $output) { throw 'Output exists; probe bundles are never overwritten' }

    Copy-Item -LiteralPath $base -Destination $output -Recurse
    foreach ($stale in @('package.json', 'SHA256SUMS.json')) {
        $path = Join-Path $output $stale
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
    }

    $hostBuild = 'src/RelaxDesk.Host/bin/Release/net11.0-windows'
    $serviceBuild = 'src/RelaxDesk.Service/bin/Release/net11.0-windows'
    foreach ($file in @('RelaxDesk.Host.exe', 'RelaxDesk.Host.dll',
            'RelaxDesk.Core.dll', 'RelaxDesk.Session.dll', 'RelaxDesk.Windows.dll')) {
        Copy-Item -LiteralPath (Join-Path $hostBuild $file) -Destination (Join-Path $output 'Host') -Force
    }
    foreach ($file in @('RelaxDesk.Service.exe', 'RelaxDesk.Service.dll', 'RelaxDesk.Core.dll', 'RelaxDesk.Session.dll')) {
        Copy-Item -LiteralPath (Join-Path $serviceBuild $file) -Destination (Join-Path $output 'Service') -Force
    }
    if (-not $NativeDll) { $NativeDll = 'build/native-roles/Release/RelaxDesk.Native.dll' }
    if (-not (Test-Path -LiteralPath $NativeDll)) { throw 'RelaxDesk.Native.dll not found; build it with scripts/build-native.ps1 or pass -NativeDll' }
    Copy-Item -LiteralPath $NativeDll -Destination (Join-Path $output 'Host/RelaxDesk.Native.dll') -Force

    Copy-Item -LiteralPath 'scripts/rdp-session-acceptance.ps1' -Destination (Join-Path $output 'rdp-session-acceptance.ps1') -Force

    $readme = @"
# RelaxDesk RDP loopback probe bundle ($revision)

Diagnostic only. Not an installer; nothing is registered as a service.

Copy this folder to the target Windows Server (for example C:\RelaxDeskProbe),
then from an elevated PowerShell:

    cd C:\RelaxDeskProbe
    .\rdp-session-acceptance.ps1 -Mode sessions
    .\rdp-session-acceptance.ps1 -Mode dry   -SessionId <Administrator session>
    .\rdp-session-acceptance.ps1 -Mode attach -SessionId <Administrator session> -KeepAlive

The script resolves Service\RelaxDesk.Service.exe and Host\RelaxDesk.Host.exe
relative to itself and runs the probe as LocalSystem through a temporary
scheduled task. The target session only changes from Disconnected to Active;
the physical console owner and every other session must stay unchanged
(the probe fails if they do not).

Finish with:

    .\rdp-session-acceptance.ps1 -Mode stop

Transcripts and capability reports are written to %ProgramData%\RelaxDesk\rdp.
Send back probe-*.log and capabilities-*.json.
"@
    Set-Content -LiteralPath (Join-Path $output 'DEPLOY.txt') -Value $readme -Encoding UTF8

    Write-Host "Probe bundle: $output"
    Write-Host "  Host:    $((Get-Item (Join-Path $output 'Host\RelaxDesk.Host.exe')).Length) bytes"
    Write-Host "  Service: $((Get-Item (Join-Path $output 'Service\RelaxDesk.Service.exe')).Length) bytes"
    Write-Host "  Native:  $((Get-Item (Join-Path $output 'Host\RelaxDesk.Native.dll')).Length) bytes"
    Write-Host 'Local smoke (session enumeration, no session change):'
    & (Join-Path $output 'Service\RelaxDesk.Service.exe') --dump-sessions
    if ($LASTEXITCODE) { throw 'Probe service executable did not run from the bundle' }
}
finally { Pop-Location }

