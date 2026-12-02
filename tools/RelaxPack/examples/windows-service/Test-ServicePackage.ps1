#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Cli,
    [Parameter(Mandatory)][string] $Engine,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [switch] $RunElevated
)

$ErrorActionPreference = 'Stop'
$cliPath = (Resolve-Path -LiteralPath $Cli).Path
$enginePath = (Resolve-Path -LiteralPath $Engine).Path
$output = [IO.Path]::GetFullPath($OutputDirectory, $PWD.Path)
if (Test-Path -LiteralPath $output) { throw 'Choose a fresh output directory.' }
if ($RunElevated) {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        if (![Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            throw 'Run elevated acceptance from an administrator PowerShell session on a test machine.'
        }
    } finally { $identity.Dispose() }
}
$null = [IO.Directory]::CreateDirectory($output)
$payload = Join-Path $output 'payload'
dotnet publish (Join-Path $PSScriptRoot 'Example.Service.csproj') -c Release -r win-x64 -p:PublishAot=true -p:DebugType=None --disable-build-servers -m:1 -o $payload
if ($LASTEXITCODE) { throw 'Native AOT service publish failed.' }
$exe = Join-Path $payload 'Example.Service.exe'
& $exe --version
if ($LASTEXITCODE) { throw 'Service executable smoke test failed.' }

$product = 'Example.Service.' + [Guid]::NewGuid().ToString('N')
$name = "$product.Worker"
$container = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) "RelaxPack.$product"
$app = Join-Path $container 'App'
$packages = foreach ($version in '1.0', '2.0') {
    $display = "RelaxPack test worker $version ($product)"
    $projectPath = Join-Path $output "project-$version.json"
    [ordered]@{
        schemaVersion = 1
        scope = 'machine'
        product = @{ id = $product; name = 'RelaxPack service fixture'; version = $version; publisher = 'Example' }
        sources = @(@{ directory = 'payload'; include = @('Example.Service.exe') })
        services = @(@{ name = $name; displayName = $display; executable = 'Example.Service.exe' })
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $projectPath -Encoding utf8
    $result = dotnet $cliPath compile $projectPath $enginePath (Join-Path $output "setup-$version") | ConvertFrom-Json
    if ($LASTEXITCODE) { throw "Setup build failed for version $version." }
    [pscustomobject]@{ Setup = $result.artifacts[0]; Display = $display; Version = $version }
}
$report = [ordered]@{
    productId = $product; serviceName = $name; packages = $packages; scm = 'not-run'
}
$reportPath = Join-Path $output 'service-result.json'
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
    if (!$service -or $service.DisplayName -cne $package.Display -or $service.StartMode -ne 'Manual' -or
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
    foreach ($package in $packages) { Remove-Item -LiteralPath $package.Setup }
    & $enginePath --silent --uninstall-machine-receipt --product-id $product
    if ($LASTEXITCODE) { throw "Independent machine uninstall exited $LASTEXITCODE." }
    if ((Get-Service -Name $name -ErrorAction SilentlyContinue) -or (Test-Path -LiteralPath $app)) {
        throw 'The test service or installed app directory remained after uninstall.'
    }
    $report.scm = 'passed'
} catch {
    $report.scm = 'failed'
    $report.error = $_.Exception.Message
    throw
} finally {
    $report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $reportPath -Encoding utf8
}
