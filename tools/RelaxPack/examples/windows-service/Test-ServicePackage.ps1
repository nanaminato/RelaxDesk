#Requires -Version 7.0
[CmdletBinding(DefaultParameterSetName = 'Build')]
param(
    [Parameter(Mandatory)][string] $Cli,
    [Parameter(Mandatory)][string] $Engine,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(ParameterSetName = 'Elevated')][switch] $RunElevated,
    [Parameter(ParameterSetName = 'Unelevated')][switch] $CheckUnelevated
)

$ErrorActionPreference = 'Stop'
$architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
if (![OperatingSystem]::IsWindows() -or $architecture -notin @('x64', 'arm64')) {
    throw 'Service acceptance requires Windows x64 or ARM64.'
}
$runtime = "win-$architecture"
$cliPath = (Resolve-Path -LiteralPath $Cli).Path
$enginePath = (Resolve-Path -LiteralPath $Engine).Path
$output = [IO.Path]::GetFullPath($OutputDirectory, $PWD.Path)
if (Test-Path -LiteralPath $output) { throw 'Choose a fresh output directory.' }
if ($RunElevated -or $CheckUnelevated) {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $isElevated = [Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
        if ($RunElevated -and !$isElevated) {
            throw 'Run elevated acceptance from an administrator PowerShell session on a test machine.'
        }
        if ($CheckUnelevated -and $isElevated) {
            throw 'Run permission rejection acceptance from a non-elevated PowerShell session.'
        }
    } finally { $identity.Dispose() }
}
$null = [IO.Directory]::CreateDirectory($output)
$payload = Join-Path $output 'payload'
dotnet publish (Join-Path $PSScriptRoot 'Example.Service.csproj') -c Release -r $runtime -p:PublishAot=true -p:DebugType=None --disable-build-servers -m:1 -o $payload
if ($LASTEXITCODE) { throw 'Native AOT service publish failed.' }
$exe = Join-Path $payload 'Example.Service.exe'
& $exe --version
if ($LASTEXITCODE) { throw 'Service executable smoke test failed.' }

$product = 'Example.Service.' + [Guid]::NewGuid().ToString('N')
$name = "$product.Worker"
$container = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) "RelaxPack.$product"
$app = Join-Path $container 'App'
$uninstallKey = "HKLM:/Software/Microsoft/Windows/CurrentVersion/Uninstall/RelaxPack.$product"
$packages = foreach ($version in '1.0', '2.0') {
    $display = "RelaxPack test worker $version ($product)"
    $projectPath = Join-Path $output "project-$version.json"
    $project = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'project.json') -Raw | ConvertFrom-Json -AsHashtable
    $project.product.id = $product
    $project.product.name = 'RelaxPack service fixture'
    $project.product.version = $version
    $project.sources[0].directory = 'payload'
    $project.sources[0].include = @('Example.Service.exe')
    $project.services[0].name = $name
    $project.services[0].displayName = $display
    $project.services[0].automaticStart = $version -eq '2.0'
    $project | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $projectPath -Encoding utf8
    $result = dotnet $cliPath compile $projectPath $enginePath (Join-Path $output "setup-$version") | ConvertFrom-Json
    if ($LASTEXITCODE) { throw "Setup build failed for version $version." }
    $setup = $result.artifacts[0]
    $inspection = dotnet $cliPath inspect --package $setup | ConvertFrom-Json
    if ($LASTEXITCODE -or $inspection.engineArchitecture -cne $architecture) {
        throw "Expected a native $architecture setup for service acceptance."
    }
    [pscustomobject]@{ Setup = $setup; Display = $display; Version = $version }
}
$report = [ordered]@{
    productId = $product; serviceName = $name; architecture = $architecture; packages = $packages; scm = 'not-run'
}
$reportPath = Join-Path $output 'service-result.json'
if ($CheckUnelevated) {
    function Assert-ServiceFixtureAbsent {
        if ((Test-Path -LiteralPath $container) -or (Test-Path -LiteralPath $uninstallKey) -or
            (Get-Service -Name $name -ErrorAction SilentlyContinue)) {
            throw "Unexpected deployment state for $product."
        }
    }

    $checks = @(
        @{ Operation = 'install'; Executable = $packages[0].Setup; Options = @() }
        @{ Operation = 'package-uninstall'; Executable = $packages[1].Setup; Options = @('--uninstall') }
        @{ Operation = 'receipt-uninstall'; Executable = $enginePath; Options = @('--uninstall-machine-receipt', '--product-id', $product) }
    )
    Assert-ServiceFixtureAbsent
    $report.permissionRejections = foreach ($check in $checks) {
        $options = $check.Options
        $diagnostic = & $check.Executable @options --silent --language en-US 2>&1
        $exitCode = $LASTEXITCODE
        if ($exitCode -ne 4 -or "$diagnostic" -notlike '*Run silent all-users operations from an elevated process.*') {
            throw "Expected a permission rejection for $($check.Operation), got exit $exitCode. $diagnostic"
        }
        Assert-ServiceFixtureAbsent
        [ordered]@{ operation = $check.Operation; exitCode = $exitCode; diagnostic = "$diagnostic" }
    }
}
if (!$RunElevated) {
    $report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $reportPath -Encoding utf8
    return
}

