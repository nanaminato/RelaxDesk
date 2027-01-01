[CmdletBinding()]
param(
    [string]$BaselineViewer,
    [string]$SharedWpfViewer,
    [Parameter(Mandatory)][string]$AvaloniaViewer,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('Quick','Standard','Final','Soak')][string]$Profile = 'Quick',
    [ValidateRange(15,14400)][int]$SoakSeconds = 7200,
    [ValidateRange(120,1800)][int]$Frames = 120,
    [string]$RelaxPackSourceDirectory,
    [string]$PreviousViewerDirectory,
    [string]$IsolatedPackageDirectory,
    [string]$PreviewPackageDirectory,
    [string]$HostPath = "$PSScriptRoot/../src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.dll",
    [string]$SmokePath = "$PSScriptRoot/../src/RelaxDesk.Smoke/bin/Release/net11.0-windows/RelaxDesk.Smoke.dll"
)
$ErrorActionPreference = 'Stop'
if ($Profile -eq 'Soak') {
    & "$PSScriptRoot/benchmark-viewer-soak.ps1" -AvaloniaViewer $AvaloniaViewer -HostPath $HostPath -OutputDirectory $OutputDirectory -Seconds $SoakSeconds
    exit $LASTEXITCODE
}
if (!$BaselineViewer -or !$SharedWpfViewer) { throw 'Provide both WPF packages for comparisons' }
if ($SoakSeconds -ne 7200) { throw 'Only standalone Soak supports a diagnostic duration override' }
# Functional and performance subsets cannot confer release eligibility on their own.
Import-Module "$PSScriptRoot/RelaxDesk.Benchmark.psm1" -Force
Import-Module "$PSScriptRoot/ViewerEvidence.psm1" -Force
$root = (Resolve-Path "$PSScriptRoot/..").Path
$output = [IO.Path]::GetFullPath($OutputDirectory, $root)
if (Test-Path -LiteralPath $output) { throw 'Use a new output directory to retain earlier runs' }
$null = New-Item -ItemType Directory -Path $output
$viewers = @{ A=$BaselineViewer; B=$SharedWpfViewer; C=$AvaloniaViewer }
$orders = @('ABC','BCA','CAB','ACB','CBA','BAC')
$report = [ordered]@{
    profile=$Profile; status='ERROR'; scope='synthetic-loopback GPU fixed frame budget'
    performance='INCONCLUSIVE'; functionalParity='INCONCLUSIVE'; securityRegression='INCONCLUSIVE'
    weakNetwork='INCONCLUSIVE'; stability='INCONCLUSIVE'; releaseRollback='INCONCLUSIVE'
    evidenceValid=$false; wpfDeprecationEligible=$false
    mandatoryMissing=@('input response','fixed replay','steady state scenarios','functional parity','security','weak network','soak','installation and rollback')
    optionalMissing=@('physical input-to-light','power meter','PresentMon')
}
function Invoke-ViewerContract([string]$Role, [string]$Name, [string[]]$Extra = @()) {
    $app = $viewers[$Role]
    $options = @("--$Name-contracts") + $Extra
    if ($app -like '*.dll') { $options = @($app) + $options; $app = 'dotnet' }
    $arguments = @($options | ForEach-Object { ConvertTo-BenchmarkArgument $_ })
    $log = Join-Path $output "$Role-$Name.log"
    $process = Start-Process $app -ArgumentList $arguments -WindowStyle Hidden -PassThru -RedirectStandardOutput $log -RedirectStandardError "$log.err"
    try {
        $timedOut = !$process.WaitForExit(60000)
        if ($timedOut) { $process.Kill($true); $process.WaitForExit() }
        $lines = @(Get-Content $log | Where-Object { $_.StartsWith('PASS ') })
        $check = @{pid=$process.Id; exitCode=$process.ExitCode; timedOut=$timedOut; checks=$lines; status='ERROR'
            logHash=(Get-FileHash -LiteralPath $log).Hash; stderrHash=(Get-FileHash -LiteralPath "$log.err").Hash}
        $report.contracts["$Role-$Name"] = $check
        # A normal nonzero exit may also mean the fixture itself failed.
        # Record abnormal Windows exception exits separately from missing checks.
        if ($timedOut -or $process.ExitCode -lt 0) {
            $check.status = 'FAIL'
            $report.functionalParity = 'FAIL'
            throw "Viewer crashed or timed out in $Role $Name. Inspect $log.err"
        }
        if ($process.ExitCode -ne 0 -or !$lines.Count) { throw "Failed $Role $Name. Inspect $log and $log.err" }
        Assert-ViewerChecks "$Role-$Name" $lines
        $check.status = 'PASS'
    }
    finally { $process.Dispose() }
}

