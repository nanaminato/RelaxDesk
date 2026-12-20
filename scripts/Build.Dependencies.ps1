# Shared media inputs for Windows development and release builds.
function Resolve-RelaxDeskOpus([string]$OpusDirectory, [string]$DependencyCacheDirectory) {
    if (!$OpusDirectory) {
        $cached = Join-Path $DependencyCacheDirectory 'opus-codec'
        if (!(Test-Path -LiteralPath $cached)) { return }
        $OpusDirectory = $cached
    }
    foreach ($asset in 'opus.dll', 'OPUS-COPYING.txt') {
        if (!(Test-Path -LiteralPath (Join-Path $OpusDirectory $asset) -PathType Leaf)) {
            throw "Missing Opus build asset: $OpusDirectory/$asset"
        }
    }
    return (Resolve-Path -LiteralPath $OpusDirectory).ProviderPath
}

function Resolve-RelaxDeskFFmpeg([string]$DependencyCacheDirectory, [string]$FfmpegArchive, [switch]$CheckOnly) {
    $ffmpegVersion = '9.1'
    $ffmpegHash = 'D010A19B78D5EAE62DCA8D4C7F195ACD56DAE8ED6FB85F72821EDD9437DA2898'
    if (!$FfmpegArchive) {
        $archiveName = "ffmpeg-$ffmpegVersion-full_build-shared.zip"
        $FfmpegArchive = Join-Path $DependencyCacheDirectory $archiveName
        if (!(Test-Path -LiteralPath $FfmpegArchive -PathType Leaf)) {
            if ($CheckOnly) { Write-Host "Will download $archiveName on first build."; return }
            [void][IO.Directory]::CreateDirectory((Split-Path -Parent $FfmpegArchive))
            $sources = @(
                "https://github.com/GyanD/codexffmpeg/releases/download/$ffmpegVersion/$archiveName"
                "https://www.gyan.dev/ffmpeg/builds/packages/$archiveName"
            )
            $downloadErrors = [Collections.Generic.List[Exception]]::new()
            foreach ($source in $sources) {
                $download = "$FfmpegArchive.$([Guid]::NewGuid().ToString('N')).download"
                try {
                    Invoke-WebRequest -Uri $source -OutFile $download
                    if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -cne $ffmpegHash) { throw 'FFmpeg archive SHA-256 mismatch' }
                    try { Move-Item -LiteralPath $download -Destination $FfmpegArchive }
                    catch {
                        if (!(Test-Path -LiteralPath $FfmpegArchive -PathType Leaf) -or
                            (Get-FileHash -LiteralPath $FfmpegArchive -Algorithm SHA256).Hash -cne $ffmpegHash) { throw }
                    }
                    break
                } catch {
                    $downloadErrors.Add($_.Exception)
                    Write-Warning "Could not obtain the reviewed FFmpeg shared archive from $(([uri]$source).Host)."
                } finally {
                    if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download }
                }
            }
            if (!(Test-Path -LiteralPath $FfmpegArchive -PathType Leaf)) {
                throw [AggregateException]::new('Could not download the reviewed FFmpeg shared archive. Supply it with -FfmpegArchive.', $downloadErrors)
            }
        }
    }
    if ((Get-FileHash -LiteralPath $FfmpegArchive -Algorithm SHA256).Hash -cne $ffmpegHash) { throw 'Use the reviewed FFmpeg 9.1 Shared archive' }
    return @{ Archive = $FfmpegArchive; Version = $ffmpegVersion }
}

function Copy-RelaxDeskMedia($FFmpeg, [string]$IceDirectory, [string]$OpusDirectory,
                            [string]$Package, [ValidateSet('Host','Viewer')][string]$Role) {
    $ffmpegVersion = $FFmpeg.Version
    $ffmpegArchive = $FFmpeg.Archive
    $iceVersion = '1.7.6'
    $codec = Join-Path $package "$role/ffmpeg-shared"
    $codecNotices = Join-Path $package 'ThirdParty/FFmpeg'
    [void][IO.Directory]::CreateDirectory($codec)
    [void][IO.Directory]::CreateDirectory($codecNotices)
    $ffmpegZip = [IO.Compression.ZipFile]::OpenRead($FfmpegArchive)
    try {
        $prefix = "ffmpeg-$ffmpegVersion-full_build-shared"
        $dllMembers = @('bin/avcodec-63.dll', 'bin/avutil-61.dll', 'bin/swresample-7.dll', 'bin/swscale-10.dll')
        $members = $dllMembers
        if (!(Test-Path -LiteralPath (Join-Path $codecNotices 'LICENSE'))) { $members += 'LICENSE', 'README.txt' }
        foreach ($member in $members) {
            $entry = $ffmpegZip.GetEntry("$prefix/$member")
            if (!$entry) { throw "Missing FFmpeg shared archive member: $member" }
            $destination = if ($member.StartsWith('bin/')) { $codec } else { $codecNotices }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $destination ([IO.Path]::GetFileName($member))), $false)
        }
    } finally { $ffmpegZip.Dispose() }
    if($iceDirectory){
        Copy-Item -LiteralPath (Join-Path $iceDirectory 'juice.dll') -Destination (Join-Path $package $role)
        if ($role -eq 'Host') {
            Copy-Item -LiteralPath (Join-Path $iceDirectory 'juice.dll') -Destination (Join-Path $package 'HostUi')
        }
        $iceNotices=Join-Path $package "ThirdParty/libjuice-$iceVersion"
        [void][IO.Directory]::CreateDirectory($iceNotices)
        Copy-Item -LiteralPath (Join-Path $iceDirectory 'libjuice-LICENSE') -Destination (Join-Path $iceNotices 'LICENSE')
        'https://github.com/paullouisageneau/libjuice/tree/9924b454794e00237192c799b7d07d9c7b00af2e' |
            Set-Content -LiteralPath (Join-Path $iceNotices 'SOURCE.txt') -Encoding ascii
    }
    if ($OpusDirectory) {
        Copy-Item -LiteralPath (Join-Path $OpusDirectory 'opus.dll') -Destination (Join-Path $package $role)
        $opusNotices = Join-Path $package 'ThirdParty/Opus'
        [void][IO.Directory]::CreateDirectory($opusNotices)
        Copy-Item -LiteralPath (Join-Path $OpusDirectory 'OPUS-COPYING.txt') -Destination $opusNotices
    }
}
