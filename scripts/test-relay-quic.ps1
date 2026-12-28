# Windows x64, .NET 11, MSVC and CMake. Uses only loopback and a synthetic desktop.
param([switch]$ReuseNative, [switch]$IncludeNat, [switch]$CompareMedia)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
function Invoke-RelayCheck([string[]]$Arguments) {
    & dotnet @Arguments
    if ($LASTEXITCODE) { throw "dotnet $($Arguments -join ' ') failed ($LASTEXITCODE)" }
}
$previousIce = $env:RELAXDESK_ICE_LIBRARY
Push-Location $root
try {
    if (!$ReuseNative) {
        & ./scripts/build-native.ps1 -BuildDirectory build/quic-relay-native
        & ./scripts/build-ice.ps1
    }
    $native = (Resolve-Path build/quic-relay-native/Release/RelaxDesk.Native.dll).Path
    $env:RELAXDESK_ICE_LIBRARY = (Resolve-Path build/ice-libjuice-windows/juice.dll).Path
    foreach ($project in 'Host','HostShell','Viewer','Smoke','Android.Tests','Tests') {
        $buildArgs = @('build', "src/RelaxDesk.$project", '-c', 'Release', '-v:q')
        if ($project -eq 'Tests') { $buildArgs += '-p:RelaxDeskIceTests=true' }
        Invoke-RelayCheck $buildArgs
    }
    Invoke-RelayCheck @('run','--project','src/RelaxDesk.Android.Tests','-c','Release','--no-build')
    $smoke = 'src/RelaxDesk.Smoke/bin/Release/net11.0-windows/RelaxDesk.Smoke.dll'
    Invoke-RelayCheck @($smoke, '--quic-relay-probe', $native)
    Invoke-RelayCheck @($smoke, '--quic-datagram-probe', $native)
    $staging = Join-Path $root "build/relay-run-$PID"
    foreach ($project in 'Host','Tests') {
        $target = Join-Path $staging $project
        New-Item -ItemType Directory -Force -Path $target | Out-Null
        Copy-Item "src/RelaxDesk.$project/bin/Release/net11.0-windows/*" $target -Recurse -Force
        Copy-Item -LiteralPath $native -Destination $target -Force
    }
    $tests = Join-Path $staging 'Tests/RelaxDesk.Tests.dll'
    $hostDll = Join-Path $staging 'Host/RelaxDesk.Host.dll'
    Invoke-RelayCheck @($hostDll, '--candidate-query-check')
    foreach ($test in 'relay-udp','relay-udp-load','loopback-relay','quic-media','host-listen','ice-candidates',
        'ice-native-family','unified-session','video-settings','control-fallback','quic-streams') {
        Invoke-RelayCheck @($tests, "--$test")
    }
    foreach ($test in 'relay-host-quic-auto','relay-host-quic','relay-host-quic-loss','relay-host-quic-timeout','relay-host-ice','relay-background-ice',
        'relay-background-ice-network-change','relay-background-ice-quic-failure','relay-host') {
        Invoke-RelayCheck @($tests, "--$test", $hostDll)
    }
    if ($IncludeNat) {
        foreach ($fault in 'host','viewer','both','blocked','idle') {
            Invoke-RelayCheck @($tests, "--relay-nat-$fault", $hostDll)
        }
    }
    if ($CompareMedia) {
        & ./scripts/compare-relay-media.ps1 -Tests $tests -HostDll $hostDll
    }
}
finally {
    $env:RELAXDESK_ICE_LIBRARY = $previousIce
    Pop-Location
}
