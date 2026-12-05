#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $output,
    [Parameter(Mandatory)][string] $cli,
    [Parameter(Mandatory)][string] $engine,
    [Parameter(Mandatory)][string] $sourceRoot,
    [Parameter(Mandatory)][string] $architecture
)

$runtime = "win-$architecture"
$frameworkCase = Join-Path $output 'net-framework'
$frameworkPayload = [IO.Directory]::CreateDirectory((Join-Path $frameworkCase 'payload')).FullName
$frameworkApp = Join-Path $frameworkPayload 'Example.Framework.exe'
$legacyCompiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$frameworkReference = Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies/Microsoft/Framework/.NETFramework/v4.8/mscorlib.dll'
& $legacyCompiler /nologo /nostdlib+ /platform:anycpu "/reference:$frameworkReference" "/out:$frameworkApp" (Join-Path $sourceRoot 'examples/net-framework/Program.cs')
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
    $csproj = Join-Path $sourceRoot "examples/$($app.folder)/$($app.name).csproj"
    $publishOptions = @(if ($app.singleFile) { '--self-contained'; '-p:PublishSingleFile=true'; '-p:PublishReadyToRun=true' } else { '--no-self-contained' })
    & dotnet publish $csproj -c Release -o $published -r $runtime @publishOptions
    if ($LASTEXITCODE) { throw "Publish failed for $($app.name)." }
    if ($app.native) {
        $libraryProject = Join-Path $sourceRoot 'examples/native-library/Example.Native.csproj'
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
Copy-Item -LiteralPath (Join-Path $sourceRoot 'examples/dotnet-console/Test-NoDotNetRuntime.ps1') -Destination $vmKit
