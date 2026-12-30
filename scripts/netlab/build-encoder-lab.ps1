#Requires -Version 7.2
# Build a private Host for the synthetic Android fixture only. Never stage this
# binary or its FFmpeg dependencies into the desktop or installer outputs.
param([string]$FfmpegArchive)
$ErrorActionPreference = 'Stop'
Push-Location (Join-Path $PSScriptRoot '../..')
try {
    . ./scripts/Build.Windows.ps1
    . ./scripts/Build.Dependencies.ps1
    $cmake = (Get-RelaxDeskToolchain).CMake
    $ff = Resolve-RelaxDeskFFmpeg "$PWD/build/dependencies" $FfmpegArchive
    $tools = "$PWD/build/qsv-lab-sdk"
    $root = "$tools/ffmpeg-$($ff.Version)-full_build-shared"
    Expand-Archive -LiteralPath $ff.Archive -DestinationPath $tools -Force
    $native = "$PWD/build/native-qsv-lab"
    $output = "$PWD/build/video-lab-host"
    & $cmake -S src/RelaxDesk.Native -B $native -A x64 -DRELAXDESK_VIDEO_LAB=ON "-DRELAXDESK_QSV_LAB_ROOT=$root"
    if ($LASTEXITCODE) { throw 'Video lab configuration failed' }
    & $cmake --build $native --config Release --target RelaxDesk.Native --parallel
    if ($LASTEXITCODE) { throw 'Video lab native build failed' }
    $binary = "$native/Release/RelaxDesk.Native.dll"
    dotnet build src/RelaxDesk.Host -c Release -o $output "-p:RelaxDeskNativePath=$binary"
    if ($LASTEXITCODE -or (Get-FileHash "$output/RelaxDesk.Native.dll").Hash -ne (Get-FileHash $binary).Hash) {
        throw 'Video lab Host build failed or native library mismatch'
    }
    foreach ($dll in 'avcodec-63.dll','avutil-61.dll','swresample-7.dll','swscale-10.dll') {
        Copy-Item -LiteralPath "$root/bin/$dll" -Destination $output
    }
    $notices = "$output/ThirdParty/FFmpeg"
    [void][IO.Directory]::CreateDirectory($notices)
    Copy-Item -LiteralPath "$root/LICENSE","$root/README.txt" -Destination $notices
    Write-Host "Local synthetic lab only: $output"
} finally {
    Pop-Location
}
