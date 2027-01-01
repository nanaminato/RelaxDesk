#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$')][string]$BuildId,
    [Parameter(Mandatory)][string]$RelaxPackSourceDirectory,
    [string]$IceDirectory = "$PSScriptRoot/../build/ice-libjuice-windows",
    [string]$OpusDirectory = "$PSScriptRoot/../build/opus/codec",
    [switch]$Isolated
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$tools = (Resolve-Path -LiteralPath $RelaxPackSourceDirectory).Path
$cli = "$tools/src/RelaxPack.Cli/bin/Release/net11.0/RelaxPack.Cli.dll"
$engine = "$tools/src/RelaxPack.Bootstrapper/bin/Release/net11.0/win-x64/native/RelaxPack.Bootstrapper.exe"
$expected = (Get-Content "$root/packaging/relaxpack/SOURCE-REVISION.txt" -Raw).Trim()
if ((git -C $tools rev-parse HEAD) -cne $expected -or (git -C $tools status --porcelain)) { throw 'Use the pinned clean RelaxPack checkout' }
$revision = git -C $root rev-parse HEAD
if (!$revision -or (git -C $root status --porcelain)) { throw 'Commit changes before packaging' }
$version = ([xml](Get-Content "$root/Directory.Build.props" -Raw)).Project.PropertyGroup.Version
$ice = (Resolve-Path -LiteralPath $IceDirectory).Path
$opus = (Resolve-Path -LiteralPath $OpusDirectory).Path
$native = "$root/build/native/Release/RelaxDesk.Native.dll"
$patch = "$root/third_party/libjuice/patches/0001-address-family-preference.patch"
$info = Get-Content "$ice/libjuice-build.json" -Raw | ConvertFrom-Json
if ($info.revision -cne '9924b454794e00237192c799b7d07d9c7b00af2e' -or $info.abi -cne 'win-x64' -or
    $info.dll -ne (Get-FileHash "$ice/juice.dll").Hash -or $info.patch -ne (Get-FileHash $patch).Hash) {
    throw 'Rebuild the pinned Windows libjuice package'
}
$inputs = @(Get-FileHash -LiteralPath $cli,$engine,$native,"$ice/juice.dll","$opus/opus.dll",$PSCommandPath)
$output = Join-Path $root "build/desktop-packages/$BuildId"
if (Test-Path -LiteralPath $output) { throw 'Use a fresh BuildId' }
$null = New-Item -ItemType Directory -Path $output
$name = 'RelaxDesk-Viewer-Desktop-win-x64'
$payload = Join-Path $output $name
$project = "$root/src/RelaxDesk.Viewer.Desktop"
dotnet publish "$project/RelaxDesk.Viewer.Desktop.csproj" -c Release -r win-x64 --no-self-contained --no-restore -p:UsedAvaloniaProducts= "-p:DesktopIceDirectory=$ice" "-p:DesktopOpusDirectory=$opus" "-p:RelaxDeskNativePath=$native" -p:CopyOutputSymbolsToPublishDirectory=false -o $payload
if ($LASTEXITCODE) { throw 'Publish failed. Restore the desktop project for win-x64 first.' }
$symbols = New-Item -ItemType Directory -Path "$output/symbols"
foreach ($symbol in Get-ChildItem -LiteralPath $payload -File -Filter '*.pdb') {
    Move-Item -LiteralPath $symbol.FullName -Destination $symbols.FullName
}
$entry = 'RelaxDesk.Viewer.Desktop.exe'
$runtime = (Get-Content "$payload/RelaxDesk.Viewer.Desktop.runtimeconfig.json" -Raw | ConvertFrom-Json).runtimeOptions
if ($runtime.framework.name -cne 'Microsoft.NETCore.App' -or $runtime.framework.version -cne '11.0.0' -or
    (Get-ChildItem -LiteralPath $payload -File | Where-Object Name -In 'coreclr.dll','PresentationFramework.dll','RelaxDesk.Viewer.exe','rdesk.exe','RelaxDesk.Host.exe')) {
    throw 'Unexpected runtime or role'
}
foreach ($file in $entry,'RelaxDesk.Native.dll','juice.dll','opus.dll','av_libglesv2.dll','libHarfBuzzSharp.dll','libSkiaSharp.dll') {
    $stream = [IO.File]::OpenRead("$payload/$file")
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            if ($pe.PEHeaders.CoffHeader.Machine -ne 'Amd64' -or $pe.PEHeaders.CorHeader) { throw "Expected native x64 $file" }
        } finally { $pe.Dispose() }
    } finally { $stream.Dispose() }
}
$notice = "$payload/ThirdParty"
Copy-Item -LiteralPath $patch -Destination $notice
"https://github.com/paullouisageneau/libjuice/tree/$($info.revision)" | Set-Content "$notice/libjuice-SOURCE.txt"
Copy-Item "$root/src/RelaxDesk.Native/third_party/msquic/LICENSE" "$notice/msquic-headers-LICENSE"
$mit = (Get-Content "$notice/msquic-headers-LICENSE" -Raw)
$mit = $mit.Substring($mit.IndexOf('MIT License', [StringComparison]::Ordinal))
$assets = Get-Content "$project/obj/project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
$deps = Get-Content "$payload/RelaxDesk.Viewer.Desktop.deps.json" -Raw | ConvertFrom-Json -AsHashtable
$packages = foreach ($key in $deps.libraries.Keys) {
    $item = $deps.libraries[$key]
    if ($item.type -ne 'package') { continue }
    $directory = $assets.packageFolders.Keys | ForEach-Object { Join-Path $_ $item.path } |
        Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (!$directory) { throw "NuGet package missing $key" }
    $meta = ([xml](Get-Content "$directory/*.nuspec" -Raw)).package.metadata
    $folder = Join-Path $notice ($key.Replace('/','-'))
    $null = New-Item -ItemType Directory -Path $folder
    Get-ChildItem $directory -File | Where-Object Name -Match 'LICENSE|NOTICE|COPYING' | Copy-Item -Destination $folder
    if ($meta.license.type -eq 'expression' -and $meta.license.InnerText -eq 'MIT' -and $meta.copyright) {
        "$($meta.copyright)`n`n$mit" | Set-Content "$folder/MIT.txt"
    } elseif ($meta.license.type -ne 'file' -or !(Test-Path -LiteralPath "$folder/$($meta.license.InnerText)")) {
        throw "Check license for $key"
    }
    [ordered]@{ package=$key; source=$meta.repository.url; revision=$meta.repository.commit; license=$meta.license.InnerText; sha512=$item.sha512 }
}
$packages | ConvertTo-Json | Set-Content "$notice/NuGet.json"
$files = @(Get-ChildItem $payload -File -Recurse | Sort-Object FullName | ForEach-Object {
    [ordered]@{ path=[IO.Path]::GetRelativePath($payload,$_.FullName).Replace('\','/'); sha256=(Get-FileHash -LiteralPath $_.FullName).Hash; bytes=$_.Length }
})
@{ revision=$revision; version=$version; runtime=$runtime.framework; files=$files } | ConvertTo-Json -Depth 6 | Set-Content "$payload/desktop-manifest.json"
$zip = "$output/$name.zip"
[IO.Compression.ZipFile]::CreateFromDirectory($payload,$zip)
Copy-Item "$root/src/RelaxDesk.Viewer/Assets/viewer.ico" $output
$id = if ($Isolated) { 'RelaxDesk.Viewer.Desktop.Check' } else { 'RelaxDesk.Viewer.Desktop' }
$recipe = [ordered]@{
    schemaVersion=1; compression='optimal'; icon='viewer.ico'
    product=@{ id=$id; name='RelaxDesk Viewer Desktop Preview'; publisher='RelaxDesk'; version=$version }
    sources=@(@{directory=$name})
    installDirectory='{localAppData}/Programs/RelaxDesk/ViewerDesktop'
    runtimeRequirements=@(@{framework='Microsoft.NETCore.App';minimumVersion='11.0.0';architecture='x64'})
}
if ($Isolated) {
    $recipe.installDirectory='{localAppData}/Programs/RelaxDesk/ViewerDesktopCheck'
} else {
    $recipe.registerInstalledApp=$true
    $recipe.installedAppIcon=$entry
    $recipe.shortcuts=@(@{name='RelaxDesk Viewer Desktop Preview';group='RelaxDesk';location='startMenu';target=$entry})
}
$recipe | ConvertTo-Json -Depth 8 | Set-Content "$output/desktop.json"
dotnet $cli compile "$output/desktop.json" $engine "$output/setup" > "$output/compile.json"
if ($LASTEXITCODE) { throw "Compilation failed. See $output/compile.json" }
$exe = "$output/setup/$id-$version-Setup.exe"
dotnet $cli inspect --package $exe > "$output/inspect.json"
if ($LASTEXITCODE) { throw "Inspection failed. See $output/inspect.json" }
$manifest = (Get-Content "$output/inspect.json" -Raw | ConvertFrom-Json).manifest
if ($manifest.product.id -cne $id -or $manifest.product.version -cne $version -or $manifest.files.Count -ne $files.Count + 1 -or
    $manifest.actions.Count -or $manifest.drivers.Count -or $manifest.registry.Count -or
    $manifest.runtimeRequirements[0].framework -cne 'Microsoft.NETCore.App') { throw 'Unexpected installer manifest' }
if ($manifest.installDirectory -cne $recipe.installDirectory -or
    [bool]$manifest.registerInstalledApp -ne !$Isolated -or
    $manifest.shortcuts.Count -ne [int](!$Isolated) -or
    (!$Isolated -and ($manifest.shortcuts[0].target -cne $entry -or $manifest.installedAppIcon -cne $entry)) -or
    $manifest.runtimeRequirements.Count -ne 1 -or $manifest.runtimeRequirements[0].architecture -cne 'x64' -or
    $manifest.runtimeRequirements[0].minimumVersion -cne '11.0.0') { throw 'Unexpected deployment settings' }
$compiled = Get-Content "$output/compile.json" -Raw | ConvertFrom-Json
$artifact = @($compiled.artifactDetails | Where-Object path -EQ ([IO.Path]::GetFullPath($exe)))
if ($artifact.Count -ne 1 -or $artifact[0].sha256 -ne (Get-FileHash $exe).Hash) { throw 'Setup hash mismatch' }
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    if ($archive.Entries.Count -ne $manifest.files.Count) { throw 'Different file counts' }
    foreach ($file in $manifest.files) {
        $member = $archive.GetEntry($file.path)
        if (!$member -or $member.Length -ne $file.bytes) { throw "Missing or invalid ZIP member $($file.path)" }
        $stream = $member.Open()
        try { $hash = (Get-FileHash -InputStream $stream).Hash }
        finally { $stream.Dispose() }
        if ($hash -ne $file.sha256 -or $hash -ne (Get-FileHash -LiteralPath "$payload/$($file.path)").Hash) {
            throw "Setup, ZIP and staging differ for $($file.path)"
        }
    }
} finally { $archive.Dispose() }
if ((git -C $root rev-parse HEAD) -cne $revision -or (git -C $root status --porcelain) -or
    (Compare-Object $inputs @(Get-FileHash -LiteralPath $cli,$engine,$native,"$ice/juice.dll","$opus/opus.dll",$PSCommandPath) -Property Path,Hash)) {
    throw 'Inputs changed during build'
}
$inputs | ConvertTo-Json | Set-Content "$output/inputs.json"
Get-FileHash -LiteralPath $zip,$exe | ForEach-Object { "$($_.Hash)  $([IO.Path]::GetRelativePath($output,$_.Path))" } |
    Set-Content "$output/SHA256SUMS.txt"
Get-Content "$output/SHA256SUMS.txt"
