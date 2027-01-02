#Requires -Version 7.2
param([string]$OpusDirectory, [string]$DependencyCacheDirectory)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
. "$PSScriptRoot/Build.Windows.ps1"
. "$PSScriptRoot/Build.Dependencies.ps1"
$desktop = Join-Path $root 'build/desktop'
$staging = Join-Path $root ('build/desktop-' + [guid]::NewGuid().ToString('N'))
$native = Join-Path $root 'build/native/Release/RelaxDesk.Native.dll'
$artifacts = Join-Path $root 'build/artifacts/desktop'
$projects = [ordered]@{ Host = 'Host'; HostUi = 'HostShell'; Viewer = 'Viewer.Desktop'; Service = 'Service'; ElevatedInput = 'ElevatedInput' }

# Only replace a generated tree. Preserve unrelated files and never follow directory links.
function Assert-DesktopOutput([string]$Path) {
    if ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Unexpected link: $Path" }
    $manifest = Join-Path $Path '.relaxdesk-output.json'
    if (!(Test-Path -LiteralPath $manifest -PathType Leaf)) { throw "Move the existing non-build directory aside: $Path" }
    $files = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json -AsHashtable
    foreach ($item in Get-ChildItem -LiteralPath $Path -Force -Recurse) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Unexpected link: $($item.FullName)" }
        if ($item.PSIsContainer -or $item.FullName -eq $manifest) { continue }
        $relative = [IO.Path]::GetRelativePath($Path, $item.FullName)
        if ($files[$relative] -ne (Get-FileHash -LiteralPath $item.FullName).Hash) { throw "Preserve local changes before rebuilding: $($item.FullName)" }
    }
}

function Move-DesktopOutput([string]$Source, [string]$Destination) {
    # Newly published EXEs may still be open briefly after the startup checks.
    for ($retry = 0; ; $retry++) {
        try { [IO.Directory]::Move($Source, $Destination); return }
        catch [UnauthorizedAccessException], [IO.IOException] {
            if ($retry -ge 20 -or (Test-Path -LiteralPath $Destination)) {
                throw "Cannot move $Source to $Destination. Close running desktop applications and retry. $_"
            }
            Start-Sleep -Milliseconds 250
        }
    }
}

if (Test-Path -LiteralPath $desktop) { Assert-DesktopOutput $desktop }
& "$PSScriptRoot/build-native.ps1"
if (!(Test-Path -LiteralPath $native -PathType Leaf)) { throw "Missing $native" }
if ($OpusDirectory) {
    $ffmpeg = Resolve-RelaxDeskFFmpeg $DependencyCacheDirectory
    & "$PSScriptRoot/build-ice.ps1" | Out-Host
}

foreach ($entry in $projects.GetEnumerator()) {
    $project = "RelaxDesk.$($entry.Value)"
    $destination = Join-Path $staging $entry.Key
    Write-Host "== Publish $project =="
    dotnet publish -p:UsedAvaloniaProducts= "$root/src/$project/$project.csproj" -c Release -r win-x64 --self-contained false --artifacts-path $artifacts -o $destination "-p:RelaxDeskNativePath=$native" -v quiet 2>&1 | Out-Host
    if ($LASTEXITCODE) { throw "Publish failed for $project ($LASTEXITCODE)." }
    if (!(Test-Path -LiteralPath "$destination/$project.exe")) { throw "Missing $project.exe" }
}

$notices = "$staging/ThirdParty/MsQuic-2.5.12"
[void][IO.Directory]::CreateDirectory($notices)
Copy-Item -LiteralPath "$root/src/RelaxDesk.Native/third_party/msquic/LICENSE" -Destination $notices
foreach ($role in 'Host','Viewer') {
    if ((Get-FileHash -LiteralPath "$staging/$role/RelaxDesk.Native.dll").Hash -ne (Get-FileHash -LiteralPath $native).Hash) {
        throw "Native DLL mismatch in $role"
    }
    Copy-Item -LiteralPath "$root/packaging/Start-$role.cmd" -Destination "$staging/Start-RelaxDesk-$role.cmd"
    if ($OpusDirectory) {
        Copy-RelaxDeskMedia $ffmpeg "$root/build/ice-libjuice-windows" $OpusDirectory $staging $role
    }
}
foreach ($role in 'Host','HostUi','Viewer') {
    $result = Invoke-RelaxDeskProcess "$staging/$role/RelaxDesk.$($projects[$role]).exe" @('--version') 20
    if ($result.ExitCode -or !$result.Output.Trim()) { throw "$role startup failed: $($result.Output)" }
    Write-Host "[OK] $role $($result.Output.Trim())"
}

$files = @{}
foreach ($file in Get-ChildItem -LiteralPath $staging -Force -Recurse -File) {
    $files[[IO.Path]::GetRelativePath($staging, $file.FullName)] = (Get-FileHash -LiteralPath $file.FullName).Hash
}
$files | ConvertTo-Json | Set-Content -LiteralPath "$staging/.relaxdesk-output.json"
$previous = "$staging-previous"
if (Test-Path -LiteralPath $desktop) {
    Assert-DesktopOutput $desktop
    Move-DesktopOutput $desktop $previous
}
try { Move-DesktopOutput $staging $desktop }
catch {
    if (Test-Path -LiteralPath $previous) { Move-DesktopOutput $previous $desktop }
    throw
}
if (Test-Path -LiteralPath $previous) {
    Assert-DesktopOutput $previous
    Remove-Item -LiteralPath $previous -Recurse -Force
}
Write-Host "Host   $desktop/HostUi/RelaxDesk.HostShell.exe"
Write-Host "Viewer $desktop/Viewer/RelaxDesk.Viewer.Desktop.exe"
if (!$OpusDirectory) { Write-Host 'Optional components omitted: ICE, Opus, FFmpeg shared. Use ./build.ps1 -Full to include them.' }
