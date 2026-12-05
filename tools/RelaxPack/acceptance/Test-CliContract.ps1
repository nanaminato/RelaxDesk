#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $output,
    [Parameter(Mandatory)][string] $cli,
    [Parameter(Mandatory)][string] $engine,
    [Parameter(Mandatory)][string] $sourceRoot
)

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

$example = Join-Path $sourceRoot 'examples/files/project.json'
$schema = Join-Path $sourceRoot 'relaxpack.schema.json'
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
& dotnet $cli init $generatedProject (Join-Path $sourceRoot 'examples/files/payload')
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
$originalCommand = Join-Path $sourceRoot 'examples/files/payload/hello.cmd'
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
