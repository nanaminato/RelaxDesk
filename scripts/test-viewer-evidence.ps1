# No Viewer is launched. Mutations are made only to in-memory copies.
$ErrorActionPreference = 'Stop'
Import-Module "$PSScriptRoot/ViewerEvidence.psm1" -Force
$baseline = Get-Content "$PSScriptRoot/viewer-baseline-win-x64.json" -Raw | ConvertFrom-Json
function Assert-Rejected([scriptblock]$Case, [string]$Reason) {
    try { & $Case }
    catch {
        if (!$_.Exception.Message.StartsWith($Reason)) { throw }
        return
    }
    throw "Expected rejection ($Reason)"
}
$entry = 'RelaxDesk.Viewer.exe'
$revision = Assert-ViewerBaseline $entry $baseline.files
if ($revision -cne $baseline.commit) { throw 'Missing revision' }
foreach ($name in 'RelaxDesk.Viewer.dll','RelaxDesk.Native.dll','RelaxDesk.Viewer.runtimeconfig.json') {
    $modified = $baseline.files | ConvertTo-Json | ConvertFrom-Json
    ($modified | Where-Object relativePath -eq $name).Hash = '0' * 64
    Assert-Rejected { Assert-ViewerBaseline $entry $modified } 'Package inventory mismatch'
}
Assert-Rejected { Assert-ViewerBaseline $entry $baseline.files[1..12] } 'Package inventory mismatch'
Assert-Rejected { Assert-ViewerBaseline $entry ($baseline.files + $baseline.files[0]) } 'Package inventory mismatch'
Assert-Rejected { Assert-ViewerBaseline 'RelaxDesk.Viewer.Desktop.exe' $baseline.files } 'Unexpected baseline'
$valid = 'PASS synthetic UDP startup interruption, presented TCP=130 recovered UDP=6'
Assert-ViewerChecks C-session-recovery @($valid)
Assert-Rejected { Assert-ViewerChecks C-session-recovery @($valid,$valid) } 'Missing or duplicate'
Assert-Rejected { Assert-ViewerChecks C-session-recovery @($valid.Replace('UDP=6','UDP=0')) } 'Missing or duplicate'
Assert-Rejected { Assert-ViewerChecks C-session @('PASS unrelated fixture') } 'Missing or duplicate'
Assert-Rejected { Assert-ViewerChecks C-signin-handoff @('PASS authenticated wallpaper transfer') } 'Missing or duplicate'
Write-Output 'PASS baseline revision, package substitutions, incomplete contracts and duplicate results'
