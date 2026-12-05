#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Inspect','Install','Upgrade','Uninstall')][string]$Phase,
    [Parameter(Mandatory)][string]$Candidates,
    [Parameter(Mandatory)][string]$Cli,
    [string]$EvidenceDirectory,
    [switch]$DedicatedVm
)

$ErrorActionPreference = 'Stop'
$kit = (Resolve-Path -LiteralPath $Candidates).Path
$cliPath = (Resolve-Path -LiteralPath $Cli).Path
function Invoke-Pack {
    $result = if ([IO.Path]::GetExtension($cliPath) -ieq '.dll') { & dotnet $cliPath @args } else { & $cliPath @args }
    if ($LASTEXITCODE) { throw "RelaxPack $($args[0]) returned $LASTEXITCODE." }
    $result | ConvertFrom-Json -AsHashtable
}

$product = 'RelaxDesk.Host.Machine.Candidate'
$hardwareId = 'ROOT\RELAXDESKVIRTUALMICROPHONE'
$manifest = @(Get-Content -LiteralPath (Join-Path $kit 'candidates.json') -Raw | ConvertFrom-Json)
$candidate = @($manifest | Where-Object role -CEQ 'host')
if ($candidate.Count -ne 1 -or !$candidate[0].driverLifecycleVmCandidate -or
    $candidate[0].deploymentMode -cnotin 'mixed','self-contained' -or
    $candidate[0].sourceRevision -notmatch '^[0-9a-f]{40}$' -or !$candidate[0].sourceVersion) {
    throw 'Supply a mixed or self-contained machine Host driver candidate.'
}
$candidate = $candidate[0]
$setup = [IO.Path]::GetFullPath($candidate.setup, $kit)
if (!$setup.StartsWith($kit + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Candidate Setup path is outside the candidate directory.'
}
$package = Invoke-Pack inspect --package $setup --sha256 $candidate.sha256
$driver = @($package.manifest.drivers)
if ($package.bytes -ne $candidate.bytes -or $package.engineArchitecture -cne 'x64' -or
    $package.manifest.product.id -cne $product -or $package.manifest.scope -cne 'machine' -or
    !$package.manifest.driverDeviceDeployment -or !$package.manifest.driverUpgradeRecovery -or
    $driver.Count -ne 1 -or $driver[0].id -cne 'virtual-microphone' -or $driver[0].mode -cne 'root' -or
    $driver[0].hardwareId -cne $hardwareId -or $driver[0].architecture -cne 'x64' -or
    ($candidate.deploymentMode -eq 'self-contained') -ne !$package.manifest.runtimeRequirements) {
    throw 'Candidate Setup did not match the machine Host identity or declared deployment mode.'
}
$driver = $driver[0]
if ($driver.inf -cne 'VirtualMicrophoneDriver/RelaxDeskVirtualMicrophone.inf' -or
    $driver.catalog -cne 'VirtualMicrophoneDriver/RelaxDeskVirtualMicrophone.cat' -or
    $driver.members.Count -ne 1 -or $driver.members[0] -cne 'RelaxDeskVirtualMicrophone.sys') {
    throw 'Candidate Setup did not declare the expected virtual microphone package members.'
}
$sourceRoot = Join-Path $kit 'RelaxDesk-Host-win-x64'
$sourceInf = Join-Path $sourceRoot $driver.inf
foreach ($relative in $driver.inf, $driver.catalog, 'VirtualMicrophoneDriver/RelaxDeskVirtualMicrophone.sys') {
    $record = @($package.manifest.files | Where-Object { $_.path -ceq $relative })
    if ($record.Count -ne 1 -or (Get-FileHash -LiteralPath (Join-Path $sourceRoot $relative)).Hash -ine $record[0].sha256) {
        throw "Driver proof does not match the signed payload file: $relative"
    }
}
$sourceDriver = Invoke-Pack inspect --driver-root-package $sourceInf x64 $hardwareId 'RelaxDeskVirtualMicrophone.sys'
$identity = @{
    productId = $product; version = $package.manifest.product.version; sourceRevision = $candidate.sourceRevision
    deployment = $candidate.deploymentMode; packageSha256 = $package.sha256; setupBytes = $package.bytes
    driverVersion = $sourceDriver.inf.version
    validationScope = if ($Phase -eq 'Inspect') { 'package-integrity' } else { 'driver-lifecycle' }
    microphoneForwarding = 'not-tested'
}
if ($Phase -eq 'Inspect') { [pscustomobject]$identity; return }
if (!$DedicatedVm -or !$EvidenceDirectory -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'Supply -DedicatedVm and -EvidenceDirectory from a dedicated x64 Windows VM.'
}
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Use an elevated VM terminal.' }
$evidence = [IO.Directory]::CreateDirectory($EvidenceDirectory).FullName
$stateFile = Join-Path $evidence 'active.json'
$rebootFile = Join-Path $evidence 'pending-reboot.json'
$boot = (Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToUniversalTime().ToString('o')
$active = if (Test-Path -LiteralPath $stateFile) { Get-Content -LiteralPath $stateFile -Raw | ConvertFrom-Json -AsHashtable }
$app = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) "RelaxPack.$product/App"
$receiptPath = Join-Path $app '.relaxpack.json'
$registration = "HKLM:/Software/Microsoft/Windows/CurrentVersion/Uninstall/RelaxPack.$product"
$cache = Join-Path (Split-Path -Parent $app) 'Uninstallers'
function Confirm-CachedUninstaller([string]$worker) {
    $sha = [IO.Path]::GetFileNameWithoutExtension($worker)
    if ((Split-Path -Parent $worker) -ine $cache -or $sha -cnotmatch '^[a-f0-9]{64}$' -or
        [IO.Path]::GetExtension($worker) -ine '.exe' -or
        (Get-FileHash -LiteralPath $worker).Hash -ine $sha) {
        throw 'Installed Apps did not point to a verified protected maintenance executable.'
    }
}
$pending = if (Test-Path -LiteralPath $rebootFile) { Get-Content -LiteralPath $rebootFile -Raw | ConvertFrom-Json -AsHashtable }
if ($pending) {
    if ($pending.phase -cne $Phase -or $pending.packageSha256 -cne $identity.packageSha256) {
        throw 'Resume the same candidate operation after reboot.'
    }
    if ($pending.boot -eq $boot) { Write-Output 'Restart Windows before retrying this operation.'; exit 3010 }
}
if ($Phase -eq 'Install' -and !$pending) {
    if ($active -or (Test-Path -LiteralPath $app) -or (Test-Path -LiteralPath $registration) -or
        @(Invoke-Pack inspect --driver-hardware $hardwareId).Count -or
        (Invoke-Pack inspect --driver-store $sourceInf x64 'RelaxDeskVirtualMicrophone.sys').publishedInf) {
        throw 'Use a clean snapshot without an installed Host candidate, microphone instance or staged candidate driver.'
    }
} elseif ($Phase -ne 'Install' -and (!$active -or $active.deployment -cne $identity.deployment -or
    ($Phase -eq 'Upgrade' -and ([version]$active.version -ge [version]$identity.version -or
        [version]$active.driverVersion -ge [version]$identity.driverVersion)) -or
    ($Phase -eq 'Uninstall' -and $active.packageSha256 -cne $identity.packageSha256))) {
    throw 'The operation requires the matching prior installation and deployment mode.'
}

$log = Join-Path $evidence "$Phase-$([guid]::NewGuid().ToString('N')).log"
$arguments = @('--silent','--language','en-US','--log',$log)
$worker = $setup
if ($Phase -eq 'Uninstall') {
    if ($active.cachedUninstaller) {
        $worker = $active.cachedUninstaller
        Confirm-CachedUninstaller $worker
        $arguments += @('--uninstall-machine-receipt','--product-id',$product)
    } else { $arguments += '--uninstall' }
}
$setupConsole = & $worker @arguments 2>&1
$code = $LASTEXITCODE
$setupConsole | Set-Content -LiteralPath "$log.console.txt" -Encoding utf8
if ($code -eq 3010) {
    @{ phase = $Phase; boot = $boot; packageSha256 = $identity.packageSha256 } |
        ConvertTo-Json | Set-Content -LiteralPath $rebootFile -Encoding utf8
    exit 3010
}
if ($code) { throw "Setup returned $code. See $log." }
$devices = @(Invoke-Pack inspect --driver-hardware $hardwareId)
$identity.installation = Invoke-Pack inspect --driver-installation $product
if ($Phase -eq 'Uninstall') {
    if ((Test-Path -LiteralPath $app) -or $devices.Count -or (Test-Path -LiteralPath $registration) -or
        $identity.installation.state -cne 'not-installed') {
        throw 'Uninstall left the Host, its ROOT device or Installed Apps registration.'
    }
    $stored = Invoke-Pack inspect --driver-store $active.inf x64 'RelaxDeskVirtualMicrophone.sys'
    if ($stored.publishedInf) { throw 'Uninstall left the candidate driver publication in Driver Store.' }
    Remove-Item -LiteralPath $stateFile
} else {
    $receipt = Get-Content -LiteralPath $receiptPath -Raw | ConvertFrom-Json -AsHashtable
    $pin = @($receipt.driverDeviceInstances | Where-Object driverId -CEQ 'virtual-microphone')
    if ($receipt.product.version -cne $identity.version -or $pin.Count -ne 1 -or $devices.Count -ne 1 -or
        $devices[0].instanceId -ine $pin[0].instanceId -or !$devices[0].owner -or
        $devices[0].started -ne $true -or $devices[0].problem -ne 0 -or
        ($active -and ($active.instanceId -ine $devices[0].instanceId -or $active.owner -ne $devices[0].owner))) {
        throw 'The Host receipt and the operational ROOT device do not match.'
    }
    $metadata = Get-Content -LiteralPath (Join-Path $app 'package.json') -Raw | ConvertFrom-Json
    if ($metadata.revision -ine $identity.sourceRevision -or $metadata.version -cne $candidate.sourceVersion -or
        $devices[0].binding.version -cne $metadata.microphone_driver_version -or
        $devices[0].binding.version -cne $identity.driverVersion) { throw 'Unexpected Host or bound driver version.' }
    foreach ($entry in 'Host/RelaxDesk.Host.exe','HostUi/RelaxDesk.HostShell.exe') {
        $reported = (& (Join-Path $app $entry) --version | Out-String).Trim()
        if ($LASTEXITCODE -or $reported -cnotin @($metadata.version, "v$($metadata.version)")) {
            throw "Installed Host application failed its version probe: $entry"
        }
    }
    $proof = [IO.Directory]::CreateDirectory((Join-Path $evidence ([guid]::NewGuid().ToString('N')))).FullName
    foreach ($member in $driver.inf, $driver.catalog, 'VirtualMicrophoneDriver/RelaxDeskVirtualMicrophone.sys') {
        Copy-Item -LiteralPath (Join-Path $app $member) -Destination $proof
    }
    $identity.inf = Join-Path $proof 'RelaxDeskVirtualMicrophone.inf'
    $stored = Invoke-Pack inspect --driver-store $identity.inf x64 'RelaxDeskVirtualMicrophone.sys'
    $observed = @($identity.installation.drivers)
    if (!$stored.publishedInf -or $stored.publishedInf -ine $devices[0].binding.publishedInf -or
        $identity.installation.state -cne 'installed' -or $identity.installation.hasBackup -or $observed.Count -ne 1 -or
        $observed[0].devicePhase -cne 'Applied' -or $observed[0].publishedInf -ine $stored.publishedInf) {
        throw 'Driver Store publication does not match the bound driver.'
    }
    if ($active) {
        $priorStore = Invoke-Pack inspect --driver-store $active.inf x64 'RelaxDeskVirtualMicrophone.sys'
        if ($priorStore.publishedInf) { throw 'Upgrade did not retire the previous driver package.' }
    }
    if ($package.manifest.registerInstalledApp) {
        $installedApp = Get-ItemProperty -LiteralPath $registration
        $match = [regex]::Match($installedApp.QuietUninstallString,
            '^"([^"]+)" --uninstall-machine-receipt --product-id ' + [regex]::Escape($product) + ' --silent$')
        if (!$match.Success -or $installedApp.InstallLocation -ine $app -or $installedApp.DisplayVersion -cne $identity.version) {
            throw 'Unexpected machine Installed Apps registration.'
        }
        $worker = $match.Groups[1].Value
        Confirm-CachedUninstaller $worker
        $identity.cachedUninstaller = $worker
    }
    $identity.instanceId = $devices[0].instanceId
    $identity.owner = $devices[0].owner
    $identity.boundDriver = $devices[0].binding
    $identity | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $stateFile -Encoding utf8
}
if ($pending) { Remove-Item -LiteralPath $rebootFile }
$identity.phase = $Phase
$identity.status = 'passed'
$identity.log = [IO.Path]::GetFileName($log)
$identity | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath "$log.json" -Encoding utf8
[pscustomobject]$identity
