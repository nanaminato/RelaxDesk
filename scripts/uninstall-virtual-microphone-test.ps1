[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [Parameter(Mandatory)][string]$SmokeApplication,
    [ValidatePattern('^oem[0-9]{1,10}\.inf$')][string]$PublishedInf
)

$ErrorActionPreference = 'Stop'
$smoke = (Resolve-Path -LiteralPath $SmokeApplication).Path
function Read-TestMicrophoneDevice {
    $json = if ([IO.Path]::GetExtension($smoke) -ieq '.dll') {
        & dotnet $smoke --virtual-microphone-driver-status-json
    } else {
        & $smoke --virtual-microphone-driver-status-json
    }
    if ($LASTEXITCODE -ne 0) { throw 'Virtual microphone device query failed.' }
    $json | ConvertFrom-Json
}
$device = Read-TestMicrophoneDevice
if ($device.State -eq 'NotPresent' -and !$PublishedInf) {
    Write-Output 'No installed virtual microphone device was found.'
    return
}
if ($device.State -ne 'NotPresent') {
    if ($device.State -notin @('Started', 'NotStarted') -or
        $device.PublishedInf -notmatch '^oem[0-9]{1,10}\.inf$' -or
        $device.InstanceId -notmatch '^ROOT\\[A-Z0-9_&-]+\\[A-Z0-9_&-]+$') {
        throw 'Could not uniquely identify the RelaxDesk virtual microphone.'
    }
    if ($PublishedInf -and $PublishedInf -ine $device.PublishedInf) {
        throw 'The requested published INF differs from the installed device driver.'
    }
    $PublishedInf = $device.PublishedInf
}
function Confirm-TestDriverPackage {
    $package = @(Get-WindowsDriver -Online -Driver $PublishedInf)
    if ($package.Count -ne 1 -or $package[0].ProviderName -ine 'RelaxDesk' -or
        [IO.Path]::GetFileName($package[0].OriginalFileName) -ine 'RelaxDeskVirtualMicrophone.inf') {
        throw 'Driver Store metadata does not identify the RelaxDesk virtual microphone package.'
    }
}
Confirm-TestDriverPackage
$target = if ($device.InstanceId) { $device.InstanceId } else { $PublishedInf }
if (!$PSCmdlet.ShouldProcess($target, "Remove virtual microphone test driver $PublishedInf")) { return }

$mutex = [Threading.Mutex]::new($false, 'Global\RelaxDesk.VirtualMicrophone.LabInstall')
$taken = $false
try {
    try { $taken = $mutex.WaitOne([TimeSpan]::FromSeconds(5)) }
    catch [Threading.AbandonedMutexException] { $taken = $true }
    if (!$taken) { throw 'Another virtual microphone lab maintenance operation is running.' }

    $current = Read-TestMicrophoneDevice
    if ($current.State -ne $device.State -or $current.InstanceId -ine $device.InstanceId -or
        $current.PublishedInf -ine $device.PublishedInf) {
        throw 'Virtual microphone device changed after confirmation. Run the removal again.'
    }
    Confirm-TestDriverPackage
    $pnp = Join-Path $env:SystemRoot 'System32/pnputil.exe'
    if ($device.InstanceId) {
        & $pnp /remove-device $device.InstanceId
        if ($LASTEXITCODE -ne 0 -or (Read-TestMicrophoneDevice).State -ne 'NotPresent') {
            throw 'Device removal did not complete. Inspect PnP status before removing the driver package.'
        }
    }
    & $pnp /delete-driver $PublishedInf
    if ($LASTEXITCODE -ne 0) { throw "Driver Store removal did not complete. Check PnP state and retry with -PublishedInf $PublishedInf." }
    if (@(Get-WindowsDriver -Online | Where-Object { $_.Driver -ieq $PublishedInf }).Count -ne 0) {
        throw "Driver Store still contains $PublishedInf."
    }
}
finally {
    if ($taken) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
