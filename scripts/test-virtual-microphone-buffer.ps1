param([string]$FixturePath)

$ErrorActionPreference = 'Stop'
if ($FixturePath) {
    $fixture = Get-Item -LiteralPath $FixturePath
    if ($fixture.PSIsContainer) { throw 'The microphone fixture must be a file.' }
}
$root = Split-Path $PSScriptRoot -Parent
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Install the Visual Studio C++ x64 build tools.' }
$vcvars = Join-Path $vs 'VC/Auxiliary/Build/vcvars64.bat'
$output = Join-Path $root 'build/microphone-driver'
New-Item -ItemType Directory -Force -Path $output | Out-Null
$commandFile = Join-Path $output ('run-checks-' + [Guid]::NewGuid().ToString('N') + '.cmd')
@('@echo off',
    ('call "{0}" >nul || exit /b 1' -f $vcvars),
    'cl /nologo /std:c++20 /EHsc /W4 /WX /O2 /Fo:build\microphone-driver\capture_buffer_checks.obj /Fe:build\microphone-driver\capture_buffer_checks.exe src\RelaxDesk.VirtualMicrophone\capture_buffer_checks.cpp || exit /b 1') | Set-Content -LiteralPath $commandFile -Encoding ascii
Push-Location -LiteralPath $root
try {
    & $env:ComSpec /d /c $commandFile
    if ($LASTEXITCODE) { throw 'Virtual microphone buffer checks could not be built.' }
    $runner = Join-Path $output 'capture_buffer_checks.exe'
    if ($FixturePath) { & $runner $fixture.FullName }
    else { & $runner }
    if ($LASTEXITCODE) { throw 'Virtual microphone buffer checks failed.' }
}
finally {
    Pop-Location
    Remove-Item -LiteralPath $commandFile -Force
}
