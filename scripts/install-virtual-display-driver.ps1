param(
    [Parameter(Mandatory)][string]$DriverDirectory,
    [switch]$VerifyOnly
)

$ErrorActionPreference = 'Stop'
$stem = 'RelaxDeskVirtualDisplay'
$source = Get-Item -LiteralPath $DriverDirectory
if (!$source.PSIsContainer -or ($source.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Use an ordinary directory for the signed driver package.'
}
$members = @("$stem.cat", "$stem.inf", "$stem.dll")
foreach ($member in $members) {
    $file = Get-Item -LiteralPath (Join-Path $source.FullName $member)
    if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Invalid driver package member: $member"
    }
}
if (!$VerifyOnly) {
    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run the installation from an administrator PowerShell, or use -VerifyOnly.'
    }
}

$kit = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Windows Kits/10/bin'
$signTool = Get-ChildItem -LiteralPath $kit -Directory -ErrorAction SilentlyContinue |
    Where-Object Name -match '^\d+\.\d+\.\d+\.\d+$' |
    Sort-Object { [version]$_.Name } -Descending |
    ForEach-Object { Join-Path $_.FullName 'x64/signtool.exe' } |
    Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
    Select-Object -First 1
if (!$signTool) { throw 'Windows SDK x64 SignTool is required.' }

$catalog = Join-Path $source.FullName "$stem.cat"
$signature = Get-AuthenticodeSignature -LiteralPath $catalog
if ($signature.Status -ne 'Valid' -or $null -eq $signature.SignerCertificate) {
    throw "The driver catalog is not trusted (Authenticode: $($signature.Status))."
}
& $signTool verify /kp $catalog | Out-Host
if ($LASTEXITCODE) { throw 'The catalog failed Windows driver-policy signature verification.' }
foreach ($member in @("$stem.inf", "$stem.dll")) {
    & $signTool verify /kp /c $catalog (Join-Path $source.FullName $member) | Out-Host
    if ($LASTEXITCODE) { throw "The catalog does not authenticate $member." }
}

$inf = Join-Path $source.FullName "$stem.inf"
$content = Get-Content -LiteralPath $inf -Raw
if ($content -notmatch '(?mi)^CatalogFile\s*=\s*RelaxDeskVirtualDisplay\.cat\s*$' -or
    $content -notmatch '(?mi)^%DeviceName%\s*=\s*[^,\r\n]+,\s*RelaxDeskVirtualDisplay\s*$') {
    throw 'The INF does not declare the RelaxDesk virtual display hardware ID and catalog.'
}
if ($VerifyOnly) {
    Write-Output 'Verified the driver catalog, signed INF and DLL, and hardware ID.'
    return
}

& (Join-Path $env:SystemRoot 'System32/pnputil.exe') /add-driver $inf | Out-Host
if ($LASTEXITCODE) { throw "Windows could not stage the virtual display driver (exit $LASTEXITCODE)." }
