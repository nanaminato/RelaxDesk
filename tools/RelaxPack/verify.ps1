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

    $cli = Join-Path $PSScriptRoot 'src/RelaxPack.Cli/bin/Release/net11.0/RelaxPack.Cli.dll'
    $invalidProject = Join-Path $output 'invalid-project.json'
    $diagnosticFile = Join-Path $output 'invalid-project.stderr.json'
    Set-Content -LiteralPath $invalidProject -Encoding utf8 -Value @('{', '  "schemaVersion": "一"', '}')
    $unexpectedOutput = & dotnet $cli validate $invalidProject 2> $diagnosticFile
    if ($LASTEXITCODE -ne 3 -or $unexpectedOutput) { throw 'Invalid JSON did not produce the expected CLI exit and output streams.' }
    $diagnostic = Get-Content -LiteralPath $diagnosticFile -Raw | ConvertFrom-Json
    if ($diagnostic.code -cne 'INVALID_PROJECT' -or $diagnostic.diagnostic.path -cne '$.schemaVersion' -or
        $diagnostic.diagnostic.line -ne 2 -or $diagnostic.diagnostic.byteColumn -ne 25) {
        throw 'CLI did not report the expected one-based UTF-8 error position.'
    }
    Set-Content -LiteralPath $invalidProject -Encoding utf8 -Value '{"schemaVersion":2}'
    $unexpectedOutput = & dotnet $cli validate $invalidProject 2> $diagnosticFile
    if ($LASTEXITCODE -ne 3 -or $unexpectedOutput) { throw 'Invalid schema version did not produce the expected CLI exit and output streams.' }
    $diagnostic = Get-Content -LiteralPath $diagnosticFile -Raw | ConvertFrom-Json
    if ($diagnostic.code -cne 'INVALID_PROJECT' -or $diagnostic.diagnostic.path -cne '$.schemaVersion' -or
        $null -ne $diagnostic.diagnostic.line -or $null -ne $diagnostic.diagnostic.byteColumn) {
        throw 'CLI did not report the expected semantic field path.'
    }

    $example = Join-Path $PSScriptRoot 'examples/files/project.json'
    $report = & dotnet $cli compile $example $engine (Join-Path $output 'cli-example')
    if ($LASTEXITCODE) { throw "CLI example compile failed ($LASTEXITCODE)." }
    $compiled = $report | ConvertFrom-Json
    if ($compiled.code -cne 'OK' -or $compiled.artifacts.Count -ne 3 -or $compiled.artifactDetails.Count -ne 3) {
        throw 'The installer, portable ZIP and checksum file must all appear in the CLI report.'
    }
    for ($index = 0; $index -lt $compiled.artifacts.Count; $index++) {
        $artifact = $compiled.artifactDetails[$index]
        if ($artifact.path -cne $compiled.artifacts[$index] -or
            $artifact.bytes -ne (Get-Item -LiteralPath $artifact.path).Length -or
            $artifact.sha256 -cne (Get-FileHash -LiteralPath $artifact.path).Hash.ToLowerInvariant()) {
            throw "CLI artifact details do not match the published file: $($artifact.path)"
        }
    }
    Write-Output 'PASS: CLI JSON diagnostics and build artifact metadata.'
} finally {
    try {
        if ($certificate) {
            Remove-Item -LiteralPath "Cert:/CurrentUser/My/$($certificate.Thumbprint)" -DeleteKey
        }
    } finally { Pop-Location }
}
