#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Prepare','InspectPrepared','Install','RejectInvalidUpgrade','Upgrade','Uninstall')][string]$Phase,
    [Parameter(Mandatory)][string]$Cli,
    [Parameter(Mandatory)][string]$WorkDirectory,
    [string]$Fixture,
    [string]$Engine,
    [switch]$DedicatedVm
)

$ErrorActionPreference = 'Stop'
$cliPath = (Resolve-Path -LiteralPath $Cli).Path
$work = [IO.Path]::GetFullPath($WorkDirectory, $PWD.Path)
$statePath = Join-Path $work 'lifecycle.json'

function Invoke-Pack {
    $output = if ([IO.Path]::GetExtension($cliPath) -ieq '.dll') { & dotnet $cliPath @args }
        else { & $cliPath @args }
    if ($LASTEXITCODE) { throw "RelaxPack $($args[0]) returned $LASTEXITCODE." }
    $output | ConvertFrom-Json -AsHashtable
}

function Save-State {
    $temporary = "$statePath.$([Guid]::NewGuid().ToString('N')).tmp"
    [IO.File]::WriteAllText($temporary, (ConvertTo-Json -InputObject $state -Depth 16))
    [IO.File]::Move($temporary, $statePath, $true)
}

function Resolve-Member([string]$Root, [string]$Relative) {
    if ([IO.Path]::IsPathRooted($Relative) -or $Relative.Contains('\') -or $Relative.Contains(':') -or
        (($Relative -split '/') | Where-Object { $_ -in '', '.', '..' })) {
        throw "Expected a safe relative fixture member path: $Relative"
    }
    $file = Get-Item -LiteralPath (Join-Path $Root $Relative)
    if ($file.PSIsContainer) { throw "Fixture member is not an ordinary file: $Relative" }
    for ($path = $file.FullName; $path; $path = [IO.Path]::GetDirectoryName($path)) {
        if ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Fixture member path contains a reparse point: $Relative"
        }
    }
    $file.FullName
}

function Inspect-Store($Version) {
    $files = @($Version.members)
    Invoke-Pack inspect --driver-store (Resolve-Member $work $Version.inf) $state.architecture @files
}

function Inspect-DriverPackage([string]$Inf, [string[]]$Members) {
    $arguments = if ($state.mode -eq 'root') {
        @('--driver-root-package', $Inf, $state.architecture, $state.hardwareId)
    } else {
        @('--driver-package', $Inf, $state.architecture)
    }
    Invoke-Pack inspect @arguments @Members
}

function Confirm-Setup($Version) {
    $setup = Resolve-Member $work $Version.setup
    $inspection = Invoke-Pack inspect --package $setup --sha256 $Version.sha256
    if (!$inspection.manifest.driverDeviceDeployment -or $inspection.manifest.product.id -cne $state.productId -or
        $inspection.manifest.product.version -cne $Version.productVersion -or $inspection.engineArchitecture -cne $state.architecture -or
        $inspection.manifest.drivers.Count -ne 1 -or $inspection.manifest.drivers[0].hardwareId -cne $state.hardwareId) {
        throw 'The installer differs from the prepared VM fixture.'
    }
    $setup
}

function Invoke-Setup($Version, [bool]$Uninstall) {
    $start = [Diagnostics.ProcessStartInfo]::new((Confirm-Setup $Version))
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($arg in @('--silent','--language','en-US')) { $start.ArgumentList.Add($arg) }
    if ($Uninstall) { $start.ArgumentList.Add('--uninstall') }
    $log = Join-Path $work "$Phase-$([Guid]::NewGuid().ToString('N')).log"
    $start.ArgumentList.Add('--log')
    $start.ArgumentList.Add($log)
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        [IO.File]::WriteAllText("$log.console.txt", $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult())
        @{ exitCode = $process.ExitCode; log = [IO.Path]::GetFileName($log) }
    } finally { $process.Dispose() }
}

