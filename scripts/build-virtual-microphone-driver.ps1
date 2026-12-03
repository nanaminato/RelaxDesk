param(
    [string]$WdkDirectory = 'build/wdk/x64-26100.6584/c',
    [string]$KitVersion = '10.0.26100.0',
    [string]$Inf2CatPath = '',
    [string]$OutputDirectory = 'build/microphone-driver/unsigned',
    [switch]$LabTone
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Push-Location -LiteralPath $root
try {
    $wdk = (Resolve-Path -LiteralPath $WdkDirectory).Path
    $kernelHeaders = Join-Path $wdk "Include/$KitVersion/km"
    $kernelLibraries = Join-Path $wdk "Lib/$KitVersion/km/x64"
    if (!(Test-Path (Join-Path $kernelHeaders 'portcls.h')) -or !(Test-Path (Join-Path $kernelLibraries 'portcls.lib'))) {
        throw 'The selected x64 WDK does not contain PortCls.'
    }
    $vswhere = "${env:ProgramFiles(x86)}/Microsoft Visual Studio/Installer/vswhere.exe"
    $vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (!$vs) { throw 'Install the Visual Studio C++ x64 build tools.' }
    $vcvars = Join-Path $vs 'VC/Auxiliary/Build/vcvars64.bat'
    if ($LabTone -and !$PSBoundParameters.ContainsKey('OutputDirectory')) {
        throw 'Specify a new output directory for the synthetic lab driver.'
    }
    if ($LabTone -and (Test-Path -LiteralPath $OutputDirectory)) {
        throw 'The synthetic lab driver requires a fresh output directory.'
    }
    $output = New-Item -ItemType Directory -Force -Path $OutputDirectory
    $labMarker = Join-Path $output.FullName 'LAB-TONE.txt'
    if ($LabTone) {
        Set-Content -LiteralPath $labMarker 'Synthetic 600 Hz capture stimulus. Dedicated lab use only.'
    } elseif (Test-Path -LiteralPath $labMarker) {
        throw 'Choose an output directory that has not been used for a synthetic lab driver.'
    }
    $toneDefine = if ($LabTone) { '/DRELAXDESK_LAB_TONE' } else { '' }
    if ($Inf2CatPath) { $Inf2CatPath = (Resolve-Path -LiteralPath $Inf2CatPath).Path }
    $catalog = Join-Path $output.FullName 'RelaxDeskVirtualMicrophone.cat'
    if (Test-Path -LiteralPath $catalog -PathType Leaf) { Remove-Item -LiteralPath $catalog }
    $buildRoot = New-Item -ItemType Directory -Force -Path 'build/microphone-driver'
    $intermediate = Join-Path $buildRoot.FullName ("compile-$([Guid]::NewGuid().ToString('N'))")
    $command = "$intermediate.cmd"
    $object = "$intermediate.obj"
    $driver = "$intermediate.sys"
    @('@echo off',
      ('call "{0}" >nul || exit /b 1' -f $vcvars),
      ('cl /nologo /c /kernel /W4 /WX /O2 /GS /std:c++20 /D_AMD64_ /DAMD64 {2} /I"{0}" /Fo:"{1}" src\RelaxDesk.VirtualMicrophone\adapter.cpp || exit /b 1' -f $kernelHeaders, $object, $toneDefine),
      ('link /nologo /driver:wdm /subsystem:native /machine:x64 /entry:GsDriverEntry /nodefaultlib /nxcompat /dynamicbase /integritycheck /libpath:"{0}" /out:"{1}" "{2}" PortCls.lib ntoskrnl.lib hal.lib Wdmsec.lib BufferOverflowK.lib' -f $kernelLibraries, $driver, $object)
    ) | Set-Content -LiteralPath $command -Encoding ascii
    try {
        & $env:ComSpec /d /c $command
        if ($LASTEXITCODE) { throw 'Virtual microphone driver build failed.' }
        $binary = [IO.File]::ReadAllBytes($driver)
        $pe = [BitConverter]::ToInt32($binary, 0x3c)
        if ($pe -lt 64 -or $pe -gt ($binary.Length - 96) -or
            [BitConverter]::ToUInt32($binary, $pe) -ne 0x4550 -or
            [BitConverter]::ToUInt16($binary, $pe + 4) -ne 0x8664 -or
            [BitConverter]::ToUInt16($binary, $pe + 24) -ne 0x20b -or
            [BitConverter]::ToUInt16($binary, $pe + 92) -ne 1 -or
            ([BitConverter]::ToUInt16($binary, $pe + 94) -band 0x01c0) -ne 0x01c0) {
            throw 'The driver PE must be native x64 with ASLR, integrity checking and NX enabled.'
        }
        $inf = Join-Path $output.FullName 'RelaxDeskVirtualMicrophone.inf'
        $sourceInf = 'src/RelaxDesk.VirtualMicrophone/RelaxDeskVirtualMicrophone.inf'
        if ($LabTone) {
            $contents = Get-Content -LiteralPath $sourceInf -Raw
            $pattern = '(?m)^(DriverVer=[^,\r\n]+,)[^\r\n]+'
            if ([regex]::Matches($contents, $pattern).Count -ne 1) { throw 'Expected one driver version.' }
            [IO.File]::WriteAllText($inf, ($contents -replace $pattern, '${1}0.0.0.1'))
        } else {
            Copy-Item -LiteralPath $sourceInf -Destination $inf
        }
        & (Join-Path $wdk "tools/$KitVersion/x64/infverif.exe") /w $inf
        if ($LASTEXITCODE) { throw 'Virtual microphone INF verification failed.' }
        Copy-Item -LiteralPath $driver -Destination (Join-Path $output.FullName 'RelaxDeskVirtualMicrophone.sys')
        if ($Inf2CatPath) {
            & $Inf2CatPath "/driver:$($output.FullName)" '/os:10_VB_X64,10_CO_X64,10_NI_X64,10_GE_X64,ServerFE_X64,Server2025_X64' /uselocaltime
            if ($LASTEXITCODE -or !(Test-Path -LiteralPath $catalog -PathType Leaf)) {
                throw 'Virtual microphone catalog generation failed.'
            }
        }
    } finally {
        Remove-Item -LiteralPath $command
        if (Test-Path -LiteralPath $object -PathType Leaf) { Remove-Item -LiteralPath $object }
        if (Test-Path -LiteralPath $driver -PathType Leaf) { Remove-Item -LiteralPath $driver }
    }
} finally {
    Pop-Location
}
