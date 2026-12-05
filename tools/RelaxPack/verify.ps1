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
    $tests = Join-Path $PSScriptRoot 'src/RelaxPack.Tests/bin/Release/net11.0/RelaxPack.Tests.dll'
    $testArguments = @($tests, $engine, (Join-Path $output 'tests'))
    if ($Authenticode) {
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
        $testArguments += @($signTool, $certificate.Thumbprint)
    }
    dotnet @testArguments
    if ($LASTEXITCODE) { throw "Installer acceptance failed ($LASTEXITCODE)." }

    $help = (& dotnet $cli --help) -join "`n"
    if ($LASTEXITCODE -or $help -notmatch '(?m)^  init ' -or $help -notmatch '(?m)^  compile ') {
        throw 'CLI general help must list supported commands.'
    }
    $help = (& dotnet $cli --language ja-JP plan --help) -join "`n"
    if ($LASTEXITCODE -or $help -notmatch 'RelaxPack コマンド' -or
        $help -notmatch '(?m)^  plan --deployment ' -or $help -match '(?m)^  compile ') {
        throw 'CLI command help must show only the localized plan topic.'
    }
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
    $schema = Join-Path $PSScriptRoot 'relaxpack.schema.json'
    $cliSchema = (& dotnet $cli schema) -join "`n"
    if ($LASTEXITCODE -or $cliSchema -cne ((Get-Content -LiteralPath $schema) -join "`n")) {
        throw 'CLI schema output differs from the source schema.'
    }
    $schemaProject = Get-Content -LiteralPath $example -Raw | ConvertFrom-Json -AsHashtable
    foreach ($boundary in @(
        @{ Type = 'dword'; Value = '4294967295'; Valid = $true },
        @{ Type = 'dword'; Value = '4294967296'; Valid = $false },
        @{ Type = 'qword'; Value = '00018446744073709551615'; Valid = $true },
        @{ Type = 'qword'; Value = '18446744073709551616'; Valid = $false },
        @{ Type = 'qword'; Value = '0'; Valid = $true },
        @{ Type = 'qword'; Value = "1`n"; Valid = $false }
    )) {
        $entry = @{ key = 'Software/Example'; name = 'Counter'; value = $boundary.Value }
        $entry[$boundary.Type] = $true
        $schemaProject.registry = @($entry)
        $json = $schemaProject | ConvertTo-Json -Depth 20
        if ((Test-Json -Json $json -SchemaFile $schema -ErrorAction SilentlyContinue) -ne $boundary.Valid) {
            throw "JSON Schema returned the wrong result for $($boundary.Type) value '$($boundary.Value)'."
        }
    }
    Write-Host 'PASS: JSON Schema enforces unsigned DWORD and QWORD decimal boundaries.'

    foreach ($scenario in @(
        @{ Inputs = @{ scope = 'invalid' }; Path = '$.scope' },
        @{ Inputs = @{ installDirectory = '{localAppData}/../escape' }; Path = '$.installDirectory' },
        @{ Inputs = @{ actions = @(@{ phase = 'preInstall'; executable = 'app.exe'; timeoutSeconds = 601 }) }; Path = '$.actions[0].timeoutSeconds' },
        @{ Inputs = @{ actions = @(@{ phase = 'preInstall'; executable = '../app.exe' }) }; Path = '$.actions[0].executable' },
        @{ Inputs = @{ registry = @(@{ key = 'Software/../Example'; name = 'Value'; value = 'test' }) }; Path = '$.registry[0].key' },
        @{ Inputs = @{ registry = @(@{ key = 'Software/Example'; name = 'Value'; value = '4294967296'; dword = $true }) }; Path = '$.registry[0].value' },
        @{ Inputs = @{ environmentVariables = @(@{ name = 'RP_FIXTURE'; value = 'first' }, @{ name = 'rp_fixture'; value = 'second' }) }; Path = '$.environmentVariables[1].name' },
        @{ Inputs = @{ services = @(@{ name = 'Example.PlainFiles.Worker'; displayName = 'Worker'; executable = 'worker.exe' }) }; Path = '$.scope' },
        @{ Inputs = @{ scope = 'machine'; services = @(@{ name = 'Other.Worker'; displayName = 'Worker'; executable = 'worker.exe' }) }; Path = '$.services[0].name' },
        @{ Inputs = @{ scope = 'machine'; services = @(@{ name = 'Example.PlainFiles.Worker'; displayName = 'Worker'; executable = '../worker.exe' }) }; Path = '$.services[0].executable' },
        @{ Inputs = @{ sources = @(@{ directory = 'payload'; destination = '../escape' }) }; Path = '$.sources[0].destination' },
        @{ Inputs = @{ sources = @(@{ directory = 'payload'; exclude = @('*.tmp', 'folder\*.tmp') }) }; Path = '$.sources[0].exclude[1]' },
        @{ Inputs = @{ shortcuts = @(@{ name = 'Example'; location = 'desktop'; target = '../example.exe' }) }; Path = '$.shortcuts[0].target' },
        @{ Inputs = @{ components = @(@{ id = 'extras'; name = 'Extras' }, @{ id = 'Extras'; name = 'Duplicate' }) }; Path = '$.components[1].id' },
        @{ Inputs = @{ branding = @(@{ language = 'en-US'; title = 'Example'; description = 'Test' }, @{ language = 'en-us'; title = 'Duplicate'; description = 'Test' }) }; Path = '$.branding[1].language' },
        @{ Inputs = @{ licenses = @(@{ language = 'ja-JP'; text = 'License' }) }; Path = '$.licenses' },
        @{ Inputs = @{ installerCatalogs = @(@{ language = 'ja-JP'; messages = @{ complete = '' } }) }; Path = '$.installerCatalogs[0].messages.complete' },
        @{ Inputs = @{ runtimeRequirements = @(@{ framework = 'Microsoft.NETCore.App'; minimumVersion = '11.0'; architecture = 'x64' }) }; Path = '$.runtimeRequirements[0].minimumVersion' }
    )) {
        $project = Get-Content -LiteralPath $example -Raw | ConvertFrom-Json -AsHashtable
        foreach ($field in $scenario.Inputs.Keys) { $project[$field] = $scenario.Inputs[$field] }
        $project | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $invalidProject -Encoding utf8
        $unexpectedOutput = & dotnet $cli validate $invalidProject 2> $diagnosticFile
        $validationExit = $LASTEXITCODE
        $diagnostic = Get-Content -LiteralPath $diagnosticFile -Raw | ConvertFrom-Json
        if ($validationExit -ne 3 -or $unexpectedOutput -or $diagnostic.code -cne 'INVALID_PROJECT' -or
            $diagnostic.diagnostic.path -cne $scenario.Path) {
            throw "CLI did not report the expected field path: $($scenario.Path)"
        }
    }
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
    $plainSetup = $compiled.artifacts[0]
    $expectedDigest = (Get-FileHash -LiteralPath $plainSetup).Hash
    $inspection = & dotnet $cli inspect --package $plainSetup --sha256 $expectedDigest | ConvertFrom-Json
    if ($LASTEXITCODE -or $inspection.sha256 -cne $expectedDigest.ToLowerInvariant()) {
        throw 'CLI did not verify the expected package digest.'
    }
    $unexpectedOutput = & dotnet $cli --language ja-JP inspect --package $plainSetup --sha256 ('0' * 64) 2> $diagnosticFile
    $diagnostic = Get-Content -LiteralPath $diagnosticFile -Raw | ConvertFrom-Json
    if ($LASTEXITCODE -ne 4 -or $unexpectedOutput -or $diagnostic.code -cne 'PACKAGE_SHA256_MISMATCH') {
        throw 'CLI did not reject an unexpected package digest on stderr.'
    }

    $unsignedInf = Join-Path $output 'unsigned-driver.inf'
    @'
