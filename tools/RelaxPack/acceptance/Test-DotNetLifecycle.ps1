#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $output,
    [Parameter(Mandatory)][string] $cli,
    [Parameter(Mandatory)][string] $engine,
    [Parameter(Mandatory)][string] $architecture
)

# Uses the console package and publish output created by Test-DotNetExamples.ps1.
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