if ($Phase -eq 'Prepare') {
    if (!$Fixture -or (Test-Path -LiteralPath $work)) { throw 'Supply a fixture JSON and a fresh work directory.' }
    $specPath = (Resolve-Path -LiteralPath $Fixture).Path
    $spec = Get-Content -LiteralPath $specPath -Raw | ConvertFrom-Json -AsHashtable
    if ($spec.mode -cnotin 'root','pnp' -or $spec.architecture -cnotin 'x64','arm64' -or
        [string]::IsNullOrWhiteSpace($spec.hardwareId)) { throw 'Invalid fixture mode, architecture or hardware ID.' }
    $state = @{
        format = 3; productId = 'RelaxPack.DriverVm.' + [Guid]::NewGuid().ToString('N')
        architecture = $spec.architecture; hardwareId = $spec.hardwareId; mode = $spec.mode
        phase = 'Prepared'; versions = @{}; history = @(); observations = @{}
    }
    $null = [IO.Directory]::CreateDirectory($work)
    foreach ($name in 'v1','v2') {
        $inputPackage = $spec[$name]
        $inputRoot = (Resolve-Path -LiteralPath ([IO.Path]::GetFullPath($inputPackage.directory, (Split-Path -Parent $specPath)))).Path
        $inf = Resolve-Member $inputRoot $inputPackage.inf
        $members = @($inputPackage.members)
        $report = Inspect-DriverPackage $inf $members
        $catalog = [IO.Path]::GetFileName($report.inf.catalog)
        $sandbox = Join-Path $work $name
        $driver = [IO.Directory]::CreateDirectory((Join-Path $sandbox 'Driver')).FullName
        $base = [IO.Directory]::CreateDirectory((Join-Path $sandbox 'Base')).FullName
        [IO.File]::WriteAllText((Join-Path $base 'fixture.txt'), "RelaxPack driver VM fixture $name")
        foreach ($member in $members) {
            $source = Resolve-Member (Split-Path -Parent $inf) $member
            $destination = Join-Path $driver $member
            $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $destination))
            Copy-Item -LiteralPath $source -Destination $destination
        }
        Copy-Item -LiteralPath $inf, $report.inf.catalog -Destination $driver
        $infName = [IO.Path]::GetFileName($inf)
        $productVersion = if ($name -eq 'v1') { '1.0' } else { '2.0' }
        if ($name -eq 'v2') {
            $older = $state.versions.v1
            if ([version]$report.inf.version -le [version]$older.version -or $infName -cne $older.infName -or
                $catalog -cne $older.catalog -or (($members -join [char]10) -cne ($older.members -join [char]10))) {
                throw 'Version 2 must be newer and use the same INF, catalog and member paths.'
            }
        }
        $project = Join-Path $sandbox 'project.json'
        @{
            schemaVersion = 1; scope = 'machine'
            product = @{ id = $state.productId; name = 'RelaxPack VM driver fixture'; version = $productVersion; publisher = 'RelaxPack' }
            sources = @(@{ directory = 'Base' }, @{ directory = 'Driver'; destination = 'Driver' })
            drivers = @(@{
                id = 'fixture'; inf = "Driver/$infName"; catalog = "Driver/$catalog"; architecture = $state.architecture
                mode = $state.mode; hardwareId = $state.hardwareId; members = $members
            })
        } | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $project -Encoding utf8
        $arguments = @('compile', $project)
        if ($Engine) { $arguments += (Resolve-Path -LiteralPath $Engine).Path }
        $arguments += @((Join-Path $sandbox 'package'), '--driver-device-deployment')
        $build = Invoke-Pack @arguments
        $artifact = @($build.artifactDetails | Where-Object path -Like '*-Setup.exe')
        if ($artifact.Count -ne 1) { throw 'Expected one driver setup artifact.' }
        $inspection = Invoke-Pack inspect --package $artifact[0].path --sha256 $artifact[0].sha256
        if (!$inspection.manifest.driverDeviceDeployment) { throw 'Missing device deployment marker.' }
        $state.versions[$name] = @{
            setup = [IO.Path]::GetRelativePath($work, $artifact[0].path).Replace('\', '/')
            sha256 = $artifact[0].sha256; inf = "$name/Driver/$infName"
            infName = $infName; catalog = $catalog; version = $report.inf.version; members = $members
            productVersion = $productVersion
        }
    }
    $invalid = Join-Path $work 'invalid-upgrade'
    $null = [IO.Directory]::CreateDirectory($invalid)
    $v2 = $state.versions.v2
    $v2Source = Join-Path $work 'v2'
    Copy-Item -LiteralPath (Join-Path $v2Source 'Base'), (Join-Path $v2Source 'Driver') -Destination $invalid -Recurse
    $badCatalog = Join-Path $invalid "Driver/$($v2.catalog)"
    [IO.File]::WriteAllBytes($badCatalog, [byte[]]@(0x30, 0x01, 0xFF))
    $project = Join-Path $invalid 'project.json'
    Copy-Item -LiteralPath (Join-Path $v2Source 'project.json') -Destination $project
    $arguments = @('compile', $project)
    if ($Engine) { $arguments += (Resolve-Path -LiteralPath $Engine).Path }
    $arguments += @((Join-Path $invalid 'package'), '--driver-device-deployment')
    $build = Invoke-Pack @arguments
    $artifact = @($build.artifactDetails | Where-Object path -Like '*-Setup.exe')
    if ($artifact.Count -ne 1) { throw 'Expected one invalid-catalog upgrade artifact.' }
    $state.invalidUpgrade = @{
        setup = [IO.Path]::GetRelativePath($work, $artifact[0].path).Replace('\', '/')
        sha256 = $artifact[0].sha256; productVersion = $v2.productVersion
    }
    Save-State
    Write-Output "Prepared $statePath. Install, Upgrade and Uninstall require a dedicated Windows VM."
    return
}

