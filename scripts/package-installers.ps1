<#
.SYNOPSIS
Builds standard Windows x64 Host and Viewer installers from verified role ZIPs.
.PARAMETER RoleDirectory
Input directory containing the Host and Viewer role ZIPs and their checksum files.
.PARAMETER OutputDirectory
Fresh path under the repository build directory.
.PARAMETER ToolsDirectory
Published RelaxPack bundle. Use this or -Cli, or omit both to build from source.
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
    [Parameter(ParameterSetName = 'RelaxPack')]
    [ValidatePattern('^[0-9a-fA-F]{40}$')][string] $SourceRevision,
    [Parameter(ParameterSetName = 'RelaxPack')][string] $SignTool,
    [Parameter(ParameterSetName = 'RelaxPack')]
    [ValidatePattern('^[0-9a-fA-F]{40}$')][string] $CertificateThumbprint,
    [Parameter(ParameterSetName = 'RelaxPack')][string] $TimestampUrl,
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

if ($ToolsDirectory) {
    if ($Cli -or $Engine) { throw 'Use -ToolsDirectory on its own, or supply -Cli with an optional -Engine.' }
    Write-Host "== Use published RelaxPack tools from $ToolsDirectory =="
    $bundle = (Resolve-Path -LiteralPath $ToolsDirectory).Path
    $Cli = Join-Path $bundle 'cli/RelaxPack.Cli.exe'
    if (!(Test-Path -LiteralPath $Cli -PathType Leaf)) { throw "RelaxPack CLI is missing from bundle: $Cli" }
}
if ($Engine -and !$Cli) { throw '-Engine requires -Cli.' }
if (($SignTool -or $CertificateThumbprint -or $TimestampUrl) -and (!$SignTool -or !$CertificateThumbprint)) {
    throw 'Signing requires both -SignTool and -CertificateThumbprint.'
}
if (!$Cli) {
    Write-Host "== Build RelaxPack tools from source =="
    $tool = Join-Path $PSScriptRoot '../tools/RelaxPack'
    Push-Location $tool
    try {
        dotnet build RelaxPack.slnx -c Release
        if ($LASTEXITCODE) { throw "RelaxPack solution build failed (exit $LASTEXITCODE). Check the MSBuild output above for tools/RelaxPack/RelaxPack.slnx." }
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
foreach ($name in 'SourceRevision', 'SignTool', 'CertificateThumbprint', 'TimestampUrl') {
    if ($PSBoundParameters.ContainsKey($name)) { $parameters[$name] = $PSBoundParameters[$name] }
}
& "$PSScriptRoot/package-relaxpack-installers.ps1" @parameters
