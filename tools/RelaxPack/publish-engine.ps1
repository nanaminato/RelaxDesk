<#
.SYNOPSIS
Publishes the standalone RelaxPack Native AOT installation engine.
.PARAMETER Runtime
Windows architecture. Defaults to win-x64. Use the same architecture when publishing the tools bundle.
.PARAMETER Output
Publish directory. A relative path is resolved from the RelaxPack source directory.
.EXAMPLE
./publish-engine.ps1 -Runtime win-x64 -Output out/engine
#>
[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-arm64')][string]$Runtime = 'win-x64',
    [string]$Output = (Join-Path $PSScriptRoot 'out/engine')
)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
    Write-Host "== Publish RelaxPack Native AOT bootstrapper ($Runtime) to $destination =="
    dotnet publish src/RelaxPack.Bootstrapper -c Release -r $Runtime -p:PublishAot=true -p:DebugType=None -o $destination
    if ($LASTEXITCODE) { throw "Bootstrapper publish failed for $Runtime (exit $LASTEXITCODE). Check the dotnet publish output above for SDK, MSVC or linker errors." }
} finally {
    Pop-Location
}
