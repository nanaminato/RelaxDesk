#Requires -Version 7.0
[CmdletBinding()]
param(
    [string] $Engine = (Join-Path $PSScriptRoot 'out/engine/RelaxPack.Bootstrapper.exe'),
    [string] $OutputDirectory,
    [ValidateSet('win-x64', 'win-arm64')][string] $Runtime = 'win-x64',
    [switch] $SelfContained
)

$ErrorActionPreference = 'Stop'
$suffix = if ($SelfContained) { '-self-contained' } else { '' }
if (!$OutputDirectory) { $OutputDirectory = Join-Path $PSScriptRoot "out/tools-$Runtime$suffix" }
$containment = if ($SelfContained) { 'true' } else { 'false' }
$enginePath = (Get-Item -LiteralPath $Engine).FullName
$output = [IO.Path]::GetFullPath($OutputDirectory, $PWD.Path)
if (Test-Path -LiteralPath $output) { throw 'Choose a fresh tools output directory.' }

$expectedMachine = if ($Runtime -eq 'win-arm64') { 'Arm64' } else { 'Amd64' }
$image = [IO.File]::OpenRead($enginePath)
try {
    $reader = [System.Reflection.PortableExecutable.PEReader]::new($image)
    try {
        $machine = $reader.PEHeaders.CoffHeader.Machine
        if (!$reader.PEHeaders.PEHeader -or $machine.ToString() -cne $expectedMachine) {
            throw "Bootstrapper architecture $machine does not match $Runtime. Publish the engine with the same -Runtime."
        }
    } finally {
        $reader.Dispose()
    }
} finally {
    $image.Dispose()
}

foreach ($tool in 'Cli', 'Studio') {
    $project = Join-Path $PSScriptRoot "src/RelaxPack.$tool/RelaxPack.$tool.csproj"
    $destination = Join-Path $output $tool.ToLowerInvariant()
    dotnet publish $project -c Release -r $Runtime --self-contained $containment -p:DebugType=None -o $destination
    if ($LASTEXITCODE) { throw "RelaxPack $tool publish failed ($LASTEXITCODE)." }
}

$engineFolder = [IO.Directory]::CreateDirectory((Join-Path $output 'engine')).FullName
Copy-Item -LiteralPath $enginePath -Destination (Join-Path $engineFolder 'RelaxPack.Bootstrapper.exe')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'examples/files') -Destination (Join-Path $output 'example') -Recurse
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'skills/relaxpack/SKILL.md') -Destination $output
