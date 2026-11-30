$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$revision = '9924b454794e00237192c799b7d07d9c7b00af2e'
$source = Join-Path $root 'build/ice-libjuice'
$output = Join-Path $root 'build/ice-libjuice-windows'
Push-Location $root
try {
    if (!(Test-Path -LiteralPath $source)) {
        git clone --depth 1 --branch v1.7.6 https://github.com/paullouisageneau/libjuice.git $source
        if ($LASTEXITCODE) { throw 'libjuice fetch failed.' }
    }
    $commit = git -C $source rev-parse HEAD
    $changes = git -C $source status --porcelain
    if ($LASTEXITCODE -or $commit -cne $revision -or $changes) { throw 'Expected an unmodified libjuice v1.7.6 checkout.' }

    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    $installation = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (!$installation) { throw 'Install Visual Studio C++ Build Tools, CMake, Ninja and the Windows SDK.' }
    $cmake = Join-Path $installation 'Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe'
    $ninja = Join-Path $installation 'Common7\IDE\CommonExtensions\Microsoft\CMake\Ninja\ninja.exe'
    $vcvars = Join-Path $installation 'VC\Auxiliary\Build\vcvars64.bat'
    $script = Join-Path $root 'build/build-ice-native.cmd'
    $log = Join-Path $root 'build/build-ice-native.log'
    @('@echo off',
        "call `"$vcvars`" >nul || exit /b 1",
        "`"$cmake`" -S `"$source`" -B `"$output`" -G Ninja -DCMAKE_MAKE_PROGRAM=`"$ninja`" -DCMAKE_BUILD_TYPE=Release -DNO_TESTS=ON || exit /b 1",
        "`"$cmake`" --build `"$output`" --parallel || exit /b 1") | Set-Content -LiteralPath $script -Encoding ASCII
    & $env:ComSpec /c $script *> $log
    if ($LASTEXITCODE -or !(Test-Path -LiteralPath (Join-Path $output 'juice.dll'))) {
        Get-Content -LiteralPath $log -Tail 30
        throw 'libjuice build failed.'
    }
    Copy-Item -LiteralPath (Join-Path $source 'LICENSE') -Destination (Join-Path $output 'libjuice-LICENSE')
    Write-Output (Join-Path $output 'juice.dll')
}
finally { Pop-Location }
