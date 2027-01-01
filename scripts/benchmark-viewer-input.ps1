[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SharedWpfViewer,
    [Parameter(Mandatory)][string]$AvaloniaViewer,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
Import-Module "$PSScriptRoot/RelaxDesk.Benchmark.psm1" -Force
$root = (Resolve-Path "$PSScriptRoot/..").Path
$output = [IO.Path]::GetFullPath($OutputDirectory, $root)
if (Test-Path -LiteralPath $output) { throw 'Choose a new input evidence directory' }
$null = New-Item -ItemType Directory -Path $output
$clients = @{wpf=(Resolve-Path -LiteralPath $SharedWpfViewer).Path; avalonia=(Resolve-Path -LiteralPath $AvaloniaViewer).Path}
Write-BenchmarkManifest -Output $output -Frames 100 -Modes @('input-marker') -Applications @($clients.Values) -Source 'synthetic-loopback'
$rounds = 3
for ($round = 1; $round -le $rounds; $round++) {
    $order = if ($round % 2) { 'wpf','avalonia' } else { 'avalonia','wpf' }
    foreach ($client in $order) {
        $app = $clients[$client]
        $arguments = @('--input-marker-contracts')
        if ($app -like '*.dll') { $arguments = @((ConvertTo-BenchmarkArgument $app)) + $arguments; $app = 'dotnet' }
        $log = Join-Path $output "$round-$client.log"
        $process = Start-Process $app -ArgumentList $arguments -WindowStyle Hidden -PassThru -RedirectStandardOutput $log -RedirectStandardError "$log.err"
        try {
            if (!$process.WaitForExit(45000)) {
                $process.Kill($true)
                throw "Input test timed out in $log"
            }
            if ($process.ExitCode -ne 0 -or !(Select-String -LiteralPath $log -Pattern '^PASS .* software input' -Quiet)) {
                throw "Input test failed. Inspect $log.err"
            }
            [pscustomobject]@{Round=$round; Client=$client; Pid=$process.Id; ExitCode=$process.ExitCode} |
                Export-Csv -LiteralPath "$output/processes.csv" -Append
        }
        finally { $process.Dispose() }
    }
    if ($round -eq $rounds) {
        python "$PSScriptRoot/compare_input_markers.py" $output $rounds
        if ($LASTEXITCODE) { throw 'Rejected input evidence' }
        $result = Get-Content "$output/input-comparison.json" -Raw | ConvertFrom-Json
        if ($round -eq 3 -and $result.status -ne 'PASS') { $rounds = 6 }
    }
}
