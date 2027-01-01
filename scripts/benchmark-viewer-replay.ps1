[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SharedWpfViewer,
    [Parameter(Mandatory)][string]$AvaloniaViewer,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('static','scroll','motion')][string[]]$Scenes = @('static','scroll','motion'),
    [ValidateRange(1,6)][int]$Rounds = 3,
    [switch]$RetestUnstable
)
$ErrorActionPreference = 'Stop'
Import-Module "$PSScriptRoot/RelaxDesk.Benchmark.psm1" -Force
$root = (Resolve-Path "$PSScriptRoot/..").Path
$output = [IO.Path]::GetFullPath($OutputDirectory, $root)
if (Test-Path -LiteralPath $output) { throw 'Choose a new replay directory' }
$null = New-Item -ItemType Directory -Path $output
if ($RetestUnstable -and $Rounds -ne 3) { throw 'Automatic replay retests require three initial rounds' }
if (($Scenes | Select-Object -Unique).Count -ne $Scenes.Count) { throw 'Duplicate replay scene' }
$clients = @{wpf=(Resolve-Path -LiteralPath $SharedWpfViewer).Path; avalonia=(Resolve-Path -LiteralPath $AvaloniaViewer).Path}

function Invoke-ReplayClient([string]$Client, [string[]]$Options, [string]$Name, [int]$Timeout) {
    $app = $clients[$Client]
    if ($app -like '*.dll') { $Options = @($app) + $Options; $app = 'dotnet' }
    $quoted = @($Options | ForEach-Object { ConvertTo-BenchmarkArgument $_ })
    $log = Join-Path $output "$Name.log"
    $process = Start-Process $app -ArgumentList $quoted -WindowStyle Hidden -PassThru -RedirectStandardOutput $log -RedirectStandardError "$log.err"
    try {
        if (!$process.WaitForExit($Timeout * 1000)) {
            $process.Kill($true)
            throw "Timeout in $Name"
        }
        if ($process.ExitCode -ne 0) { throw "Failed $Name. Inspect $log.err" }
        if ($Options -contains '--viewer-replay') {
            $lines = @(Get-Content $log | Where-Object { $_.StartsWith('replay_result ') })
            if ($lines.Count -ne 1) { throw "Missing or duplicate replay result in $log" }
            $result = $lines[0].Substring(14) | ConvertFrom-Json
            if ($result.client -ne $Client -or $result.pid -ne $process.Id -or $result.renderer -ne 'd3d11' -or
                $result.hash -ne $Options[-1] -or $result.submitted -le 0 -or $result.submitted -gt $result.expected -or
                $result.timing.Frames -ne $result.submitted) { throw "Invalid replay result in $log" }
            return $result
        }
    }
    finally { $process.Dispose() }
}

Write-BenchmarkManifest -Output $output -Frames 0 -Modes $Scenes -Applications @($clients.Values) -Source 'synthetic-replay'
foreach ($scene in $Scenes) {
    $seconds = if ($scene -eq 'static') { 30 } else { 60 }
    $file = Join-Path $output "$scene.rdm"
    Invoke-ReplayClient wpf @('--generate-replay', $file, $scene, "$seconds") "generate-$scene" 300
    $hash = (Get-FileHash -LiteralPath $file).Hash
    $count = $Rounds
    for ($round = 1; $round -le $count; $round++) {
        $order = if ($round % 2) { 'wpf','avalonia' } else { 'avalonia','wpf' }
        foreach ($client in $order) {
            $data = Invoke-ReplayClient $client @('--viewer-replay', $file, $hash) "$scene-$round-$client" ($seconds + 30)
            if ($data.warmup -ne 60 -or $data.expected -ne $seconds * 60) { throw "Incorrect replay duration in $scene" }
            $row = [ordered]@{
                Scene=$scene; Round=$round; Client=$client; Hash=$hash; Expected=$data.expected
                Submitted=$data.submitted; DropPercent=100 * ($data.expected - $data.submitted) / $data.expected
            }
            foreach ($metric in 'schedule_late','decode','video_submit_latency','frame_interval') {
                $stage = @($data.timing.Stages | Where-Object Name -eq $metric)
                if ($stage.Count -ne 1 -or $stage[0].Samples -le 0) { throw "Missing $metric in $scene" }
                $row[$metric] = $stage[0].P95Milliseconds
            }
            [pscustomobject]$row | Export-Csv -LiteralPath "$output/replay.csv" -Append
            Write-Output "$scene $round $client submitted=$($data.submitted)/$($data.expected)"
        }
        if ($round -eq $count) {
            python "$PSScriptRoot/compare_viewer_samples.py" --replay $output $scene $count
            if ($LASTEXITCODE) { throw "Failed to compare $scene replay evidence" }
            $comparison = Get-Content "$output/$scene-comparison.json" -Raw | ConvertFrom-Json
            if ($comparison.hash -cne $hash) { throw "Replay evidence does not identify the generated $scene clip" }
            if ($RetestUnstable -and $comparison.retest) { $count = 6 }
        }
    }
}
