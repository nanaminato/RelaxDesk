param([Parameter(Mandatory)][int]$Transport, [Parameter(Mandatory)][string]$Apk, [string]$Native, [switch]$Usb, [switch]$DirectIPv6, [switch]$AttachmentLoss,
    [ValidateRange(1,30)][int]$Rounds = 1)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$package = 'com.relaxdesk.test.relayheaders'
if ($Rounds -gt 1 -and !$DirectIPv6) { throw 'Repeated trials require -DirectIPv6.' }
if ($DirectIPv6 -and !$Usb) { throw 'Direct IPv6 test requires the USB control fixture.' }
if ($AttachmentLoss -and !$Native) { throw 'Attachment loss requires a native Windows fixture.' }
if ($Usb -and !$Native) { throw 'USB test requires a native Windows fixture.' }
if (!$Usb -and (adb -t $Transport shell getprop ro.kernel.qemu).Trim() -ne '1') { throw 'Expected an emulator.' }
$installed = adb -t $Transport shell pm list packages --user current $package
if ($LASTEXITCODE -or $installed -contains "package:$package") { throw 'Device unavailable or test package already installed.' }
if ((Split-Path $Apk -Leaf) -ne "$package-Signed.apk") { throw 'Expected the isolated test APK.' }
if ($Usb) {
    $sdk = Split-Path (Split-Path (Get-Command adb).Source -Parent) -Parent
    $aapt = Get-ChildItem -LiteralPath "$sdk/build-tools" -Recurse -Filter aapt2.exe |
        Sort-Object FullName -Descending | Select-Object -First 1
    if (!$aapt) { throw 'Cannot verify the test APK without Android SDK build-tools.' }
    $manifest = & $aapt.FullName dump badging $Apk
    if ($LASTEXITCODE -or !($manifest -cmatch "^package: name='$([regex]::Escape($package))'")) {
        throw 'Unexpected application ID. Refusing to install.'
    }
}
if ($DirectIPv6) {
    $ice = if ($env:RELAXDESK_ICE_LIBRARY) { $env:RELAXDESK_ICE_LIBRARY } else { "$root/build/ice-libjuice-windows/juice.dll" }
    $ice = (Resolve-Path -LiteralPath $ice).Path
}
$tfm = if ($Native) { 'net11.0-windows' } else { 'net11.0' }
dotnet build "$root/src/RelaxDesk.Tests" -c Release "-p:RelaxDeskIceTests=$([bool]$Native)" -v:q
if ($LASTEXITCODE) { throw 'Test build failed' }
adb -t $Transport install --user current --no-incremental --no-streaming $Apk
if ($LASTEXITCODE) { throw 'Install failed.' }
$mapped = $false
try {
    if ($Usb) {
        adb -t $Transport reverse --no-rebind tcp:49381 tcp:49381
        if ($LASTEXITCODE) { throw 'Could not reserve the USB test port.' }
        $mapped = $true
    }
    $start = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $start.CreateNoWindow = $true
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    if ($DirectIPv6) { $start.Environment['RELAXDESK_ICE_LIBRARY'] = $ice }
    $start.ArgumentList.Add("$root/src/RelaxDesk.Tests/bin/Release/$tfm/RelaxDesk.Tests.dll")
    $fixtureMode = if ($DirectIPv6) { '--relay-ipv6-fixture' } else { '--relay-header-fixture' }
    $start.ArgumentList.Add($fixtureMode)
    if ($Native) { $start.ArgumentList.Add((Resolve-Path $Native).Path) }
    $fixture = [Diagnostics.Process]::Start($start)
    try {
        $pin = $fixture.StandardOutput.ReadLine()
        if ($pin -cnotmatch '^[A-F0-9]{64}$') { throw 'Missing fixture certificate.' }
        $since = (adb -t $Transport shell date +%s).Trim() + '.000'
        $extra = if ($Usb) { @('--ez','usb','true') } else { @() }
        if ($AttachmentLoss) { $extra += @('--ez','loss','true') }
        if ($DirectIPv6) { $extra += @('--ez','ipv6','true','--ei','rounds',$Rounds) }
        adb -t $Transport shell am start -W -n "$package/.Probe" --es pin $pin @extra | Out-Null
        if ($LASTEXITCODE) { throw 'Could not launch the test activity.' }
        for ($n = 0; $n -lt 35 + 3 * $Rounds; $n++) {
            Start-Sleep -Milliseconds 1000
            $lines = adb -t $Transport logcat -d -T $since -s RelaxDeskHeaders
            if ($lines -match 'FAIL|PASS patched') { break }
        }
        $lines
        if ($DirectIPv6) {
            $successes = @($lines | ForEach-Object {
                if ($_ -match 'direct_sample n=\d+ result=ok first_ms=(\d+) frames=16') { [int]$Matches[1] }
            } | Sort-Object)
            if ($successes.Count) {
                $p50 = $successes[[Math]::Ceiling($successes.Count * 0.50) - 1]
                $p95 = $successes[[Math]::Ceiling($successes.Count * 0.95) - 1]
                Write-Output "Direct IPv6 probe success=$($successes.Count)/$Rounds first_ms_p50=$p50 first_ms_p95=$p95"
            }
        }
        if (($DirectIPv6 -and $successes.Count -ne $Rounds) -or
            ($AttachmentLoss -and !($lines -match 'PASS media attachment budget=\d+ retries=2')) -or
            ($Native -and !($lines -match 'PASS Relay decoded=16')) -or
            ($Usb -and !($lines -match 'PASS four native ICE')) -or ($Native -and !($lines -match 'PASS mobile QUIC')) -or !($lines -match 'PASS WSS') -or !($lines -match 'PASS patched') -or
            !$fixture.WaitForExit(5000) -or $fixture.ExitCode) { throw 'Android header test failed.' }
    } finally {
        if (!$fixture.HasExited) { $fixture.Kill() }
        $fixture.Dispose()
    }
} finally {
    $mappingFailed = $false
    if ($mapped) {
        adb -t $Transport reverse --remove tcp:49381
        $mappingFailed = $LASTEXITCODE -ne 0
    }
    adb -t $Transport uninstall --user current $package
    if ($LASTEXITCODE) { throw 'Test package cleanup failed.' }
    if ($mappingFailed) { throw 'USB mapping cleanup failed.' }
}
