<#
.SYNOPSIS
Verifies RelaxDesk role ZIPs, generates RelaxPack projects and compiles and inspects candidate installers.
.DESCRIPTION
Use scripts/package-installers.ps1 for the standard delivery layout. Call this script directly to vary
candidate settings. Each role gets a generated project JSON and package directory under the output.
.PARAMETER RoleDirectory
Input directory containing both win-x64 role ZIPs and their checksum files.
.PARAMETER Cli
RelaxPack CLI executable, DLL or directory containing one of those.
.PARAMETER Engine
Optional native x64 bootstrapper. Otherwise the CLI discovers its bundled engine.
.PARAMETER OutputDirectory
Fresh directory below the repository build directory.
.PARAMETER SourceRevision
Full Git commit matching both roles' metadata. Defaults to the repository HEAD.
.PARAMETER Compression
RelaxPack payload compression mode. Defaults to optimal.
.PARAMETER DriverLifecycleVmCandidate
Builds an isolated VM candidate for the verified driver-bearing Host role.
.PARAMETER SignTool
SignTool executable. Requires -CertificateThumbprint. -TimestampUrl is optional.
.PARAMETER DesktopShortcutByDefault
Preselects the optional desktop shortcut. Requires -OptionalDesktopShortcut.
#>

#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $RoleDirectory,
    [Parameter(Mandatory)][string] $Cli,
    [string] $Engine,
    [ValidateSet('optimal', 'fastest', 'smallestSize', 'solidBrotli', 'solidBrotliDedup', 'none')][string] $Compression = 'optimal',
    [Parameter(Mandatory)][string] $OutputDirectory,
    [ValidatePattern('^[0-9a-fA-F]{40}$')][string] $SourceRevision,
    [switch] $RegisterInstalledApp,
    [switch] $CreateShortcuts,
    [switch] $OptionalDesktopShortcut,
    [switch] $DesktopShortcutByDefault,
    [switch] $OfferLaunchAfterInstall,
    [switch] $RegisterViewerRunAlias,
    [ValidateSet('relaxpack-rdesk.exe', 'rdesk.exe')][string] $ViewerRunAlias = 'relaxpack-rdesk.exe',
    [switch] $StandardLayout,
    [switch] $DriverLifecycleVmCandidate,
    [string] $SignTool,
    [ValidatePattern('^[0-9a-fA-F]{40}$')][string] $CertificateThumbprint,
    [string] $TimestampUrl
)

$ErrorActionPreference = 'Stop'
if ($OptionalDesktopShortcut -and !$CreateShortcuts) { throw '-OptionalDesktopShortcut requires -CreateShortcuts.' }
if ($DesktopShortcutByDefault -and !$OptionalDesktopShortcut) { throw '-DesktopShortcutByDefault requires -OptionalDesktopShortcut.' }
if ($PSBoundParameters.ContainsKey('ViewerRunAlias') -and !$RegisterViewerRunAlias) {
    throw '-ViewerRunAlias requires -RegisterViewerRunAlias.'
}
$signingArguments = @()
if ($SignTool -or $CertificateThumbprint -or $TimestampUrl) {
    if (!$SignTool -or !$CertificateThumbprint) { throw 'Signing requires both -SignTool and -CertificateThumbprint.' }
    $signingArguments = @('--sign-tool', (Resolve-Path -LiteralPath $SignTool).Path, '--certificate', $CertificateThumbprint)
    if ($TimestampUrl) { $signingArguments += @('--timestamp', $TimestampUrl) }
}
$signed = $signingArguments.Count -ne 0
$repository = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if (!$SourceRevision) {
    $SourceRevision = (& git -C $repository rev-parse HEAD).Trim()
    if ($LASTEXITCODE -or $SourceRevision -notmatch '^[0-9a-f]{40}$') { throw 'Cannot determine the source revision.' }
}
$RoleDirectory = (Resolve-Path -LiteralPath $RoleDirectory).Path
$Cli = (Resolve-Path -LiteralPath $Cli).Path
if (Test-Path -LiteralPath $Cli -PathType Container) {
    $tool = @('cli/RelaxPack.Cli.exe', 'RelaxPack.Cli.exe', 'cli/RelaxPack.Cli.dll', 'RelaxPack.Cli.dll') |
        ForEach-Object { Join-Path $Cli $_ } |
        Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    if (!$tool) { throw 'The RelaxPack tool directory has no CLI executable or DLL.' }
    $Cli = $tool
}
$cliExtension = [IO.Path]::GetExtension($Cli)
if ($cliExtension -notin '.dll', '.exe' -or !(Test-Path -LiteralPath $Cli -PathType Leaf)) {
    throw 'Supply a RelaxPack CLI .exe or .dll.'
}
function Read-PeHeader([string] $path) {
    $stream = [IO.File]::OpenRead($path)
    try {
        $image = [Reflection.PortableExecutable.PEReader]::new($stream, [Reflection.PortableExecutable.PEStreamOptions]::LeaveOpen)
        try {
            if ($image.PEHeaders.PEHeader) { $image.PEHeaders }
        } catch [BadImageFormatException] {
            # Extensions alone do not identify executables.
        } finally { $image.Dispose() }
    } finally { $stream.Dispose() }
}
if ($Engine) {
    $Engine = (Resolve-Path -LiteralPath $Engine).Path
    $header = Read-PeHeader $Engine
    if (!$header -or $header.CorHeader -or $header.CoffHeader.Machine -ne 'Amd64') {
        throw 'The win-x64 role installers require a native x64 Bootstrapper.'
    }
}
function Invoke-RelaxPack {
    if ($cliExtension -ieq '.dll') { & dotnet $Cli @args }
    else { & $Cli @args }
}
$output = [IO.Path]::GetFullPath($OutputDirectory, $PWD.Path)
if (Test-Path -LiteralPath $output) { throw 'Use a new output directory.' }
$buildRoot = [IO.Path]::Combine($repository, 'build')
if (!$output.StartsWith($buildRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Keep experimental output under the repository build directory.'
}
for ($path = $output; $path; $path = [IO.Path]::GetDirectoryName($path)) {
    if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Output path contains a reparse point: $path"
    }
}
$null = [IO.Directory]::CreateDirectory($output)