function Invoke-Setup($package, [int] $expected, [string[]] $options = @()) {
    & $package.Setup --silent @options
    if ($LASTEXITCODE -ne $expected) { throw "Setup $($package.Version) exited $LASTEXITCODE; expected $expected." }
}

function Assert-Service($package) {
    $service = Get-CimInstance Win32_Service -Filter "Name = '$name'"
    $expectedMode = if ($package.Version -eq '2.0') { 'Auto' } else { 'Manual' }
    if (!$service -or $service.DisplayName -cne $package.Display -or $service.StartMode -ne $expectedMode -or
        $service.StartName -ine 'NT AUTHORITY\LocalService' -or $service.PathName -ine ('"' + (Join-Path $app 'Example.Service.exe') + '"')) {
        throw "Unexpected SCM registration for $name."
    }
}

try {
    if ((Test-Path -LiteralPath $container) -or (Get-Service -Name $name -ErrorAction SilentlyContinue)) {
        throw 'The generated acceptance product or service already exists.'
    }
    Invoke-Setup $packages[0] 0
    Assert-Service $packages[0]
    Start-Service -Name $name
    (Get-Service -Name $name).WaitForStatus('Running', [TimeSpan]::FromSeconds(20))
    Invoke-Setup $packages[1] 4
    Assert-Service $packages[0]
    Invoke-Setup $packages[0] 4 @('--uninstall')
    Stop-Service -Name $name
    (Get-Service -Name $name).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(20))
    Invoke-Setup $packages[1] 0
    Assert-Service $packages[1]
    if ((Get-Service -Name $name).Status -ne 'Stopped') { throw 'Setup unexpectedly started the automatically configured service.' }
    $registration = Get-ItemProperty -LiteralPath $uninstallKey
    $cache = Join-Path $container 'Uninstallers'
    $pattern = '^"' + [regex]::Escape($cache) + '[\\/]([0-9a-f]{64})\.exe" '
    $match = [regex]::Match($registration.QuietUninstallString, $pattern)
    $quietArguments = "--uninstall-machine-receipt --product-id $product --silent"
    if ($registration.DisplayVersion -cne '2.0' -or $registration.InstallLocation -cne $app -or !$match.Success -or
        $registration.EstimatedSize -ne [Math]::Ceiling((Get-Item -LiteralPath $exe).Length / 1KB) -or
        (Get-Item -LiteralPath $uninstallKey).GetValueKind('EstimatedSize') -ne 'DWord' -or
        $registration.DisplayIcon -cne ('"{0}",0' -f (Join-Path $app 'Example.Service.exe')) -or
        $registration.QuietUninstallString.Substring($match.Length) -cne $quietArguments -or
        $registration.UninstallString -cne ($registration.QuietUninstallString -replace ' --silent$', ' --gui')) {
        throw 'Unexpected machine Installed Apps registration.'
    }
    $cachedEngine = Join-Path $cache ($match.Groups[1].Value + '.exe')
    if ((Get-FileHash -LiteralPath $cachedEngine).Hash -ine $match.Groups[1].Value) {
        throw 'Cached machine uninstaller hash mismatch.'
    }
    foreach ($package in $packages) { Remove-Item -LiteralPath $package.Setup }
    & $cachedEngine --silent --uninstall-machine-receipt --product-id $product
    if ($LASTEXITCODE) { throw "Independent machine uninstall exited $LASTEXITCODE." }
    if ((Get-Service -Name $name -ErrorAction SilentlyContinue) -or (Test-Path -LiteralPath $app)) {
        throw 'The test service or installed app directory remained after uninstall.'
    }
    $removed = Get-ItemProperty -LiteralPath $uninstallKey -ErrorAction SilentlyContinue
    if ($removed.DisplayName -or $removed.DisplayIcon -or $null -ne $removed.EstimatedSize) {
        throw 'Machine Installed Apps registration remained after uninstall.'
    }
    $report.installedApps = 'passed'
    $report.scm = 'passed'
} catch {
    $report.scm = 'failed'
    $report.error = $_.Exception.Message
    throw
} finally {
    $report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $reportPath -Encoding utf8
}
