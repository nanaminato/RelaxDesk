#Requires -Version 7.0
[CmdletBinding()]
param([ValidateSet('Host', 'Viewer')][string[]] $Role = @('Host', 'Viewer'))

$ErrorActionPreference = 'Stop'
$uninstallRoot = 'HKCU:/Software/Microsoft/Windows/CurrentVersion/Uninstall'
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
    [ordered]@{
        role = $name.ToLowerInvariant()
        state = $state
        innoRegisteredLocation = $innoApp.InstallLocation
        innoReceiptRoot = $innoReceipt.Root
        innoRegisteredVersion = $innoApp.DisplayVersion
        relaxPackRegisteredLocation = $relaxPackApp.InstallLocation
        relaxPackRegisteredVersion = $relaxPackApp.DisplayVersion
    }
})
ConvertTo-Json -InputObject $reports -Depth 3
