<#
.SYNOPSIS
Assembles RelaxPack CLI, Studio, bootstrapper and example into a Windows tools bundle.
.PARAMETER Engine
Path to the previously published bootstrapper. Defaults to out/engine/RelaxPack.Bootstrapper.exe under RelaxPack.
.PARAMETER Runtime
Windows architecture. Must match the bootstrapper. Defaults to win-x64.
.PARAMETER OutputDirectory
Fresh bundle directory. Defaults to out/tools-<runtime> under RelaxPack, with a -self-contained suffix when applicable.
.PARAMETER SelfContained
Includes the .NET runtime with CLI and Studio.
.EXAMPLE
./publish-tools.ps1 -Runtime win-x64 -Engine out/engine/RelaxPack.Bootstrapper.exe
#>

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
$output = [IO.Path]::GetFullPath($OutputDirectory, $PWD.Path)
if (Test-Path -LiteralPath $output) { throw "Tools output already exists: $output. Choose a fresh -OutputDirectory." }

Write-Host "== Validate RelaxPack bootstrapper ($Runtime) =="
if (!(Test-Path -LiteralPath $Engine -PathType Leaf)) {
    throw "Bootstrapper not found: $Engine. Run publish-engine.ps1 -Runtime $Runtime or supply -Engine."
}
$enginePath = (Get-Item -LiteralPath $Engine).FullName

$expectedMachine = if ($Runtime -eq 'win-arm64') { 'Arm64' } else { 'Amd64' }
$image = [IO.File]::OpenRead($enginePath)
try {
    $reader = [System.Reflection.PortableExecutable.PEReader]::new($image)
    try {
        $machine = $reader.PEHeaders.CoffHeader.Machine
        if (!$reader.PEHeaders.PEHeader -or $machine.ToString() -cne $expectedMachine) {
            throw "Bootstrapper PE machine $machine in $enginePath does not match $Runtime. Publish the engine with the same -Runtime."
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
    Write-Host "== Publish RelaxPack $tool ($Runtime, self-contained=$containment) to $destination =="
    dotnet publish $project -c Release -r $Runtime --self-contained $containment -p:DebugType=None -o $destination
    if ($LASTEXITCODE) { throw "RelaxPack $tool publish failed (exit $LASTEXITCODE). Check dotnet publish output for $project. Use a fresh output directory after fixing the failure." }
}

Write-Host "== Assemble RelaxPack tools bundle at $output =="
$engineFolder = [IO.Directory]::CreateDirectory((Join-Path $output 'engine')).FullName
Copy-Item -LiteralPath $enginePath -Destination (Join-Path $engineFolder 'RelaxPack.Bootstrapper.exe')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'examples/files') -Destination (Join-Path $output 'example') -Recurse
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'skills/relaxpack/SKILL.md') -Destination $output
