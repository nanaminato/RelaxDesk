#Requires -Version 7.2
[CmdletBinding()]
param(
    [ValidateSet('software','hardware','hevc','av1')]
    [string[]]$Modes = @('software','hardware','hevc'),
    [ValidateRange(1,100)][int]$Rounds = 3,
    [string]$OutputDirectory = 'artifacts/video-replay/settle'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$viewer = Join-Path $root 'src/RelaxDesk.Viewer/bin/Release/net11.0-windows/RelaxDesk.Viewer.dll'
if (!(Test-Path -LiteralPath $viewer)) { throw 'Build RelaxDesk.Viewer -c Release first' }
$null = New-Item -ItemType Directory -Path $OutputDirectory -Force
$results = foreach ($round in 1..$Rounds) {
    foreach ($mode in $Modes) {
        $path = Join-Path $OutputDirectory "r$round-$mode.jsonl"
        dotnet $viewer --office-settle-quality $mode > $path
        if ($LASTEXITCODE) { throw "$mode failed with exit code $LASTEXITCODE" }
        $rows = @(Get-Content -LiteralPath $path | ConvertFrom-Json)
        if ($rows.Count -ne 12) { throw "Incomplete run $path" }
        foreach ($group in ($rows | Group-Object bitrate)) {
            if (($group.Group.limit -join ',') -ne '0,1,2,6') { throw "Invalid prefix series $path" }
            $base = $group.Group[-1]
            $candidate = $group.Group | Where-Object { $_.limit -eq $base.candidate }
            if (!$candidate -or $candidate.totalBytes -gt $base.totalBytes -or $candidate.motionBytes -ne $base.motionBytes) {
                throw "Inconsistent byte accounting $path"
            }
            $review = $false
            for ($i = 0; $i -lt 4; $i++) {
                $a = $base.retained[$i].metrics
                $b = $candidate.retained[$i].metrics
                if ($b.LumaMae -gt 1.05 * $a.LumaMae -or $b.ColoredSyntaxErr -gt 1.05 * $a.ColoredSyntaxErr) {
                    $review = $true
                }
            }
            [pscustomobject]@{
                Round = $round
                Mode = $mode
                Bitrate = $base.bitrate
                Repeats = $candidate.limit
                BaselineBytes = $base.totalBytes
                CandidateBytes = $candidate.totalBytes
                SavedPercent = [math]::Round(100 * (1 - $candidate.totalBytes / $base.totalBytes), 3)
                BaselineLumaMae = $base.quality.LumaMae
                CandidateLumaMae = $candidate.quality.LumaMae
                BaselineSyntaxError = $base.quality.ColoredSyntaxErr
                CandidateSyntaxError = $candidate.quality.ColoredSyntaxErr
                ReviewQuality = $review
            }
        }
    }
}
$results | Export-Csv -LiteralPath (Join-Path $OutputDirectory 'comparison.csv')
$results
