<#
.SYNOPSIS
Builds the Windows x64 Host and Viewer role ZIPs and checksum files from a clean committed checkout.
.PARAMETER OutputDirectory
Fresh directory under build/. Defaults to a timestamped directory under build/.
.PARAMETER NativeBuildDirectory
Native C++ build directory relative to the repository, default build/native-roles.
.PARAMETER SkipNativeBuild
Reuses RelaxDesk.Native.dll from the native build directory.
.PARAMETER StableRelease
Use the project version without a development build suffix.
.PARAMETER SelfContained
Includes the .NET runtime with the published Host and Viewer. Omit by default for framework-dependent role packages.
.PARAMETER FfmpegArchive
Local copy of the reviewed FFmpeg shared ZIP. Otherwise uses -DependencyCacheDirectory (or RELAXDESK_DEPENDENCY_CACHE / build/dependencies) or downloads it.
.PARAMETER DependencyCacheDirectory
Optional persistent directory outside build/ for caching downloaded FFmpeg shared ZIP and prebuilt Opus codec (also honors RELAXDESK_DEPENDENCY_CACHE).
.PARAMETER MsQuicOpenSslPackage
Optional reviewed OpenSSL MsQuic package. Mutually exclusive with -MsQuicSchannelPackage.
.PARAMETER MsQuicSchannelPackage
Optional reviewed Schannel MsQuic package. Mutually exclusive with -MsQuicOpenSslPackage.
.PARAMETER OpusDirectory
Optional Opus output containing opus.dll and OPUS-COPYING.txt. Required for the microphone driver input.
.PARAMETER MicrophoneDriverDirectory
Optional signed microphone driver input for the Host role. Requires -MicrophoneDriverCatalogSha256 and -OpusDirectory.
.PARAMETER MicrophoneDriverCatalogSha256
Reviewed catalog SHA-256 for -MicrophoneDriverDirectory.
.PARAMETER SkipIce
Omits the libjuice ICE runtime from the role ZIPs.
#>
param(
    [string] $OutputDirectory = '',
    [string] $NativeBuildDirectory = 'build/native-roles',
    [switch] $SkipNativeBuild,
    [string] $MsQuicOpenSslPackage = '',
    [string] $MsQuicSchannelPackage = '',
    [switch] $StableRelease,
    [switch] $SelfContained,
    [string] $FfmpegArchive = '',
    [string] $DependencyCacheDirectory = '',
    [string] $MicrophoneDriverDirectory = '',
    [string] $MicrophoneDriverCatalogSha256 = '',
    [string] $OpusDirectory = '',
    [switch] $SkipIce
)

