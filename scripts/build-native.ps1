param([string]$BuildDirectory = 'build/native')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
. "$PSScriptRoot/Build.Windows.ps1"
$tools = Get-RelaxDeskToolchain
$cmake = $tools.CMake
$build = Join-Path $root $BuildDirectory
$source = Join-Path $root 'src/RelaxDesk.Native'

$configure = Invoke-RelaxDeskProcess $cmake @('-S', $source, '-B', $build, '-A', 'x64')
if ($configure.ExitCode) {
    # Some Build Tools installations are not recognized by CMake's
    # Visual Studio generator even though the compiler works. Keep the stable
    # managed build contract and fall back to Ninja under that toolchain.
    Write-Warning ('Visual Studio CMake generator failed; retrying the native build with Ninja under vcvars64. ' + $configure.Output.Trim())
    $ninjaBuild = "$build-ninja"
    $fallback = Invoke-RelaxDeskNinja $tools $source $ninjaBuild
    if ($fallback.ExitCode) { Write-Host $fallback.Output; throw 'Native build failed (Ninja fallback).' }
    $release = Join-Path $build 'Release'
    New-Item -ItemType Directory -Force $release | Out-Null
    foreach ($name in @('RelaxDesk.Native.dll', 'RelaxDesk.NativeProbe.exe')) {
        $artifact = Join-Path $ninjaBuild $name
        if (!(Test-Path -LiteralPath $artifact)) { throw "Ninja native output missing: $name" }
        Copy-Item -LiteralPath $artifact -Destination (Join-Path $release $name) -Force
    }
    return
}
$buildResult = Invoke-RelaxDeskProcess $cmake @('--build', $build, '--config', 'Release', '--parallel')
if ($buildResult.ExitCode) { Write-Host $buildResult.Output; throw 'Native build failed' }
