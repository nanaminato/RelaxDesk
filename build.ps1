#Requires -Version 7.2
<#
.SYNOPSIS
Build runnable Windows x64 apps, test, create release packages or build the Android Viewer.
.EXAMPLE
./build.ps1
.EXAMPLE
./build.ps1 -Check -Test -Full
.EXAMPLE
./build.ps1 -Installer
.LINK
docs/guides/BUILD.md
#>
[CmdletBinding()]
param(
    [switch]$Check,
    [switch]$Test,
    [switch]$Full,
    [switch]$Package,
    [switch]$Installer,
    [switch]$SelfContained,
    [switch]$Android,
    [string]$DependencyCacheDirectory = $env:RELAXDESK_DEPENDENCY_CACHE,
    [ValidatePattern('^[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}$')][string]$BuildId = (Get-Date -Format 'yyyyMMdd-HHmmss-fff')
)

$ErrorActionPreference = 'Stop'
$releasePackage = $Package -or $Installer
if ($Android -and ($Test -or $releasePackage)) { throw 'Run -Android separately from Windows tests and packages.' }
if ($Test -and $releasePackage) { throw 'Run -Test separately before packaging.' }
if ($SelfContained -and !$releasePackage) { throw '-SelfContained requires -Package or -Installer.' }
$media = $Full -or $releasePackage
$cache = if ($DependencyCacheDirectory) { [IO.Path]::GetFullPath($DependencyCacheDirectory, $PWD.Path) } else { Join-Path $PSScriptRoot 'build/dependencies' }
. "$PSScriptRoot/scripts/Build.Checks.ps1"
. "$PSScriptRoot/scripts/Build.Windows.ps1"
. "$PSScriptRoot/scripts/Build.Dependencies.ps1"

function Get-DesktopOpus {
    $cached = Resolve-RelaxDeskOpus '' $cache
    if ($cached) { return $cached }
    if (!(Test-Path build/opus/source)) {
        git clone --depth 1 --branch v1.6.1 https://github.com/xiph/opus.git build/opus/source | Out-Host
        if ($LASTEXITCODE) { throw 'Cannot fetch Opus v1.6.1.' }
    }
    & ./scripts/build-microphone-opus.ps1 | Out-Host
    Resolve-RelaxDeskOpus 'build/opus/codec' $cache
}

function New-RelaxDeskRelease {
    $roles = "build/packages/$BuildId"
    $installers = "build/installers/$BuildId"
    if ((Test-Path $roles) -or ($Installer -and (Test-Path $installers))) { throw 'Release output exists. Use a new -BuildId.' }
    if ($Installer) {
        $pin = (Get-Content packaging/relaxpack/SOURCE-REVISION.txt -Raw).Trim()
        if (!(Test-Path build/RelaxPack)) {
            git clone --no-checkout https://github.com/nanaminato/RelaxPack.git build/RelaxPack
            if ($LASTEXITCODE) { throw 'Cannot fetch RelaxPack.' }
            git -C build/RelaxPack checkout --detach $pin
            if ($LASTEXITCODE) { throw "Cannot select RelaxPack $pin." }
        }
        Assert-RelaxDeskCheckout build/RelaxPack $pin
    }
    $opus = Get-DesktopOpus
    $roleOptions = @{ OutputDirectory = $roles; DependencyCacheDirectory = $cache; OpusDirectory = $opus }
    if ($SelfContained) { $roleOptions.SelfContained = $true }
    & ./scripts/package-roles.ps1 @roleOptions
    if ($Installer) {
        & ./scripts/package-installers.ps1 -RoleDirectory $roles -OutputDirectory $installers -RelaxPackSourceDirectory build/RelaxPack
        Write-Host "Installers: $PSScriptRoot/$installers"
    }
    Write-Host "Role ZIPs: $PSScriptRoot/$roles"
}

function New-AndroidViewer {
    $output = if ($Full) { 'build/arm64-ice-package' } else { 'build/artifacts/android' }
    $options = @('-p:SkipProbeAssetCheck=true', "-p:AndroidSdkDirectory=$env:ANDROID_HOME", "-p:JavaSdkDirectory=$env:JAVA_HOME")
    if ($Full) {
        $options += '-p:RelaxDeskRequireIce=true','-p:RelaxDeskRequireOpus=true',"-p:RelaxDeskMobileNativeDir=$PSScriptRoot/build/android-native"
    } else {
        $options += '-p:RelaxDeskIncludeLocalNativeLibs=false'
    }
    dotnet build src/RelaxDesk.Android -c Release -r android-arm64 --artifacts-path $output @options 2>&1 | Out-Host
    if ($LASTEXITCODE) { throw 'Android build failed.' }
    $apk = "$output/bin/RelaxDesk.Android/release_android-arm64/com.relaxdesk.viewer.probe-Signed.apk"
    if (!(Test-Path -LiteralPath $apk -PathType Leaf)) { throw "APK missing: $apk" }
    Write-Host "APK: $PSScriptRoot/$apk"
}

$clock = [Diagnostics.Stopwatch]::StartNew()
$originalHome = $env:DOTNET_CLI_HOME
$recording = $false
Push-Location -LiteralPath $PSScriptRoot
try {
    Assert-RelaxDeskEnvironment -Android:$Android -Test:$Test -Media:$media -ReleasePackage:$releasePackage -Installer:$Installer
    if (!$Android -and $media) {
        $null = Resolve-RelaxDeskOpus '' $cache
        if ($Check) { $null = Resolve-RelaxDeskFFmpeg $cache -CheckOnly }
    }
    if ($Check) { return }
    [void][IO.Directory]::CreateDirectory("$PSScriptRoot/build/logs")
    $log = "$PSScriptRoot/build/logs/$BuildId-$PID.log"
    Start-Transcript -LiteralPath $log -Append | Out-Null
    $recording = $true
    if ($Android) {
        New-AndroidViewer
    } elseif ($releasePackage) {
        New-RelaxDeskRelease
    } else {
        $opus = if ($Full) { Get-DesktopOpus }
        & ./scripts/build-desktop.ps1 -OpusDirectory $opus -DependencyCacheDirectory $cache
        if ($Test) {
            dotnet build RelaxDesk.sln -c Release --artifacts-path build/artifacts/tests 2>&1 | Out-Host
            if ($LASTEXITCODE) { throw 'Solution build failed.' }
            dotnet build/artifacts/tests/bin/RelaxDesk.Tests/release/RelaxDesk.Tests.dll 2>&1 | Out-Host
            if ($LASTEXITCODE) { throw 'Protocol and TLS tests failed.' }
            & ./scripts/test-desktop-build.ps1 -Full:$Full
        }
    }
    Write-Host ('Build passed in {0:N1}s.' -f $clock.Elapsed.TotalSeconds)
} catch {
    if ($recording) { Write-Host "Build failed: $_" }
    throw
} finally {
    if ($recording) { Stop-Transcript | Out-Null; Write-Host "Log: $log" }
    $env:DOTNET_CLI_HOME = $originalHome
    Pop-Location
}
