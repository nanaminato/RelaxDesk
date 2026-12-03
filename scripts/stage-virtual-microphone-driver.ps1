param(
    [Parameter(Mandatory)][string]$DriverDirectory,
    [Parameter(Mandatory)][ValidatePattern('^[A-Fa-f0-9]{64}$')][string]$CatalogSha256,
    [Parameter(Mandatory)][string]$HostPackageDirectory,
    [switch]$VerifyOnly
)
$ErrorActionPreference = 'Stop'
$stem = 'RelaxDeskVirtualMicrophone'
$members = @("$stem.cat", "$stem.inf", "$stem.sys")
$source = Get-Item -LiteralPath $DriverDirectory
$package = Get-Item -LiteralPath $HostPackageDirectory
if (!$source.PSIsContainer -or !$package.PSIsContainer -or
    ($source.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    ($package.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Use ordinary directories for the driver input and Host payload.'
}
if (!(Test-Path -LiteralPath (Join-Path $package.FullName 'Host/RelaxDesk.Host.exe') -PathType Leaf)) {
    throw 'The virtual microphone driver belongs only in the Host role payload.'
}
if (Test-Path -LiteralPath (Join-Path $source.FullName 'LAB-TONE.txt')) {
    throw 'The synthetic lab driver is ineligible for Host distribution.'
}

$kit = Join-Path "${env:ProgramFiles(x86)}" 'Windows Kits/10/bin'
$signtool = Get-ChildItem -LiteralPath $kit -Directory |
    Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
    Sort-Object { [version]$_.Name } -Descending |
    ForEach-Object { Join-Path $_.FullName 'x64/signtool.exe' } |
    Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
    Select-Object -First 1
if (!$signtool) { throw 'Windows SDK x64 SignTool is required.' }

$destination = Join-Path $package.FullName 'VirtualMicrophoneDriver'
if ($VerifyOnly) {
    if ($source.FullName -ine $destination) { throw 'Verification requires the driver directory inside the Host package.' }
} elseif (Test-Path -LiteralPath $destination) { throw 'Driver destination already exists.' }
$files = foreach ($member in $members) {
    $file = Get-Item -LiteralPath (Join-Path $source.FullName $member)
    if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Invalid driver package member: $member"
    }
    [pscustomobject]@{ Source = $file.FullName; Name = $member }
}
$staging = if ($VerifyOnly) { $source.FullName } else {
    $temporary = Join-Path $package.FullName ('mic-driver-' + [guid]::NewGuid().ToString('N'))
    New-Item -Path $temporary -ItemType Directory | Out-Null
    $temporary
}
try {
    if (!$VerifyOnly) {
        foreach ($file in $files) {
            Copy-Item -LiteralPath $file.Source -Destination (Join-Path $staging $file.Name)
        }
    }
    $driverVersion = & "$PSScriptRoot/read-virtual-microphone-driver-version.ps1" -InfPath (Join-Path $staging "$stem.inf")
    if ($driverVersion -ceq '0.0.0.1') { throw 'The synthetic lab INF version is ineligible for Host distribution.' }
    $catalog = Join-Path $staging "$stem.cat"
    if ((Get-FileHash -LiteralPath $catalog -Algorithm SHA256).Hash -ine $CatalogSha256) {
        throw 'Driver catalog SHA-256 differs from the reviewed release catalog.'
    }
    & $signtool verify /kp $catalog | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'The catalog failed kernel driver signature verification.' }

    $signature = Get-AuthenticodeSignature -LiteralPath $catalog
    if ($signature.Status -ne 'Valid' -or $null -eq $signature.SignerCertificate) {
        throw 'The catalog has no trusted Authenticode signer.'
    }
    $eku = $signature.SignerCertificate.Extensions |
        Where-Object { $_ -is [System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension] } |
        ForEach-Object { $_.EnhancedKeyUsages } |
        ForEach-Object { $_.Value }
    if ($eku -notcontains '1.3.6.1.4.1.311.10.3.5') {
        throw 'The catalog requires Microsoft Windows Hardware Driver Verification signing for the Server release.'
    }
    foreach ($member in @("$stem.inf", "$stem.sys")) {
        & $signtool verify /kp /c $catalog (Join-Path $staging $member) | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "The catalog does not authenticate $member." }
    }
    if (!$VerifyOnly) { [IO.Directory]::Move($staging, $destination) }
    $driverVersion
}
finally {
    if (!$VerifyOnly -and (Test-Path -LiteralPath $staging -PathType Container)) {
        foreach ($member in $members) {
            Remove-Item -LiteralPath (Join-Path $staging $member) -ErrorAction SilentlyContinue
        }
        Remove-Item -LiteralPath $staging
    }
}
