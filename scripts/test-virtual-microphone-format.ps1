param(
    [string]$SdkIncludeDirectory = "${env:ProgramFiles(x86)}\Windows Kits\10\Include\10.0.26100.0"
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$sdk = (Resolve-Path -LiteralPath $SdkIncludeDirectory).Path
$shared = Join-Path $sdk 'shared'
$um = Join-Path $sdk 'um'
if (!(Test-Path (Join-Path $shared 'ksmedia.h')) -or !(Test-Path (Join-Path $um 'windows.h'))) {
    throw 'The selected Windows SDK include directory does not contain the shared audio headers.'
}
$vswhere = "${env:ProgramFiles(x86)}/Microsoft Visual Studio/Installer/vswhere.exe"
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Install the Visual Studio C++ x64 build tools.' }
$vcvars = Join-Path $vs 'VC/Auxiliary/Build/vcvars64.bat'
$output = Join-Path $root 'build/microphone-driver'
New-Item -ItemType Directory -Force -Path $output | Out-Null
$commandFile = Join-Path $output ('run-format-checks-' + [Guid]::NewGuid().ToString('N') + '.cmd')
@('@echo off',
  ('call "{0}" >nul || exit /b 1' -f $vcvars),
  ('cl /nologo /std:c++20 /EHsc /W4 /WX /O2 /I"{0}" /I"{1}" /Fo:build\microphone-driver\capture_format_checks.obj /Fe:build\microphone-driver\capture_format_checks.exe src\RelaxDesk.VirtualMicrophone\capture_format_checks.cpp || exit /b 1' -f $shared, $um)) |
    Set-Content -LiteralPath $commandFile -Encoding ascii
Push-Location -LiteralPath $root
try {
    & $env:ComSpec /d /c $commandFile
    if ($LASTEXITCODE) { throw 'Virtual microphone format checks could not be built.' }
    & (Join-Path $output 'capture_format_checks.exe')
    if ($LASTEXITCODE) { throw 'Virtual microphone format checks failed.' }
} finally {
    Pop-Location
    Remove-Item -LiteralPath $commandFile -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath (Join-Path $output 'capture_format_checks.obj') -Force -ErrorAction SilentlyContinue
}