$state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json -AsHashtable
if ($state.format -ne 3 -or $state.productId -cnotmatch '^RelaxPack\.DriverVm\.[0-9a-f]{32}$') {
    throw 'Invalid or obsolete lifecycle state. Prepare a new fixture with this script.'
}
if ($Phase -eq 'InspectPrepared') {
    foreach ($version in $state.versions.v1, $state.versions.v2) {
        $null = Confirm-Setup $version
        $members = @($version.members)
        $package = Inspect-DriverPackage (Resolve-Member $work $version.inf) $members
        if ($package.inf.version -cne $version.version) { throw 'Driver package version differs from the prepared fixture.' }
    }
    $null = Confirm-Setup $state.invalidUpgrade
    Write-Output 'PASS both prepared driver packages. No device or store writes were performed.'
    return
}
if (!$DedicatedVm) { throw 'Device writes require a dedicated VM. Supply -DedicatedVm there.' }
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Use an elevated VM terminal.' }
$app = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) ("RelaxPack." + $state.productId + '/App')
if ($Phase -eq 'RejectInvalidUpgrade') {
    if ($state.phase -ne 'Installed') { throw 'Install the valid first version before testing a rejected upgrade.' }
    $receiptPath = Join-Path $app '.relaxpack.json'
    $receipt = Get-Content -LiteralPath $receiptPath -Raw | ConvertFrom-Json -AsHashtable
    if ($receipt.product.id -cne $state.productId -or $receipt.product.version -cne $state.versions.v1.productVersion) {
        throw 'The original fixture installation could not be confirmed.'
    }
    $beforeReceipt = (Get-FileHash -LiteralPath $receiptPath).Hash
    $beforePayload = (Get-FileHash -LiteralPath (Join-Path $app 'fixture.txt')).Hash
    $beforeDevices = @(Invoke-Pack inspect --driver-hardware $state.hardwareId)
    $beforeStore = (Inspect-Store $state.versions.v1).publishedInf
    if ($beforeDevices.Count -ne 1 -or !$beforeStore -or (Inspect-Store $state.versions.v2).publishedInf) {
        throw 'Unexpected baseline before testing a rejected upgrade.'
    }
    $run = Invoke-Setup $state.invalidUpgrade $false
    $state.history += @{ operation = $Phase; exitCode = $run.exitCode; log = $run.log; utc = [DateTimeOffset]::UtcNow.ToString('o') }
    Save-State
    $afterDevices = @(Invoke-Pack inspect --driver-hardware $state.hardwareId)
    if ($run.exitCode -ne 4 -or
        (Get-Content -LiteralPath (Join-Path $work $run.log) -Raw) -notmatch 'RESULT (DRIVER_VALIDATION_FAILED exitCode=4 driver=fixture|FAILED exitCode=4 exception=DriverPackageValidationException)' -or
        (Get-FileHash -LiteralPath $receiptPath).Hash -cne $beforeReceipt -or
        (Get-FileHash -LiteralPath (Join-Path $app 'fixture.txt')).Hash -cne $beforePayload -or
        ($afterDevices | ConvertTo-Json -Depth 12 -Compress) -cne ($beforeDevices | ConvertTo-Json -Depth 12 -Compress) -or
        (Inspect-Store $state.versions.v1).publishedInf -ine $beforeStore -or (Inspect-Store $state.versions.v2).publishedInf) {
        throw 'Invalid catalog upgrade did not leave the installed application and driver state intact.'
    }
    $state.invalidUpgradeRejected = $true
    Save-State
    Write-Output 'PASS invalid catalog rejected and prior installation preserved.'
    return
}
$operation = switch ($Phase) {
    Install { @{ start = 'Prepared'; pending = 'Installing'; done = 'Installed'; version = 'v1' } }
    Upgrade { @{ start = 'Installed'; pending = 'Upgrading'; done = 'Upgraded'; version = 'v2' } }
    Uninstall { @{ start = 'Upgraded'; pending = 'Uninstalling'; done = 'Uninstalled'; version = 'v2' } }
}
if ($state.phase -notin $operation.start, $operation.pending) { throw "Invalid phase: $($state.phase)." }
$retry = $state.phase -eq $operation.pending
if ($state.phase -eq 'Prepared') {
    if (Test-Path -LiteralPath $app) { throw 'The test app location is already in use.' }
    if ((Inspect-Store $state.versions.v1).publishedInf -or (Inspect-Store $state.versions.v2).publishedInf) {
        throw 'Use a snapshot without either fixture driver package staged.'
    }
    $state.before = @(Invoke-Pack inspect --driver-hardware $state.hardwareId)
    if (($state.mode -eq 'root' -and $state.before.Count -ne 0) -or ($state.mode -eq 'pnp' -and $state.before.Count -ne 1)) {
        throw 'Fixture must have no ROOT instance or exactly one PnP instance before installation.'
    }
}
$version = $state.versions[$operation.version]
$last = @($state.history) | Select-Object -Last 1
$bootUtc = (Get-CimInstance -ClassName Win32_OperatingSystem).LastBootUpTime.ToUniversalTime().ToString('o')
if ($retry -and $last.operation -eq $Phase -and $last.exitCode -eq 3010 -and $last.bootUtc -eq $bootUtc) {
    Write-Output "Reboot required. Restart the VM before retrying $Phase."
    exit 3010
}
$state.phase = $operation.pending
Save-State
$alreadyRan = $retry -and $last.operation -eq $Phase -and $last.exitCode -eq 0
$uninstallMayHaveFinished = $retry -and $Phase -eq 'Uninstall' -and !(Test-Path -LiteralPath $app)
$exitCode = 0
if (!$alreadyRan -and !$uninstallMayHaveFinished) {
    $run = Invoke-Setup $version ($Phase -eq 'Uninstall')
    $exitCode = $run.exitCode
    $state.history += @{ operation = $Phase; exitCode = $exitCode; log = $run.log; bootUtc = $bootUtc; utc = [DateTimeOffset]::UtcNow.ToString('o') }
    Save-State
}
if ($exitCode -eq 3010) {
    Write-Output "Reboot required. Restart the VM and rerun $Phase with the same work directory."
    exit 3010
}
if ($exitCode) { throw "Setup returned $exitCode. Logs and pending state are preserved in $work." }

