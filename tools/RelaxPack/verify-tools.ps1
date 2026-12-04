#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Bundle,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory)][ValidateSet('x64', 'arm64')][string] $Architecture
)

$ErrorActionPreference = 'Stop'
$bundlePath = (Resolve-Path -LiteralPath $Bundle).Path
$output = [IO.Path]::GetFullPath($OutputDirectory, $PWD.Path)
$target = Join-Path $output 'installed'
$cli = Join-Path $bundlePath 'cli/RelaxPack.Cli.exe'
$engine = Join-Path $bundlePath 'engine/RelaxPack.Bootstrapper.exe'
$project = Join-Path $bundlePath 'example/project.json'

if (Test-Path -LiteralPath $output) { throw 'Choose a fresh tools acceptance directory.' }
$result = & $cli compile $project $engine (Join-Path $output 'package') | ConvertFrom-Json
if ($LASTEXITCODE) { throw 'The published CLI failed to compile the bundled example.' }
$setup = $result.artifacts[0]
$inspection = & $cli inspect --package $setup --sha256 $result.artifactDetails[0].sha256 | ConvertFrom-Json
if ($LASTEXITCODE -or $inspection.engineArchitecture -cne $Architecture) { throw 'Unexpected bundled engine architecture.' }

& $setup --silent --directory $target
if ($LASTEXITCODE -or !(Test-Path -LiteralPath (Join-Path $target 'hello.cmd') -PathType Leaf)) {
    throw 'Bundled setup failed to install.'
}
& $setup --silent --directory $target --uninstall
if ($LASTEXITCODE -or (Test-Path -LiteralPath $target)) { throw 'Bundled setup failed to uninstall.' }
"PASS $Architecture tool bundle compile, verification, silent install and uninstall."
