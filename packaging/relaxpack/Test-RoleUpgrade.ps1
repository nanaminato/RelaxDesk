#Requires -Version 7.0
[CmdletBinding(DefaultParameterSetName = 'Upgrade')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Upgrade')][string] $PreviousCandidates,
    [Parameter(Mandatory, ParameterSetName = 'Fresh')][switch] $FreshOnly,
    [Parameter(Mandatory)][string] $NextCandidates,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [switch] $VerifyInstalledApps,
    [switch] $VerifyInstalledSize,
    [switch] $VerifyShortcuts,
    [Parameter(ParameterSetName = 'Fresh')][switch] $VerifyRoleIsolation,
    [Parameter(ParameterSetName = 'Fresh')][switch] $SelectDesktopShortcut,
    [Parameter(ParameterSetName = 'Fresh')][switch] $VerifyStandardDelivery,
    [Parameter(ParameterSetName = 'Upgrade')][switch] $VerifyPreviousFlatShortcuts,
    [switch] $VerifyViewerRunAlias
)

$ErrorActionPreference = 'Stop'
if ($VerifyStandardDelivery) {
    $VerifyInstalledSize = $true
    $SelectDesktopShortcut = $true
    $VerifyViewerRunAlias = $true
}
if ($VerifyInstalledSize) { $VerifyInstalledApps = $true }
if ($VerifyRoleIsolation -and $VerifyInstalledApps) {
    throw 'Use the workspace-only installation layout for the combined role isolation check.'
}
$repository = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$output = [IO.Path]::GetFullPath($OutputDirectory, $PWD.Path)
$buildRoot = Join-Path $repository 'build'
if (!$output.StartsWith($buildRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
    (Test-Path -LiteralPath $output)) { throw 'Use a fresh test directory under the repository build directory.' }
for ($path = $output; $path; $path = [IO.Path]::GetDirectoryName($path)) {
    if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Test path contains a reparse point: $path"
    }
}
$null = [IO.Directory]::CreateDirectory($output)

function Get-Candidate([string] $directory, [string] $role) {
    $directory = (Resolve-Path -LiteralPath $directory).Path
    $candidates = @(Get-Content -LiteralPath (Join-Path $directory 'candidates.json') -Raw | ConvertFrom-Json)
    $entry = @($candidates | Where-Object role -CEQ $role)
    if ($entry.Count -ne 1) { throw "Expected one $role candidate in $directory." }
    if ($entry[0].driverLifecycleVmCandidate -eq $true) {
        throw 'Use a dedicated Windows VM harness for the machine driver candidate.'
    }
    $file = [IO.Path]::GetFullPath($entry[0].setup, $directory)
    if (!$file.StartsWith($directory + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetExtension($file) -ine '.exe' -or !(Test-Path -LiteralPath $file -PathType Leaf)) {
        throw "Invalid installer path for $role in $directory."
    }
    for ($path = $file; $path; $path = [IO.Path]::GetDirectoryName($path)) {
        if ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Candidate installer path contains a reparse point: $path"
        }
    }
    if ((Get-Item -LiteralPath $file).Length -ne $entry[0].bytes -or
        (Get-FileHash -LiteralPath $file).Hash -ine $entry[0].sha256) {
        throw "Invalid installer size or checksum for $role in $directory."
    }
    return @{ File = $file; Revision = $entry[0].sourceRevision; Version = $entry[0].sourceVersion; Icon = $entry[0].installedAppIcon;
        OptionalDesktop = $entry[0].optionalDesktopShortcut -eq $true; StandardLayout = $entry[0].standardLayout -eq $true;
        RegisterInstalledApp = $entry[0].registerInstalledApp -eq $true; InstallDirectory = $entry[0].installDirectory;
        ViewerRunAlias = $entry[0].viewerRunAlias }
}

if (!('RelaxDeskPackaging.FileAllocation' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RelaxDeskPackaging
{
    public static class FileAllocation
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct FileStandardInfo
        {
            public long AllocationSize;
            public long EndOfFile;
            public uint NumberOfLinks;
            public byte DeletePending;
            public byte Directory;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(
            SafeFileHandle handle, int informationClass, out FileStandardInfo information, uint size);

        public static long GetBytes(string path)
        {
            using (var handle = File.OpenHandle(path))
            {
                const int FileStandardInformationClass = 1;
                if (!GetFileInformationByHandleEx(handle, FileStandardInformationClass,
                        out var information, (uint)Marshal.SizeOf<FileStandardInfo>()))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), path);
                return information.AllocationSize;
            }
        }
    }
}
'@
}