[Version]
Signature="$Windows NT$"
Class=System
ClassGuid={4d36e97d-e325-11ce-bfc1-08002be10318}
Provider=%Provider%
CatalogFile=unsigned-driver.cat
DriverVer=12/04/2026,1.2.3.4
[Strings]
Provider="RelaxPack Test"
'@ | Set-Content -LiteralPath $unsignedInf -Encoding ascii
    foreach ($language in 'en-US', 'zh-CN', 'zh-TW', 'ja-JP') {
        $unexpectedOutput = & dotnet $cli --language $language inspect --driver-inf $unsignedInf 2> $diagnosticFile
        $inspectExit = $LASTEXITCODE
        $diagnostic = Get-Content -LiteralPath $diagnosticFile -Raw | ConvertFrom-Json
        if ($inspectExit -ne 4 -or $unexpectedOutput -or $diagnostic.code -cne 'DRIVER_INF_INVALID' -or
            $diagnostic.message -notmatch '0x[0-9A-F]{8}') {
            throw "SetupAPI did not reject the unsigned INF in $language."
        }
    }
    foreach ($driverMembers in @(
        @('unsigned-driver.sys'),
        @('../unsigned-driver.sys'),
        @('unsigned-driver.sys', 'UNSIGNED-DRIVER.SYS')
    )) {
        $unexpectedOutput = & dotnet $cli inspect --driver-package $unsignedInf x64 @driverMembers 2> $diagnosticFile
        $inspectExit = $LASTEXITCODE
        $diagnostic = Get-Content -LiteralPath $diagnosticFile -Raw | ConvertFrom-Json
        if ($inspectExit -ne 4 -or $unexpectedOutput -or $diagnostic.code -cne 'DRIVER_PACKAGE_INVALID') {
            throw 'Driver package inspection accepted an unsigned package or unsafe member declaration.'
        }
    }
    $unexpectedOutput = & dotnet $cli inspect --driver-store $unsignedInf x64 'unsigned-driver.sys' 2> $diagnosticFile
    $inspectExit = $LASTEXITCODE
    $diagnostic = Get-Content -LiteralPath $diagnosticFile -Raw | ConvertFrom-Json
    if ($inspectExit -ne 4 -or $unexpectedOutput -or $diagnostic.code -cne 'DRIVER_STORE_INSPECTION_FAILED') {
        throw 'Driver Store inspection accepted an unverified package.'
    }
    if ($Authenticode) {
        # Compile and inspect only. The fixture files are deliberately untrusted.
        $signingFixture = Join-Path $output 'driver-signing'
        $payload = [IO.Directory]::CreateDirectory((Join-Path $signingFixture 'payload')).FullName
        Copy-Item -LiteralPath $unsignedInf -Destination (Join-Path $payload 'sample.inf')
        Set-Content -LiteralPath (Join-Path $payload 'sample.cat') -Value 'Untrusted catalog fixture'
        Set-Content -LiteralPath (Join-Path $payload 'sample.sys') -Value 'Untrusted driver fixture'
        $driverConfig = @{
            schemaVersion = 1; scope = 'machine'
            sources = @(@{ directory = 'payload'; destination = 'Driver' })
            product = @{ id = 'Example.DriverSigning'; name = 'Driver Signing'; version = '1.0'; publisher = 'Example' }
            drivers = @(@{ id = 'example'; mode = 'root'; architecture = $architecture; inf = 'Driver/sample.inf';
                catalog = 'Driver/sample.cat'; members = @('sample.sys'); hardwareId = 'ROOT\RELAXPACK_SIGNING_FIXTURE' })
        }
        $driverProject = Join-Path $signingFixture 'driver.json'
        $driverConfig | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $driverProject -Encoding utf8
        $signedDriver = & dotnet $cli compile $driverProject $engine (Join-Path $signingFixture 'setup') --sign-tool $signTool --certificate $certificate.Thumbprint --driver-device-deployment | ConvertFrom-Json
        if ($LASTEXITCODE) { throw 'Signing the outer driver Setup failed.' }
        $signedSetup = $signedDriver.artifactDetails[0]
        $signedInspection = & dotnet $cli inspect --package $signedSetup.path --sha256 $signedSetup.sha256 | ConvertFrom-Json
        if ($LASTEXITCODE -or !$signedInspection.hasCertificateTable -or !$signedInspection.manifest.driverDeviceDeployment -or
            !$signedInspection.manifest.driverUpgradeRecovery -or $signedInspection.manifest.drivers[0].hardwareId -cne $driverConfig.drivers[0].hardwareId) {
            throw 'The signed driver artifact lost its signature, recovery mode or declaration.'
        }
        $signer = (Get-AuthenticodeSignature -LiteralPath $signedSetup.path).SignerCertificate
        if ($signer.Thumbprint -ne $certificate.Thumbprint) { throw 'The signed driver Setup has the wrong signer.' }
    }
    $absentHardware = 'ROOT\RELAXPACK_VERIFY_' + [Guid]::NewGuid().ToString('N')
    $device = & dotnet $cli inspect --driver-device ($absentHardware + '\0000')
    if ($LASTEXITCODE -or $device -cne 'null') { throw 'Absent device instance did not return JSON null.' }
    $matches = & dotnet $cli inspect --driver-hardware $absentHardware
    if ($LASTEXITCODE -or $matches -cne '[]') { throw 'Absent hardware ID did not return an empty JSON array.' }
    $absentProduct = 'Example.DriverStatus.' + [Guid]::NewGuid().ToString('N')
    $absentInstallation = & dotnet $cli inspect --driver-installation $absentProduct | ConvertFrom-Json
    if ($LASTEXITCODE -or $absentInstallation.state -cne 'not-installed' -or $absentInstallation.drivers.Count -ne 0 -or
        (Test-Path -LiteralPath (Join-Path ([Environment]::GetFolderPath('ProgramFiles')) "RelaxPack.$absentProduct"))) {
        throw 'Read-only inspection reported an unexpected installation or created state.'
    }

    $generatedProject = Join-Path $output 'generated-project.json'
    $missingSource = Join-Path $output 'missing-source'
    foreach ($initArguments in @(
        @('init', $generatedProject, $missingSource),
        @('init', $generatedProject, $missingSource, '--entry', 'Example.Console.exe')
    )) {
        $unexpectedOutput = & dotnet $cli @initArguments 2> $diagnosticFile
        $initExit = $LASTEXITCODE
        $diagnostic = Get-Content -LiteralPath $diagnosticFile -Raw | ConvertFrom-Json
        if ($initExit -ne 4 -or $unexpectedOutput -or (Test-Path -LiteralPath $generatedProject) -or
            $diagnostic.code -cne 'SOURCE_DIRECTORY_NOT_FOUND' -or $diagnostic.diagnostic.path -cne '$.sources[0].directory') {
            throw "CLI $($initArguments[0]) must report the missing directory without creating a project."
        }
    }
    & dotnet $cli init $generatedProject (Join-Path $PSScriptRoot 'examples/files/payload')
    if ($LASTEXITCODE) { throw 'CLI init failed for the plain-files directory.' }
    & dotnet $cli validate $generatedProject
    if ($LASTEXITCODE) { throw 'The generated plain-files project did not validate.' }
    $generated = Get-Content -LiteralPath $generatedProject -Raw | ConvertFrom-Json
    $generated.sources[0].directory = 'missing-source'
    $generated | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $invalidProject -Encoding utf8
    foreach ($verb in 'validate', 'plan') {
        $unexpectedOutput = & dotnet $cli $verb $invalidProject 2> $diagnosticFile
        $validationExit = $LASTEXITCODE
        $diagnostic = Get-Content -LiteralPath $diagnosticFile -Raw | ConvertFrom-Json
        if ($validationExit -ne 3 -or $unexpectedOutput -or $diagnostic.code -cne 'INVALID_PROJECT' -or
            $diagnostic.diagnostic.path -cne '$.sources[0].directory') {
            throw "CLI $verb did not identify the missing source field."
        }
    }

    $plainTarget = Join-Path $output 'plain-files-installed'
    & $plainSetup --silent --directory $plainTarget
    if ($LASTEXITCODE) { throw 'Plain-files setup failed.' }
    $plainCommand = Join-Path $plainTarget 'hello.cmd'
    $originalCommand = Join-Path $PSScriptRoot 'examples/files/payload/hello.cmd'
    if ((Get-FileHash -LiteralPath $plainCommand).Hash -cne (Get-FileHash -LiteralPath $originalCommand).Hash) {
        throw 'The installed plain-files command differs from its source.'
    }
    $greeting = & $plainCommand
    if ($LASTEXITCODE -or $greeting -cne 'Hello from a plain Windows program.') {
        throw 'The installed plain-files command did not run as expected.'
    }
    & $plainSetup --silent --directory $plainTarget --uninstall
    if ($LASTEXITCODE -or (Test-Path -LiteralPath $plainTarget)) { throw 'Plain-files uninstall failed.' }
    Write-Output 'PASS: install, run and uninstall the plain Windows files example.'

    $frameworkCase = Join-Path $output 'net-framework'
    $frameworkPayload = [IO.Directory]::CreateDirectory((Join-Path $frameworkCase 'payload')).FullName
    $frameworkApp = Join-Path $frameworkPayload 'Example.Framework.exe'
    $legacyCompiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
    $frameworkReference = Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies/Microsoft/Framework/.NETFramework/v4.8/mscorlib.dll'
    & $legacyCompiler /nologo /nostdlib+ /platform:anycpu "/reference:$frameworkReference" "/out:$frameworkApp" (Join-Path $PSScriptRoot 'examples/net-framework/Program.cs')
    if ($LASTEXITCODE) { throw '.NET Framework fixture build failed.' }
    $frameworkProject = Join-Path $frameworkCase 'project.json'
    $legacy = & dotnet $cli inspect --deployment $frameworkApp | ConvertFrom-Json
    if ($LASTEXITCODE -or $legacy.deploymentType -cne 'net-framework' -or $legacy.architecture -cne 'anycpu' -or
        $legacy.targetFramework -cne '.NETFramework,Version=v4.8' -or
        $legacy.runtimeRequirements -or $legacy.diagnostic -cne 'LEGACY_FRAMEWORK_RUNTIME_NOT_CHECKED') {
        throw 'CLI did not distinguish .NET Framework from modern .NET requirements.'
    }
    $legacyInit = & dotnet $cli init $frameworkProject $frameworkPayload --entry 'Example.Framework.exe' | ConvertFrom-Json
    if ($LASTEXITCODE -or $legacyInit.warnings[0].code -cne 'LEGACY_FRAMEWORK_RUNTIME_NOT_CHECKED') {
        throw 'Project initialization did not report the legacy framework diagnostic.'
    }
    $legacyBuild = & dotnet $cli compile $frameworkProject $engine (Join-Path $frameworkCase 'package') | ConvertFrom-Json
    if ($LASTEXITCODE) { throw '.NET Framework package build failed.' }
    $legacySetup = $legacyBuild.artifacts[0]
    $legacyTarget = Join-Path $frameworkCase 'installed'
    & $legacySetup --silent --directory $legacyTarget
    if ($LASTEXITCODE) { throw '.NET Framework example install failed.' }
    $greeting = & (Join-Path $legacyTarget 'Example.Framework.exe')
    if ($LASTEXITCODE -or $greeting -cne 'Hello from a .NET Framework app.') { throw '.NET Framework example failed to run.' }
    & $legacySetup --silent --directory $legacyTarget --uninstall
    if ($LASTEXITCODE -or (Test-Path -LiteralPath $legacyTarget)) { throw '.NET Framework example uninstall failed.' }
    Write-Output 'PASS: inspect, package, install, run and uninstall a .NET Framework application.'

    foreach ($app in @(
        @{ folder = 'dotnet-console'; name = 'Example.Console'; framework = 'Microsoft.NETCore.App'; arguments = @() },
        @{ folder = 'dotnet-console'; name = 'Example.Console'; framework = 'Microsoft.NETCore.App'; arguments = @('--native-smoke'); native = $true },
        @{ folder = 'dotnet-console'; name = 'Example.Console'; arguments = @(); singleFile = $true },
        @{ folder = 'dotnet-wpf'; name = 'Example.Wpf'; framework = 'Microsoft.WindowsDesktop.App'; arguments = @('--smoke') }
    )) {
        $caseName = if ($app.native) { 'dotnet-native-library' }
            elseif ($app.singleFile) { 'dotnet-single-file-ready-to-run' } else { $app.folder }
        $case = Join-Path $output $caseName
        $null = [IO.Directory]::CreateDirectory($case)
        $published = Join-Path $case 'publish'
        $project = Join-Path $case 'package.json'
        $csproj = Join-Path $PSScriptRoot "examples/$($app.folder)/$($app.name).csproj"
        $publishOptions = @(if ($app.singleFile) { '--self-contained'; '-p:PublishSingleFile=true'; '-p:PublishReadyToRun=true' } else { '--no-self-contained' })
        & dotnet publish $csproj -c Release -o $published -r $runtime @publishOptions
        if ($LASTEXITCODE) { throw "Publish failed for $($app.name)." }
        if ($app.native) {
            $libraryProject = Join-Path $PSScriptRoot 'examples/native-library/Example.Native.csproj'
            $libraryOutput = Join-Path $case 'native-build'
            dotnet publish $libraryProject -c Release -r $runtime -o $libraryOutput
            if ($LASTEXITCODE) { throw 'Native library publish failed.' }
            $nativeDirectory = [IO.Directory]::CreateDirectory((Join-Path $published 'native')).FullName
            Copy-Item -LiteralPath (Join-Path $libraryOutput 'Example.Native.dll') -Destination $nativeDirectory
        }
        $deployment = & dotnet $cli inspect --deployment (Join-Path $published "$($app.name).exe") | ConvertFrom-Json
        $expectedDeployment = if ($app.singleFile) { 'self-contained' } else { 'framework-dependent' }
        if ($LASTEXITCODE -or $deployment.deploymentType -cne $expectedDeployment -or
            $deployment.singleFile -ne [bool]$app.singleFile -or $deployment.diagnostic) {
            throw "Unexpected deployment inspection result for $caseName."
        }
        & dotnet $cli init $project $published --entry "$($app.name).exe"
        if ($LASTEXITCODE) { throw "Project generation failed for $($app.name)." }
        $config = Get-Content -LiteralPath $project -Raw | ConvertFrom-Json
        if ($app.singleFile) {
            if ($config.runtimeRequirements -or (Test-Path -LiteralPath (Join-Path $published "$($app.name).dll"))) {
                throw 'Expected a bundled application assembly and no external runtime requirement.'
            }
        } elseif (!($config.runtimeRequirements | Where-Object { $_.framework -ceq $app.framework -and $_.architecture -ceq $architecture })) {
            throw "Expected $architecture runtime requirement was not inferred for $($app.name)."
        }
        $result = & dotnet $cli compile $project $engine (Join-Path $case 'package') | ConvertFrom-Json
        if ($LASTEXITCODE) { throw "Package build failed for $($app.name)." }
        $setup = $result.artifacts[0]
        $target = Join-Path $case 'installed'
        & $setup --silent --directory $target
        if ($LASTEXITCODE) { throw "Setup failed for $($app.name)." }
        if ($app.native) {
            $nativeFile = 'native/Example.Native.dll'
            if ((Get-FileHash -LiteralPath (Join-Path $published $nativeFile)).Hash -cne
                (Get-FileHash -LiteralPath (Join-Path $target $nativeFile)).Hash) {
                throw 'Installed native library does not match its published file.'
            }
        }
        $probe = [Diagnostics.ProcessStartInfo]::new((Join-Path $target "$($app.name).exe"))
        $probe.UseShellExecute = $false
        foreach ($argument in $app.arguments) { $probe.ArgumentList.Add($argument) }
        $process = [Diagnostics.Process]::Start($probe)
        try {
            if (!$process.WaitForExit(15000)) {
                $process.Kill()
                throw "Application smoke test timed out for $($app.name)."
            }
            if ($process.ExitCode) { throw "Application smoke test failed for $($app.name)." }
        } finally { $process.Dispose() }
        if ($caseName -eq 'dotnet-console') {
            $probe.RedirectStandardInput = $true
            $probe.RedirectStandardOutput = $true
            $probe.ArgumentList.Add('--wait-for-input')
            $process = [Diagnostics.Process]::Start($probe)
            try {
                $ready = $process.StandardOutput.ReadLineAsync()
                if (!$ready.Wait(15000) -or $ready.Result -cne 'Hello from a .NET console app.') {
                    throw 'The installed executable did not start for the file occupancy check.'
                }
                $installedExe = Join-Path $target "$($app.name).exe"
                $before = (Get-FileHash -LiteralPath $installedExe).Hash
                foreach ($operation in '--repair', '--uninstall') {
                    $lockedLog = Join-Path $case "occupied$operation.log"
                    $failure = (& $setup --silent --language ja-JP --directory $target $operation --log $lockedLog 2>&1) -join "`n"
                    if ($LASTEXITCODE -ne 4 -or
                        $failure -notmatch 'ファイルは使用中です。' -or
                        $failure -notmatch 'Example\.Console\.(exe|dll)' -or
                        (Get-Content -LiteralPath $lockedLog -Raw) -notmatch 'Cannot replace Example\.Console\.(exe|dll)\.' -or
                        (Get-FileHash -LiteralPath $installedExe).Hash -cne $before -or $process.HasExited) {
                        throw "Setup did not preserve the running installation during $operation. See $lockedLog."
                    }
                }
                $process.StandardInput.Close()
                if (!$process.WaitForExit(15000) -or $process.ExitCode) {
                    throw 'The occupancy fixture did not exit cleanly.'
                }
            } finally {
                if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
                $process.Dispose()
            }
            & $setup --silent --directory $target --repair
            if ($LASTEXITCODE) { throw 'Repair failed after the installed executable exited.' }
            Write-Output 'PASS: running executable blocks repair and uninstall; both can be retried after exit.'
        }
        $uninstallLog = Join-Path $case 'uninstall.log'
        & $setup --silent --directory $target --uninstall --log $uninstallLog
        if ($LASTEXITCODE -or (Test-Path -LiteralPath $target)) { throw "Uninstall failed for $caseName. See $uninstallLog." }
        Write-Output "PASS: publish, initialize, install, run and uninstall $(Split-Path $case -Leaf)."
    }

    # Portable no-.NET VM kit from the two exercised console packages.
    $vmKit = [IO.Directory]::CreateDirectory((Join-Path $output 'no-dotnet-vm-kit')).FullName
    $vmPackages = [ordered]@{ 'FrameworkDependent.exe' = 'dotnet-console'; 'SelfContained.exe' = 'dotnet-single-file-ready-to-run' }
    $vmHashes = @{}
    foreach ($name in $vmPackages.Keys) {
        $setup = @(Get-ChildItem -LiteralPath (Join-Path $output "$($vmPackages[$name])/package") -File -Filter '*-Setup.exe')
        if ($setup.Count -ne 1) { throw "Expected exactly one console Setup for $name." }
        $vmFile = Join-Path $vmKit $name
        Copy-Item -LiteralPath $setup[0].FullName -Destination $vmFile
        $vmHashes[$name] = (Get-FileHash -LiteralPath $vmFile).Hash
    }
    $vmDependent = & dotnet $cli inspect --package (Join-Path $vmKit 'FrameworkDependent.exe') | ConvertFrom-Json
    if ($LASTEXITCODE -or $vmDependent.manifest.runtimeRequirements.Count -ne 1) { throw 'Invalid VM runtime fixture.' }
    $vmRequirement = $vmDependent.manifest.runtimeRequirements[0]
    @{ architecture = $vmRequirement.architecture; framework = $vmRequirement.framework;
        minimumVersion = $vmRequirement.minimumVersion; sha256 = $vmHashes } |
        ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $vmKit 'vm-kit.json') -Encoding utf8
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'examples/dotnet-console/Test-NoDotNetRuntime.ps1') -Destination $vmKit

    # Mixed deployment fixture
    $mixedCase = Join-Path $output 'mixed-runtime-components'
    $null = [IO.Directory]::CreateDirectory($mixedCase)
    $mixedProject = Join-Path $mixedCase 'project.json'
    $optionalSource = '../dotnet-console/publish'
    $optionalApp = Join-Path $mixedCase "$optionalSource/Example.Console.exe"
    $optional = & dotnet $cli inspect --deployment $optionalApp | ConvertFrom-Json
    if ($LASTEXITCODE -or $optional.runtimeRequirements.Count -ne 1) {
        throw 'Could not inspect the optional framework-dependent application.'
    }
    # A deliberately unavailable prerequisite makes component mistakes observable on any runner.
    $config = @{
        schemaVersion = 1
        product = @{ id = 'Example.MixedRuntime'; name = 'Mixed Runtime'; version = '1.0'; publisher = 'Example' }
        sources = @(
            @{ directory = '../dotnet-single-file-ready-to-run/publish'; destination = 'base' },
            @{ directory = $optionalSource; destination = 'optional'; component = 'optional-app' }
        )
        components = @(@{ id = 'optional-app'; name = 'Optional application' })
        runtimeRequirements = @(@{ framework = $optional.runtimeRequirements[0].framework; minimumVersion = '999.0.0';
            architecture = $optional.runtimeRequirements[0].architecture; exactVersion = $true; component = 'optional-app' })
    }
    $config | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $mixedProject -Encoding utf8
    $mixed = & dotnet $cli compile $mixedProject $engine (Join-Path $mixedCase 'package') | ConvertFrom-Json
    if ($LASTEXITCODE) { throw 'Mixed deployment package build failed.' }
    $target = Join-Path $mixedCase 'installed'
    $setup = $mixed.artifacts[0]
    $failed = (& $setup --silent --directory $target --components optional-app 2>&1) -join "`n"
    if ($LASTEXITCODE -ne 4 -or (Test-Path -LiteralPath $target) -or $failed -notmatch 'Microsoft\.NETCore\.App 999\.0\.0') {
        throw 'The optional application did not block installation with its missing prerequisite.'
    }
    & $setup --silent --directory $target --components ''
    if ($LASTEXITCODE -or (Test-Path -LiteralPath (Join-Path $target 'optional'))) {
        throw 'An unselected optional runtime prevented base installation or leaked optional files.'
    }
    $greeting = & (Join-Path $target 'base/Example.Console.exe')
    if ($LASTEXITCODE -or $greeting -cne 'Hello from a .NET console app.') { throw 'The installed base application failed.' }
    & $setup --silent --directory $target --repair
    if ($LASTEXITCODE) { throw 'Repair forgot the persisted component selection.' }
    & $setup --silent --directory $target --uninstall
    if ($LASTEXITCODE -or (Test-Path -LiteralPath $target)) { throw 'Mixed deployment uninstall failed.' }
    Write-Output 'PASS: mixed deployment applies only selected runtime prerequisites and preserves selection on repair.'

    $timeoutCase = Join-Path $output 'action-timeout'
    $null = [IO.Directory]::CreateDirectory($timeoutCase)
    $timeoutProject = Join-Path $timeoutCase 'project.json'
    $config = Get-Content -LiteralPath (Join-Path $output 'dotnet-console/package.json') -Raw | ConvertFrom-Json -AsHashtable
    $config.sources[0].directory = '../dotnet-console/publish'
    foreach ($phase in 'preInstall', 'postInstall') {
        $config.actions = @(@{ phase = $phase; executable = 'Example.Console.exe'; arguments = @('--wait-for-timeout'); timeoutSeconds = 1 })
        $config | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $timeoutProject -Encoding utf8
        $result = & dotnet $cli compile $timeoutProject $engine (Join-Path $timeoutCase $phase) | ConvertFrom-Json
        if ($LASTEXITCODE) { throw "Could not compile $phase timeout fixture." }
        $target = Join-Path $timeoutCase "$phase-installed"
        $log = Join-Path $timeoutCase "$phase.log"
        & $result.artifacts[0] --silent --directory $target --allow-actions --log $log
        $committed = Test-Path -LiteralPath (Join-Path $target 'Example.Console.exe') -PathType Leaf
        if ($LASTEXITCODE -ne 4 -or
            (Get-Content -LiteralPath $log -Raw) -notmatch 'Action exceeded its 1-second timeout: Example\.Console\.exe' -or
            $committed -ne ($phase -eq 'postInstall') -or
            (Get-ChildItem -LiteralPath $timeoutCase -Filter "$phase-installed.relaxpack-stage-*")) {
            throw "Unexpected state after $phase timeout. See $log."
        }
        if ($committed) {
            & $result.artifacts[0] --silent --directory $target --uninstall --allow-actions
            if ($LASTEXITCODE -or (Test-Path -LiteralPath $target)) { throw 'Could not uninstall after postInstall timeout.' }
        }
    }
    Write-Output 'PASS: preInstall timeout discards staging; postInstall timeout preserves the committed installation.'

    $baseSetup = (Get-ChildItem -LiteralPath (Join-Path $output 'dotnet-console/package') -Filter '*-Setup.exe').FullName
    $target = Join-Path $timeoutCase 'interrupted-upgrade'
    $receipt = Join-Path $target '.relaxpack.json'
    & $baseSetup --silent --directory $target
    if ($LASTEXITCODE) { throw 'Could not prepare the interrupted upgrade fixture.' }
    $oldReceiptDigest = (Get-FileHash -LiteralPath $receipt).Hash
    $exe = Join-Path $target 'Example.Console.exe'
    $oldExeDigest = (Get-FileHash -LiteralPath $exe).Hash
    $sentinel = Join-Path $timeoutCase 'external-user-data.txt'
    Set-Content -LiteralPath $sentinel -Value 'preserve through interrupted upgrade'
    $sentinelDigest = (Get-FileHash -LiteralPath $sentinel).Hash
    $config.product.version = '65535.0'
    $config.actions = @(@{ phase = 'preInstall'; executable = 'Example.Console.exe'; arguments = @('--wait-for-timeout'); timeoutSeconds = 30 })
    $config | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $timeoutProject -Encoding utf8
    $interrupted = & dotnet $cli compile $timeoutProject $engine (Join-Path $timeoutCase 'interrupt-setup') | ConvertFrom-Json
    if ($LASTEXITCODE) { throw 'Could not compile the interrupted upgrade fixture.' }
    $log = Join-Path $timeoutCase 'interrupted-upgrade.log'
    $start = [Diagnostics.ProcessStartInfo]::new($interrupted.artifacts[0])
    $start.UseShellExecute = $false
    foreach ($argument in '--silent', '--directory', $target, '--allow-actions', '--log', $log) {
        $start.ArgumentList.Add($argument)
    }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        while (!(Test-Path -LiteralPath $log) -or (Get-Content -LiteralPath $log -Raw) -notmatch 'Running preInstall action') {
            if ($process.HasExited -or $clock.Elapsed.TotalSeconds -ge 15) { throw 'Upgrade did not reach the staging interruption point.' }
            Start-Sleep -Milliseconds 25
        }
        if ($process.HasExited) { throw 'Upgrade exited before the interruption could be injected.' }
    } finally {
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
    if ((Get-FileHash -LiteralPath $receipt).Hash -cne $oldReceiptDigest -or
        (Get-FileHash -LiteralPath $exe).Hash -cne $oldExeDigest) {
        throw 'Interrupted staging changed the previous installation.'
    }
    $config.Remove('actions')
    $config | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $timeoutProject -Encoding utf8
    $retry = & dotnet $cli compile $timeoutProject $engine (Join-Path $timeoutCase 'retry-setup') | ConvertFrom-Json
    if ($LASTEXITCODE) { throw 'Could not compile the retry fixture.' }
    & $retry.artifacts[0] --silent --directory $target
    if ($LASTEXITCODE -or (Get-Content -LiteralPath $receipt -Raw | ConvertFrom-Json).product.version -cne $config.product.version) {
        throw 'Retry did not upgrade the previous installation.'
    }
    & $retry.artifacts[0] --silent --directory $target --uninstall
    if ($LASTEXITCODE -or (Test-Path -LiteralPath $target) -or (Get-FileHash -LiteralPath $sentinel).Hash -cne $sentinelDigest) {
        throw 'The retried setup did not uninstall cleanly or changed external data.'
    }
    Write-Output 'PASS: killing Setup before commit preserves the previous installation and permits retry.'

    $publishedConsole = Join-Path $output 'dotnet-console/publish'
    $rollForwardCase = Join-Path $output 'dotnet-latest-major'
    $null = [IO.Directory]::CreateDirectory($rollForwardCase)
    $rollForwardPayload = Join-Path $rollForwardCase 'publish'
    Copy-Item -LiteralPath $publishedConsole -Destination $rollForwardPayload -Recurse
    $configPath = Join-Path $rollForwardPayload 'Example.Console.runtimeconfig.json'
    $runtimeConfig = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json -AsHashtable
    $runtimeConfig.runtimeOptions.rollForward = 'LatestMajor'
    $runtimeConfig.runtimeOptions.framework.version = '10.999.0'
    $runtimeConfig | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $configPath -Encoding utf8
    $rollForwardProject = Join-Path $rollForwardCase 'package.json'
    $null = & dotnet $cli init $rollForwardProject $rollForwardPayload --entry Example.Console.exe
    if ($LASTEXITCODE) { throw 'Could not initialize the roll-forward fixture.' }
    $rollForward = Get-Content -LiteralPath $rollForwardProject -Raw | ConvertFrom-Json
    $requirement = $rollForward.runtimeRequirements[0]
    if ($requirement.rollForward -cne 'LatestMajor' -or $requirement.minimumVersion -cne '10.999.0') {
        throw 'The imported runtime requirement changed the original roll-forward policy.'
    }
    $result = & dotnet $cli compile $rollForwardProject $engine (Join-Path $rollForwardCase 'package') | ConvertFrom-Json
    if ($LASTEXITCODE) { throw 'Could not compile the roll-forward fixture.' }
    $target = Join-Path $rollForwardCase 'installed'
    & $result.artifacts[0] --silent --directory $target
    if ($LASTEXITCODE) { throw 'Setup rejected the later major runtime allowed by LatestMajor.' }
    $greeting = & (Join-Path $target 'Example.Console.exe')
    if ($LASTEXITCODE -or $greeting -cne 'Hello from a .NET console app.') { throw 'The .NET host did not run the roll-forward fixture.' }

    $installedRuntime = (& dotnet --list-runtimes) | ForEach-Object {
        if ($_ -match '^Microsoft\.NETCore\.App (?<version>11\.\d+\.\d+) \[(?<shared>.+)\]$') {
            [pscustomobject]@{ Version = [version]$Matches.version; Shared = $Matches.shared }
        }
    } | Sort-Object Version -Descending | Select-Object -First 1
    if ($LASTEXITCODE -or !$installedRuntime) { throw 'A native .NET 11 runtime is required for the private runtime fixture.' }
    $dotnetRoot = Split-Path -Parent (Split-Path -Parent $installedRuntime.Shared)
    $privateRuntime = Join-Path $rollForwardCase 'private-dotnet'
    $version = $installedRuntime.Version.ToString()
    foreach ($component in 'host/fxr', 'shared/Microsoft.NETCore.App') {
        $destination = [IO.Directory]::CreateDirectory((Join-Path $privateRuntime $component)).FullName
        Copy-Item -LiteralPath (Join-Path $dotnetRoot "$component/$version") -Destination $destination -Recurse
    }
    Copy-Item -LiteralPath (Join-Path $dotnetRoot 'dotnet.exe') -Destination $privateRuntime
    $runtimeTrace = Join-Path $rollForwardCase 'private-apphost.trace'
    $variable = "DOTNET_ROOT_$($architecture.ToUpperInvariant())"
    $probe = [Diagnostics.ProcessStartInfo]::new((Join-Path $target 'Example.Console.exe'))
    $probe.UseShellExecute = $false
    $probe.RedirectStandardOutput = $true
    $probe.Environment[$variable] = $privateRuntime
    $probe.Environment['DOTNET_HOST_TRACE'] = '1'
    $probe.Environment['DOTNET_HOST_TRACEFILE'] = $runtimeTrace
    $process = [Diagnostics.Process]::Start($probe)
    try {
        if (!$process.WaitForExit(15000)) {
            $process.Kill()
            throw 'Application launch with the private runtime timed out.'
        }
        if ($process.ExitCode -or $process.StandardOutput.ReadLine() -cne 'Hello from a .NET console app.' -or
            !(Select-String -LiteralPath $runtimeTrace -SimpleMatch "Using environment variable $variable=[$privateRuntime]" -Quiet)) {
            throw "The installed application did not launch using its private $architecture runtime."
        }
    } finally { $process.Dispose() }
    Write-Output "PASS: the installed $architecture apphost launched with its private .NET runtime."

    & $result.artifacts[0] --silent --directory $target --uninstall
    if ($LASTEXITCODE -or (Test-Path -LiteralPath $target)) { throw 'Could not uninstall the roll-forward fixture.' }
    Write-Output 'PASS: LatestMajor import, installation and application launch with the later runtime.'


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
