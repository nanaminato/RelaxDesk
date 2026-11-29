param([string]$BuildDirectory = 'build/native')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$installation = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$installation) { throw 'Install stable Visual Studio C++ Build Tools and Windows SDK.' }
$cmake = Join-Path $installation 'Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe'
$build = Join-Path $root $BuildDirectory
$source = Join-Path $root 'src/RelaxDesk.Native'

# Native tools write diagnostics to stderr. Capture both streams explicitly so
# an expected CMake generator failure is data, not a terminating PowerShell
# NativeCommandError, and can be retried.
function Quote-Native([string]$Value) {
    if ($Value -ne '' -and $Value -notmatch '[\s"]') { return $Value }
    return '"' + (($Value -replace '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"'
}
function Invoke-Native([string]$FilePath, [string[]]$Arguments) {
    $start = [System.Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $FilePath
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.Arguments = ($Arguments | ForEach-Object { Quote-Native $_ }) -join ' '
    $process = [System.Diagnostics.Process]::Start($start)
    try {
        $output = $process.StandardOutput.ReadToEnd()
        $errorText = $process.StandardError.ReadToEnd()
        $process.WaitForExit()
        return [pscustomobject]@{ ExitCode = $process.ExitCode; Output = $output + $errorText }
    } finally { $process.Dispose() }
}

$configure = Invoke-Native $cmake @('-S', $source, '-B', $build, '-A', 'x64')
if ($configure.ExitCode) {
    # Some preview Build Tools installations are not recognized by CMake's
    # Visual Studio generator even though the compiler works. Keep the stable
    # managed build contract and fall back to Ninja under that toolchain.
    Write-Warning ('Visual Studio CMake generator failed; retrying the native build with Ninja under vcvars64. ' + $configure.Output.Trim())
    $vcvars = Join-Path $installation 'VC\Auxiliary\Build\vcvars64.bat'
    $ninja = Join-Path $installation 'Common7\IDE\CommonExtensions\Microsoft\CMake\Ninja\ninja.exe'
    if (!(Test-Path -LiteralPath $vcvars) -or !(Test-Path -LiteralPath $ninja)) {
        throw 'Native configure failed and the Ninja fallback is unavailable.'
    }
    $ninjaBuild = "$build-ninja"
    $fallbackScript = Join-Path ([System.IO.Path]::GetTempPath()) ('relaxdesk-native-' + [guid]::NewGuid().ToString('N') + '.cmd')
    try {
        $lines = @(
            '@echo off',
            "call `"$vcvars`" >nul",
            "`"$cmake`" -S `"$source`" -B `"$ninjaBuild`" -G Ninja -DCMAKE_BUILD_TYPE=Release -DCMAKE_MAKE_PROGRAM=`"$ninja`" || exit /b 1",
            "`"$cmake`" --build `"$ninjaBuild`" --config Release --parallel || exit /b 1"
        )
        Set-Content -LiteralPath $fallbackScript -Value $lines -Encoding ASCII
        $fallback = Invoke-Native $env:ComSpec @('/c', $fallbackScript)
        if ($fallback.ExitCode) { Write-Host $fallback.Output; throw 'Native build failed (Ninja fallback).' }
    }
    finally { Remove-Item -LiteralPath $fallbackScript -Force -ErrorAction SilentlyContinue }
    $release = Join-Path $build 'Release'
    New-Item -ItemType Directory -Force $release | Out-Null
    foreach ($name in @('RelaxDesk.Native.dll', 'RelaxDesk.NativeProbe.exe')) {
        $artifact = Join-Path $ninjaBuild $name
        if (!(Test-Path -LiteralPath $artifact)) { throw "Ninja native output missing: $name" }
        Copy-Item -LiteralPath $artifact -Destination (Join-Path $release $name) -Force
    }
    return
}
$buildResult = Invoke-Native $cmake @('--build', $build, '--config', 'Release', '--parallel')
if ($buildResult.ExitCode) { Write-Host $buildResult.Output; throw 'Native build failed' }
