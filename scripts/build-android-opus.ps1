param(
    [Parameter(Mandatory)] [string]$NdkDirectory,
    [ValidateSet('arm64-v8a', 'x86_64')] [string]$Abi = 'arm64-v8a',
    [string]$CMake = 'cmake',
    [string]$Ninja = 'ninja'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$source = Join-Path $root 'build/opus/source'
$revision = & git -C $source rev-parse HEAD
if ($LASTEXITCODE -or $revision -ne '22244de5a79bd1d6d623c32e72bf1954b56235be') {
    throw 'Check out official Xiph libopus v1.6.1 in build/opus/source.'
}
$changed = & git -C $source status --porcelain
if ($LASTEXITCODE -or $changed) { throw 'The Opus checkout must be clean.' }

$toolchain = (Resolve-Path (Join-Path $NdkDirectory 'build/cmake/android.toolchain.cmake')).Path
$build = Join-Path $root "build/android-native-build/$Abi/opus"
$stage = Join-Path $root "build/android-native/$Abi"
$options = @(
    "-DCMAKE_MAKE_PROGRAM=$Ninja", "-DCMAKE_TOOLCHAIN_FILE=$toolchain", "-DANDROID_ABI=$Abi",
    '-DANDROID_PLATFORM=android-29', '-DCMAKE_BUILD_TYPE=Release',
    '-DCMAKE_SHARED_LINKER_FLAGS=-Wl,-z,max-page-size=16384',
    '-DOPUS_BUILD_SHARED_LIBRARY=ON', '-DOPUS_BUILD_TESTING=OFF', '-DOPUS_BUILD_PROGRAMS=OFF'
)
& $CMake -S $source -B $build -G Ninja @options
if ($LASTEXITCODE) { throw 'Android Opus configure failed.' }
& $CMake --build $build --target opus --parallel
if ($LASTEXITCODE) { throw 'Android Opus build failed.' }
New-Item -ItemType Directory -Force (Join-Path $stage 'notices') | Out-Null
Copy-Item -LiteralPath (Join-Path $build 'libopus.so') -Destination $stage -Force
Copy-Item -LiteralPath (Join-Path $source 'COPYING') -Destination (Join-Path $stage 'notices/OPUS-COPYING.txt') -Force
