#Requires -RunAsAdministrator
[CmdletBinding()]
param([switch]$DedicatedVm)

$ErrorActionPreference = 'Stop'
if (!$DedicatedVm) { throw 'Specify -DedicatedVm inside the test guest.' }
$computer = Get-CimInstance Win32_ComputerSystem
if ($computer.Manufacturer -notmatch 'VMware') { throw 'Expected a dedicated VMware guest.' }
$work = Join-Path $env:LOCALAPPDATA ('VirtualCable-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory $work
$log = Join-Path $work 'routing.log'
$phase = 'verify-package'
$result = 2
Start-Transcript -Path $log
try {
    $upstream = Join-Path $PSScriptRoot 'upstream.zip'
    $hash = (Get-FileHash $upstream).Hash
    if ($hash -ne 'DD10560994DE65A7E587FB8B93C0D7E9838292D9C3566A0976C2786D727292BD') { throw 'Upstream archive hash mismatch.' }
    Expand-Archive -LiteralPath $upstream -DestinationPath $work
    $inf = Join-Path $work 'Virtual Audio Driver/VirtualAudioDriver.inf'
    $sys = [IO.Path]::ChangeExtension($inf, '.sys')
    $cat = [IO.Path]::ChangeExtension($inf, '.cat')
    foreach ($file in $sys,$inf) {
        & "$PSScriptRoot/signtool.exe" verify /pa /c $cat $file
        if ($LASTEXITCODE) { throw 'Upstream catalog verification failed.' }
    }
    & "$PSScriptRoot/signtool.exe" verify /kp /c $cat $sys
    Write-Host "Guest kernel signing policy check exit=$LASTEXITCODE"
    $phase = 'driver-install'
    function Find-Adapter {
        @(Get-PnpDevice -Class MEDIA | Where-Object {
            $ids = (Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName DEVPKEY_Device_HardwareIds -ErrorAction SilentlyContinue).Data
            $ids -contains 'ROOT\VirtualAudioDriver'
        })
    }
    $adapters = @(Find-Adapter)
    if (!$adapters.Count) {
        & "$PSScriptRoot/devcon.exe" install $inf 'ROOT\VirtualAudioDriver'
        if ($LASTEXITCODE -eq 1) { throw 'Installation requested a reboot; restart guest and rerun.' }
        if ($LASTEXITCODE) { throw 'Device installation failed; inspect setupapi.dev.log.' }
        Start-Sleep -Seconds 5
        $adapters = @(Find-Adapter)
    }
    if ($adapters.Count -ne 1 -or $adapters[0].Status -ne 'OK') {
        $adapters | Format-List Status,InstanceId,Problem
        throw 'Expected exactly one healthy upstream adapter.'
    }
    $bound = (Get-PnpDeviceProperty -InstanceId $adapters[0].InstanceId -KeyName DEVPKEY_Device_DriverInfPath).Data
    $store = (Get-WindowsDriver -Online -Driver $bound).OriginalFileName
    foreach ($file in $sys,$inf) {
        $copy = Join-Path (Split-Path $store) (Split-Path $file -Leaf)
        if ((Get-FileHash $copy).Hash -ne (Get-FileHash $file).Hash) { throw 'Installed package differs from upstream.' }
    }
    Write-Host "Bound INF=$bound instance=$($adapters[0].InstanceId)"
    $phase = 'routing'
    & "$PSScriptRoot/Test-VirtualCable.exe"
    $result = $LASTEXITCODE
} catch {
    Write-Host "$phase failed: $($_.Exception.Message)"
} finally {
    Stop-Transcript
    $zip = Join-Path ([Environment]::GetFolderPath('Desktop')) ((Split-Path $work -Leaf) + '.zip')
    [pscustomobject]@{phase=$phase;exitCode=$result;upstreamSha256=$hash} |
        ConvertTo-Json | Set-Content "$work/result.json"
    Compress-Archive -LiteralPath $log,"$work/result.json" -DestinationPath $zip
    Write-Host "Evidence: $zip"
}
exit $result
