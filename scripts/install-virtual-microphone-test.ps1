[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][string]$TestPackageDirectory,
    [Parameter(Mandatory)][string]$SignToolPath,
    [switch]$Upgrade,
    [Parameter(Mandatory)][string]$SmokeApplication
)

$ErrorActionPreference = 'Stop'
$sign = (Resolve-Path -LiteralPath $SignToolPath).Path
$smoke = (Resolve-Path -LiteralPath $SmokeApplication).Path
$source = (Resolve-Path -LiteralPath $TestPackageDirectory).Path
$stem = 'RelaxDeskVirtualMicrophone'
$hardwareId = 'ROOT\RELAXDESKVIRTUALMICROPHONE'
$inf = Join-Path $source "$stem.inf"
$sys = Join-Path $source "$stem.sys"
$cat = Join-Path $source "$stem.cat"
foreach ($member in @($inf, $sys)) {
    & $sign verify /pa /c $cat $member
    if ($LASTEXITCODE -ne 0) { throw "Test package signature verification failed for $member." }
}

function Invoke-MicrophoneProbe {
    param([string[]]$ProbeArguments)
    $result = if ([IO.Path]::GetExtension($smoke) -ieq '.dll') {
        & dotnet $smoke @ProbeArguments
    } else {
        & $smoke @ProbeArguments
    }
    if ($LASTEXITCODE -ne 0) { throw 'Could not verify the virtual microphone device.' }
    $result
}

$version = & "$PSScriptRoot/read-virtual-microphone-driver-version.ps1" -InfPath $inf
function Confirm-TestMicrophoneVersion {
    if ((Invoke-MicrophoneProbe @('--virtual-microphone-driver-action', $version)) -cne
        'Virtual microphone action=AlreadyCurrent') {
        throw "Test driver $version could not be confirmed as active."
    }
    Write-Output "Test driver $version is active. Verify WASAPI capture."
}

if ($Upgrade) {
    $action = Invoke-MicrophoneProbe @('--virtual-microphone-driver-action', $version)
    if ($action -ceq 'Virtual microphone action=AlreadyCurrent') {
        Write-Output "Test driver $version is already installed."
        return
    }
    if ($action -cne 'Virtual microphone action=Upgrade') { throw "Driver version or device state does not allow an upgrade: $action" }
    $operation = "Upgrade the test virtual microphone to $version"
    $installArguments = @('--virtual-microphone-lab-upgrade', $inf, $version)
} else {
    $device = Invoke-MicrophoneProbe @('--virtual-microphone-driver-status-json', '--include-non-present') | ConvertFrom-Json
    if ($device.State -cne 'NotPresent') {
        throw "Device status does not allow first-time installation: $($device.State)"
    }
    $operation = 'Install virtual microphone on the dedicated test machine'
    $installArguments = @('--virtual-microphone-lab-install', $inf)
}

if (!$PSCmdlet.ShouldProcess($hardwareId, $operation)) { return }

if ([IO.Path]::GetExtension($smoke) -ieq '.dll') {
    & dotnet $smoke @installArguments
} else {
    & $smoke @installArguments
}
switch ($LASTEXITCODE) {
    0 { Confirm-TestMicrophoneVersion }
    3010 { Write-Output 'Test installation requests a reboot. Reboot manually before verification.' }
    default { throw 'Test installation failed. Inspect SetupAPI and check for a partially created device before retrying.' }
}