function Assert-RoleMember([string] $relative) {
    foreach ($part in $relative.Split('/')) {
        if ($part -match '^[ .]*$|[ .]$|[\\<>:"|?*\x00-\x1f]|^(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³])(?: *\.|$)') {
            throw "Unsafe archive path: $relative"
        }
    }
}

function Measure-RolePayload($payload, $files) {
    $runtimePaths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $files) {
        if ($file.path -notlike '*.deps.json') { continue }
        $deps = Get-Content -LiteralPath (Join-Path $payload $file.path) -Raw | ConvertFrom-Json -AsHashtable
        $directory = [IO.Path]::GetDirectoryName($file.path).Replace('\', '/')
        foreach ($library in $deps.targets[$deps.runtimeTarget.name].GetEnumerator()) {
            if ($library.Key -notlike 'runtimepack.*') { continue }
            foreach ($kind in 'runtime', 'native', 'resources') {
                if (!$library.Value[$kind]) { continue }
                foreach ($asset in $library.Value[$kind].Keys) {
                    $name = [IO.Path]::GetFileName($asset)
                    if ($kind -eq 'resources') { $name = "$($library.Value[$kind][$asset].locale)/$name" }
                    $null = $runtimePaths.Add($(if ($directory) { "$directory/$name" } else { $name }))
                }
            }
        }
    }
    $runtimeBytes = $nativeBytes = 0L
    foreach ($file in $files) {
        if ($runtimePaths.Contains($file.path)) {
            $runtimeBytes += $file.bytes
            continue
        }
        if ([IO.Path]::GetExtension($file.path) -notin '.dll', '.exe', '.sys') { continue }
        $header = Read-PeHeader (Join-Path $payload $file.path)
        if ($header -and !$header.CorHeader) { $nativeBytes += $file.bytes }
    }
    @{ RuntimeBytes = $runtimeBytes; NativeBytes = $nativeBytes }
}

