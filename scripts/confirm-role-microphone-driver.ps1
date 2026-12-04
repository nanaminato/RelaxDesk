[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Host', 'Viewer')][string]$Role,
    [Parameter(Mandatory)][string]$Payload,
    [Parameter(Mandatory)]$Metadata,
    [Parameter(Mandatory)][object[]]$Manifest
)

$ErrorActionPreference = 'Stop'
$directory = Join-Path $Payload 'VirtualMicrophoneDriver'
$entries = @($Manifest | Where-Object { $_.path -like 'VirtualMicrophoneDriver/*' })
$declared = $Metadata.microphone_driver_version -or $Metadata.microphone_driver_catalog_sha256 -or
    $Metadata.microphone_driver_member_sha256
if (!$entries.Count -and !$declared -and !(Test-Path -LiteralPath $directory)) { return }
if ($Role -ne 'Host') { throw 'Viewer installer input contains Host virtual microphone assets.' }
if ($entries.Count -ne 3 -or !$Metadata.microphone_driver_version) {
    throw 'Host virtual microphone package is incomplete.'
}

$hashes = @{
    cat = $Metadata.microphone_driver_catalog_sha256
    inf = $Metadata.microphone_driver_member_sha256.inf
    sys = $Metadata.microphone_driver_member_sha256.sys
}
foreach ($extension in $hashes.Keys) {
    $relative = "VirtualMicrophoneDriver/RelaxDeskVirtualMicrophone.$extension"
    $entry = @($entries | Where-Object { $_.path -ceq $relative })
    if ($entry.Count -ne 1 -or $hashes[$extension] -notmatch '^[0-9a-fA-F]{64}$' -or
        $entry[0].sha256 -ine $hashes[$extension]) {
        throw "Host virtual microphone member differs from the verified driver payload: $relative"
    }
}
$verification = @{ VerifyOnly = $true; DriverDirectory = $directory; CatalogSha256 = $hashes.cat; HostPackageDirectory = $Payload }
$version = & "$PSScriptRoot/stage-virtual-microphone-driver.ps1" @verification
if ($version -cne $Metadata.microphone_driver_version) {
    throw 'Host virtual microphone INF version differs from the installer payload metadata.'
}
[pscustomobject]@{ Version = $version; Hashes = $hashes }
