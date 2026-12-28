param([Parameter(Mandatory)][int]$Transport, [Parameter(Mandatory)][string]$Apk, [string]$Native)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$package = 'com.relaxdesk.test.relayheaders'
if ((adb -t $Transport shell getprop ro.kernel.qemu).Trim() -ne '1') { throw 'Expected an emulator.' }
if (adb -t $Transport shell pm path $package) { throw 'Test package already installed.' }
if ((Split-Path $Apk -Leaf) -ne "$package-Signed.apk") { throw 'Expected the isolated test APK.' }
$tfm = if ($Native) { 'net11.0-windows' } else { 'net11.0' }
dotnet build "$root/src/RelaxDesk.Tests" -c Release "-p:RelaxDeskIceTests=$([bool]$Native)" -v:q
if ($LASTEXITCODE) { throw 'Test build failed' }
adb -t $Transport install --no-incremental $Apk
if ($LASTEXITCODE) { throw 'Install failed.' }
try {
    $start = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $start.CreateNoWindow = $true
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.ArgumentList.Add("$root/src/RelaxDesk.Tests/bin/Release/$tfm/RelaxDesk.Tests.dll")
    $start.ArgumentList.Add('--relay-header-fixture')
    if ($Native) { $start.ArgumentList.Add((Resolve-Path $Native).Path) }
    $fixture = [Diagnostics.Process]::Start($start)
    try {
        $pin = $fixture.StandardOutput.ReadLine()
        if ($pin -cnotmatch '^[A-F0-9]{64}$') { throw 'Missing fixture certificate.' }
        $since = (adb -t $Transport shell date +%s).Trim() + '.000'
        adb -t $Transport shell am start -W -n "$package/.Probe" --es pin $pin | Out-Null
        for ($n = 0; $n -lt 25; $n++) {
            Start-Sleep -Milliseconds 1000
            $lines = adb -t $Transport logcat -d -T $since -s RelaxDeskHeaders
            if ($lines -match 'FAIL|PASS patched') { break }
        }
        $lines
        if (($Native -and !($lines -match 'PASS mobile QUIC')) -or !($lines -match 'PASS WSS') -or !($lines -match 'PASS patched') -or
            !$fixture.WaitForExit(5000) -or $fixture.ExitCode) { throw 'Android header test failed.' }
    } finally {
        if (!$fixture.HasExited) { $fixture.Kill() }
        $fixture.Dispose()
    }
} finally { adb -t $Transport uninstall $package }