function Get-RoleApplications($inputRole) {
    $role = $inputRole.Role
    $expected = if ($inputRole.Metadata.self_contained) { 'self-contained' } else { 'framework-dependent' }
    $applications = if ($role -eq 'Host') {
        [ordered]@{
            'HostUi/RelaxDesk.HostShell.exe' = $expected
            'Host/RelaxDesk.Host.exe' = $expected
            'Service/RelaxDesk.Service.exe' = 'self-contained'
            'ElevatedInput/RelaxDesk.ElevatedInput.exe' = 'self-contained'
        }
    } else {
        [ordered]@{ 'Viewer/RelaxDesk.Viewer.Desktop.exe' = $expected }
    }
    $payload = Join-Path $output $inputRole.Name
    foreach ($entry in $applications.Keys) {
        $executable = Join-Path $payload $entry
        $report = Invoke-RelaxPack inspect --deployment $executable | ConvertFrom-Json
        if ($LASTEXITCODE) { throw "Could not inspect $role/$entry." }
        $expectedMode = $applications[$entry]
        if ($report.deploymentType -cne $expectedMode -or $report.architecture -cne 'x64' -or $report.diagnostic -or
            ($expectedMode -eq 'framework-dependent' -and !$report.runtimeRequirements) -or
            ($expectedMode -eq 'self-contained' -and $report.runtimeRequirements)) {
            $diagnostic = if ($report.diagnostic) { " ($($report.diagnostic))" } else { '' }
            throw "$role/$entry must be $expectedMode x64. Detected $($report.deploymentType) $($report.architecture)$diagnostic."
        }
        if ($expectedMode -eq 'self-contained' -and !$report.singleFile) {
            $directory = Split-Path -Parent $executable
            foreach ($file in 'hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll', 'System.Private.CoreLib.dll') {
                $runtimeFile = Join-Path $directory $file
                if (!(Test-Path -LiteralPath $runtimeFile -PathType Leaf)) {
                    throw "Self-contained $role/$entry is missing $file."
                }
                $header = Read-PeHeader $runtimeFile
                if (!$header -or $header.CoffHeader.Machine -ne 'Amd64' -or
                    [bool]$header.CorHeader -ne ($file -eq 'System.Private.CoreLib.dll')) {
                    throw "Self-contained $role/$entry has an invalid or non-x64 $file."
                }
            }
        }
        [pscustomobject]@{ entry = $entry; deploymentType = $report.deploymentType; architecture = $report.architecture;
            singleFile = $report.singleFile; runtimeRequirements = @($report.runtimeRequirements) }
    }
}

