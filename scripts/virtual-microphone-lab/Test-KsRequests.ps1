#Requires -RunAsAdministrator
[CmdletBinding()]
param([switch]$DedicatedVm, [switch]$VerifyOnly)
$ErrorActionPreference = 'Stop'
if (!$DedicatedVm) { throw 'Use -DedicatedVm on the dedicated test VM.' }
$smoke = Join-Path $PSScriptRoot 'smoke/RelaxDesk.Smoke.exe'
$log = Join-Path $env:LOCALAPPDATA ("RelaxDesk-Endpoint-{0}.log" -f [guid]::NewGuid())
Start-Transcript -Path $log
try {
    & $smoke --virtual-microphone-lab-preflight
    if ($LASTEXITCODE) { throw 'Lab preflight failed.' }
    if (!$VerifyOnly) {
        $cert = Join-Path $PSScriptRoot 'VM-test-only.cer'
        foreach ($store in 'Root','TrustedPublisher') {
            & certutil.exe -addstore $store $cert
            if ($LASTEXITCODE) { throw "Certificate import failed for $store." }
        }
        $driver = Join-Path $PSScriptRoot 'lab-tone'
        & $smoke --virtual-microphone-lab-verify-inf "$driver/RelaxDeskVirtualMicrophone.inf"
        if ($LASTEXITCODE) { throw 'INF trust check failed.' }
        & "$PSScriptRoot/uninstall-virtual-microphone-test.ps1" -SmokeApplication $smoke
        & "$PSScriptRoot/install-virtual-microphone-test.ps1" -TestPackageDirectory $driver -SignToolPath "$PSScriptRoot/signtool.exe" -SmokeApplication $smoke
        Start-Sleep -Seconds 6
    }
    $statusJson = & $smoke --virtual-microphone-driver-status-json --include-non-present
    if ($LASTEXITCODE) { throw 'Device status failed.' }
    Write-Host $statusJson
    $status = $statusJson | ConvertFrom-Json
    if ($status.State -ne 'Started' -or $status.PublishedInf -notmatch '^oem[0-9]+\.inf$') { throw 'Expected a started device with a published INF.' }
    $package = Get-WindowsDriver -Online -Driver $status.PublishedInf
    $storeDir = Split-Path $package.OriginalFileName
    foreach ($name in 'RelaxDeskVirtualMicrophone.inf','RelaxDeskVirtualMicrophone.sys') {
        $installed = (Get-FileHash -LiteralPath (Join-Path $storeDir $name)).Hash
        $expected = (Get-FileHash -LiteralPath (Join-Path "$PSScriptRoot/lab-tone" $name)).Hash
        Write-Host "$name store=$installed kit=$expected"
        if ($installed -ne $expected) { throw 'Driver Store package mismatch.' }
    }
    $dir = Join-Path $env:LOCALAPPDATA ('RelaxDesk-KsRequests-' + [guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory $dir
    function Mark([string]$phase) {
        ('{0:o} {1}' -f [DateTimeOffset]::UtcNow,$phase) | Add-Content "$dir/timeline.txt"
    }
    & wpr.exe -start Audio -start "$PSScriptRoot/KsRequests.wprp!EndpointStacks" -filemode
    if ($LASTEXITCODE) { throw 'Could not start the KS and EndpointBuilder recording.' }
    try {
        Mark "Restart $($status.InstanceId)"
        & pnputil.exe /restart-device $status.InstanceId
        if ($LASTEXITCODE) { throw 'Device restart failed.' }
        Start-Sleep -Seconds 6
        Get-PnpDevice -Class AudioEndpoint | Select-Object Status,FriendlyName,InstanceId |
            ConvertTo-Json | Set-Content "$dir/endpoints.json" -Encoding UTF8
        Mark 'WASAPI begin'
        $tone = Start-Process $smoke -ArgumentList '--virtual-microphone-wasapi','tone','600','20' -WindowStyle Hidden -PassThru -Wait -RedirectStandardOutput "$dir/tone.txt" -RedirectStandardError "$dir/tone-error.txt"
        $tone.ExitCode | Set-Content "$dir/tone-exit.txt"
        Mark "WASAPI exit $($tone.ExitCode)"
        Get-Content "$dir/tone.txt","$dir/tone-error.txt"
        if ($tone.ExitCode) {
            foreach ($mode in 'format','exclusive-tone') {
                Mark "Diagnostic $mode begin"
                $arguments = @('--virtual-microphone-wasapi', $mode)
                if ($mode -eq 'exclusive-tone') { $arguments += '600','3' }
                $check = Start-Process $smoke -ArgumentList $arguments -WindowStyle Hidden -PassThru -Wait -RedirectStandardOutput "$dir/$mode.txt" -RedirectStandardError "$dir/$mode-error.txt"
                Mark "Diagnostic $mode exit $($check.ExitCode)"
            }
        }
        Mark 'Separate KS probe begin'
        $probe = Start-Process "$PSHOME/powershell.exe" -ArgumentList @('-NoProfile','-ExecutionPolicy','Bypass','-File',('"{0}/Test-KsEndpoint.ps1"' -f $PSScriptRoot),'-InstanceId',$status.InstanceId) -WindowStyle Hidden -Wait -PassThru -RedirectStandardOutput "$dir/ks-probe.txt" -RedirectStandardError "$dir/ks-probe-error.txt"
        if ($probe.ExitCode -or !(Select-String -Quiet -LiteralPath "$dir/ks-probe.txt" -Pattern 'JackDescription: count=')) {
            throw 'The KS positive control did not read a jack description.'
        }
        Mark 'Separate KS probe end'
    } finally {
        & wpr.exe -stop "$dir/ks-endpoint.etl"
        if ($LASTEXITCODE) { throw "Could not save trace. Evidence directory: $dir" }
    }
    $decoded = Join-Path $dir 'ks-events.xml'
    & tracerpt.exe "$dir/ks-endpoint.etl" -of XML -o $decoded -y
    if ($LASTEXITCODE -or !(Select-String -Quiet -LiteralPath $decoded -Pattern '<Task>KsProperty</Task>')) {
        throw 'Recording incomplete: the ETL has no decoded miniport KsProperty event.'
    }
} finally {
    Stop-Transcript
    if ($dir -and (Test-Path "$dir/ks-endpoint.etl")) {
        Copy-Item $log "$dir/install-and-test.log"
        $zip = Join-Path ([Environment]::GetFolderPath('Desktop')) ((Split-Path $dir -Leaf) + '.zip')
        Compress-Archive -LiteralPath (Get-ChildItem $dir -File | Where-Object Name -ne 'ks-events.xml').FullName -DestinationPath $zip
        Write-Host "Evidence: $zip"
    }
}
exit $tone.ExitCode
