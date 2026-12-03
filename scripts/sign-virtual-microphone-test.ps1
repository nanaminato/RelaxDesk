param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{40}$')][string]$CertificateThumbprint,
    [Parameter(Mandatory)][string]$Inf2CatPath,
    [string]$UnsignedDirectory = 'build/microphone-driver/unsigned',
    [string]$SignToolPath
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Push-Location -LiteralPath $root
try {
    $certificate = Get-Item -LiteralPath "Cert:/CurrentUser/My/$CertificateThumbprint"
    if (!$certificate.HasPrivateKey) { throw 'The test certificate has no accessible private key.' }
    $inf2cat = (Resolve-Path -LiteralPath $Inf2CatPath).Path
    if ($SignToolPath) {
        $sign = (Get-Item -LiteralPath $SignToolPath).FullName
    } else {
        $kit = Join-Path "${env:ProgramFiles(x86)}" 'Windows Kits/10/bin'
        if (Test-Path -LiteralPath $kit -PathType Container) {
            $sign = Get-ChildItem -LiteralPath $kit -Directory |
                Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
                Sort-Object { [version]$_.Name } -Descending |
                ForEach-Object { Join-Path $_.FullName 'x64/signtool.exe' } |
                Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
                Select-Object -First 1
        }
    }
    if (!$sign -or !(Test-Path -LiteralPath $sign -PathType Leaf)) {
        throw 'Windows SDK x64 SignTool is required. Specify its location with -SignToolPath.'
    }
    $stem = 'RelaxDeskVirtualMicrophone'
    $members = @("$stem.inf", "$stem.sys", "$stem.cat")
    $id = [guid]::NewGuid().ToString('N')
    $staging = Join-Path $root "build/microphone-driver/signing-$id"
    $output = Join-Path $root "build/microphone-driver/test-signed-$id"
    $null = New-Item -Path $staging -ItemType Directory
    try {
        foreach ($member in $members[0..1]) {
            Copy-Item -LiteralPath (Join-Path $UnsignedDirectory $member) -Destination (Join-Path $staging $member)
        }
        $marker = Join-Path $UnsignedDirectory 'LAB-TONE.txt'
        if (Test-Path -LiteralPath $marker -PathType Leaf) {
            Copy-Item -LiteralPath $marker -Destination $staging
        }
        $sys = Join-Path $staging "$stem.sys"
        & $sign sign /fd SHA256 /s My /sha1 $CertificateThumbprint $sys
        if ($LASTEXITCODE) { throw 'Test SYS signature failed.' }
        & $inf2cat "/driver:$staging" '/os:10_VB_X64,10_CO_X64,10_NI_X64,10_GE_X64,ServerFE_X64,Server2025_X64' /uselocaltime
        $catalog = Join-Path $staging "$stem.cat"
        if ($LASTEXITCODE -or !(Test-Path -LiteralPath $catalog -PathType Leaf)) { throw 'Test catalog generation failed.' }
        & $sign sign /fd SHA256 /s My /sha1 $CertificateThumbprint $catalog
        if ($LASTEXITCODE) { throw 'Test catalog signature failed.' }
        foreach ($member in $members[0..1]) {
            & $sign verify /pa /c $catalog (Join-Path $staging $member)
            if ($LASTEXITCODE) { throw "Test certificate trust or catalog member verification failed: $member." }
        }
        [IO.Directory]::Move($staging, $output)
        Write-Output "Test-signed driver package: $output"
    } finally {
        if (Test-Path -LiteralPath $staging -PathType Container) {
            foreach ($member in ($members + 'LAB-TONE.txt')) {
                Remove-Item -LiteralPath (Join-Path $staging $member) -ErrorAction SilentlyContinue
            }
            Remove-Item -LiteralPath $staging
        }
    }
} finally {
    Pop-Location
}
