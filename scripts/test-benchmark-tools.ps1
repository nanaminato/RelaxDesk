param([string]$OutputDirectory = '')
$ErrorActionPreference = 'Stop'
Import-Module "$PSScriptRoot/RelaxDesk.Benchmark.psm1" -Force
if (!$OutputDirectory) { $OutputDirectory = Join-Path (Split-Path $PSScriptRoot -Parent) ('build/benchmark-tools-' + [guid]::NewGuid().ToString('N')) }
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Choose a fresh fixture directory' }
[IO.Directory]::CreateDirectory($OutputDirectory) | Out-Null
$checks = 0
function Check([bool]$Value,[string]$Message) { if (!$Value) { throw $Message }; $script:checks++ }
function Reject([scriptblock]$Action,[string]$Message) { $denied=$false; try { & $Action | Out-Null } catch { $denied=$true }; Check $denied $Message }
Check ((ConvertTo-BenchmarkArgument 'C:\with space\') -eq '"C:\with space\\"') 'Trailing slash argument quoting'
$self = Get-Process -Id $PID
try {
    $entry = [pscustomobject]@{Role='host';ProcessId=$PID;StartedUtcTicks=$self.StartTime.ToUniversalTime().Ticks}
    $log = Join-Path $OutputDirectory 'driver.txt'
    $record = 'benchmark_process ' + ($entry | ConvertTo-Json -Compress)
    [IO.File]::WriteAllText($log,$record + "`n" + 'benchmark_process {incomplete')
    $observed = @(Get-BenchmarkProcesses -Driver $self -Log $log -Roles @('host'))
    Check ($observed.Count -eq 1 -and $observed[0].ProcessId -eq $PID) 'Live identity/partial-line handling'
    [IO.File]::WriteAllText($log,$record + "`n" + $record + "`n")
    Reject { Get-BenchmarkProcesses -Driver $self -Log $log -Roles @('host') } 'Duplicate role accepted'
    $entry.StartedUtcTicks--
    [IO.File]::WriteAllText($log,'benchmark_process ' + ($entry | ConvertTo-Json -Compress) + "`n")
    Reject { Get-BenchmarkProcesses -Driver $self -Log $log -Roles @('host') } 'Reused process identity accepted'
    [IO.File]::WriteAllText($log,"benchmark_process {broken}`n")
    Reject { Get-BenchmarkProcesses -Driver $self -Log $log -Roles @('host') } 'Malformed complete identity accepted'
    $empty = Join-Path $OutputDirectory 'reused.json'
    $starts=@{}; $starts[$PID]=$entry.StartedUtcTicks
    & "$PSScriptRoot/measure-resources.ps1" -ProcessIds @($PID) -ExpectedProcessStarts $starts -Seconds 1 -OutputPath $empty
    Check ((Get-Content -LiteralPath $empty -Raw) -match '^\s*\[\s*\]\s*$') 'Mismatched identity produced samples/invalid empty JSON'
    $one = Join-Path $OutputDirectory 'one.json'
    $starts[$PID]=$self.StartTime.ToUniversalTime().Ticks
    & "$PSScriptRoot/measure-resources.ps1" -ProcessIds @($PID) -ExpectedProcessStarts $starts -Seconds 1 -OutputPath $one
    $text=Get-Content -LiteralPath $one -Raw; $rows=@($text | ConvertFrom-Json)
    Check ($text.TrimStart().StartsWith('[') -and $rows.Count -eq 1) 'Single sample is not an array'
    Check ($null -eq $rows[0].CpuPercent -and $rows[0].WorkingSetBytes -gt 0 -and $rows[0].StartedUtcTicks -eq $starts[$PID]) 'First CPU sample/working set/identity contract'
    Reject { & "$PSScriptRoot/measure-resources.ps1" -ProcessIds @($PID,$PID) -Seconds 1 -OutputPath $one } 'Duplicate PID accepted'
} finally { $self.Dispose() }

$adaptiveLog = Join-Path $OutputDirectory 'adaptive-reconnect.log'
$attempt = '0123456789abcdef0123456789abcdef'
@"
I RelaxDesk: first_frame_presented correlation_id=$attempt after_connect_ms=431 attempt_ms=2871 reconnect=True video_path=DirectTcp control_path=DirectTcp
I RelaxDesk: adaptive_path correlation_id=$attempt after_connect_ms=6007 video_path=DirectQuic control_path=DirectTcp
"@ | Set-Content -LiteralPath $adaptiveLog -Encoding utf8
$adaptiveJson = & python "$PSScriptRoot/summarize-adaptive-first-frames.py" $adaptiveLog $adaptiveLog
Check ($LASTEXITCODE -eq 0) 'Adaptive reconnect log could not be summarized'
$adaptive = $adaptiveJson | ConvertFrom-Json
$transitions = @($adaptive.groups[0].observed_path_changes)
Check ($adaptive.groups[0].reconnect -and $adaptive.duplicate_records -eq 2 -and $transitions.Count -eq 1) 'Duplicate exports or missing path transition'
$transition = $transitions[0]
Check ($transition.channel -eq 'video' -and $transition.from -eq 'DirectTcp' -and $transition.to -eq 'DirectQuic' -and $transition.count -eq 1 -and $transition.observed_after_connect_ms.p50 -eq 6007) 'Incorrect transition from the reconnect first-frame path'
Write-Output "PASS $checks benchmark and adaptive summary contracts; no desktop or input exercised; fixtures=$OutputDirectory"
