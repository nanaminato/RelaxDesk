param(
    [Parameter(Mandatory)][string]$AuthorizedLog,
    [Parameter(Mandatory)][string]$ObserverLog,
    [ValidateSet('Any', 'SameUser', 'DifferentUsers')][string]$UserRelationship = 'Any',
    [ValidateSet('BeforeAuthorized', 'DuringAuthorized')][string]$ObserverStart = 'BeforeAuthorized',
    [switch]$ExpectOpenDenied,
    [switch]$ExpectLabToneInObserver,
    [string]$WaveRtLog
)

$ErrorActionPreference = 'Stop'
if ($ExpectOpenDenied -and $ExpectLabToneInObserver) { throw 'Choose one observer expectation.' }

function Read-ProbeTime([string]$Value) {
    [DateTimeOffset]::ParseExact($Value, 'O', [Globalization.CultureInfo]::InvariantCulture)
}

function Read-ProbeLog([string]$Path, [bool]$ExpectDenial = $false) {
    $log = Get-Content -LiteralPath $Path -Raw
    function Read-Record([string]$Pattern) {
        $records = [regex]::Matches($log, '(?m)^Virtual microphone ' + $Pattern + '\r?$')
        if ($records.Count -ne 1) { throw "Expected one matching WASAPI record in $Path" }
        $records[0].Groups
    }
    $identity = Read-Record 'probe session=(\d+) logon=([A-F0-9]{16}) user_key=([A-F0-9]{16})'
    $endpoint = Read-Record 'endpoint_key=([A-F0-9]{16})'
    $captureMode = '(shared|raw|exclusive)'
    $opening = if ($WaveRtLog) { Read-Record ('WASAPI opening utc=(\S+) mode=' + $captureMode) }
    $openedAt = if ($opening) { Read-ProbeTime $opening[1].Value }
    if ($ExpectDenial) {
        if ($log -match '(?m)^Virtual microphone WASAPI ready ') { throw "The observer opened the endpoint in $Path" }
        $denial = Read-Record ('WASAPI stage=open utc=(\S+) mode=' + $captureMode + ' type=\w+ HRESULT=0x([0-9A-F]{8})')
        if ($denial[3].Value -ne '80070005') {
            throw "Observer open failed with HRESULT 0x$($denial[3].Value), not E_ACCESSDENIED."
        }
        return [pscustomobject]@{
            Session = $identity[1].Value; Logon = $identity[2].Value; Endpoint = $endpoint[1].Value
            User = $identity[3].Value
            OpenedAt = $openedAt
            DeniedAt = Read-ProbeTime $denial[1].Value; Mode = $denial[2].Value
        }
    }
    $ready = Read-Record ('WASAPI ready utc=(\S+) duration_seconds=(\d+) mode=' + $captureMode + '(?: tone_hz=(\d+))?')
    $result = Read-Record 'WASAPI utc=(\S+) notifications=(\d+) samples=(\d+) nonzero=(\d+) discontinuities=(\d+) tone_frames=(\d+) max_tone_gap_frames=(\d+) result=PASS'
    $begin = Read-ProbeTime $ready[1].Value
    $end = Read-ProbeTime $result[1].Value
    $seconds = [int]$ready[2].Value
    if ($seconds -lt 3 -or $seconds -gt 300 -or ($end - $begin).TotalSeconds -lt ($seconds - 0.1) -or
        [int]$result[2].Value -lt 2 -or [int]$result[3].Value -lt (($seconds - 1) * 48000) -or
        [int]$result[5].Value -ne 0) {
        throw "Incomplete or discontinuous WASAPI capture in $Path"
    }
    [pscustomobject]@{
        Session = $identity[1].Value; Logon = $identity[2].Value; Endpoint = $endpoint[1].Value
        User = $identity[3].Value
        Begin = $begin; End = $end; Mode = $ready[3].Value; Seconds = $seconds
        ToneHz = $ready[4].Value
        OpenedAt = $openedAt
        Nonzero = [int]$result[4].Value; ToneFrames = [int]$result[6].Value
        MaximumToneGap = [int]$result[7].Value
    }
}