try {
    $identities = @{}
    foreach ($role in 'A','B','C') {
        $app = (Resolve-Path -LiteralPath $viewers[$role]).Path
        $viewers[$role] = $app
        $identities[$role] = Get-FileHash -LiteralPath ([IO.Path]::ChangeExtension($app, '.dll'))
    }
    if ($identities.A.Hash -eq $identities.B.Hash) { throw 'Baseline A and candidate B have identical managed binaries' }
    $report.binaries = $identities
    $report.packageFiles = @{}
    foreach ($role in 'A','B','C') {
        $report.packageFiles[$role] = @(Get-ViewerPackageFiles $viewers[$role])
    }
    $report.baselineRevision = Assert-ViewerBaseline $viewers.A $report.packageFiles.A
    if ($identities.B.Hash -eq $identities.C.Hash) { throw 'Candidate clients cannot be identical' }
    $report.runtimes = @(dotnet --list-runtimes)
    $report.fixtureBinaries = @(Get-FileHash -LiteralPath $HostPath,$SmokePath)
    $report.revision = git -C $root rev-parse HEAD
    $report.frames = $Frames
    $report.scripts = @(Get-FileHash -LiteralPath $PSCommandPath,"$PSScriptRoot/test-desktop-install.ps1","$PSScriptRoot/ViewerEvidence.psm1","$PSScriptRoot/viewer-baseline-win-x64.json","$PSScriptRoot/RelaxDesk.Benchmark.psm1","$PSScriptRoot/benchmark-renderers.ps1","$PSScriptRoot/measure-resources.ps1","$PSScriptRoot/summarize-renderers.py","$PSScriptRoot/compare_viewer_samples.py","$PSScriptRoot/benchmark-viewer-replay.ps1","$PSScriptRoot/compare-windows-network.ps1","$PSScriptRoot/compare_viewer_network.py","$PSScriptRoot/benchmark-viewer-network.ps1","$PSScriptRoot/analyze_viewer_network.py","$PSScriptRoot/benchmark-viewer-soak.ps1","$PSScriptRoot/analyze_viewer_soak.py","$PSScriptRoot/benchmark-viewer-cycles.ps1","$PSScriptRoot/benchmark-viewer-input.ps1","$PSScriptRoot/compare_input_markers.py")
    $report.contracts = @{}
    if ($Profile -eq 'Final') {
        $installer = @{
            RelaxPackSourceDirectory=$RelaxPackSourceDirectory
            PreviousViewerDirectory=$PreviousViewerDirectory
            IsolatedPackageDirectory=$IsolatedPackageDirectory
            PreviewPackageDirectory=$PreviewPackageDirectory
        }
        $provided = @($installer.Values | Where-Object { $_ }).Count
        if ($provided -eq 4) {
            $report.installation = Invoke-ViewerInstallEvidence -WpfViewer $viewers.B -AvaloniaViewer $viewers.C @installer
            $report.mandatoryMissing = @($report.mandatoryMissing | Where-Object { $_ -ne 'installation and rollback' }) +
                'clean account installation and registered shortcuts'
        }
        elseif ($provided) { throw 'Supply all four installation paths together' }
    }
    Invoke-ViewerContract B keyboard
    Invoke-ViewerContract B input-ui
    Invoke-ViewerContract B signin-handoff
    Invoke-ViewerContract C signin-handoff
    Invoke-ViewerContract C hwnd
    Invoke-ViewerContract C library
    Invoke-ViewerContract C file
    Invoke-ViewerContract C session @((Resolve-Path -LiteralPath $HostPath).Path)
    if ($Profile -ne 'Quick') {
        if ($Profile -eq 'Final' -or (Test-Path (Join-Path (Split-Path $viewers.C) 'juice.dll'))) {
            Invoke-ViewerContract C guest-direct
        }
        Invoke-ViewerContract C session-udp @((Resolve-Path -LiteralPath $HostPath).Path)
        Invoke-ViewerContract C session-recovery @((Resolve-Path -LiteralPath $HostPath).Path)
    }
    $count = if ($Profile -eq 'Quick') { 1 } else { 3 }
    for ($round = 1; $round -le $count; $round++) {
        foreach ($letter in $orders[$round-1].ToCharArray()) {
            $role = [string]$letter
            $folder = Join-Path $output "$round-$role"
            $relative = [IO.Path]::GetRelativePath($root, $folder)
            & "$PSScriptRoot/benchmark-renderers.ps1" -ViewerPath $viewers[$role] -HostPath $HostPath -SmokePath $SmokePath -Modes gpu -Frames $Frames -OutputDirectory $relative
            python "$PSScriptRoot/summarize-renderers.py" $folder --modes gpu
            if ($LASTEXITCODE) { throw "Unable to summarize $folder" }
        }
        if ($round -eq $count) {
            python "$PSScriptRoot/compare_viewer_samples.py" $output $count
            if ($LASTEXITCODE) { throw 'Comparison failed' }
            $report.fixedBudget = Get-Content "$output/comparison.json" -Raw | ConvertFrom-Json
            if ($count -eq 3 -and $report.fixedBudget.retest) { $count = 6 }
        }
    }
    $report.performance = if ($report.fixedBudget.status -eq 'FAIL') { 'FAIL' } else { 'INCONCLUSIVE' }
    if ($Profile -ne 'Quick') {
        $report.scope += ' and paired 1080p60 replay and software input to GPU submission'
        $inputResults = Join-Path $output 'input'
        & "$PSScriptRoot/benchmark-viewer-input.ps1" -SharedWpfViewer $viewers.B -AvaloniaViewer $viewers.C -OutputDirectory $inputResults
        $report.softwareInput = Get-Content "$inputResults/input-comparison.json" -Raw | ConvertFrom-Json
        if ($report.softwareInput.status -eq 'FAIL') { $report.performance = 'FAIL' }
        if ($report.softwareInput.status -eq 'PASS') {
            $report.mandatoryMissing = @($report.mandatoryMissing | Where-Object { $_ -ne 'input response' })
        }
        $replay = Join-Path $output 'replay'
        & "$PSScriptRoot/benchmark-viewer-replay.ps1" -SharedWpfViewer $viewers.B -AvaloniaViewer $viewers.C -OutputDirectory $replay -RetestUnstable
        $report.replay = @{}
        foreach ($scene in 'static','scroll','motion') {
            $result = Get-Content "$replay/$scene-comparison.json" -Raw | ConvertFrom-Json
            $report.replay[$scene] = $result
            if ($result.status -eq 'FAIL') { $report.performance = 'FAIL' }
        }
        if (@($report.replay.Values | Where-Object status -ne 'PASS').Count -eq 0) {
            $report.mandatoryMissing = @($report.mandatoryMissing | Where-Object { $_ -ne 'fixed replay' })
        }
    }
    if ($Profile -eq 'Final') {
        $network = Join-Path $output 'network'
        & "$PSScriptRoot/compare-windows-network.ps1" -WpfViewer $viewers.B -AvaloniaViewer $viewers.C -HostPath $HostPath -SmokePath $SmokePath -OutputDirectory $network
        $networkResult = Get-Content "$network/report.json" -Raw | ConvertFrom-Json
        $report.weakNetwork = $networkResult.status
        if ($report.weakNetwork -eq 'ERROR') { throw "Network fixture failed $($networkResult.error)" }
        $cycles = Join-Path $output 'cycles'
        & "$PSScriptRoot/benchmark-viewer-cycles.ps1" -AvaloniaViewer $viewers.C -HostPath $HostPath -OutputDirectory $cycles
        $report.cycles = Get-Content "$cycles/cycles.json" -Raw | ConvertFrom-Json
        if ($report.cycles.status -eq 'FAIL') { $report.stability = 'FAIL' }
        elseif ($report.cycles.status -ne 'PASS') { throw 'Missing cycle evidence' }
        if ($report.cycles.status -eq 'PASS') {
            $soak = Join-Path $output 'soak'
            & "$PSScriptRoot/benchmark-viewer-soak.ps1" -AvaloniaViewer $viewers.C -HostPath $HostPath -OutputDirectory $soak
            $report.soak = Get-Content "$soak/report.json" -Raw | ConvertFrom-Json
            if ($report.soak.status -eq 'FAIL') { $report.stability = 'FAIL' }
            elseif ($report.soak.status -eq 'PASS' -and $report.soak.continuous -and $report.soak.elapsed -ge 7200) {
                $report.mandatoryMissing = @($report.mandatoryMissing | Where-Object { $_ -ne 'soak' }) + 'resource trend review'
            }
            elseif ($report.soak.status -eq 'INCONCLUSIVE' -and $report.soak.continuous) {
                $report.mandatoryMissing += 'resource trend review'
            }
            else { throw 'Missing two-hour soak evidence' }
        }
    }
    foreach ($role in 'A','B','C') {
        Assert-ViewerPackage $report.packageFiles[$role] @(Get-ViewerPackageFiles $viewers[$role]) $role
    }
    foreach ($file in @($report.scripts) + @($report.fixtureBinaries)) {
        if ((Get-FileHash -LiteralPath $file.Path).Hash -cne $file.Hash) { throw "Evidence changed $($file.Path)" }
    }
    foreach ($key in $report.contracts.Keys) {
        $check = $report.contracts[$key]
        if ((Get-FileHash -LiteralPath "$output/$key.log").Hash -cne $check.logHash -or
            (Get-FileHash -LiteralPath "$output/$key.log.err").Hash -cne $check.stderrHash) {
            throw "Contract logs changed for $key"
        }
    }
    if ($report.installation -and (Get-FileHash -LiteralPath $report.installation.path).Hash -ne $report.installation.hash) {
        throw 'Installation report changed during comparison'
    }
    $report.inputsUnchanged = $true
    $report.status = if ('FAIL' -in $report.functionalParity,$report.stability,$report.weakNetwork,$report.performance) { 'FAIL' }
        elseif ($Profile -eq 'Final' -and $report.mandatoryMissing.Count) { 'INCONCLUSIVE' }
        else { $report.performance }
}
catch {
    if ('FAIL' -in $report.functionalParity,$report.stability,$report.weakNetwork,$report.performance) { $report.status = 'FAIL' }
    $report.error = $_.Exception.Message
    Write-Warning $report.error
}
finally {
    $report | ConvertTo-Json -Depth 10 | Set-Content "$output/report.json"
}
exit @{FAIL=1; INCONCLUSIVE=2; ERROR=3}[$report.status]