function Measure-InstalledTree([string] $target) {
    $options = [IO.EnumerationOptions]::new()
    $options.RecurseSubdirectories = $true
    $options.AttributesToSkip = [IO.FileAttributes]::ReparsePoint
    $options.IgnoreInaccessible = $false
    $count = $length = $allocation = 0L
    foreach ($path in [IO.Directory]::EnumerateFiles($target, '*', $options)) {
        $count++
        $length += [IO.FileInfo]::new($path).Length
        $allocation += [RelaxDeskPackaging.FileAllocation]::GetBytes($path)
    }
    @{ Count = $count; LogicalBytes = $length; AllocatedBytes = $allocation }
}

function Invoke-Setup([string] $file, [string] $target, [int] $expected, [string[]] $extra = @()) {
    $start = [Diagnostics.ProcessStartInfo]::new($file)
    $start.UseShellExecute = $false
    $start.RedirectStandardError = $true
    $start.ArgumentList.Add('--silent')
    if ($extra -notcontains '--uninstall-receipt' -and $extra -notcontains '--uninstall' -and $extra -notcontains '--repair') {
        if (Test-Path 'HKLM:/SYSTEM/CurrentControlSet/Services/RelaxDeskBroker') {
            throw 'Run installer lifecycle tests on a clean VM without a deployed RelaxDesk broker.'
        }
        $start.ArgumentList.Add('--allow-actions')
    }
    if ($target) {
        $start.ArgumentList.Add('--directory')
        $start.ArgumentList.Add($target)
    }
    foreach ($argument in $extra) { $start.ArgumentList.Add($argument) }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stderr = $process.StandardError.ReadToEndAsync()
        $peakWorkingSet = $null
        $peakPrivateBytes = $null
        $samples = 0
        do {
            try {
                $process.Refresh()
                $workingSet = $process.WorkingSet64
                if ($workingSet -gt 0) {
                    $peakWorkingSet = [Math]::Max([long]$peakWorkingSet, $workingSet)
                    $peakPrivateBytes = [Math]::Max([long]$peakPrivateBytes, $process.PrivateMemorySize64)
                    $samples++
                }
            } catch [InvalidOperationException] {
                if (!$process.HasExited) { throw }
            }
            if ($clock.Elapsed.TotalSeconds -ge 180 -and !$process.HasExited) {
                throw "Installer still running: $file; retain process and fixture for inspection"
            }
        } until ($process.WaitForExit(25))
        $clock.Stop()
        if ($process.ExitCode -ne $expected) {
            throw "Expected exit $expected, got $($process.ExitCode) from $file. $($stderr.GetAwaiter().GetResult())"
        }
        return [pscustomobject]@{
            elapsedMs = [Math]::Round($clock.Elapsed.TotalMilliseconds, 1)
            sampledPeakWorkingSetBytes = $peakWorkingSet
            sampledPeakPrivateBytes = $peakPrivateBytes
            workingSetSamples = $samples
        }
    } finally { $process.Dispose() }
}

function Assert-InstalledRevision([string] $target, $candidate) {
    $metadata = Get-Content -LiteralPath (Join-Path $target 'package.json') -Raw | ConvertFrom-Json
    if ($metadata.revision -cne $candidate.Revision -or $metadata.version -cne $candidate.Version) {
        throw "Unexpected installed role version in $target."
    }
}

function Confirm-ApplicationProbe([string] $file, [string] $argument, [string[]] $expectedOutput) {
    $start = [Diagnostics.ProcessStartInfo]::new($file)
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.ArgumentList.Add($argument)
    if ($argument -ceq '--ice-runtime-check') { [void]$start.Environment.Remove('RELAXDESK_ICE_LIBRARY') }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(15000)) {
            $process.Kill($true)
            $process.WaitForExit()
            throw "Application probe $argument timed out: $file."
        }
        $reported = $stdout.GetAwaiter().GetResult().Trim()
        if ($process.ExitCode -ne 0 -or $reported -cnotin $expectedOutput) {
            throw "Application probe $argument failed for $file (exit $($process.ExitCode), output '$reported'). $($stderr.GetAwaiter().GetResult())"
        }
        return $reported
    } finally { $process.Dispose() }
}

