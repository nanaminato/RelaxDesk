#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $output,
    [Parameter(Mandatory)][string] $cli,
    [Parameter(Mandatory)][string] $engine,
    [Parameter(Mandatory)][string] $architecture,
    [string] $signTool,
    [string] $certificateThumbprint
)

$diagnosticFile = Join-Path $output 'driver-inspection.stderr.json'
$unsignedInf = Join-Path $output 'unsigned-driver.inf'
@'
[Version]
Signature="$Windows NT$"
Class=System
ClassGuid={4d36e97d-e325-11ce-bfc1-08002be10318}
Provider=%Provider%
CatalogFile=unsigned-driver.cat
DriverVer=12/04/2026,1.2.3.4
[Strings]
Provider="RelaxPack Test"
'@ | Set-Content -LiteralPath $unsignedInf -Encoding ascii
foreach ($language in 'en-US', 'zh-CN', 'zh-TW', 'ja-JP') {
    $unexpectedOutput = & dotnet $cli --language $language inspect --driver-inf $unsignedInf 2> $diagnosticFile
    $inspectExit = $LASTEXITCODE
    $diagnostic = Get-Content -LiteralPath $diagnosticFile -Raw | ConvertFrom-Json
    if ($inspectExit -ne 4 -or $unexpectedOutput -or $diagnostic.code -cne 'DRIVER_INF_INVALID' -or
        $diagnostic.message -notmatch '0x[0-9A-F]{8}') {
        throw "SetupAPI did not reject the unsigned INF in $language."
    }
}
foreach ($driverMembers in @(
    @('unsigned-driver.sys'),
    @('../unsigned-driver.sys'),
    @('unsigned-driver.sys', 'UNSIGNED-DRIVER.SYS')
)) {
    $unexpectedOutput = & dotnet $cli inspect --driver-package $unsignedInf x64 @driverMembers 2> $diagnosticFile
    $inspectExit = $LASTEXITCODE
    $diagnostic = Get-Content -LiteralPath $diagnosticFile -Raw | ConvertFrom-Json
    if ($inspectExit -ne 4 -or $unexpectedOutput -or $diagnostic.code -cne 'DRIVER_PACKAGE_INVALID') {
        throw 'Driver package inspection accepted an unsigned package or unsafe member declaration.'
    }
}
$unexpectedOutput = & dotnet $cli inspect --driver-store $unsignedInf x64 'unsigned-driver.sys' 2> $diagnosticFile
$inspectExit = $LASTEXITCODE
$diagnostic = Get-Content -LiteralPath $diagnosticFile -Raw | ConvertFrom-Json
if ($inspectExit -ne 4 -or $unexpectedOutput -or $diagnostic.code -cne 'DRIVER_STORE_INSPECTION_FAILED') {
    throw 'Driver Store inspection accepted an unverified package.'
}
if ($certificateThumbprint) {
    # Compile and inspect only. The fixture files are deliberately untrusted.
    $signingFixture = Join-Path $output 'driver-signing'
    $payload = [IO.Directory]::CreateDirectory((Join-Path $signingFixture 'payload')).FullName
    Copy-Item -LiteralPath $unsignedInf -Destination (Join-Path $payload 'sample.inf')
    Set-Content -LiteralPath (Join-Path $payload 'sample.cat') -Value 'Untrusted catalog fixture'
    Set-Content -LiteralPath (Join-Path $payload 'sample.sys') -Value 'Untrusted driver fixture'
    $driverConfig = @{
        schemaVersion = 1; scope = 'machine'
        sources = @(@{ directory = 'payload'; destination = 'Driver' })
        product = @{ id = 'Example.DriverSigning'; name = 'Driver Signing'; version = '1.0'; publisher = 'Example' }
        drivers = @(@{ id = 'example'; mode = 'root'; architecture = $architecture; inf = 'Driver/sample.inf';
            catalog = 'Driver/sample.cat'; members = @('sample.sys'); hardwareId = 'ROOT\RELAXPACK_SIGNING_FIXTURE' })
    }
    $driverProject = Join-Path $signingFixture 'driver.json'
    $driverConfig | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $driverProject -Encoding utf8
    $signedDriver = & dotnet $cli compile $driverProject $engine (Join-Path $signingFixture 'setup') --sign-tool $signTool --certificate $certificateThumbprint --driver-device-deployment | ConvertFrom-Json
    if ($LASTEXITCODE) { throw 'Signing the outer driver Setup failed.' }
    $signedSetup = $signedDriver.artifactDetails[0]
    $signedInspection = & dotnet $cli inspect --package $signedSetup.path --sha256 $signedSetup.sha256 | ConvertFrom-Json
    if ($LASTEXITCODE -or !$signedInspection.hasCertificateTable -or !$signedInspection.manifest.driverDeviceDeployment -or
        !$signedInspection.manifest.driverUpgradeRecovery -or $signedInspection.manifest.drivers[0].hardwareId -cne $driverConfig.drivers[0].hardwareId) {
        throw 'The signed driver artifact lost its signature, recovery mode or declaration.'
    }
    $signer = (Get-AuthenticodeSignature -LiteralPath $signedSetup.path).SignerCertificate
    if ($signer.Thumbprint -ne $certificateThumbprint) { throw 'The signed driver Setup has the wrong signer.' }
}
$absentHardware = 'ROOT\RELAXPACK_VERIFY_' + [Guid]::NewGuid().ToString('N')
$device = & dotnet $cli inspect --driver-device ($absentHardware + '\0000')
if ($LASTEXITCODE -or $device -cne 'null') { throw 'Absent device instance did not return JSON null.' }
$matches = & dotnet $cli inspect --driver-hardware $absentHardware
if ($LASTEXITCODE -or $matches -cne '[]') { throw 'Absent hardware ID did not return an empty JSON array.' }
$absentProduct = 'Example.DriverStatus.' + [Guid]::NewGuid().ToString('N')
$absentInstallation = & dotnet $cli inspect --driver-installation $absentProduct | ConvertFrom-Json
if ($LASTEXITCODE -or $absentInstallation.state -cne 'not-installed' -or $absentInstallation.drivers.Count -ne 0 -or
    (Test-Path -LiteralPath (Join-Path ([Environment]::GetFolderPath('ProgramFiles')) "RelaxPack.$absentProduct"))) {
    throw 'Read-only inspection reported an unexpected installation or created state.'
}
