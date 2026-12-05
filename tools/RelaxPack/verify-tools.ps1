#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Bundle,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory)][ValidateSet('x64', 'arm64')][string] $Architecture,
    [switch] $SelfContained
)

$ErrorActionPreference = 'Stop'
$bundlePath = (Resolve-Path -LiteralPath $Bundle).Path
$output = [IO.Path]::GetFullPath($OutputDirectory, $PWD.Path)
$target = Join-Path $output 'installed'
$cli = Join-Path $bundlePath 'cli/RelaxPack.Cli.exe'
$project = Join-Path $bundlePath 'example/project.json'

if (Test-Path -LiteralPath $output) { throw 'Choose a fresh tools acceptance directory.' }
foreach ($tool in 'cli', 'studio') {
    $hasRuntime = Test-Path -LiteralPath (Join-Path $bundlePath "$tool/coreclr.dll") -PathType Leaf
    if ($hasRuntime -ne $SelfContained.IsPresent) { throw "Unexpected runtime bundling for $tool." }
}
$capabilities = & $cli capabilities | ConvertFrom-Json
if ($LASTEXITCODE -or $capabilities.contractVersion -ne 1 -or !$capabilities.bundledBootstrapperDiscovery) {
    throw 'The published CLI did not report bundle capabilities.'
}
$generated = Join-Path $output 'generated.json'
$null = [IO.Directory]::CreateDirectory($output)
$null = & $cli init $generated (Join-Path $bundlePath 'example/payload')
if ($LASTEXITCODE) { throw 'The published CLI failed to initialize the plain payload.' }
$null = & $cli validate $generated
if ($LASTEXITCODE) { throw 'The generated configuration failed validation.' }
$plan = & $cli plan --deployment $generated | ConvertFrom-Json
if ($LASTEXITCODE -or !$plan) { throw 'The generated configuration failed deployment planning.' }
$generatedResult = & $cli compile $generated (Join-Path $output 'generated-package') | ConvertFrom-Json
if ($LASTEXITCODE -or !(Test-Path -LiteralPath $generatedResult.artifactDetails[0].path -PathType Leaf)) {
    throw 'The published CLI failed to compile the generated configuration.'
}
$result = & $cli compile $project (Join-Path $output 'package') | ConvertFrom-Json
if ($LASTEXITCODE) { throw 'The published CLI failed to compile the bundled example.' }
$setup = $result.artifacts[0]
$inspection = & $cli inspect --package $setup --sha256 $result.artifactDetails[0].sha256 | ConvertFrom-Json
if ($LASTEXITCODE -or $inspection.engineArchitecture -cne $Architecture) { throw 'Unexpected bundled engine architecture.' }

$portable = @($result.artifactDetails | Where-Object path -Like '*-portable.zip')
if ($portable.Count -ne 1 -or (Get-FileHash -LiteralPath $portable[0].path).Hash -ine $portable[0].sha256) {
    throw 'The bundled example did not produce the expected portable ZIP.'
}
$expanded = Join-Path $output 'portable'
Expand-Archive -LiteralPath $portable[0].path -DestinationPath $expanded
$portableProgram = Join-Path $expanded 'hello.cmd'
$bundledProgram = Join-Path $bundlePath 'example/payload/hello.cmd'
if ((Get-FileHash -LiteralPath $portableProgram).Hash -cne (Get-FileHash -LiteralPath $bundledProgram).Hash) {
    throw 'The extracted portable program differs from the bundled example.'
}
$message = & $portableProgram
if ($LASTEXITCODE -or $message -cne 'Hello from a plain Windows program.') { throw 'Portable program did not run as expected.' }

& $setup --silent --directory $target
if ($LASTEXITCODE -or !(Test-Path -LiteralPath (Join-Path $target 'hello.cmd') -PathType Leaf)) {
    throw 'Bundled setup failed to install.'
}
& $setup --silent --directory $target --uninstall
if ($LASTEXITCODE -or (Test-Path -LiteralPath $target)) { throw 'Bundled setup failed to uninstall.' }
"PASS $Architecture tool bundle compile, portable launch, verification, silent install and uninstall."
