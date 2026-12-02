#Requires -Version 7.0
[CmdletBinding()]
param(
    [string] $OutputDirectory = (Join-Path $PSScriptRoot 'out/acceptance')
)

$ErrorActionPreference = 'Stop'
$output = [IO.Path]::GetFullPath($OutputDirectory, $PWD.Path)
if (Test-Path -LiteralPath $output) {
    throw 'Choose a fresh acceptance output directory.'
}
if (![OperatingSystem]::IsWindows() -or
    [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne [Runtime.InteropServices.Architecture]::X64) {
    throw 'The acceptance suite requires Windows x64.'
}

Push-Location $PSScriptRoot
try {
    dotnet build RelaxPack.slnx -c Release
    if ($LASTEXITCODE) { throw "Release build failed ($LASTEXITCODE)." }

    $engineDirectory = Join-Path $output 'engine'
    & (Join-Path $PSScriptRoot 'publish-engine.ps1') -Output $engineDirectory
    $engine = Join-Path $engineDirectory 'RelaxPack.Bootstrapper.exe'
    $tests = Join-Path $PSScriptRoot 'src/RelaxPack.Tests/bin/Release/net11.0/RelaxPack.Tests.dll'
    dotnet $tests $engine (Join-Path $output 'tests')
    if ($LASTEXITCODE) { throw "Installer acceptance failed ($LASTEXITCODE)." }
} finally {
    Pop-Location
}
