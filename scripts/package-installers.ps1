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
    & "$PSScriptRoot/package-exe-installers.ps1" -RoleDirectory $RoleDirectory `
        -CompilerDirectory $CompilerDirectory -OutputDirectory $OutputDirectory
    return
}

if ($ToolsDirectory) {
    if ($Cli -or $Engine) { throw 'Use -ToolsDirectory on its own, or supply -Cli with an optional -Engine.' }
    $bundle = (Resolve-Path -LiteralPath $ToolsDirectory).Path
    $Cli = Join-Path $bundle 'cli/RelaxPack.Cli.exe'
    if (!(Test-Path -LiteralPath $Cli -PathType Leaf)) { throw "RelaxPack CLI is missing from bundle: $Cli" }
}
if ($Engine -and !$Cli) { throw '-Engine requires -Cli.' }
if (($SignTool -or $CertificateThumbprint -or $TimestampUrl) -and (!$SignTool -or !$CertificateThumbprint)) {
    throw 'Signing requires both -SignTool and -CertificateThumbprint.'
}
if (!$Cli) {
    $tool = Join-Path $PSScriptRoot '../tools/RelaxPack'
    Push-Location $tool
    try {
        dotnet build RelaxPack.slnx -c Release
        if ($LASTEXITCODE) { throw "RelaxPack build failed ($LASTEXITCODE)." }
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
