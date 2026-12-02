param([Parameter(Mandatory)][string]$InfPath)

$ErrorActionPreference = 'Stop'
$inVersion = $false
$versions = @(
    foreach ($line in Get-Content -LiteralPath $InfPath) {
        if ($line -match '^\s*\[([^\]]+)\]\s*(?:;.*)?$') {
            $inVersion = $Matches[1] -ieq 'Version'
        } elseif ($inVersion -and $line -match '^\s*DriverVer\s*=') {
            if ($line -notmatch '^\s*DriverVer\s*=\s*\d{2}/\d{2}/\d{4}\s*,\s*(\d{1,5}(?:\.\d{1,5}){3})\s*(?:;.*)?$') {
                throw 'Invalid virtual microphone DriverVer.'
            }
            $version = [version]$Matches[1]
            if (@($version.Major, $version.Minor, $version.Build, $version.Revision).Where({ $_ -gt 65535 }).Count) {
                throw 'Virtual microphone DriverVer component exceeds 65535.'
            }
            $version
        }
    }
)
if ($versions.Count -ne 1) { throw 'Expected exactly one virtual microphone DriverVer in [Version].' }
$versions[0].ToString()