Write-Host "== Verify role ZIP hashes, revision $SourceRevision and payload receipts =="
$verified = foreach ($role in 'Host', 'Viewer') {
    $name = "RelaxDesk-$role-win-x64"
    $archive = Join-Path $RoleDirectory "$name.zip"
    $archiveHash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
    $expected = (Get-Content -LiteralPath ($archive + '.sha256') -Raw).Trim() -split '\s+', 2
    if ($archiveHash -ine $expected[0]) { throw "Role ZIP hash mismatch: $role" }
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        $paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $zip.Entries) {
            if (!$entry.FullName.StartsWith("$name/", [StringComparison]::Ordinal) -or
                !$paths.Add($entry.FullName.TrimEnd('/'))) {
                throw "Unexpected or duplicate role member: $($entry.FullName)"
            }
            Assert-RoleMember ($entry.FullName.TrimEnd('/'))
        }
        [IO.Compression.ZipFileExtensions]::ExtractToDirectory($zip, $output)
    } finally { $zip.Dispose() }

    $payload = Join-Path $output $name
    $metadata = Get-Content -LiteralPath (Join-Path $payload 'package.json') -Raw | ConvertFrom-Json
    if ($metadata.role -cne $role.ToLowerInvariant() -or $metadata.rid -cne 'win-x64' -or $metadata.revision -ine $SourceRevision -or
        $metadata.self_contained -isnot [bool] -or $metadata.working_tree_dirty -ne $false -or
        !$metadata.version -or $metadata.file_version -notmatch '^\d+(?:\.\d+){3}$') {
        throw "Role metadata did not match the expected revision or package format: $role"
    }
    $manifestPath = Join-Path $payload 'SHA256SUMS.json'
    $manifest = @(Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json)
    $owned = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $manifest) {
        $relative = [string]$entry.path
        Assert-RoleMember $relative
        if (!$owned.Add($relative) -or $relative -ieq 'SHA256SUMS.json') { throw "Duplicate or reserved receipt entry: $relative" }
        $file = Get-Item -LiteralPath (Join-Path $payload $relative)
        if ($file.PSIsContainer -or $file.Length -ne $entry.bytes -or (Get-FileHash -LiteralPath $file.FullName).Hash -ine $entry.sha256) {
            throw "Role receipt verification failed: $relative"
        }
    }
    $files = @(Get-ChildItem -LiteralPath $payload -File -Recurse -Force)
    if ($files.Count -ne $owned.Count + 1) { throw "Role payload contains unlisted files: $role" }
    $driver = $null
    $driverEntries = @($manifest | Where-Object { $_.path -like 'VirtualMicrophoneDriver/*' })
    if ($driverEntries.Count -or $metadata.microphone_driver_version -or $metadata.microphone_driver_catalog_sha256 -or
        $metadata.microphone_driver_member_sha256 -or (Test-Path -LiteralPath (Join-Path $payload 'VirtualMicrophoneDriver'))) {
        if ($role -ne 'Host' -or !$DriverLifecycleVmCandidate) {
            throw 'Driver-bearing roles require a Host candidate with -DriverLifecycleVmCandidate. Use the Inno path for release.'
        }
        $stem = 'VirtualMicrophoneDriver/RelaxDeskVirtualMicrophone'
        $releaseDriver = & "$repository/scripts/confirm-role-microphone-driver.ps1" -Role $role -Payload $payload -Metadata $metadata -Manifest $manifest
        $sys = 'RelaxDeskVirtualMicrophone.sys'
        $hardwareId = 'ROOT\RELAXDESKVIRTUALMICROPHONE'
        $inspected = Invoke-RelaxPack inspect --driver-root-package (Join-Path $payload "$stem.inf") x64 $hardwareId $sys | ConvertFrom-Json
        if ($LASTEXITCODE -or $inspected.inf.version -cne $releaseDriver.Version -or
            [IO.Path]::GetFileName($inspected.inf.catalog) -cne 'RelaxDeskVirtualMicrophone.cat') {
            throw 'Host driver package, signature, catalog or version validation failed.'
        }
        $driver = @{ id = 'virtual-microphone'; inf = "$stem.inf"; catalog = "$stem.cat"; architecture = 'x64';
            mode = 'root'; hardwareId = $hardwareId; members = @($sys) }
    }
    [pscustomobject]@{ Role = $role; Name = $name; Metadata = $metadata; ArchiveSha256 = $archiveHash; Driver = $driver }
}
if ($DriverLifecycleVmCandidate -and !$verified[0].Driver) { throw 'The VM driver candidate requires a verified driver-bearing Host ZIP.' }
if ($verified[0].Metadata.version -cne $verified[1].Metadata.version -or
    $verified[0].Metadata.file_version -cne $verified[1].Metadata.file_version -or
    $verified[0].Metadata.self_contained -ne $verified[1].Metadata.self_contained) {
    throw 'Host and Viewer must have matching package versions and runtime deployment modes.'
}
$applicationsByRole = @{}
Write-Host "== Inspect Host and Viewer deployment modes with $Cli =="
foreach ($inputRole in $verified) { $applicationsByRole[$inputRole.Role] = @(Get-RoleApplications $inputRole) }

if ($StandardLayout) {
    $brandPaths = [ordered]@{
        Host = 'src/RelaxDesk.HostShell/Assets/host.ico'
        Viewer = 'src/RelaxDesk.Viewer/Assets/viewer.ico'
    }
    $brandArchive = Join-Path $output 'installer-icons.zip'
    $paths = @($brandPaths.Values)
    try {
        & git -C $repository archive --format=zip "--output=$brandArchive" $SourceRevision -- @paths
        if ($LASTEXITCODE) { throw "Could not export installer icons from $SourceRevision." }
        $zip = [IO.Compression.ZipFile]::OpenRead($brandArchive)
        try {
            foreach ($role in $brandPaths.Keys) {
                $item = $zip.GetEntry($brandPaths[$role])
                if ($null -eq $item) { throw "Installer icon for $role is missing from $SourceRevision." }
                [IO.Compression.ZipFileExtensions]::ExtractToFile($item, (Join-Path $output "$role.ico"))
            }
        } finally { $zip.Dispose() }
    } finally {
        if (Test-Path -LiteralPath $brandArchive -PathType Leaf) { Remove-Item -LiteralPath $brandArchive }
    }
}

