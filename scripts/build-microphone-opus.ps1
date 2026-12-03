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

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Install the Visual Studio C++ x64 build tools.' }
New-Item -ItemType Directory -Force -Path $output | Out-Null
$script = Join-Path $output ('build-opus-' + [Guid]::NewGuid().ToString('N') + '.cmd')
$env:RELAXDESK_OPUS_SOURCE = $source
$env:RELAXDESK_OPUS_OUTPUT = $output
$env:RELAXDESK_OPUS_VCVARS = Join-Path $vs 'VC/Auxiliary/Build/vcvars64.bat'
$env:RELAXDESK_OPUS_CMAKE = Join-Path $vs 'Common7/IDE/CommonExtensions/Microsoft/CMake/CMake/bin/cmake.exe'
$env:RELAXDESK_OPUS_NINJA = Join-Path $vs 'Common7/IDE/CommonExtensions/Microsoft/CMake/Ninja/ninja.exe'
@'
@echo off
call "%RELAXDESK_OPUS_VCVARS%" >nul || exit /b 1
"%RELAXDESK_OPUS_CMAKE%" -S "%RELAXDESK_OPUS_SOURCE%" -B "%RELAXDESK_OPUS_OUTPUT%" -G Ninja -DCMAKE_BUILD_TYPE=Release "-DCMAKE_MAKE_PROGRAM=%RELAXDESK_OPUS_NINJA%" -DOPUS_BUILD_SHARED_LIBRARY=ON -DOPUS_BUILD_TESTING=OFF -DOPUS_BUILD_PROGRAMS=OFF -DOPUS_STATIC_RUNTIME=ON || exit /b 1
"%RELAXDESK_OPUS_CMAKE%" --build "%RELAXDESK_OPUS_OUTPUT%" --target opus --parallel || exit /b 1
'@ | Set-Content -LiteralPath $script -Encoding ascii
try {
    & $env:ComSpec /d /c $script
    if ($LASTEXITCODE) { throw 'Opus build failed.' }
    Copy-Item -LiteralPath (Join-Path $source 'COPYING') -Destination (Join-Path $output 'OPUS-COPYING.txt') -Force
}
finally {
    Remove-Item -LiteralPath $script -Force
    foreach ($name in @('SOURCE','OUTPUT','VCVARS','CMAKE','NINJA')) {
        Remove-Item -LiteralPath "Env:RELAXDESK_OPUS_$name" -ErrorAction SilentlyContinue
    }
}