function Get-RoleShortcutPaths([string] $role, [switch] $Flat) {
    $title = if ($role -eq 'host') { 'Host' } else { 'Viewer' }
    $name = if ($VerifyStandardDelivery) { "RelaxDesk $title.lnk" } else { "RelaxDesk $title (RelaxPack candidate).lnk" }
    foreach ($folder in 'Programs', 'DesktopDirectory') {
        $directory = [Environment]::GetFolderPath($folder)
        if (![IO.Path]::IsPathFullyQualified($directory) -or !(Test-Path -LiteralPath $directory -PathType Container)) {
            throw "Windows shortcut folder unavailable: $folder"
        }
        if ($folder -eq 'Programs' -and !$Flat) { $directory = Join-Path $directory 'RelaxDesk' }
        Join-Path $directory $name
    }
}

$registrationRoot = 'HKCU:/Software/Microsoft/Windows/CurrentVersion/Uninstall'
$registeredValues = @('DisplayName', 'DisplayVersion', 'Publisher', 'InstallLocation', 'UninstallString', 'QuietUninstallString', 'DisplayIcon', 'EstimatedSize')
if ($VerifyInstalledApps) {
    foreach ($product in 'RelaxDesk.Host', 'RelaxDesk.Viewer') {
        $key = Join-Path $registrationRoot "RelaxPack.$product"
        if (Test-Path -LiteralPath $key) {
            $entry = Get-Item -LiteralPath $key
            if ($entry.ValueCount -or $entry.SubKeyCount) { throw "Existing app registration: $key" }
        }
    }
}
if ($VerifyPreviousFlatShortcuts -or $SelectDesktopShortcut) { $VerifyShortcuts = $true }
if ($VerifyShortcuts) {
    foreach ($role in 'host', 'viewer') {
        $paths = @(Get-RoleShortcutPaths $role) + @(Get-RoleShortcutPaths $role -Flat)[0]
        foreach ($link in $paths) {
            if (Test-Path -LiteralPath $link) { throw "Existing test shortcut: $link" }
        }
    }
    $shell = New-Object -ComObject WScript.Shell
}
$appPaths = 'HKCU:/Software/Microsoft/Windows/CurrentVersion/App Paths'
$candidateAlias = if ($VerifyStandardDelivery) { 'rdesk.exe' } else { 'relaxpack-rdesk.exe' }
$candidateAliasKey = Join-Path $appPaths $candidateAlias
$existingAliasKey = Join-Path $appPaths 'rdesk.exe'
function Get-DefaultRegistryValue([string] $key) {
    if (Test-Path -LiteralPath $key) { (Get-Item -LiteralPath $key).GetValue('') }
}
if ($VerifyViewerRunAlias) {
    if ($null -ne (Get-DefaultRegistryValue $candidateAliasKey) -or
        (Get-Command $candidateAlias -ErrorAction SilentlyContinue)) {
        throw 'An existing command occupies the Viewer candidate alias.'
    }
    if ($VerifyStandardDelivery -and $null -ne (Get-DefaultRegistryValue 'HKLM:/Software/Microsoft/Windows/CurrentVersion/App Paths/rdesk.exe')) {
        throw 'An existing machine registration occupies the standard Viewer alias.'
    }
    $originalViewerAlias = Get-DefaultRegistryValue $existingAliasKey
}

$roleCases = foreach ($role in 'host', 'viewer') {
    $after = Get-Candidate $NextCandidates $role
    $before = if (!$FreshOnly) { Get-Candidate $PreviousCandidates $role }
    if ($before -and $before.Revision -ceq $after.Revision) { throw 'Choose candidates built from different source commits.' }
    if ($SelectDesktopShortcut -and !$after.OptionalDesktop) { throw "No optional desktop shortcut for $role." }
    $target = Join-Path $output "$role-app"
    if ($VerifyStandardDelivery) {
        $title = if ($role -eq 'host') { 'Host' } else { 'Viewer' }
        $relative = "Programs/RelaxDesk/$title"
        if (!$after.StandardLayout -or !$after.RegisterInstalledApp -or
            $after.InstallDirectory -cne "{localAppData}/$relative" -or
            ($role -eq 'viewer' -and $after.ViewerRunAlias -cne $candidateAlias)) {
            throw "Package does not describe the standard delivery for $role."
        }
        $local = [Environment]::GetFolderPath('LocalApplicationData')
        if (![IO.Path]::IsPathFullyQualified($local)) { throw 'Local Application Data is unavailable.' }
        $target = Join-Path $local $relative
        if (Test-Path -LiteralPath $target) { throw "Existing installation at $target. Use a dedicated test account." }
    }
    [pscustomobject]@{ Role = $role; Before = $before; After = $after; Target = $target }
}