$results = foreach ($inputRole in $verified) {
    $role = $inputRole.Role
    $metadata = $inputRole.Metadata
    $project = [ordered]@{
        schemaVersion = 1
        compression = $Compression
        product = @{ id = "RelaxDesk.$role"; name = "RelaxDesk $role"; version = $metadata.file_version; publisher = 'RelaxDesk' }
        sources = @(@{ directory = $inputRole.Name })
    }
    $entry = if ($role -eq 'Host') { 'HostUi/RelaxDesk.HostShell.exe' } else { 'Viewer/RelaxDesk.Viewer.Desktop.exe' }
    $updateBroker = $StandardLayout -and $role -eq 'Host' -and !$inputRole.Driver -and
        $metadata.PSObject.Properties['update_installed_service'] -and $metadata.update_installed_service -eq $true
    if ($updateBroker) {
        $project.installerCatalogs = @(
            @{ language = 'en-US'; messages = @{ runningPostInstall = 'Checking and updating the RelaxDesk service if installed…' } }
            @{ language = 'zh-CN'; messages = @{ runningPostInstall = '正在检查并更新已安装的 RelaxDesk 服务…' } }
            @{ language = 'zh-TW'; messages = @{ runningPostInstall = '正在檢查並更新已安裝的 RelaxDesk 服務…' } }
            @{ language = 'ja-JP'; messages = @{ runningPostInstall = 'RelaxDesk サービスを確認し、インストール済みの場合は更新しています…' } }
        )
        $project.actions = @(@{
            phase = 'postInstall'
            executable = 'Service/RelaxDesk.Service.exe'
            arguments = @('--update-installed-service')
            timeoutSeconds = 600
        })
    }
    if ($StandardLayout) {
        $project.installDirectory = "{localAppData}/Programs/RelaxDesk/$role"
        $project.icon = "$role.ico"
    }
    if ($inputRole.Driver) {
        $project.product.id = 'RelaxDesk.Host.Machine.Candidate'
        $project.product.name = 'RelaxDesk Host (driver lifecycle candidate)'
        $project.scope = 'machine'
        $project.Remove('installDirectory')
        $project.drivers = @($inputRole.Driver)
    }
    if ($OfferLaunchAfterInstall -and !$inputRole.Driver) { $project.launchAfterInstall = $entry }
    if ($RegisterInstalledApp) {
        $project.registerInstalledApp = $true
        $project.installedAppIcon = $entry
    }
    if ($CreateShortcuts -and !$inputRole.Driver) {
        if ($OptionalDesktopShortcut) {
            $project.components = @(@{ id = 'desktop-shortcut'; name = 'Desktop shortcut'; default = $DesktopShortcutByDefault.IsPresent })
            $project.componentTranslations = @(
                @{ component = 'desktop-shortcut'; language = 'en-US'; name = 'Desktop shortcut'; description = 'Create a shortcut on the desktop.' }
                @{ component = 'desktop-shortcut'; language = 'zh-CN'; name = '桌面快捷方式'; description = '在桌面上创建快捷方式。' }
                @{ component = 'desktop-shortcut'; language = 'zh-TW'; name = '桌面捷徑'; description = '在桌面上建立捷徑。' }
                @{ component = 'desktop-shortcut'; language = 'ja-JP'; name = 'デスクトップ ショートカット'; description = 'デスクトップにショートカットを作成します。' }
            )
        }
        $project.shortcuts = @(foreach ($location in 'startMenu', 'desktop') {
            $shortcutName = if ($StandardLayout) { "RelaxDesk $role" } else { "RelaxDesk $role (RelaxPack candidate)" }
            $shortcut = @{ name = $shortcutName; location = $location; target = $entry }
            if ($location -eq 'startMenu') { $shortcut.group = 'RelaxDesk' }
            if ($location -eq 'desktop' -and $OptionalDesktopShortcut) { $shortcut.component = 'desktop-shortcut' }
            $shortcut
        })
    }
    if ($RegisterViewerRunAlias -and $role -eq 'Viewer') {
        $project.registry = @(@{
            key = "Software/Microsoft/Windows/CurrentVersion/App Paths/$ViewerRunAlias"
            name = ''
            value = '{installDir}\Viewer\rdesk.exe'
        })
    }
    $applications = $applicationsByRole[$role]
    $requirements = @($applications | ForEach-Object { $_.runtimeRequirements })
    if ($requirements.Count) {
        $project.runtimeRequirements = @($requirements | Sort-Object framework, minimumVersion, architecture, exactVersion, rollForward -Unique)
    }
    $projectPath = Join-Path $output "$role.json"
    $project | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $projectPath -Encoding utf8
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $packageDirectory = Join-Path $output "$role-package"
    $compileArguments = @('compile', $projectPath)
    if ($Engine) { $compileArguments += $Engine }
    $compileArguments += @($packageDirectory) + $signingArguments
    if ($inputRole.Driver) { $compileArguments += '--driver-device-deployment' }
    Write-Host "== Compile $role installer from $projectPath =="
    $report = Invoke-RelaxPack @compileArguments
    $clock.Stop()
    if ($LASTEXITCODE) { throw "RelaxPack compile failed for $role (exit $LASTEXITCODE). Read the CLI diagnostic above and check $projectPath." }
    $compiled = $report | ConvertFrom-Json
    $exe = Join-Path $packageDirectory "$($project.product.id)-$($project.product.version)-Setup.exe"
    $detail = @($compiled.artifactDetails | Where-Object path -CEQ $exe)
    if ($compiled.code -cne 'OK' -or $exe -cnotin $compiled.artifacts -or $detail.Count -ne 1 -or
        $detail[0].sha256 -cnotmatch '^[0-9a-f]{64}$' -or $detail[0].bytes -ne (Get-Item -LiteralPath $exe).Length) {
        throw "Invalid RelaxPack artifact report: $role"
    }
    Write-Host "== Inspect compiled $role installer at $exe =="
    $inspection = Invoke-RelaxPack inspect --package $exe | ConvertFrom-Json
    if ($updateBroker) {
        foreach ($translation in $project.installerCatalogs) {
            $catalog = @($inspection.manifest.installerCatalogs | Where-Object language -CEQ $translation.language)
            if ($catalog.Count -ne 1 -or $catalog[0].messages.runningPostInstall -cne $translation.messages.runningPostInstall) {
                throw "Missing service progress message for $($translation.language)."
            }
        }
        $actions = @($inspection.manifest.actions)
        if ($actions.Count -ne 1 -or $actions[0].phase -cne 'postInstall' -or
            $actions[0].executable -cne 'Service/RelaxDesk.Service.exe' -or
            $actions[0].arguments.Count -ne 1 -or $actions[0].arguments[0] -cne '--update-installed-service') {
            throw 'Host installer is missing the expected service update action.'
        }
    }
    if ($LASTEXITCODE -or $inspection.sha256 -cne $detail[0].sha256 -or $inspection.bytes -ne $detail[0].bytes -or
        $inspection.hasCertificateTable -ne $signed -or $inspection.engineArchitecture -cne 'x64' -or
        $inspection.manifest.product.id -cne $project.product.id -or
        $inspection.manifest.product.version -cne $project.product.version -or
        ($inputRole.Driver -and (!$inspection.manifest.driverDeviceDeployment -or
            $inspection.manifest.scope -cne 'machine'))) {
        throw "Compiled installer did not match the candidate identity or build report: $role"
    }
    $manifest = $inspection.manifest
    $footprint = Measure-RolePayload (Join-Path $output $inputRole.Name) $manifest.files
    [pscustomobject]@{
        role = $role.ToLowerInvariant()
        setup = [IO.Path]::GetRelativePath($output, $exe)
        sha256 = $detail[0].sha256.ToUpperInvariant()
        bytes = $detail[0].bytes
        compileMilliseconds = [Math]::Round($clock.Elapsed.TotalMilliseconds, 1)
        compression = $Compression
        sourceArchiveSha256 = $inputRole.ArchiveSha256
        sourceRevision = $metadata.revision
        engineArchitecture = $inspection.engineArchitecture
        installedAppIcon = $manifest.installedAppIcon
        launchAfterInstall = $manifest.launchAfterInstall
        installDirectory = $manifest.installDirectory
        standardLayout = $StandardLayout.IsPresent
        optionalDesktopShortcut = $OptionalDesktopShortcut.IsPresent
        sourceVersion = $metadata.version
        deploymentMode = if ($metadata.self_contained) { 'self-contained' } elseif ($role -eq 'Host') { 'mixed' } else { 'framework-dependent' }
        applications = $applications
        payloadFileCount = $manifest.files.Count
        installedPayloadBytes = ($manifest.files | Measure-Object -Property bytes -Sum).Sum
        dotNetRuntimePackBytes = $footprint.RuntimeBytes
        nonRuntimeNativePeBytes = $footprint.NativeBytes
        driverLifecycleVmCandidate = $null -ne $inputRole.Driver
        registerInstalledApp = $manifest.registerInstalledApp -eq $true
        createShortcuts = $manifest.shortcuts.Count -gt 0
        viewerRunAlias = if ($RegisterViewerRunAlias -and $role -eq 'Viewer') { $ViewerRunAlias } else { $null }
        signature = if ($signed) { 'AUTHENTICODE_SIGNED' } else { 'UNSIGNED_EXPERIMENTAL' }
    }
}
$results | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'candidates.json') -Encoding utf8
$results