$devices = @(Invoke-Pack inspect --driver-hardware $state.hardwareId)
$v1Store = Inspect-Store $state.versions.v1
$v2Store = Inspect-Store $state.versions.v2
if ($Phase -eq 'Uninstall') {
    if ((Test-Path -LiteralPath $app) -or $v1Store.publishedInf -or $v2Store.publishedInf) { throw 'Uninstall left fixture state.' }
    if ($devices.Count -ne @($state.before).Count -or ($devices.Count -eq 1 -and
        ($devices[0].instanceId -ine $state.before[0].instanceId -or
         $devices[0].binding.publishedInf -ine $state.before[0].binding.publishedInf -or
         $devices[0].binding.version -ne $state.before[0].binding.version -or
         $devices[0].started -ne $state.before[0].started -or $devices[0].problem -ne $state.before[0].problem))) {
        throw 'Uninstall did not restore the original device.'
    }
} else {
    $activeStore = if ($Phase -eq 'Install') { $v1Store } else { $v2Store }
    $inactiveStore = if ($Phase -eq 'Install') { $v2Store } else { $v1Store }
    if (!(Test-Path -LiteralPath (Join-Path $app 'fixture.txt')) -or !$activeStore.publishedInf -or $inactiveStore.publishedInf -or
        $devices.Count -ne 1 -or $devices[0].binding.publishedInf -ine $activeStore.publishedInf -or
        $devices[0].binding.version -ne $version.version -or $devices[0].started -ne $true -or $devices[0].problem -ne 0) {
        throw "Device, store or application differs after $Phase."
    }
    if ($Phase -eq 'Install') {
        $state.installedInstance = $devices[0].instanceId
        $state.installedOwner = $devices[0].owner
        if ($state.mode -eq 'root' -and !$state.installedOwner) { throw 'The new ROOT device has no ownership marker.' }
        if ($state.mode -eq 'pnp' -and $state.installedInstance -ine $state.before[0].instanceId) { throw 'The wrong PnP instance was installed.' }
    } elseif ($devices[0].instanceId -ine $state.installedInstance -or $devices[0].owner -ne $state.installedOwner) {
        throw 'Upgrade changed the instance or ownership marker.'
    }
}
$state.phase = $operation.done
$state.observations[$Phase] = @{ devices = $devices; v1 = $v1Store; v2 = $v2Store; bootUtc = $bootUtc }
Save-State
Write-Output "PASS $Phase. Evidence saved to $statePath."
