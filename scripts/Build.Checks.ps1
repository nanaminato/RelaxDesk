function Assert-RelaxDeskEnvironment {
    param([switch]$Android, [switch]$Test, [switch]$Media, [switch]$ReleasePackage, [switch]$Installer)

    $failures = [Collections.Generic.List[string]]::new()
    function Test-Requirement([string]$Name, [scriptblock]$Probe) {
        try {
            $detail = & $Probe
            Write-Host "[OK] $Name $detail"
        } catch {
            $failures.Add("$Name - $($_.Exception.Message)")
        }
    }
    Test-Requirement '.NET SDK' {
        $requested = (Get-Content global.json -Raw | ConvertFrom-Json).sdk.version
        $version = & dotnet --version
        if ($LASTEXITCODE -or $version -notmatch '^\d+\.\d+\.\d+$' -or
            [version]$version -lt [version]$requested -or
            ($version -replace '\d{2}$','') -ne ($requested -replace '\d{2}$','')) {
            throw "Install stable SDK $requested (global.json, latestPatch)."
        }
        $version
    }
    if ($Android) {
        Test-Requirement 'Android workload' {
            $installed = & dotnet workload list
            if ($LASTEXITCODE -or !($installed -match '^\s*android\s')) { throw 'Run dotnet workload install android.' }
        }
        Test-Requirement 'Android SDK' {
            if (!$env:ANDROID_HOME -or !(Test-Path "$env:ANDROID_HOME/platforms/android-37.0/android.jar")) {
                throw 'Set ANDROID_HOME to an SDK with platform android-37.0.'
            }
            $env:ANDROID_HOME
        }
        Test-Requirement 'JDK' {
            if (!$env:JAVA_HOME -or !(Test-Path "$env:JAVA_HOME/bin/javac*")) { throw 'Set JAVA_HOME to JDK 21.' }
            $env:JAVA_HOME
        }
        if ($Media) {
            Test-Requirement 'Android ARM64 native input' {
                foreach ($asset in 'libjuice.so','librelaxdesk_quic_client.so','libopus.so','notices/OPUS-COPYING.txt',
                    'notices/libjuice-LICENSE','notices/MsQuic-LICENSE','notices/MsQuic-THIRD-PARTY-NOTICES','notices/QuicTLS-LICENSE') {
                    if (!(Test-Path "build/android-native/arm64-v8a/$asset")) { throw "Missing $asset. See docs/guides/ANDROID-VIEWER.md." }
                }
            }
        }
    } else {
        Test-Requirement 'Windows x64' {
            if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
                throw 'Use x64 PowerShell 7 on Windows.'
            }
        }
        Test-Requirement 'MSVC, CMake and Ninja' {
            $tools = Get-RelaxDeskToolchain
            $info = & $tools.CMake --version
            if ($LASTEXITCODE -or $info[0] -notmatch 'version (\d+\.\d+\.\d+)' -or [version]$Matches[1] -lt [version]'3.24.0') {
                throw 'Install Visual Studio C++ CMake tools (CMake >= 3.24).'
            }
            $info[0]
        }
        Test-Requirement 'Windows SDK' {
            $kits = Get-ItemPropertyValue 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows Kits\Installed Roots' KitsRoot10
            $sdk = Get-ChildItem "$kits/bin" -Directory -Filter '10.*' | Where-Object {
                [version]$_.Name -ge [version]'10.0.26100.0' -and (Test-Path "$($_.FullName)/x64/fxc.exe")
            } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
            if (!$sdk) { throw 'Install Windows SDK 10.0.26100.0 or later with x64 fxc.exe.' }
            $sdk.Name
        }
        Test-Requirement 'Windows Desktop Runtime' {
            if (!(& dotnet --list-runtimes | Select-String '^Microsoft.WindowsDesktop.App 11\.0\.\d+ ')) { throw 'Install .NET 11 Desktop Runtime x64.' }
        }
        if ($Media) { Test-Requirement 'Git' { git --version; if ($LASTEXITCODE) { throw 'Install Git.' } } }
        if ($ReleasePackage) {
            Test-Requirement 'Release source' {
                $changes = & git status --porcelain
                if ($LASTEXITCODE -or $changes) { throw 'Role ZIPs require a clean Git checkout. Check git status --short.' }
            }
        }
        if ($Installer) {
            Test-Requirement 'RelaxPack revision' {
                $pin = (Get-Content packaging/relaxpack/SOURCE-REVISION.txt -Raw).Trim()
                if ($pin -cnotmatch '^[a-f0-9]{40}$') { throw 'Invalid RelaxPack source pin.' }
                if (Test-Path build/RelaxPack) { Assert-RelaxDeskCheckout build/RelaxPack $pin }
                $pin
            }
        }
        if ($Test) {
            Test-Requirement 'Node.js' {
                $node = & node -p 'process.versions.node'
                $version = $node -as [version]
                $supported = ($version.Major -eq 22 -and $version -ge [version]'22.22.3') -or
                    ($version.Major -eq 24 -and $version -ge [version]'24.15.0') -or $version -ge [version]'26.0.0'
                if ($LASTEXITCODE -or !$supported) {
                    throw 'RelayAdmin needs Node.js ^22.22.3, ^24.15.0 or >=26.'
                }
                $node
            }
            Test-Requirement 'npm' { npm --version; if ($LASTEXITCODE) { throw 'Install npm.' } }
        }
    }
    if ($failures.Count) { throw ("Build prerequisites failed:`n - " + ($failures -join "`n - ")) }
}

function Assert-RelaxDeskCheckout([string]$Directory, [string]$Revision) {
    if (!(Test-Path -LiteralPath "$Directory/.git")) { throw "Expected a Git checkout in $Directory." }
    $head = git -C $Directory rev-parse HEAD
    if ($LASTEXITCODE -or $head -cne $Revision) { throw "Expected $Revision in $Directory. Move the existing checkout aside or select that revision." }
    $pending = git -C $Directory status --porcelain
    if ($LASTEXITCODE -or $pending) { throw "Local changes in $Directory. Use a clean checkout." }
}
