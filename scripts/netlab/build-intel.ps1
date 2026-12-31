#Requires -Version 7.2
# Opt-in experiment. Do not overwrite the desktop build or installer inputs.
param([string]$FfmpegArchive, [switch]$NativeOnly)
$ErrorActionPreference = 'Stop'
Push-Location (Join-Path $PSScriptRoot '../..')
try {
    . ./scripts/Build.Windows.ps1
    . ./scripts/Build.Dependencies.ps1
    $cmake = (Get-RelaxDeskToolchain).CMake
    $source = "$PWD/build/libvpl-2.18"
    $sdk = "$PWD/build/vpl-sdk"
    $build = "$PWD/build/vpl-static"
    $commit = '614c133fb0996eb3058af8ad297cbe7c8db01b31'
    if (!(Test-Path -LiteralPath $source)) {
        git clone --depth 1 --branch v2.18.0 https://github.com/intel/libvpl.git $source
        if ($LASTEXITCODE) { throw 'Could not download the Intel dispatcher' }
    }
    $revision = git -C $source rev-parse HEAD
    if ($LASTEXITCODE -or $revision -cne $commit) { throw 'Unexpected libvpl revision' }
    $changes = git -C $source status --porcelain
    if ($LASTEXITCODE -or $changes) { throw 'Use an unmodified libvpl checkout' }
    # CMP0091 must be in effect before the dispatcher's first project().
    & $cmake -S $source -B $build -A x64 -DCMAKE_POLICY_DEFAULT_CMP0091=NEW '-DCMAKE_CXX_FLAGS_RELEASE=/O2 /Ob2 /DNDEBUG' `
        '-DCMAKE_C_FLAGS_RELEASE=/O2 /Ob2 /DNDEBUG' -DBUILD_SHARED_LIBS=OFF -DBUILD_EXAMPLES=OFF `
        -DUSE_MSVC_STATIC_RUNTIME=ON "-DCMAKE_INSTALL_PREFIX=$sdk"
    if ($LASTEXITCODE) { throw 'libvpl configuration failed' }
    & $cmake --build $build --target INSTALL --config Release --parallel
    if ($LASTEXITCODE) { throw 'libvpl build failed' }

    $ffRoot = ''
    $suffix = if ($NativeOnly) { '-vpl' } else { '' }
    if (!$NativeOnly) {
        $ff = Resolve-RelaxDeskFFmpeg "$PWD/build/dependencies" $FfmpegArchive
        $tools = "$PWD/build/qsv-lab-sdk"
        $ffRoot = "$tools/ffmpeg-$($ff.Version)-full_build-shared"
        Expand-Archive -LiteralPath $ff.Archive -DestinationPath $tools -Force
    }
    $native = "$PWD/build/native-intel$suffix"
    & $cmake -S src/RelaxDesk.Native -B $native -A x64 "-DRELAXDESK_VPL_SDK=$sdk" "-DRELAXDESK_FFMPEG_SDK=$ffRoot"
    if ($LASTEXITCODE) { throw 'Intel native configuration failed' }
    & $cmake --build $native --config Release --target RelaxDesk.Native --parallel
    if ($LASTEXITCODE) { throw 'Intel native build failed' }
    $binary = "$native/Release/RelaxDesk.Native.dll"
    foreach ($role in 'Host','Tests') {
        $out = "$PWD/build/intel-$($role.ToLowerInvariant())$suffix"
        $options = @()
        if ($role -eq 'Tests') { $options += '-p:RelaxDeskIceTests=true' }
        dotnet build "src/RelaxDesk.$role" -c Release -o $out "-p:RelaxDeskNativePath=$binary" @options
        if ($LASTEXITCODE -or (Get-FileHash "$out/RelaxDesk.Native.dll").Hash -ne (Get-FileHash $binary).Hash) {
            throw "Intel $role build failed or native mismatch"
        }
        $notices = "$out/ThirdParty/oneVPL"
        [void][IO.Directory]::CreateDirectory($notices)
        Copy-Item "$sdk/share/vpl/licensing/*.txt" -Destination $notices
        if (!$NativeOnly) {
            $notices = "$out/ThirdParty/FFmpeg"
            [void][IO.Directory]::CreateDirectory($notices)
            Copy-Item -LiteralPath "$ffRoot/LICENSE","$ffRoot/README.txt" -Destination $notices
            [void][IO.Directory]::CreateDirectory("$out/ffmpeg-shared")
            foreach ($dll in 'avcodec-63.dll','avutil-61.dll','swresample-7.dll','swscale-10.dll') {
                Copy-Item -LiteralPath "$ffRoot/bin/$dll" -Destination "$out/ffmpeg-shared"
            }
        }
        Write-Host "Local Intel $role build: $out"
    }
} finally {
    Pop-Location
}
