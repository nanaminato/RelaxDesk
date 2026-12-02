param(
    [ValidateSet('win-x64', 'win-arm64')][string]$Runtime = 'win-x64',
    [string]$Output = (Join-Path $PSScriptRoot 'out/engine')
)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    dotnet publish src/RelaxPack.Bootstrapper -c Release -r $Runtime -p:PublishAot=true -p:DebugType=None -o $Output
    if ($LASTEXITCODE) { throw "Bootstrapper publish failed ($LASTEXITCODE)." }
} finally {
    Pop-Location
}
