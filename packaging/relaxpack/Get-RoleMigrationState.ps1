#Requires -Version 7.0
[CmdletBinding()]
param([ValidateSet('Host', 'Viewer')][string[]] $Role = @('Host', 'Viewer'))

$ErrorActionPreference = 'Stop'
$uninstallRoot = 'HKCU:/Software/Microsoft/Windows/CurrentVersion/Uninstall'
$appPaths = 'Software\Microsoft\Windows\CurrentVersion\App Paths'

function Get-ViewerRunAliases {
    $nativeView = if ([Environment]::Is64BitOperatingSystem) { 'Registry64' } else { 'Registry32' }
    # App Paths is shared between WOW64 views under both hives on supported Windows.
    foreach ($hive in 'CurrentUser', 'LocalMachine') {
        $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey($hive, $nativeView)
        try {
            foreach ($aliasName in 'rdesk.exe', 'relaxpack-rdesk.exe') {
                $key = $base.OpenSubKey("$appPaths\$aliasName")
                if ($null -eq $key) { continue }
                try {
                    [ordered]@{
                        name = $aliasName
                        hive = $hive
                        view = $nativeView
                        target = $key.GetValue('', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
                    }
                } finally { $key.Dispose() }
            }
        } finally { $base.Dispose() }
    }
}

$reports = @(foreach ($name in $Role) {
    $innoApp = Get-ItemProperty -LiteralPath (Join-Path $uninstallRoot "RelaxDesk.${name}_is1") -ErrorAction SilentlyContinue
    $innoReceipt = Get-ItemProperty -LiteralPath "HKCU:/Software/RelaxDesk/Installations/$name" -ErrorAction SilentlyContinue
    $relaxPackApp = Get-ItemProperty -LiteralPath (Join-Path $uninstallRoot "RelaxPack.RelaxDesk.$name") -ErrorAction SilentlyContinue
    $hasInno = [bool]($innoApp.DisplayName -or $innoApp.InstallLocation -or $innoReceipt.Root -or $innoReceipt.Receipts)
    $hasRelaxPack = [bool]($relaxPackApp.DisplayName -or $relaxPackApp.InstallLocation)
    $state = if ($hasInno -and $hasRelaxPack) { 'BOTH_REGISTERED' }
        elseif ($hasInno) { 'INNO_REGISTERED' }
        elseif ($hasRelaxPack) { 'RELAXPACK_REGISTERED' }
        else { 'NO_REGISTRATION' }
    $report = [ordered]@{
        role = $name.ToLowerInvariant()
        state = $state
        innoRegisteredLocation = $innoApp.InstallLocation
        innoReceiptRoot = $innoReceipt.Root
        innoRegisteredVersion = $innoApp.DisplayVersion
        relaxPackRegisteredLocation = $relaxPackApp.InstallLocation
        relaxPackRegisteredVersion = $relaxPackApp.DisplayVersion
    }
    if ($name -eq 'Viewer') {
        $report.viewerRunAliases = @(Get-ViewerRunAliases)
    }
    $report
})
ConvertTo-Json -InputObject $reports -Depth 4
