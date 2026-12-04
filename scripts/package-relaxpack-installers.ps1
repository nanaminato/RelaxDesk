#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $RoleDirectory,
    [Parameter(Mandatory)][string] $Cli,
    [string] $Engine,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [ValidatePattern('^[0-9a-fA-F]{40}$')][string] $SourceRevision,
    [string] $SignTool,
    [ValidatePattern('^[0-9a-fA-F]{40}$')][string] $CertificateThumbprint,
    [string] $TimestampUrl
)

$ErrorActionPreference = 'Stop'
$output = [IO.Path]::GetFullPath($OutputDirectory, $PWD.Path)
if (Test-Path -LiteralPath $output) { throw 'Choose a fresh installer output directory.' }
$builder = Join-Path $PSScriptRoot '../packaging/relaxpack/Build-RoleCandidates.ps1'
$parameters = @{
    RoleDirectory = $RoleDirectory
    Cli = $Cli
    OutputDirectory = Join-Path $output 'work'
    StandardLayout = $true
    RegisterInstalledApp = $true
    CreateShortcuts = $true
    OptionalDesktopShortcut = $true
    OfferLaunchAfterInstall = $true
    RegisterViewerRunAlias = $true
    ViewerRunAlias = 'rdesk.exe'
}
if ($Engine) { $parameters.Engine = $Engine }
if ($SourceRevision) { $parameters.SourceRevision = $SourceRevision }
if ($SignTool) { $parameters.SignTool = $SignTool }
if ($CertificateThumbprint) { $parameters.CertificateThumbprint = $CertificateThumbprint }
if ($TimestampUrl) { $parameters.TimestampUrl = $TimestampUrl }
$packages = @(& $builder @parameters)
if ($packages.Count -ne 2 -or @($packages | Where-Object engineArchitecture -CEQ x64).Count -ne 2) {
    throw 'Expected two standard Windows x64 installers.'
}

$checksums = foreach ($package in $packages) {
    $role = if ($package.role -ceq 'host') { 'Host' } elseif ($package.role -ceq 'viewer') { 'Viewer' }
        else { throw "Unexpected installer role: $($package.role)" }
    $source = Join-Path $parameters.OutputDirectory $package.setup
    $name = "RelaxDesk-$role-Setup-x64.exe"
    $destination = Join-Path $output $name
    Copy-Item -LiteralPath $source -Destination $destination
    $checksum = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash
    if ($checksum -cne $package.sha256 -or (Get-Item -LiteralPath $destination).Length -ne $package.bytes) {
        throw "Published installer differs from the verified package: $role"
    }
    $package.setup = $name
    "$checksum *$name"
}
$checksums | Set-Content -LiteralPath (Join-Path $output 'SHA256SUMS.txt') -Encoding ascii
ConvertTo-Json -InputObject $packages -Depth 5 | Set-Content -LiteralPath (Join-Path $output 'candidates.json') -Encoding utf8
$packages
