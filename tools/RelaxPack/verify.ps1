#Requires -Version 7.0
[CmdletBinding()]
param(
    [string] $OutputDirectory = (Join-Path $PSScriptRoot 'out/acceptance'),
    [switch] $Authenticode,
    [ValidateSet('All', 'Installer', 'Cli', 'DotNet')]
    [string] $Suite = 'All'
)

$ErrorActionPreference = 'Stop'
$output = [IO.Path]::GetFullPath($OutputDirectory, $PWD.Path)
if (Test-Path -LiteralPath $output) {
    throw 'Choose a fresh acceptance output directory.'
}
$architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
if (![OperatingSystem]::IsWindows() -or $architecture -notin @('x64', 'arm64')) {
    throw 'The acceptance suite requires Windows x64 or ARM64.'
}
$runtime = "win-$architecture"

Push-Location $PSScriptRoot
$certificate = $null
$originalConsoleEncoding = [Console]::OutputEncoding
try {
    [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
    Write-Host '== Build and publish acceptance prerequisites =='
    & (Join-Path $PSScriptRoot 'verify-locales.ps1')
    dotnet build RelaxPack.slnx -c Release
    if ($LASTEXITCODE) { throw "Release build failed ($LASTEXITCODE)." }

    $engineDirectory = Join-Path $output 'engine'
    & (Join-Path $PSScriptRoot 'publish-engine.ps1') -Runtime $runtime -Output $engineDirectory
    $engine = Join-Path $engineDirectory 'RelaxPack.Bootstrapper.exe'
    $cli = Join-Path $PSScriptRoot 'src/RelaxPack.Cli/bin/Release/net11.0/RelaxPack.Cli.dll'
    $engineDeployment = & dotnet $cli inspect --deployment $engine | ConvertFrom-Json
    if ($LASTEXITCODE -or $engineDeployment.deploymentType -cne 'native-aot' -or $engineDeployment.runtimeRequirements) {
        throw 'Expected the Bootstrapper to be detected as Native AOT without external .NET requirements.'
    }

    $signTool = $null
    if ($Authenticode -and $Suite -ne 'DotNet') {
        $sdk = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin'
        $signTool = Get-ChildItem -LiteralPath $sdk -Directory |
            Where-Object { $_.Name -as [version] } |
            Sort-Object { [version]$_.Name } -Descending |
            ForEach-Object { Join-Path $_.FullName "$architecture/signtool.exe" } |
            Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
            Select-Object -First 1
        if (!$signTool) { throw "Windows SDK $architecture SignTool is required for Authenticode acceptance." }
        $subject = 'CN=RelaxPack Acceptance ' + [guid]::NewGuid().ToString('N')
        $certificate = New-SelfSignedCertificate -Type CodeSigningCert -Subject $subject `
            -CertStoreLocation Cert:/CurrentUser/My -NotAfter (Get-Date).AddHours(2)
    }

    $acceptance = Join-Path $PSScriptRoot 'acceptance'
    $artifacts = @{ Output = $output; Cli = $cli; Engine = $engine }
    if ($Suite -in 'All', 'Installer') {
        Write-Host '== Installer lifecycle =='
        $tests = Join-Path $PSScriptRoot 'src/RelaxPack.Tests/bin/Release/net11.0/RelaxPack.Tests.dll'
        $testArguments = @($tests, $engine, (Join-Path $output 'tests'))
        if ($certificate) { $testArguments += @($signTool, $certificate.Thumbprint) }
        dotnet @testArguments
        if ($LASTEXITCODE) { throw "Installer acceptance failed ($LASTEXITCODE)." }
    }
    if ($Suite -in 'All', 'Cli') {
        Write-Host '== CLI contract and plain-files package =='
        & (Join-Path $acceptance 'Test-CliContract.ps1') @artifacts -SourceRoot $PSScriptRoot

        Write-Host '== Read-only driver inspection =='
        & (Join-Path $acceptance 'Test-DriverInspection.ps1') @artifacts -Architecture $architecture `
            -SignTool $signTool -CertificateThumbprint $certificate.Thumbprint
    }
    if ($Suite -in 'All', 'DotNet') {
        Write-Host '== .NET package examples and VM kit =='
        & (Join-Path $acceptance 'Test-DotNetExamples.ps1') @artifacts -SourceRoot $PSScriptRoot -Architecture $architecture

        Write-Host '== .NET deployment, recovery and runtime selection =='
        & (Join-Path $acceptance 'Test-DotNetLifecycle.ps1') @artifacts -Architecture $architecture
    }
} finally {
    try {
        if ($certificate) {
            Remove-Item -LiteralPath "Cert:/CurrentUser/My/$($certificate.Thumbprint)" -DeleteKey
        }
    } finally {
        [Console]::OutputEncoding = $originalConsoleEncoding
        Pop-Location
    }
}
