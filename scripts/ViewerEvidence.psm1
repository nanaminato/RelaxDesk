Set-StrictMode -Version Latest

function Get-ViewerPackageFiles([string]$Application) {
    $folder = Split-Path -LiteralPath $Application
    Get-ChildItem -LiteralPath $folder -Recurse -File -Force -ErrorAction Stop |
        Sort-Object FullName | Get-FileHash -Algorithm SHA256 -ErrorAction Stop |
        Select-Object @{Name='relativePath';Expression={[IO.Path]::GetRelativePath($folder, $_.Path).Replace('\','/')}},Hash
}

function Assert-ViewerPackage([object[]]$Expected, [object[]]$Actual, [string]$Role) {
    if (!$Expected.Count -or $Expected.Count -ne $Actual.Count -or
        (Compare-Object $Expected $Actual -Property relativePath,Hash -CaseSensitive)) {
        throw "Package inventory mismatch for $Role"
    }
}

function Assert-ViewerBaseline([string]$Application, [object[]]$Files) {
    $manifest = Get-Content "$PSScriptRoot/viewer-baseline-win-x64.json" -Raw | ConvertFrom-Json
    if ($manifest.commit -cne '98cec6804e007cb68fb7aa710a7934718a36b1bd' -or
        [IO.Path]::GetFileName($Application) -cnotin 'RelaxDesk.Viewer.exe','RelaxDesk.Viewer.dll') {
        throw 'Unexpected baseline revision or entry point'
    }
    Assert-ViewerPackage $manifest.files $Files A
    return $manifest.commit
}

function Assert-ViewerChecks([string]$Contract, [string[]]$Lines) {
    $patterns = switch ($Contract) {
        'B-keyboard' { '\d+ real WPF/native keyboard-routing checks' }
        'B-input-ui' { '\d+ WPF input adapter/committed-text contracts' }
        'B-signin-handoff' { 'WPF sign-in EOF, pending desktop, authenticated full session, frames, fresh input and explicit end' }
        'C-signin-handoff' {
            'authenticated wallpaper transfer'
            'ordinary TLS desktop reconnect-only, fresh input and delayed terminal takeover'
            'control takeover takes precedence over transient probe failure'
            'saved password removal and trust revocation both blocked recovery before TLS'
            'login-only termination, wrong grant rejection and native teardown'
            'Avalonia stored login, TLS sign-in EOF, pending desktop, fresh input and terminal takeover'
        }
        'C-hwnd' {
            'Avalonia microphone session revocation, unlock and unsubscription without capture'
            'Avalonia HWND, key routing, resize and destruction'
        }
        'C-library' { 'independent desktop library, fingerprint change, revocation and stale writers' }
        'C-file' { 'scoped file queue, Unicode tree, empty folder, bytes, repeat, clipboard conflict, cancellation and revocation' }
        'C-session' {
            'RejectFingerprint blocked connection, presentation and input'
            'Deny blocked connection, presentation and input'
            'Cancel blocked connection, presentation and input'
            'software display, one automatic and one manual preview, pause denied'
            'system audio reattached and video advanced on same session'
            'upload resumed at [1-9]\d*, same job, video and control, SHA256 matched'
            'cancelled interrupted upload not replayed, next selection succeeded'
            'network change probe acknowledged on original session'
            'unavailable microphone query without capture'
            'three shared display crops and worker retirement bitmap=False'
            'hidden presentation and input gate, restore'
            'password, full fingerprint, approval, synthetic input applied, display switch, shortcut, scoped upload and disconnect'
        }
        'C-guest-direct' { 'guest loopback libjuice .* independent attachment and datagram' }
        'C-session-udp' {
            'simulated desktop pause, fresh presentation before input'
            'manual and automatic quality with presented generations'
            'password, full fingerprint, approval, synthetic input applied, display switch, shortcut, scoped upload and disconnect'
        }
        'C-session-recovery' { 'synthetic UDP startup interruption, presented TCP=[1-9]\d* recovered UDP=[1-9]\d*' }
        default { throw "Unknown contract $Contract" }
    }
    foreach ($pattern in $patterns) {
        if (@($Lines | Where-Object { $_ -cmatch "^PASS $pattern" }).Count -ne 1) {
            throw "Missing or duplicate check in $Contract ($pattern)"
        }
    }
}

function Invoke-ViewerInstallEvidence {
    param(
        [Parameter(Mandatory)][string]$WpfViewer,
        [Parameter(Mandatory)][string]$AvaloniaViewer,
        [Parameter(Mandatory)][string]$RelaxPackSourceDirectory,
        [Parameter(Mandatory)][string]$PreviousViewerDirectory,
        [Parameter(Mandatory)][string]$IsolatedPackageDirectory,
        [Parameter(Mandatory)][string]$PreviewPackageDirectory
    )
    $wpf = Split-Path -LiteralPath (Resolve-Path -LiteralPath $WpfViewer).Path
    $candidate = Split-Path -LiteralPath (Resolve-Path -LiteralPath $AvaloniaViewer).Path
    $script = "$PSScriptRoot/test-desktop-install.ps1"
    $lines = @(& $script -RelaxPackSourceDirectory $RelaxPackSourceDirectory -PreviousViewerDirectory $PreviousViewerDirectory `
        -WpfViewerDirectory $wpf -CandidateViewerDirectory $candidate -IsolatedPackageDirectory $IsolatedPackageDirectory `
        -PreviewPackageDirectory $PreviewPackageDirectory)
    $path = Join-Path $lines[0] 'result.json'
    $result = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    if ($result.status -ne 'PASS' -or !$result.isolated -or $result.cleanAccount -or
        $result.script -ne (Get-FileHash -LiteralPath $script).Hash -or
        $result.wpf -ne (Get-FileHash -LiteralPath "$wpf/RelaxDesk.Viewer.dll").Hash -or
        $result.candidate -ne (Get-FileHash -LiteralPath "$candidate/RelaxDesk.Viewer.Desktop.dll").Hash -or
        ($result.checks -join ',') -cne 'install,interrupted,rollback,upgrade,upgraded,guest,repair,uninstall,wpf') {
        throw 'Incomplete or mismatched isolated installer evidence'
    }
    return @{path=$path; hash=(Get-FileHash -LiteralPath $path).Hash; result=$result}
}

Export-ModuleMember -Function Invoke-ViewerInstallEvidence, Get-ViewerPackageFiles,Assert-ViewerPackage,Assert-ViewerBaseline,Assert-ViewerChecks
