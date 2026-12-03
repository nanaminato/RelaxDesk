#Requires -Version 7.0
[CmdletBinding()]
param(
    [string] $Engine = (Join-Path $PSScriptRoot 'out/engine/RelaxPack.Bootstrapper.exe'),
    [string] $OutputDirectory,
    [ValidateSet('win-x64', 'win-arm64')][string] $Runtime = 'win-x64'
)

$ErrorActionPreference = 'Stop'
if (!$OutputDirectory) { $OutputDirectory = Join-Path $PSScriptRoot "out/tools-$Runtime" }
$enginePath = (Get-Item -LiteralPath $Engine).FullName
$output = [IO.Path]::GetFullPath($OutputDirectory, $PWD.Path)
if (Test-Path -LiteralPath $output) { throw 'Choose a fresh tools output directory.' }

foreach ($tool in 'Cli', 'Studio') {
    $project = Join-Path $PSScriptRoot "src/RelaxPack.$tool/RelaxPack.$tool.csproj"
    $destination = Join-Path $output $tool.ToLowerInvariant()
    dotnet publish $project -c Release -r $Runtime --self-contained true -p:DebugType=None -o $destination
    if ($LASTEXITCODE) { throw "RelaxPack $tool publish failed ($LASTEXITCODE)." }
}

$engineFolder = [IO.Directory]::CreateDirectory((Join-Path $output 'engine')).FullName
Copy-Item -LiteralPath $enginePath -Destination (Join-Path $engineFolder 'RelaxPack.Bootstrapper.exe')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'examples/files') -Destination (Join-Path $output 'example') -Recurse