$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
Push-Location $root
try {
    if ([bool]$MicrophoneDriverDirectory -ne [bool]$MicrophoneDriverCatalogSha256) { throw 'Supply both microphone driver directory and reviewed catalog SHA-256.' }
    if ($MicrophoneDriverDirectory -and !$OpusDirectory) { throw 'A microphone driver package requires the Opus build directory.' }
    if ($OpusDirectory) {
        $OpusDirectory = (Resolve-Path -LiteralPath $OpusDirectory).Path
        foreach ($asset in @('opus.dll', 'OPUS-COPYING.txt')) {
            if (!(Test-Path -LiteralPath (Join-Path $OpusDirectory $asset) -PathType Leaf)) { throw "Missing Opus build asset: $asset" }
        }
    }
    $env:DOTNET_CLI_HOME=Join-Path $root '.dotnet'
    $revision=& git rev-parse HEAD
    if($LASTEXITCODE){throw 'Source revision unavailable'}
    $changes=@(& git status --porcelain)
    if($LASTEXITCODE -or $changes.Count){throw 'Role packages require committed, clean source'}
    function Assert-PackageRevision {
        $head = & git rev-parse HEAD
        if ($LASTEXITCODE -or $head -cne $revision) { throw 'Source revision changed during role packaging' }
        $pending = @(& git status --porcelain)
        if ($LASTEXITCODE -or $pending.Count) { throw 'Source files changed during role packaging' }
    }
    $stamp=Get-Date -Format 'yyyyMMdd-HHmmss'
    $baseVersion = [version]([xml](Get-Content (Join-Path $root 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
    if ($StableRelease) {
        $version = $baseVersion.ToString(3)
        $fileVersion = "$version.0"
    } else {
        $version = "$baseVersion-roles.$stamp.g" + $revision.Substring(0,7)
        $fileVersion = $baseVersion.ToString(2) + '.' + (Get-Date -Format 'MMdd') + '.' + (Get-Date -Format 'HHmm')
    }
    if(!$OutputDirectory){$OutputDirectory='build/RelaxDesk-separated-win-x64-'+$stamp}
    $output=[IO.Path]::GetFullPath((Join-Path $root $OutputDirectory))
    if(!$output.StartsWith((Join-Path $root 'build')+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)){throw 'Role output must be a fresh directory inside repository/build'}
    if(Test-Path -LiteralPath $output){throw 'Output exists; packages and evidence are never overwritten'}
    [void][IO.Directory]::CreateDirectory($output)
    Write-Host "== Resolve RelaxDesk role dependencies for $output =="
    $quicProvider='schannel'
    $quicRuntimeSource='dotnet-runtime'
    $quicAssets=$null
    if($MsQuicOpenSslPackage -and $MsQuicSchannelPackage){throw 'Choose one MsQuic package'}
    if($MsQuicOpenSslPackage -or $MsQuicSchannelPackage){
        $quicRuntimeSource='microsoft-nuget'
        $quicSource=$MsQuicSchannelPackage
        $expectedHash='98C7B6AC85CC1A1DB4C40EACFA2D153ED4434595C2D3A8B182FCF8D9764BB6CA'
        $quicNotices=@('LICENSE')
        if($MsQuicOpenSslPackage){
            $quicProvider='openssl'
            $quicSource=$MsQuicOpenSslPackage
            $expectedHash='2DCCC0030B7B85408612F1E7B1442B494B8CAAADE445C2DC6478A6D62CE4579E'
            $quicNotices+='THIRD-PARTY-NOTICES'
        }
        $quicPackage=(Resolve-Path -LiteralPath $quicSource).Path
        if((Get-FileHash -LiteralPath $quicPackage -Algorithm SHA256).Hash -cne $expectedHash){
            throw "Use the reviewed MsQuic 2.5.13 package for $quicProvider"
        }
        dotnet nuget verify --all $quicPackage
        if($LASTEXITCODE){throw 'MsQuic package signature verification failed'}
        $quicAssets=Join-Path $output 'msquic-input'
        [void][IO.Directory]::CreateDirectory($quicAssets)
        $quicArchive=[IO.Compression.ZipFile]::OpenRead($quicPackage)
        try {
            foreach($asset in @('build/native/bin/x64/msquic.dll')+$quicNotices){
                $entry=$quicArchive.GetEntry($asset)
                if(!$entry){throw "Missing MsQuic package entry: $asset"}
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,(Join-Path $quicAssets ([IO.Path]::GetFileName($asset))),$false)
            }
        } finally {$quicArchive.Dispose()}
    }
    if(!$SkipNativeBuild){& "$PSScriptRoot/build-native.ps1" -BuildDirectory $NativeBuildDirectory}
    $native=Join-Path $root "$NativeBuildDirectory/Release/RelaxDesk.Native.dll"
    if(!(Test-Path -LiteralPath $native -PathType Leaf)){throw "Native DLL missing: $native. Check build-native.ps1 output or the directory passed to -NativeBuildDirectory."}
    $iceDirectory=$null
    $iceVersion=$null
    $iceHash=$null
    if(!$SkipIce){
        & "$PSScriptRoot/build-ice.ps1" | Out-Host
        $iceDirectory=Join-Path $root 'build/ice-libjuice-windows'
        $iceHash=(Get-FileHash -LiteralPath (Join-Path $iceDirectory 'juice.dll') -Algorithm SHA256).Hash
        $iceVersion='1.7.6'
    }
    $artifacts=Join-Path $root ('build/package-roles-artifacts-'+$stamp)
    $roles=[ordered]@{
        Host=[ordered]@{Name='RelaxDesk-Host-win-x64';Projects=[ordered]@{'RelaxDesk.Host'='Host';'RelaxDesk.HostShell'='HostUi';'RelaxDesk.Service'='Service';'RelaxDesk.ElevatedInput'='ElevatedInput'};Launcher='Start-Host.cmd';Entry='Start-RelaxDesk-Host.cmd';Guide='HOST.md';LocalizedGuide='HOST.zh-CN.md'}
        Viewer=[ordered]@{Name='RelaxDesk-Viewer-win-x64';Projects=[ordered]@{'RelaxDesk.Viewer'='Viewer'};Launcher='Start-Viewer.cmd';Entry='Start-RelaxDesk-Viewer.cmd';Guide='VIEWER.md';LocalizedGuide='VIEWER.zh-CN.md'}
    }
    if (!$DependencyCacheDirectory) {
        $DependencyCacheDirectory = if ($env:RELAXDESK_DEPENDENCY_CACHE) { $env:RELAXDESK_DEPENDENCY_CACHE } else { Join-Path $root 'build/dependencies' }
    }
    if (!$OpusDirectory) {
        $cachedOpus = Join-Path $DependencyCacheDirectory 'opus-codec'
        if (Test-Path -LiteralPath $cachedOpus -PathType Container) { $OpusDirectory = $cachedOpus }
    }
    $ffmpegVersion = '9.1'
    $ffmpegHash = 'D010A19B78D5EAE62DCA8D4C7F195ACD56DAE8ED6FB85F72821EDD9437DA2898'
    if (!$FfmpegArchive) {
        $archiveName = "ffmpeg-$ffmpegVersion-full_build-shared.zip"
        $FfmpegArchive = Join-Path $DependencyCacheDirectory $archiveName
        if (!(Test-Path -LiteralPath $FfmpegArchive -PathType Leaf)) {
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

    $roleOutputs = @()
    foreach($role in $roles.Keys){
        $definition=$roles[$role];$package=Join-Path $output $definition.Name
        [void][IO.Directory]::CreateDirectory($package)
        foreach($project in $definition.Projects.Keys){
            Assert-PackageRevision
            $bundleRuntime = $SelfContained.IsPresent -or $project -in @("RelaxDesk.Service", "RelaxDesk.ElevatedInput")
            Write-Host "== Publish $role project $project (win-x64) =="
            dotnet publish "src/$project/$project.csproj" --artifacts-path $artifacts -c Release -r win-x64 --self-contained ($bundleRuntime.ToString().ToLowerInvariant()) -p:PublishSingleFile=false -p:PublishTrimmed=false "-p:InformationalVersion=$version" "-p:FileVersion=$fileVersion" -p:IncludeSourceRevisionInInformationalVersion=false "-p:RelaxDeskNativePath=$native" -o (Join-Path $package $definition.Projects[$project])
            if($LASTEXITCODE){throw "Publish failed for $role project $project (exit $LASTEXITCODE). Check the dotnet publish output above and build artifacts at $artifacts."}
            if ($project -in @('RelaxDesk.Host', 'RelaxDesk.Viewer')) {
                $runtime = Join-Path (Join-Path $package $definition.Projects[$project]) 'msquic.dll'
                if($quicAssets){Copy-Item -LiteralPath (Join-Path $quicAssets 'msquic.dll') -Destination $runtime -Force}
                $quicVersion = if (Test-Path -LiteralPath $runtime -PathType Leaf) {
                    (Get-Item -LiteralPath $runtime).VersionInfo.FileVersion
                } elseif ($bundleRuntime) { throw "Bundled MsQuic runtime missing: $project" } else { $null }

                $codec = Join-Path $package "$role/ffmpeg-shared"
                $codecNotices = Join-Path $package 'ThirdParty/FFmpeg'
                [void][IO.Directory]::CreateDirectory($codec)
                [void][IO.Directory]::CreateDirectory($codecNotices)
                $ffmpegZip = [IO.Compression.ZipFile]::OpenRead($FfmpegArchive)
                try {
                    $prefix = "ffmpeg-$ffmpegVersion-full_build-shared"
                    $dllMembers = @('bin/avcodec-63.dll', 'bin/avutil-61.dll', 'bin/swresample-7.dll', 'bin/swscale-10.dll')
                    foreach ($member in ($dllMembers + @('LICENSE', 'README.txt'))) {
                        $entry = $ffmpegZip.GetEntry("$prefix/$member")
                        if (!$entry) { throw "Missing FFmpeg shared archive member: $member" }
                        $destination = if ($member.StartsWith('bin/')) { $codec } else { $codecNotices }
                        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $destination ([IO.Path]::GetFileName($member))), $false)
                    }
                } finally { $ffmpegZip.Dispose() }
            }
            if (!$bundleRuntime) { continue }
            $assets=Get-Content -LiteralPath "$artifacts/obj/$project/project.assets.json" -Raw | ConvertFrom-Json
            $packs=@($assets.project.frameworks.PSObject.Properties.Value.downloadDependencies | Where-Object {$_.name -match '^Microsoft\.(NETCore|WindowsDesktop)\.App\.Runtime\.win-x64$'})
            if(!$packs.Count){throw "Runtime redistribution inventory missing: $project"}
            foreach($library in $packs){
                $packVersion=($library.version.Trim('[',']').Split(',')[0]).Trim()
                $relative=$library.name.ToLowerInvariant()+'/'+$packVersion
                $found=$false
                foreach($folder in $assets.packageFolders.PSObject.Properties.Name){
                    $directory=Join-Path $folder $relative
                    if(Test-Path -LiteralPath $directory){
                        $notices=Join-Path $package ('ThirdParty/'+$library.name+'-'+$packVersion)
                        [void][IO.Directory]::CreateDirectory($notices)
                        $files=@(Get-ChildItem -LiteralPath $directory -File | Where-Object {$_.Name -match 'LICENSE|NOTICE|THIRD.PARTY'})
                        if($files.Count){$files | Copy-Item -Destination $notices -Force;$found=$true}
                    }
                }
                if(!$found){throw "Runtime notices missing: $($library.name)"}
            }
        }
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
        $microphoneDriverVersion = $null
        $microphoneCatalogHash = $null
        $microphoneMemberHashes = $null
        if ($role -eq 'Host' -and $MicrophoneDriverDirectory) {
            $microphoneDriverVersion = & "$PSScriptRoot/stage-virtual-microphone-driver.ps1" -DriverDirectory $MicrophoneDriverDirectory `
                -CatalogSha256 $MicrophoneDriverCatalogSha256 -HostPackageDirectory $package
            $microphoneCatalogHash = $MicrophoneDriverCatalogSha256.ToUpperInvariant()
            $driverPayload = Join-Path $package 'VirtualMicrophoneDriver'
            $microphoneMemberHashes = @{
                inf = (Get-FileHash -LiteralPath (Join-Path $driverPayload 'RelaxDeskVirtualMicrophone.inf')).Hash
                sys = (Get-FileHash -LiteralPath (Join-Path $driverPayload 'RelaxDeskVirtualMicrophone.sys')).Hash
            }
        }
        # App Paths is registered under the executable's own name. The .NET
        # apphost embeds the managed DLL name, so this copy opens the same Viewer.
        if($role -eq 'Viewer'){
            Copy-Item -LiteralPath (Join-Path $package 'Viewer/RelaxDesk.Viewer.exe') -Destination (Join-Path $package 'Viewer/rdesk.exe')
        }
        $msquicNotices = Join-Path $package 'ThirdParty/MsQuic-2.5.12'
        [void][IO.Directory]::CreateDirectory($msquicNotices)
        Copy-Item -LiteralPath (Join-Path $root 'src/RelaxDesk.Native/third_party/msquic/LICENSE') -Destination $msquicNotices
        if($quicAssets){
            $runtimeNotices=Join-Path $package "ThirdParty/MsQuic-$quicProvider-2.5.13"
            [void][IO.Directory]::CreateDirectory($runtimeNotices)
            foreach($notice in $quicNotices){
                Copy-Item -LiteralPath (Join-Path $quicAssets $notice) -Destination $runtimeNotices
            }
        }
        Copy-Item -LiteralPath (Join-Path $root ('packaging/'+$definition.Launcher)) -Destination (Join-Path $package $definition.Entry)
        Copy-Item -LiteralPath (Join-Path $root ('packaging/roles/'+$definition.Guide)) -Destination (Join-Path $package 'README.txt')
        Copy-Item -LiteralPath (Join-Path $root ('packaging/roles/'+$definition.LocalizedGuide)) -Destination (Join-Path $package 'README.zh-CN.txt')
        if (Get-ChildItem -LiteralPath $package -Recurse -File -Filter 'host-video-policy.json') {
            throw 'Role payload contains a per-user Host video policy file'
        }
        [pscustomobject]@{format=1;role=$role.ToLowerInvariant();version=$version;file_version=$fileVersion;revision=$revision;working_tree_dirty=$false;built_at=(Get-Date -Format o);rid='win-x64';self_contained=$SelfContained.IsPresent;service_self_contained=($role -eq "Host");ffmpeg_version=$ffmpegVersion;trimmed=$false;native_abi=5;ice_version=$iceVersion;ice_sha256=$iceHash;quic_tls_provider=$quicProvider;quic_runtime_version=$quicVersion;quic_runtime_source=$(if (!$SelfContained -and !$quicAssets) { "shared-dotnet-runtime" } else { $quicRuntimeSource });entry=$definition.Entry;components=@($definition.Projects.Keys);home_physical_console='NOT_TESTED';microphone_driver_version=$microphoneDriverVersion;microphone_driver_catalog_sha256=$microphoneCatalogHash;microphone_driver_member_sha256=$microphoneMemberHashes;signature='UNSIGNED_EXPERIMENTAL'} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $package 'package.json') -Encoding utf8
        $hashes=@(Get-ChildItem -LiteralPath $package -Recurse -File | Sort-Object FullName | ForEach-Object {
            [pscustomobject]@{path=$_.FullName.Substring($package.Length+1).Replace('\','/');sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash;bytes=$_.Length}
        })
        $hashes | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $package 'SHA256SUMS.json') -Encoding utf8
        $archive=$package+'.zip'
        Compress-Archive -LiteralPath $package -DestinationPath $archive -CompressionLevel Optimal
        $hash=Get-FileHash -LiteralPath $archive -Algorithm SHA256
        ($hash.Hash+' *'+[IO.Path]::GetFileName($archive)) | Set-Content -LiteralPath ($archive+'.sha256') -Encoding ascii
        $roleOutputs += ($role.ToUpperInvariant()+'_PACKAGE='+$archive)
        $roleOutputs += ($role.ToUpperInvariant()+'_SHA256='+$hash.Hash)
    }
    Assert-PackageRevision
    $roleOutputs | Write-Output
    Write-Output ('VERSION='+$version)
    Write-Output ('ARTIFACTS='+$artifacts)
} finally {Pop-Location}
