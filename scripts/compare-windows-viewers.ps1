[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BaselineViewer,
    [Parameter(Mandatory)][string]$SharedWpfViewer,
    [Parameter(Mandatory)][string]$AvaloniaViewer,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('Quick','Standard','Final')][string]$Profile = 'Quick',
    [ValidateRange(120,1800)][int]$Frames = 120,
    [string]$HostPath = "$PSScriptRoot/../src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.dll",
    [string]$SmokePath = "$PSScriptRoot/../src/RelaxDesk.Smoke/bin/Release/net11.0-windows/RelaxDesk.Smoke.dll"
)
$ErrorActionPreference = 'Stop'
# Only the fixed-budget synthetic subset is available. Never grant release eligibility here.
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
try {
    $identities = @{}
    foreach ($role in 'A','B','C') {
        $app = (Resolve-Path -LiteralPath $viewers[$role]).Path
        $viewers[$role] = $app
        $identities[$role] = Get-FileHash -LiteralPath ([IO.Path]::ChangeExtension($app, '.dll'))
    }
    if ($identities.A.Hash -eq $identities.B.Hash) { throw 'Baseline A and candidate B have identical managed binaries' }
    $report.binaries = $identities
    $report.revision = git -C $root rev-parse HEAD
    $report.frames = $Frames
    $report.scripts = @(Get-FileHash -LiteralPath $PSCommandPath,"$PSScriptRoot/benchmark-renderers.ps1","$PSScriptRoot/measure-resources.ps1","$PSScriptRoot/summarize-renderers.py","$PSScriptRoot/compare_viewer_samples.py")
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
    $report.status = $report.performance
}
catch {
    $report.error = $_.Exception.Message
    Write-Warning $report.error
}
finally {
    $report | ConvertTo-Json -Depth 10 | Set-Content "$output/report.json"
}
exit @{FAIL=1; INCONCLUSIVE=2; ERROR=3}[$report.status]
