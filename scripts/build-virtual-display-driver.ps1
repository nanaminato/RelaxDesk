param(
    [string]$OutputDirectory = 'build/virtual-display-driver',
    [string]$WdkDirectory = '',
    [string]$KitVersion = '10.0.26100.0',
    [string]$DriverVersion = '0.1.0.0',
    [switch]$PrepareOnly
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$output = [IO.Path]::GetFullPath($OutputDirectory, $root)
if (!$output.StartsWith((Join-Path $root 'build') + [IO.Path]::DirectorySeparatorChar,
        [StringComparison]::OrdinalIgnoreCase) -or (Test-Path -LiteralPath $output)) {
    throw 'Choose a fresh virtual display driver output directory under build/.'
}
# Retain the Microsoft sample's MS-PL license and record the source revision.
$revision = 'd5569c08aa2818c6240744bb47a00f67f20fdb54'
$repo = "https://raw.githubusercontent.com/microsoft/Windows-driver-samples/$revision"
$sample = New-Item -ItemType Directory -Path (Join-Path $output 'source') -Force
$package = (New-Item -ItemType Directory -Path (Join-Path $output 'package')).FullName
foreach ($name in 'Driver.cpp','Driver.h','IddSampleDriver.inf','IddSampleDriver.rc','IddSampleDriver.vcxproj','Trace.h') {
    Invoke-WebRequest "$repo/video/IndirectDisplay/IddSampleDriver/$name" -OutFile (Join-Path $sample.FullName $name)
}
Invoke-WebRequest "$repo/LICENSE" -OutFile (Join-Path $sample.FullName 'LICENSE')
$cpp = Join-Path $sample.FullName 'Driver.cpp'
$content = Get-Content -LiteralPath $cpp -Raw
if (!$content.Contains('IDD_SAMPLE_MONITOR_COUNT = 3;')) { throw 'Unexpected upstream virtual monitor configuration.' }
Set-Content -LiteralPath $cpp -Value ($content.Replace('IDD_SAMPLE_MONITOR_COUNT = 3;', 'IDD_SAMPLE_MONITOR_COUNT = 1;')) -Encoding utf8
$inf = Join-Path $sample.FullName 'IddSampleDriver.inf'
$content = Get-Content -LiteralPath $inf -Raw
$content = $content -replace '(?m)^%DeviceName%=MyDevice_Install, Root\\IddSampleDriver[^\r\n]*\r?\n',''
$content = $content -replace '(?m)^%DeviceName%=MyDevice_Install, IddSampleDriver[^\r\n]*','%DeviceName%=MyDevice_Install, RelaxDeskVirtualDisplay'
$content = $content.Replace('IddSampleDriver', 'RelaxDeskVirtualDisplay')
$content = $content.Replace('<Your manufacturer name>', 'RelaxDesk').Replace('RelaxDeskVirtualDisplay Device', 'RelaxDesk Virtual Display')
$content = $content.Replace('RelaxDeskVirtualDisplay Installation Disk', 'RelaxDesk Virtual Display Installation Disk')
$content = $content.Replace('=Standard,NT$ARCH$.10.0...22000', '=Standard,NT$ARCH$.10.0...19041,NT$ARCH$.10.0...22000')
$legacy = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../packaging/virtual-display/windows10-reflector.inf.inc') -Raw
$content = $content.Replace('[Standard.NT$ARCH$.10.0...22000]', $legacy + [Environment]::NewLine + '[Standard.NT$ARCH$.10.0...22000]')
$content = $content.Replace('[Strings]', "[Strings]" + [Environment]::NewLine + 'ReflectorName="Windows Driver Foundation - User-mode Driver Framework Reflector"')
if (!$content.Contains('MyDevice_Install, RelaxDeskVirtualDisplay') -or $content.Contains('Root\IddSampleDriver')) {
    throw 'Could not customize the pinned INF hardware ID.'
}
Set-Content -LiteralPath $inf -Value $content -Encoding ascii
Set-Content (Join-Path $output 'SOURCE-REVISION.txt') $revision -Encoding ascii
if ($PrepareOnly) { Write-Output $sample.FullName; return }

$programFilesX86 = [Environment]::GetFolderPath('ProgramFilesX86')
$sdk = Join-Path $programFilesX86 'Windows Kits\10'
if (!$WdkDirectory) { $WdkDirectory = $sdk }
$wdk = (Resolve-Path -LiteralPath $WdkDirectory).Path
foreach ($required in "Include/$KitVersion/um/iddcx/1.6/IddCx.h",
    'Include/wdf/umdf/2.25/wdf.h', 'Lib/wdf/umdf/x64/2.25/WdfDriverStubUm.lib',
    "Lib/$KitVersion/um/x64/iddcx/1.6/iddcxstub.lib",
    "bin/$KitVersion/x64/stampinf.exe", "bin/$KitVersion/x86/Inf2Cat.exe") {
    if (!(Test-Path -LiteralPath (Join-Path $wdk $required))) { throw "The compatible Windows Driver Kit is missing $required." }
}
$vswhere = Join-Path $programFilesX86 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Install the Visual Studio C++ x64 build tools.' }
$batch = Join-Path $output 'compile.cmd'
$vars = @{
    VC = (Join-Path $vs 'VC/Auxiliary/Build/vcvars64.bat'); SDK = $sdk; WDK = $wdk; KIT = $KitVersion
    SOURCES = $sample.FullName; PACKAGE = $package; VERSION = $DriverVersion
    DATE = [DateTime]::Now.ToString('MM/dd/yyyy', [Globalization.CultureInfo]::InvariantCulture)
}
foreach ($entry in $vars.GetEnumerator()) { Set-Item "Env:RELAXDESK_IDD_$($entry.Key)" $entry.Value }
@'
@echo off
setlocal
call "%RELAXDESK_IDD_VC%" >nul || exit /b 1
set "sdk=%RELAXDESK_IDD_SDK%"
set "wdk=%RELAXDESK_IDD_WDK%"
set "kit=%RELAXDESK_IDD_KIT%"
set "package=%RELAXDESK_IDD_PACKAGE%"
pushd "%RELAXDESK_IDD_SOURCES%" || exit /b 1
"%sdk%\bin\%kit%\x64\tracewpp.exe" -um "-cfgdir:%sdk%\bin\%kit%\WppConfig\Rev1" -scan:Trace.h -odir:. Driver.cpp || exit /b 1
cl.exe /nologo /c /O2 /Z7 /EHsc /std:c++17 /MT /wd4005 /D_WIN64 /D_AMD64_ /DAMD64 /D_ATL_NO_WIN_SUPPORT /DUMDF_DRIVER /DIDDCX_VERSION_MAJOR=1 /DIDDCX_VERSION_MINOR=6 /DIDDCX_MINIMUM_VERSION_REQUIRED=4 /DUMDF_VERSION_MAJOR=2 /DUMDF_VERSION_MINOR=25 /DUMDF_MINIMUM_VERSION_REQUIRED=25 "/I%wdk%\Include\wdf\umdf\2.25" "/I%wdk%\Include\%kit%\um\iddcx\1.6" "/I%wdk%\Include\%kit%\km" Driver.cpp || exit /b 1
link.exe /nologo /dll /debug:full /opt:ref /opt:icf /pdb:"%package%\RelaxDeskVirtualDisplay.pdb" /pdbaltpath:RelaxDeskVirtualDisplay.pdb /out:"%package%\RelaxDeskVirtualDisplay.dll" /implib:RelaxDeskVirtualDisplay.lib /export:FxDriverEntryUm Driver.obj "%wdk%\Lib\wdf\umdf\x64\2.25\WdfDriverStubUm.lib" "%wdk%\Lib\%kit%\um\x64\iddcx\1.6\iddcxstub.lib" onecoreuap.lib avrt.lib d3d11.lib dxgi.lib ntdll.lib libucrt.lib libvcruntime.lib || exit /b 1
copy /y IddSampleDriver.inf "%package%\RelaxDeskVirtualDisplay.inf" >nul || exit /b 1
"%wdk%\bin\%kit%\x64\stampinf.exe" -f "%package%\RelaxDeskVirtualDisplay.inf" -a amd64 -u 2.25.0 -d "%RELAXDESK_IDD_DATE%" -v "%RELAXDESK_IDD_VERSION%" || exit /b 1
"%wdk%\bin\%kit%\x86\Inf2Cat.exe" "/driver:%package%" /os:10_VB_X64,10_CO_X64,10_NI_X64,10_GE_X64 /uselocaltime || exit /b 1
popd
'@ | Set-Content -LiteralPath $batch -Encoding ascii
try {
    $log = Join-Path $output 'compile.log'
    & $env:ComSpec /d /c $batch *> $log
    $result = $LASTEXITCODE
    Get-Content -LiteralPath $log -Tail 30 | Out-Host
    if ($result -or !(Test-Path -LiteralPath (Join-Path $package 'RelaxDeskVirtualDisplay.cat'))) {
        throw "The unsigned driver package build failed. See $log."
    }
} finally {
    foreach ($name in $vars.Keys) { Remove-Item "Env:RELAXDESK_IDD_$name" -ErrorAction SilentlyContinue }
}
Copy-Item -LiteralPath (Join-Path $sample.FullName 'LICENSE') -Destination (Join-Path $output 'MICROSOFT-SAMPLE-LICENSE.txt')
$ddf = Join-Path $output 'submission.ddf'
$files = 'RelaxDeskVirtualDisplay.inf', 'RelaxDeskVirtualDisplay.dll', 'RelaxDeskVirtualDisplay.pdb', 'RelaxDeskVirtualDisplay.cat'
@(
    '.OPTION EXPLICIT'
    '.Set Cabinet=on'
    '.Set Compress=on'
    '.Set CompressionType=MSZIP'
    '.Set MaxDiskSize=0'
    '.Set CabinetNameTemplate=RelaxDeskVirtualDisplay.cab'
    '.Set DestinationDir=RelaxDeskVirtualDisplay'
    ".Set DiskDirectoryTemplate=""$output"""
    ".Set InfFileName=""$output\submission.inf"""
    ".Set RptFileName=""$output\submission.rpt"""
    foreach ($file in $files) { '"' + (Join-Path $package $file) + '"' }
) | Set-Content -LiteralPath $ddf -Encoding ascii
& makecab.exe /f $ddf | Out-Host
if ($LASTEXITCODE -or !(Test-Path -LiteralPath (Join-Path $output 'RelaxDeskVirtualDisplay.cab'))) {
    throw 'The driver package built successfully, but MakeCab did not produce the signing submission.'
}
Write-Output "Unsigned driver package for signing: $package"