$results = foreach ($case in $roleCases) {
    $role = $case.Role
    $after = $case.After
    $before = $case.Before
    $target = $case.Target
    $sentinel = Join-Path $output "$role-user-data.txt"
    [IO.File]::WriteAllText($sentinel, 'Preserve through every operation.')
    $sentinelHash = (Get-FileHash -LiteralPath $sentinel).Hash
    $initial = $before ?? $after
    $selection = @(if ($SelectDesktopShortcut) { '--components'; 'desktop-shortcut' })
    $install = Invoke-Setup $initial.File $(if (!$VerifyStandardDelivery) { $target }) 0 $selection
    Assert-InstalledRevision $target $initial
    $product = if ($role -eq 'host') { 'RelaxDesk.Host' } else { 'RelaxDesk.Viewer' }
    $key = Join-Path $registrationRoot "RelaxPack.$product"
    $previousInstalledSize = if ($before -and $VerifyInstalledSize -and (Test-Path -LiteralPath $key)) {
        $previousRegistration = Get-Item -LiteralPath $key
        try { $previousRegistration.GetValue('EstimatedSize') }
        finally { $previousRegistration.Dispose() }
    }
    $flatLink = if ($VerifyShortcuts) { @(Get-RoleShortcutPaths $role -Flat)[0] }
    if ($VerifyPreviousFlatShortcuts -and !(Test-Path -LiteralPath $flatLink -PathType Leaf)) {
        throw "Previous installer did not create its flat Start menu link: $flatLink"
    }
    $upgrade = $repair = $null
    if ($before) {
        $installedMetadata = Join-Path $target 'package.json'
        $lock = [IO.File]::Open($installedMetadata, 'Open', 'ReadWrite', 'None')
        try { $null = Invoke-Setup $after.File $target 4 } finally { $lock.Dispose() }
        Assert-InstalledRevision $target $before
        $upgrade = Invoke-Setup $after.File $target 0
        Assert-InstalledRevision $target $after
        $null = Invoke-Setup $before.File $target 4
        Assert-InstalledRevision $target $after
        Remove-Item -LiteralPath $installedMetadata
        $repair = Invoke-Setup $after.File $target 0 @('--repair')
    }
    Assert-InstalledRevision $target $after
    $applicationVersions = [ordered]@{}
    $executables = if ($role -eq 'host') {
        'Host/RelaxDesk.Host.exe', 'HostUi/RelaxDesk.HostShell.exe'
    } else { 'Viewer/RelaxDesk.Viewer.Desktop.exe' }
    foreach ($relative in $executables) {
        $applicationVersions[$relative] = Confirm-ApplicationProbe (Join-Path $target $relative) '--version' @($after.Version, "v$($after.Version)")
    }
    $iceRuntimeVerified = $false
    $installedPackage = Get-Content -LiteralPath (Join-Path $target 'package.json') -Raw | ConvertFrom-Json
    if ($installedPackage.ice_version -or $installedPackage.ice_sha256) {
        $roleFolder = if ($role -eq 'host') { 'Host' } else { 'Viewer' }
        $iceLibrary = Join-Path $target "$roleFolder/juice.dll"
        if (!$installedPackage.ice_version -or $installedPackage.ice_sha256 -notmatch '^[a-f0-9]{64}$' -or
            !(Test-Path -LiteralPath $iceLibrary -PathType Leaf) -or
            (Get-FileHash -LiteralPath $iceLibrary -Algorithm SHA256).Hash -ine $installedPackage.ice_sha256) {
            throw "The installed $role libjuice library is missing or differs from its role manifest."
        }
        $null = Confirm-ApplicationProbe (Join-Path $target @($executables)[0]) '--ice-runtime-check' @('PASS libjuice loopback gathering')
        $iceRuntimeVerified = $true
    }
    $verifiedLinks = @()
    if ($VerifyShortcuts) {
        if (Test-Path -LiteralPath $flatLink) { throw "Obsolete flat Start menu link remains: $flatLink" }
        $entry = if ($role -eq 'host') { 'HostUi/RelaxDesk.HostShell.exe' } else { 'Viewer/RelaxDesk.Viewer.Desktop.exe' }
        $expectedTarget = [IO.Path]::GetFullPath((Join-Path $target $entry))
        $verifiedLinks = @(Get-RoleShortcutPaths $role)
        if ($after.OptionalDesktop -and !$SelectDesktopShortcut) {
            if (Test-Path -LiteralPath $verifiedLinks[1]) { throw "Unselected desktop shortcut was created: $($verifiedLinks[1])" }
            $verifiedLinks = @($verifiedLinks[0])
        }
        foreach ($link in $verifiedLinks) {
            if (!(Test-Path -LiteralPath $link -PathType Leaf) -or $shell.CreateShortcut($link).TargetPath -ine $expectedTarget) {
                throw "Missing or incorrect shortcut: $link"
            }
        }
    }
    $runAliasError = $null
    if ($VerifyViewerRunAlias -and $role -eq 'viewer') {
        try {
            $expected = [IO.Path]::GetFullPath((Join-Path $target 'Viewer/rdesk.exe'))
            if ((Get-DefaultRegistryValue $candidateAliasKey) -ine $expected) {
                throw 'The Viewer candidate alias points to an unexpected executable.'
            }
            $start = [Diagnostics.ProcessStartInfo]::new($candidateAlias)
            $start.UseShellExecute = $true
            $start.WorkingDirectory = $output
            $start.ArgumentList.Add('--version')
            $process = [Diagnostics.Process]::Start($start)
            try {
                if (!$process.WaitForExit(15000) -or $process.ExitCode -ne 0) {
                    throw 'Viewer candidate alias failed its version launch.'
                }
            } finally { $process.Dispose() }
        } catch { $runAliasError = $_ }
    }
    $registrationVerified = $false
    $installedTree = Measure-InstalledTree $target
    $installedSize = $null
    if ($VerifyInstalledApps) {
        $registration = Get-ItemProperty -LiteralPath $key
        if ($VerifyInstalledSize) {
            $receipt = Get-Content -LiteralPath (Join-Path $target '.relaxpack.json') -Raw | ConvertFrom-Json
            $expectedSize = [Math]::Min([uint32]::MaxValue, [Math]::Ceiling(($receipt.files.bytes | Measure-Object -Sum).Sum / 1KB))
            if ($null -eq $registration.EstimatedSize -or (Get-Item -LiteralPath $key).GetValueKind('EstimatedSize') -ne 'DWord') {
                throw "Missing Installed Apps DWORD size for $product."
            }
            $installedSize = [BitConverter]::ToUInt32([BitConverter]::GetBytes([int]$registration.EstimatedSize), 0)
            if ($installedSize -ne $expectedSize) { throw "Unexpected Installed Apps size for $product." }
        }
        if ($after.Icon) {
            $icon = [IO.Path]::GetFullPath((Join-Path $target $after.Icon))
            if ($registration.DisplayIcon -cne ('"{0}",0' -f $icon) -or !(Test-Path -LiteralPath $icon -PathType Leaf)) {
                throw "Unexpected Installed Apps icon for $product."
            }
        }
        $metadata = Get-Content -LiteralPath (Join-Path $target 'package.json') -Raw | ConvertFrom-Json
        $cache = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'RelaxPack/Uninstallers'
        $pattern = '^"' + [regex]::Escape($cache) + '[\\/]([0-9a-f]{64})\.exe" '
        $match = [regex]::Match($registration.QuietUninstallString, $pattern)
        $expectedArguments = "--uninstall-receipt --product-id $product --directory `"$target`" --silent"
        if ($registration.InstallLocation -cne $target -or $registration.Publisher -cne 'RelaxDesk' -or
            $registration.DisplayVersion -cne $metadata.file_version -or
            !$match.Success -or $registration.QuietUninstallString.Substring($match.Length) -cne $expectedArguments -or
            $registration.UninstallString -cne ($registration.QuietUninstallString -replace ' --silent$', ' --gui')) {
            throw "Unexpected Installed Apps registration for $product."
        }
        $engine = Join-Path $cache ($match.Groups[1].Value + '.exe')
        if ((Get-FileHash -LiteralPath $engine).Hash -ine $match.Groups[1].Value) {
            throw "Cached uninstaller hash mismatch for $product."
        }
        $uninstall = Invoke-Setup $engine $target 0 @('--uninstall-receipt', '--product-id', $product)
        if ((Test-Path -LiteralPath $key) -and @((Get-Item -LiteralPath $key).GetValueNames() |
                Where-Object { $_ -in $registeredValues }).Count) {
            throw "Owned Installed Apps values remained for $product."
        }
        $registrationVerified = $true
    } else {
        $uninstall = Invoke-Setup $after.File $target 0 @('--uninstall')
    }
    foreach ($link in $verifiedLinks) {
        if (Test-Path -LiteralPath $link) { throw "Uninstall left a shortcut: $link" }
    }
    $runAliasVerified = $false
    if ($VerifyViewerRunAlias -and $role -eq 'viewer') {
        if ($null -ne (Get-DefaultRegistryValue $candidateAliasKey) -or
            (Get-DefaultRegistryValue $existingAliasKey) -cne $originalViewerAlias) {
            throw 'Uninstall left the candidate alias or changed the existing rdesk registration.'
        }
        if ($runAliasError) { throw $runAliasError }
        $runAliasVerified = $true
    }
    if ((Test-Path -LiteralPath $target) -or (Get-FileHash -LiteralPath $sentinel).Hash -cne $sentinelHash) {
        throw "Uninstall left files or changed external user data for $role."
    }
    [pscustomobject]@{
        role = $role
        previous = $before.Revision
        next = $after.Revision
        installMs = $install.elapsedMs
        upgradeMs = $upgrade.elapsedMs
        repairMs = $repair.elapsedMs
        uninstallMs = $uninstall.elapsedMs
        applicationVersions = $applicationVersions
        iceRuntimeVerified = $iceRuntimeVerified
        installedAppsRegistrationVerified = $registrationVerified
        previousInstalledSizeKiB = $previousInstalledSize
        installedSizeKiB = $installedSize
        installedFileCount = $installedTree.Count
        installedLogicalBytes = $installedTree.LogicalBytes
        installedAllocatedBytes = $installedTree.AllocatedBytes
        shortcutCountVerified = $verifiedLinks.Count
        viewerRunAliasVerified = $runAliasVerified
        memory = [ordered]@{
            install = $install
            upgrade = $upgrade
            repair = $repair
            uninstall = $uninstall
        }
        rejectedLockedFile = if ($before) { $true } else { $null }
        rejectedDowngrade = if ($before) { $true } else { $null }
        preservedExternalData = $true
    }
}
$isolationVerified = $false
if ($VerifyRoleIsolation) {
    $hostCase, $viewerCase = $roleCases
    try {
        foreach ($case in $roleCases) {
            $null = Invoke-Setup $case.After.File $case.Target 0
            Assert-InstalledRevision $case.Target $case.After
        }
        foreach ($pair in @(@{ Remove = $hostCase; Keep = $viewerCase }, @{ Remove = $viewerCase; Keep = $hostCase })) {
            $keep = $pair.Keep
            $entry = if ($keep.Role -eq 'host') { 'HostUi/RelaxDesk.HostShell.exe' } else { 'Viewer/RelaxDesk.Viewer.Desktop.exe' }
            $entryPath = Join-Path $keep.Target $entry
            $beforeHash = (Get-FileHash -LiteralPath $entryPath).Hash
            $null = Invoke-Setup $pair.Remove.After.File $pair.Remove.Target 0 @('--uninstall')
            if (Test-Path -LiteralPath $pair.Remove.Target) { throw 'Uninstall did not remove the expected role.' }
            Assert-InstalledRevision $keep.Target $keep.After
            if ((Get-FileHash -LiteralPath $entryPath).Hash -cne $beforeHash) { throw 'Uninstall changed the other role.' }
            $null = Confirm-ApplicationProbe $entryPath '--version' @($keep.After.Version, "v$($keep.After.Version)")
            if ($pair.Remove.Role -eq 'host') {
                $null = Invoke-Setup $hostCase.After.File $hostCase.Target 0
            }
        }
        $isolationVerified = $true
    } finally {
        foreach ($case in $roleCases) {
            if (Test-Path -LiteralPath (Join-Path $case.Target '.relaxpack.json')) {
                $null = Invoke-Setup $case.After.File $case.Target 0 @('--uninstall')
            }
        }
    }
}
foreach ($result in $results) {
    $result | Add-Member -NotePropertyName roleIsolationVerified -NotePropertyValue $isolationVerified
}
$reportName = if ($FreshOnly) { 'fresh-results.json' } else { 'upgrade-results.json' }
$results | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $output $reportName) -Encoding utf8
$results
