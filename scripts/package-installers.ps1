#Requires -Version 7.0
[CmdletBinding(DefaultParameterSetName = 'RelaxPack')]
param(
    [Parameter(Mandatory)][string] $RoleDirectory,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(ParameterSetName = 'RelaxPack')][string] $Cli,
    [Parameter(ParameterSetName = 'RelaxPack')][string] $Engine,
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

if ([bool]$Cli -ne [bool]$Engine) { throw 'Supply both -Cli and -Engine, or omit both to build RelaxPack.' }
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
& "$PSScriptRoot/package-relaxpack-installers.ps1" -RoleDirectory $RoleDirectory -Cli $Cli `
    -Engine $Engine -OutputDirectory $OutputDirectory
