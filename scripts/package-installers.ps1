<#
.SYNOPSIS
Builds standard Windows x64 Host and Viewer installers from verified role ZIPs.
.PARAMETER RoleDirectory
Input directory containing the Host and Viewer role ZIPs and their checksum files.
.PARAMETER OutputDirectory
Fresh path under the repository build directory.
.PARAMETER ToolsDirectory
Published RelaxPack bundle. Supply one of -ToolsDirectory, -Cli or -RelaxPackSourceDirectory.
.PARAMETER RelaxPackSourceDirectory
Separate RelaxPack source checkout. Builds the CLI and native x64 bootstrapper.
.PARAMETER Cli
RelaxPack executable, DLL or tool directory. Use -Engine if the CLI cannot discover the matching engine.
.PARAMETER Engine
Explicit native x64 bootstrapper for -Cli.
.PARAMETER SourceRevision
Full commit recorded in the role metadata. Defaults to the repository HEAD.
.PARAMETER SignTool
SignTool executable. Requires -CertificateThumbprint. -TimestampUrl is optional.
.PARAMETER CertificateThumbprint
SHA-1 thumbprint of the signing certificate, as 40 hexadecimal characters.
.PARAMETER TimestampUrl
Optional RFC 3161 timestamp server for signed output.
.PARAMETER DesktopShortcutByDefault
Preselect the optional desktop shortcut in both RelaxPack installers.
.PARAMETER UseInno
Use Inno Setup instead of RelaxPack. Requires -CompilerDirectory.
.PARAMETER CompilerDirectory
Directory containing the approved ISCC.exe and its license for the Inno path.
#>

#Requires -Version 7.0
[CmdletBinding(DefaultParameterSetName = 'RelaxPack')]
param(
    [Parameter(Mandatory)][string] $RoleDirectory,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(ParameterSetName = 'RelaxPack')][string] $Cli,
    [Parameter(ParameterSetName = 'RelaxPack')][string] $Engine,
    [Parameter(ParameterSetName = 'RelaxPack')][string] $ToolsDirectory,
    [Parameter(ParameterSetName = 'RelaxPack')][string] $RelaxPackSourceDirectory,
    [Parameter(ParameterSetName = 'RelaxPack')]
    [ValidatePattern('^[0-9a-fA-F]{40}$')][string] $SourceRevision,
    [Parameter(ParameterSetName = 'RelaxPack')][string] $SignTool,
    [Parameter(ParameterSetName = 'RelaxPack')]
    [ValidatePattern('^[0-9a-fA-F]{40}$')][string] $CertificateThumbprint,
    [Parameter(ParameterSetName = 'RelaxPack')][string] $TimestampUrl,
    [Parameter(ParameterSetName = 'RelaxPack')][switch] $DesktopShortcutByDefault,
    [Parameter(Mandatory, ParameterSetName = 'Inno')][switch] $UseInno,
    [Parameter(Mandatory, ParameterSetName = 'Inno')][string] $CompilerDirectory
)

$ErrorActionPreference = 'Stop'
if ($PSCmdlet.ParameterSetName -eq 'Inno') {
    if (!$UseInno) { throw 'Specify -UseInno to select the Inno Setup fallback.' }
    Write-Host "== Build RelaxDesk installers with Inno Setup =="
    & "$PSScriptRoot/package-exe-installers.ps1" -RoleDirectory $RoleDirectory `
        -CompilerDirectory $CompilerDirectory -OutputDirectory $OutputDirectory
    return
}

if (!(Test-Path -LiteralPath $RoleDirectory -PathType Container)) {
    throw "Role directory not found: $RoleDirectory. Run scripts/package-roles.ps1 or pass an existing role ZIP directory."
}
if (Test-Path -LiteralPath $OutputDirectory) {
    throw "Installer output already exists: $OutputDirectory. Choose a fresh -OutputDirectory under build/."
}

$toolInputs = @($ToolsDirectory, $Cli, $RelaxPackSourceDirectory | Where-Object { $_ })
if ($toolInputs.Count -ne 1) {
    throw 'Supply exactly one of -ToolsDirectory, -Cli or -RelaxPackSourceDirectory. See docs/guides/EXE-INSTALLERS.md.'
}
if ($Engine -and !$Cli) { throw '-Engine requires -Cli.' }
if ($ToolsDirectory) {
    Write-Host "== Use published RelaxPack tools from $ToolsDirectory =="
    $bundle = (Resolve-Path -LiteralPath $ToolsDirectory).Path
    $Cli = Join-Path $bundle 'cli/RelaxPack.Cli.exe'
    if (!(Test-Path -LiteralPath $Cli -PathType Leaf)) { throw "RelaxPack CLI is missing from bundle: $Cli" }
}
if (($SignTool -or $CertificateThumbprint -or $TimestampUrl) -and (!$SignTool -or !$CertificateThumbprint)) {
    throw 'Signing requires both -SignTool and -CertificateThumbprint.'
}
if ($RelaxPackSourceDirectory) {
    $tool = (Resolve-Path -LiteralPath $RelaxPackSourceDirectory).ProviderPath
    $solution = Join-Path $tool 'RelaxPack.slnx'
    $publisher = Join-Path $tool 'publish-engine.ps1'
    if (!(Test-Path -LiteralPath $solution -PathType Leaf) -or !(Test-Path -LiteralPath $publisher -PathType Leaf)) {
        throw "Invalid RelaxPack source directory: $tool"
    }
    Write-Host "== Build RelaxPack tools from $tool =="
    Push-Location $tool
    try {
        dotnet build RelaxPack.slnx -c Release
        if ($LASTEXITCODE) { throw "RelaxPack solution build failed (exit $LASTEXITCODE). Check the MSBuild output for $solution." }
        & ./publish-engine.ps1
        $Cli = Join-Path $PWD.Path 'src/RelaxPack.Cli/bin/Release/net11.0/RelaxPack.Cli.dll'
        $Engine = Join-Path $PWD.Path 'out/engine/RelaxPack.Bootstrapper.exe'
    } finally {
        Pop-Location
    }
}
$parameters = @{
    RoleDirectory = $RoleDirectory
    OutputDirectory = $OutputDirectory
    Cli = $Cli
}
if ($Engine) { $parameters.Engine = $Engine }
foreach ($name in 'SourceRevision', 'SignTool', 'CertificateThumbprint', 'TimestampUrl', 'DesktopShortcutByDefault') {
    if ($PSBoundParameters.ContainsKey($name)) { $parameters[$name] = $PSBoundParameters[$name] }
}
& "$PSScriptRoot/package-relaxpack-installers.ps1" @parameters
