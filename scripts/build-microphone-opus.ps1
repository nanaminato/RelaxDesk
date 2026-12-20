param([string]$SourceDirectory = 'build/opus/source', [string]$BuildDirectory = 'build/opus/codec')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$source = (Resolve-Path -LiteralPath (Join-Path $root $SourceDirectory)).Path
$output = [IO.Path]::GetFullPath((Join-Path $root $BuildDirectory))
if (!$output.StartsWith($root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Opus build directory must be inside the repository.'
}
$revision = & git -C $source rev-parse HEAD
if ($LASTEXITCODE -or $revision -ne '22244de5a79bd1d6d623c32e72bf1954b56235be') {
    throw 'Check out the official Xiph libopus v1.6.1 source before building.'
}
$changed = & git -C $source status --porcelain
if ($LASTEXITCODE -or $changed) { throw 'The Opus checkout must be clean.' }

. "$PSScriptRoot/Build.Windows.ps1"
$tools = Get-RelaxDeskToolchain
$options = '-DOPUS_BUILD_SHARED_LIBRARY=ON -DOPUS_BUILD_TESTING=OFF -DOPUS_BUILD_PROGRAMS=OFF -DOPUS_STATIC_RUNTIME=ON'
$result = Invoke-RelaxDeskNinja $tools $source $output $options '--target opus'
if ($result.ExitCode) { Write-Host $result.Output; throw 'Opus build failed.' }
Copy-Item -LiteralPath (Join-Path $source 'COPYING') -Destination (Join-Path $output 'OPUS-COPYING.txt') -Force
Write-Host "[OK] Opus: $output"