$authorized = Read-ProbeLog $AuthorizedLog
$observer = Read-ProbeLog $ObserverLog $ExpectOpenDenied.IsPresent
if ($authorized.Endpoint -ne $observer.Endpoint -or $authorized.Mode -ne $observer.Mode) {
    throw 'The two probes must use the same endpoint and capture mode.'
}
if ($authorized.Mode -eq 'exclusive' -and !$ExpectOpenDenied) {
    throw 'Exclusive mode cannot demonstrate simultaneous capture. Verify the explicit open-denied scenario.'
}
if ($authorized.Logon -eq $observer.Logon) { throw 'The probes must run under different Windows logons.' }
if ($WaveRtLog) {
    $observerEnd = if ($ExpectOpenDenied) { $observer.DeniedAt } else { $observer.Begin }
    if ($authorized.OpenedAt -gt $authorized.Begin -or $observer.OpenedAt -gt $observerEnd) {
        throw 'The WASAPI open trace has inconsistent timestamps.'
    }
    $attempts = @(
        foreach ($line in Get-Content -LiteralPath $WaveRtLog) {
            if ($line -match 'RelaxDesk lab WaveRT attempt utc_100ns=(\d+) pid=(?:0x)?[0-9a-f]+ session=(\d+) logon=([0-9a-f]{16})(?: impersonation_level=(-?\d+) impersonation_session=(\d+) impersonation_logon=([0-9a-f]{16}))?') {
                [pscustomobject]@{
                    Time = [DateTimeOffset]::FromFileTime([long]$Matches[1]); Session = $Matches[2]; Logon = $Matches[3]
                    ImpersonationLevel = $Matches[4]; ImpersonationSession = $Matches[5]; ImpersonationLogon = $Matches[6]
                }
            }
        }
    )
    function Write-WaveRtSummary($Probe, $End, [string]$Label) {
        $inWindow = @($attempts | Where-Object { $_.Time -ge $Probe.OpenedAt -and $_.Time -le $End })
        $sameLogon = @($inWindow | Where-Object { $_.Session -eq $Probe.Session -and $_.Logon -eq $Probe.Logon })
        $sameImpersonation = @($inWindow | Where-Object {
            $_.ImpersonationLevel -in '1','2','3' -and $_.ImpersonationSession -eq $Probe.Session -and $_.ImpersonationLogon -eq $Probe.Logon
        })
        Write-Output "DIAGNOSTIC WaveRT probe=$Label attempts=$($inWindow.Count) matching_primary_logon=$($sameLogon.Count) matching_impersonation_logon=$($sameImpersonation.Count)"
    }
    Write-WaveRtSummary $authorized $authorized.Begin 'authorized'
    Write-WaveRtSummary $observer $observerEnd 'observer'
}
if ($UserRelationship -ne 'Any' -and ($authorized.Session -eq $observer.Session -or
    $authorized.Session -eq '0' -or $observer.Session -eq '0')) {
    throw 'This isolation scenario requires two distinct interactive Windows sessions.'
}
$sameUser = $authorized.User -eq $observer.User
if (($UserRelationship -eq 'SameUser' -and !$sameUser) -or
    ($UserRelationship -eq 'DifferentUsers' -and $sameUser)) {
    throw "The account fingerprints do not match the requested scenario: $UserRelationship"
}
if ($authorized.Nonzero -eq 0 -or $authorized.ToneFrames -lt 25 * ($authorized.Seconds - 1) -or
    $authorized.MaximumToneGap -gt 25) {
    throw 'Expected a sustained matching test tone in the authorized probe.'
}
if ($ExpectOpenDenied) {
    if ($observer.DeniedAt -le $authorized.Begin -or $observer.DeniedAt -ge $authorized.End) {
        throw 'The observer must attempt to open the endpoint during the authorized capture window.'
    }
    Write-Output "PASS WASAPI open denied mode=$($authorized.Mode) authorized_session=$($authorized.Session) observer_session=$($observer.Session)"
    return
}
if ($observer.End -le $authorized.End) {
    throw 'The observer must continue capturing after the authorized capture window.'
}
if ($ObserverStart -eq 'BeforeAuthorized') {
    if ($observer.Begin -ge $authorized.Begin) {
        throw 'The observer must start capturing before the authorized capture window.'
    }
}
elseif ($observer.Begin -le $authorized.Begin -or ($authorized.End - $observer.Begin).TotalSeconds -lt 3) {
    throw 'The observer must start during the authorized capture window and overlap it for at least three seconds.'
}
if ($ExpectLabToneInObserver) {
    if ($authorized.ToneHz -ne '600' -or $observer.ToneHz -ne '600' -or $observer.Nonzero -eq 0 -or
        $observer.ToneFrames -lt 25 * ($observer.Seconds - 1) -or $observer.MaximumToneGap -gt 25) {
        throw 'Expected a sustained 600 Hz synthetic lab tone in both probes.'
    }
    Write-Output "OBSERVED lab tone in two Windows logons mode=$($authorized.Mode) authorized_session=$($authorized.Session) observer_session=$($observer.Session)"
    return
}
if ($observer.Nonzero -ne 0 -or $observer.ToneFrames -ne 0) {
    throw 'Expected silence in the observer.'
}
Write-Output "PASS WASAPI log pair mode=$($authorized.Mode) observer_start=$ObserverStart authorized_session=$($authorized.Session) observer_session=$($observer.Session)"
