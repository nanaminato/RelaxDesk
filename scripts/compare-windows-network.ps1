[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$WpfViewer,
    [Parameter(Mandatory)][string]$AvaloniaViewer,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$HostPath = "$PSScriptRoot/../src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.dll",
    [string]$SmokePath = "$PSScriptRoot/../src/RelaxDesk.Smoke/bin/Release/net11.0-windows/RelaxDesk.Smoke.dll"
)
$ErrorActionPreference = 'Stop'
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Use a fresh output directory' }
$null = New-Item -ItemType Directory -Path $output
$report = [ordered]@{ status='INCONCLUSIVE'; profiles=@{}; evidenceValid=$false
    mandatoryMissing=@('quality and file progress review','baseline regression review') }
try {
    $report.scripts = @(Get-FileHash -LiteralPath $PSCommandPath,"$PSScriptRoot/compare_viewer_network.py","$PSScriptRoot/compare_viewer_samples.py")
    $report.smoke = Get-FileHash -LiteralPath $SmokePath
    if ($SmokePath -like '*.dll') { dotnet $SmokePath --media-link-contracts > "$output/saturation.log" }
    else { & $SmokePath --media-link-contracts > "$output/saturation.log" }
    if ($LASTEXITCODE -ne 0) { throw 'Shared media budget verification failed' }
    $profiles = @(Get-Content "$output/saturation.log" | ForEach-Object { ($_ | ConvertFrom-Json).networkProfile })
    if (($profiles -join ',') -cne 'B,C') { throw 'Missing saturation evidence' }
    foreach ($profile in 'B','C','outage','files') {
        $rounds = @()
        for ($i = 1; $i -le 6; ++$i) {
            $folder = Join-Path $output "$profile-$i"
            $rounds += $folder
            & "$PSScriptRoot/benchmark-viewer-network.ps1" -WpfViewer $WpfViewer -AvaloniaViewer $AvaloniaViewer -HostPath $HostPath -OutputDirectory $folder -Chart -NetworkProfile $profile -AvaloniaFirst:($i % 2 -eq 0)
            $run = Get-Content "$folder/report.json" -Raw | ConvertFrom-Json
            if ($run.status -eq 'FAIL') {
                $report.status = 'FAIL'
                $report.profiles[$profile] = @{ performance='FAIL'; round=$i; path=$folder }
                break
            }
            if ($run.status -eq 'ERROR') { throw "Invalid pair $folder" }
            if (@($run.samples | Where-Object { $_.result.coverage.Count }).Count) {
                $report.profiles[$profile] = @{ performance='INCONCLUSIVE'; round=$i; path=$folder }
                break
            }
            if ($i -notin 3,6) { continue }
            $json = python "$PSScriptRoot/compare_viewer_network.py" $profile @rounds
            if ($LASTEXITCODE -ne 0) { throw "Invalid comparison $profile" }
            $result = $json | ConvertFrom-Json
            $report.profiles[$profile] = $result
            if ($result.performance -eq 'FAIL') { $report.status = 'FAIL' }
            if (!$result.repeat) { break }
        }
    }
    if (Compare-Object $report.scripts @(Get-FileHash -LiteralPath $PSCommandPath,"$PSScriptRoot/compare_viewer_network.py","$PSScriptRoot/compare_viewer_samples.py") -Property Path,Hash) { throw 'Changed comparator' }
}
catch {
    if ($report.status -ne 'FAIL') { $report.status = 'ERROR' }
    $report.error = $_.Exception.Message
    Write-Warning $report.error
}
finally { $report | ConvertTo-Json -Depth 12 | Set-Content "$output/report.json" }
exit @{FAIL=1;INCONCLUSIVE=2;ERROR=3}[$report.status]
