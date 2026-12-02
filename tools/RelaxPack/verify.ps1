#Requires -Version 7.0
[CmdletBinding()]
param(
    [string] $OutputDirectory = (Join-Path $PSScriptRoot 'out/acceptance'),
    [switch] $Authenticode
)

$ErrorActionPreference = 'Stop'
$output = [IO.Path]::GetFullPath($OutputDirectory, $PWD.Path)
if (Test-Path -LiteralPath $output) {
    throw 'Choose a fresh acceptance output directory.'
}
if (![OperatingSystem]::IsWindows() -or
    [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne [Runtime.InteropServices.Architecture]::X64) {
    throw 'The acceptance suite requires Windows x64.'
}

Push-Location $PSScriptRoot
$certificate = $null
try {
    dotnet build RelaxPack.slnx -c Release
    if ($LASTEXITCODE) { throw "Release build failed ($LASTEXITCODE)." }

    $engineDirectory = Join-Path $output 'engine'
    & (Join-Path $PSScriptRoot 'publish-engine.ps1') -Output $engineDirectory
    $engine = Join-Path $engineDirectory 'RelaxPack.Bootstrapper.exe'
    $tests = Join-Path $PSScriptRoot 'src/RelaxPack.Tests/bin/Release/net11.0/RelaxPack.Tests.dll'
    $testArguments = @($tests, $engine, (Join-Path $output 'tests'))
    if ($Authenticode) {
        $sdk = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin'
        $signTool = Get-ChildItem -LiteralPath $sdk -Directory |
            Where-Object { $_.Name -as [version] } |
            Sort-Object { [version]$_.Name } -Descending |
            ForEach-Object { Join-Path $_.FullName 'x64/signtool.exe' } |
            Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
            Select-Object -First 1
        if (!$signTool) { throw 'Windows SDK x64 SignTool is required for Authenticode acceptance.' }
        $subject = 'CN=RelaxPack Acceptance ' + [guid]::NewGuid().ToString('N')
        $certificate = New-SelfSignedCertificate -Type CodeSigningCert -Subject $subject `
            -CertStoreLocation Cert:/CurrentUser/My -NotAfter (Get-Date).AddHours(2)
        $testArguments += @($signTool, $certificate.Thumbprint)
    }
    dotnet @testArguments
    if ($LASTEXITCODE) { throw "Installer acceptance failed ($LASTEXITCODE)." }
} finally {
    try {
        if ($certificate) {
            Remove-Item -LiteralPath "Cert:/CurrentUser/My/$($certificate.Thumbprint)" -DeleteKey
        }
    } finally { Pop-Location }
}
