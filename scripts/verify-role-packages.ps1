param([Parameter(Mandatory)][string]$HostArchive,[Parameter(Mandatory)][string]$ViewerArchive,[Parameter(Mandatory)][string]$SmokeApplication,[Parameter(Mandatory)][string]$OutputDirectory,[switch]$SkipMachineServicePreview,[string]$TestsApplication,[switch]$VerifyAdaptiveIce,[switch]$VerifyFirstFrameDiagnostics,[switch]$VerifyAudioRecovery,[switch]$VerifyDirectQuicReconnect,[switch]$VerifyMstscVideo,[switch]$VerifyPhysicalMotion,[switch]$VerifySessionLimits,[switch]$VerifyPhysicalEncoderPaths)
$ErrorActionPreference='Stop'
if ($VerifyAdaptiveIce -and !$TestsApplication) { throw 'Adaptive ICE verification requires -TestsApplication built with RelaxDeskIceTests=true.' }
if ($VerifyFirstFrameDiagnostics -and !$TestsApplication) { throw 'First-frame verification requires -TestsApplication.' }
$repository=Split-Path $PSScriptRoot -Parent
$output=[IO.Path]::GetFullPath($OutputDirectory)
if(!$output.StartsWith((Join-Path $repository 'build')+'\',[StringComparison]::OrdinalIgnoreCase) -or (Test-Path -LiteralPath $output)){throw 'Use a fresh verification directory under repository/build'}
[void][IO.Directory]::CreateDirectory($output)
$steps=New-Object 'Collections.Generic.List[object]'
$checks=0;$status='FAIL';$details=$null;$physicalMotion='NOT_TESTED';$sessionLimits='NOT_TESTED'
function Confirm([bool]$Condition,[string]$Message){if(!$Condition){throw $Message};$script:checks++}
function Invoke-App([string]$Name,[string]$Application,[string[]]$Arguments,[int]$Seconds=90,[int]$ExpectedExitCode=0,[string]$IceLibrary='',[int]$LogicalProcessors=0){
    $applicationPath=[IO.Path]::GetFullPath($Application)
    $info=[Diagnostics.ProcessStartInfo]::new()
    $info.FileName=if($applicationPath.EndsWith('.dll',[StringComparison]::OrdinalIgnoreCase)){'dotnet'}else{$applicationPath}
    $info.UseShellExecute=$false;$info.CreateNoWindow=$true;$info.RedirectStandardOutput=$true;$info.RedirectStandardError=$true
    if($info.FileName -eq 'dotnet'){$info.ArgumentList.Add($applicationPath)}
    if ($Arguments[0] -cin @('--h264-444-probe', '--physical-host-bitmap-motion-tls', '--bitmap-probe-contracts')) {
        [void]$info.Environment.Remove('RELAXDESK_FFMPEG_444')
    [void]$info.Environment.Remove('RELAXDESK_AVCODEC_DIR')
    }
    if ($Arguments -contains "--ice-runtime-check") { [void]$info.Environment.Remove("RELAXDESK_ICE_LIBRARY") }
    if ($IceLibrary) { $info.Environment['RELAXDESK_ICE_LIBRARY'] = $IceLibrary }
    if ($LogicalProcessors) { $info.Environment['DOTNET_PROCESSOR_COUNT'] = [string]$LogicalProcessors }
    foreach($argument in $Arguments){$info.ArgumentList.Add($argument)}
    $process=[Diagnostics.Process]::new();$process.StartInfo=$info;$timer=[Diagnostics.Stopwatch]::StartNew()
    try {
        if(!$process.Start()){throw 'Verification process failed to start'}
        $stdout=$process.StandardOutput.ReadToEndAsync();$stderr=$process.StandardError.ReadToEndAsync()
        if(!$process.WaitForExit($Seconds*1000)){$process.Kill($true);$process.WaitForExit();throw "Verification timed out: $Name"}
        [IO.File]::WriteAllText((Join-Path $output ($Name+'.stdout.txt')),$stdout.GetAwaiter().GetResult())
        [IO.File]::WriteAllText((Join-Path $output ($Name+'.stderr.txt')),$stderr.GetAwaiter().GetResult())
        $steps.Add([pscustomobject]@{name=$Name;exit_code=$process.ExitCode;seconds=$timer.Elapsed.TotalSeconds})
        if($process.ExitCode -ne $ExpectedExitCode){throw "Verification failed: $Name (exit $($process.ExitCode), expected $ExpectedExitCode)"}
        Write-Host "$Name : PASS"
        return $stdout.GetAwaiter().GetResult()
    } finally {$process.Dispose()}
}
try {
    $archives=@([IO.Path]::GetFullPath($HostArchive),[IO.Path]::GetFullPath($ViewerArchive))
    $packages=@()
    foreach($archive in $archives){
        $name=[IO.Path]::GetFileNameWithoutExtension($archive);$destination=Join-Path $output ($name+'-extracted')
        $hash=(Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
        $expected=(Get-Content -LiteralPath ($archive+'.sha256') -Raw).Split(' ')[0].Trim()
        Confirm ($hash -ceq $expected) 'ZIP hash sidecar mismatch'
        Expand-Archive -LiteralPath $archive -DestinationPath $destination
        $package=Join-Path $destination $name
        $metadata=Get-Content -LiteralPath (Join-Path $package 'package.json') -Raw | ConvertFrom-Json
        Confirm ($metadata.role -in @('host','viewer')) 'Unknown role metadata'
        $manifest=(Get-Content -LiteralPath (Join-Path $package 'SHA256SUMS.json') -Raw | ConvertFrom-Json)
        Confirm (@(Get-ChildItem -LiteralPath $package -Recurse -File).Count -eq $manifest.Count+1) 'Unlisted package files'
        Confirm ($metadata.self_contained -is [bool] -and !$metadata.working_tree_dirty -and $metadata.rid -eq 'win-x64') 'Unexpected package provenance/runtime'
        Confirm ($metadata.version -and $metadata.file_version -and $metadata.revision -cmatch '^[0-9a-f]{40}([0-9a-f]{24})?$') 'Missing or invalid role build provenance'
        Confirm (Test-Path -LiteralPath (Join-Path $package $metadata.entry) -PathType Leaf) 'Role entry missing'
        $packages+= [pscustomobject]@{root=$package;metadata=$metadata;archive=$archive;sha256=$hash;bytes=(Get-Item -LiteralPath $archive).Length;manifest_files=$manifest.Count}
    }
    $hostPackage=$packages[0];$viewerPackage=$packages[1]
    Confirm ($hostPackage.metadata.role -eq 'host' -and $viewerPackage.metadata.role -eq 'viewer') 'Wrong role assignments'
    Confirm ($hostPackage.metadata.version -ceq $viewerPackage.metadata.version -and
        $hostPackage.metadata.file_version -ceq $viewerPackage.metadata.file_version -and
        $hostPackage.metadata.revision -ceq $viewerPackage.metadata.revision -and $hostPackage.metadata.self_contained -eq $viewerPackage.metadata.self_contained) 'Role build mismatch'
    foreach($package in $packages){
        $null=Invoke-App ($package.metadata.role+'-manifest') $SmokeApplication @('--collect-package',$package.root,'--verify-only')
    }
    Confirm (!(Test-Path (Join-Path $hostPackage.root 'Viewer')) -and !(Test-Path (Join-Path $viewerPackage.root 'Host')) -and !(Test-Path (Join-Path $viewerPackage.root 'HostUi')) -and !(Test-Path (Join-Path $viewerPackage.root 'Service')) -and !(Test-Path (Join-Path $viewerPackage.root 'ElevatedInput'))) 'Cross-role payload found'
    Confirm (@($hostPackage.metadata.components).Count -eq 4 -and $hostPackage.metadata.components -contains 'RelaxDesk.ElevatedInput' -and @($viewerPackage.metadata.components).Count -eq 1) 'Unexpected role components'
    Confirm (Test-Path -LiteralPath (Join-Path $hostPackage.root 'ElevatedInput/RelaxDesk.ElevatedInput.exe') -PathType Leaf) 'Administrator input worker missing from Host package'
    $hostDriver = Join-Path $hostPackage.root 'VirtualMicrophoneDriver'
    Confirm (!(Test-Path -LiteralPath (Join-Path $viewerPackage.root 'VirtualMicrophoneDriver'))) 'Host microphone driver found in Viewer package'
    $hostOpus = Join-Path $hostPackage.root 'Host/opus.dll'
    $viewerOpus = Join-Path $viewerPackage.root 'Viewer/opus.dll'
    $hasHostOpus = Test-Path -LiteralPath $hostOpus -PathType Leaf
    $hasViewerOpus = Test-Path -LiteralPath $viewerOpus -PathType Leaf
    Confirm ($hasHostOpus -eq $hasViewerOpus) 'Opus codec must be present in both paired role packages'
    if ($hasHostOpus) {
        Confirm ((Get-FileHash -LiteralPath $hostOpus).Hash -ceq (Get-FileHash -LiteralPath $viewerOpus).Hash) 'Role packages contain different Opus binaries'
        foreach ($package in @($hostPackage, $viewerPackage)) {
            Confirm (Test-Path -LiteralPath (Join-Path $package.root 'ThirdParty/Opus/OPUS-COPYING.txt') -PathType Leaf) 'Opus license missing'
        }
    }
    Confirm (!$viewerPackage.metadata.microphone_driver_version -and !$viewerPackage.metadata.microphone_driver_catalog_sha256 -and
        !$viewerPackage.metadata.microphone_driver_member_sha256) 'Viewer metadata declares a Host microphone driver'
    if (Test-Path -LiteralPath $hostDriver) {
        Confirm $hasHostOpus 'Host microphone driver requires the Opus codec'
        $driverFiles = @(Get-ChildItem -LiteralPath $hostDriver -Force)
        Confirm ($driverFiles.Count -eq 3 -and @($driverFiles | Where-Object {
            $_.PSIsContainer -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                $_.Name -cnotin @('RelaxDeskVirtualMicrophone.inf', 'RelaxDeskVirtualMicrophone.sys', 'RelaxDeskVirtualMicrophone.cat')
        }).Count -eq 0) 'Unexpected files in the Host microphone driver directory'
        $driverVersion = & "$PSScriptRoot/read-virtual-microphone-driver-version.ps1" -InfPath (Join-Path $hostDriver 'RelaxDeskVirtualMicrophone.inf')
        Confirm ($hostPackage.metadata.microphone_driver_version -ceq $driverVersion) 'Host microphone driver version differs from package metadata'
        $catalogHash = (Get-FileHash -LiteralPath (Join-Path $hostDriver 'RelaxDeskVirtualMicrophone.cat') -Algorithm SHA256).Hash
        Confirm ($hostPackage.metadata.microphone_driver_catalog_sha256 -ceq $catalogHash) 'Host microphone catalog differs from the reviewed catalog hash'
        foreach ($extension in @('inf', 'sys')) {
            $memberHash = (Get-FileHash -LiteralPath (Join-Path $hostDriver "RelaxDeskVirtualMicrophone.$extension") -Algorithm SHA256).Hash
            Confirm ($hostPackage.metadata.microphone_driver_member_sha256.$extension -ceq $memberHash) "Host microphone $extension differs from the verified staged file"
        }
        $null = Invoke-App 'host-microphone-driver-preflight' (Join-Path $hostPackage.root 'Host/RelaxDesk.Host.exe') @('--virtual-microphone-verify-host-package', $hostPackage.root)
    } else {
        Confirm (!$hostPackage.metadata.microphone_driver_version -and !$hostPackage.metadata.microphone_driver_catalog_sha256 -and
            !$hostPackage.metadata.microphone_driver_member_sha256) 'Host metadata declares an absent microphone driver'
    }
    $hostExe=Join-Path $hostPackage.root 'Host/RelaxDesk.Host.exe';$shellExe=Join-Path $hostPackage.root 'HostUi/RelaxDesk.HostShell.exe';$serviceExe=Join-Path $hostPackage.root 'Service/RelaxDesk.Service.exe';$viewerExe=Join-Path $viewerPackage.root 'Viewer/RelaxDesk.Viewer.exe'
    $native=@((Join-Path $hostPackage.root 'Host/RelaxDesk.Native.dll'),(Join-Path $hostPackage.root 'HostUi/RelaxDesk.Native.dll'),(Join-Path $viewerPackage.root 'Viewer/RelaxDesk.Native.dll')) | ForEach-Object {(Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash}
    Confirm (@($native | Select-Object -Unique).Count -eq 1) 'Native DLL mismatch'
    $iceVersion=$hostPackage.metadata.ice_version
    $iceHash=$hostPackage.metadata.ice_sha256
    Confirm ($iceVersion -ceq $viewerPackage.metadata.ice_version -and $iceHash -ceq $viewerPackage.metadata.ice_sha256) 'libjuice manifest mismatch'
    Confirm ([bool]$iceVersion -eq [bool]$iceHash) 'Incomplete libjuice manifest'
    foreach($package in $packages){
        $roleFolder=if($package.metadata.role -eq 'host'){'Host'}else{'Viewer'}
        $iceDll=Join-Path $package.root "$roleFolder/juice.dll"
        Confirm ((Test-Path -LiteralPath $iceDll -PathType Leaf) -eq [bool]$iceVersion) 'libjuice payload differs from manifest'
        if ($roleFolder -eq 'Host') {
            $guestIce = Join-Path $package.root 'HostUi/juice.dll'
            Confirm ((Test-Path -LiteralPath $guestIce -PathType Leaf) -eq [bool]$iceVersion) 'HostUi libjuice payload differs from manifest'
            if ($iceVersion) {
                Confirm ((Get-FileHash -LiteralPath $guestIce -Algorithm SHA256).Hash -ceq $iceHash) 'HostUi libjuice binary mismatch'
            }
        }
        if($iceVersion){
            Confirm ($iceVersion -ceq '1.7.6' -and (Get-FileHash -LiteralPath $iceDll -Algorithm SHA256).Hash -ceq $iceHash) 'libjuice binary or version mismatch'
            foreach($notice in @('LICENSE','SOURCE.txt')){
                Confirm (Test-Path -LiteralPath (Join-Path $package.root "ThirdParty/libjuice-$iceVersion/$notice") -PathType Leaf) 'libjuice redistribution notice missing'
            }
        }
    }
    if ($VerifyAdaptiveIce) {
        $iceLibrary = Join-Path $hostPackage.root 'Host/juice.dll'
        Confirm (Test-Path -LiteralPath $iceLibrary -PathType Leaf) 'Adaptive ICE verification requires the packaged ICE library'
        $testNative = Join-Path (Split-Path ([IO.Path]::GetFullPath($TestsApplication))) 'RelaxDesk.Native.dll'
        Confirm ((Test-Path -LiteralPath $testNative -PathType Leaf) -and
            (Get-FileHash -LiteralPath $testNative -Algorithm SHA256).Hash -ceq $native[0]) 'Adaptive ICE test client needs the packaged RelaxDesk.Native.dll in its output directory'
    }
    if($iceVersion){
        $null=Invoke-App 'host-ice-runtime' $hostExe @('--ice-runtime-check')
        $null=Invoke-App 'viewer-ice-runtime' $viewerExe @('--ice-runtime-check')
    }
    $deployment=Invoke-App 'host-runtime' $hostExe @('--deployment-info') | ConvertFrom-Json
    $usesBundledRuntime = $deployment.runtime.StartsWith((Join-Path $hostPackage.root 'Host')+'\',[StringComparison]::OrdinalIgnoreCase)
    Confirm ($deployment.x64 -and $usesBundledRuntime -eq $hostPackage.metadata.self_contained -and $deployment.version -ceq $hostPackage.metadata.version) 'Host runtime does not match package metadata'
    foreach ($package in $packages) {
        $roleFolder = if ($package.metadata.role -eq 'host') { 'Host' } else { 'Viewer' }
        foreach ($dll in @('avcodec-63.dll', 'avutil-61.dll', 'swresample-7.dll', 'swscale-10.dll')) {
            Confirm (Test-Path -LiteralPath (Join-Path $package.root "$roleFolder/ffmpeg-shared/$dll") -PathType Leaf) "Bundled FFmpeg shared library missing: $dll"
        }
        foreach ($notice in @('LICENSE','README.txt')) {
            Confirm (Test-Path -LiteralPath (Join-Path $package.root "ThirdParty/FFmpeg/$notice") -PathType Leaf) 'FFmpeg license or build notice missing'
        }
    }
    $null = Invoke-App 'host-ffmpeg' $hostExe @('--h264-444-probe')
    $null = Invoke-App 'viewer-ffmpeg' $viewerExe @('--h264-444-probe')
    if ($VerifyPhysicalMotion -or $VerifyPhysicalEncoderPaths) {
        $physicalMotion='FAIL'
        $motionSize=$null
        $motionCodecs=[ordered]@{}
        if ($VerifyPhysicalMotion) {
            $motionCodecs['h264']='H264'
            $motionCodecs['h264-444']='H264444'
            $motionCodecs['rgb-refresh']='DeflateBgra'
        }
        $expectedHardwareFrames=@{}
        if ($VerifyPhysicalEncoderPaths) {
            $motionCodecs['h264-software']='H264'
            $motionCodecs['h264-hardware']='H264'
            $expectedHardwareFrames['h264-software']=0
            $expectedHardwareFrames['h264-hardware']=60
        }
        foreach ($mode in $motionCodecs.Keys) {
            $codec=$motionCodecs[$mode]
            $motion=Invoke-App "packaged-physical-motion-$mode" $viewerExe @('--physical-host-bitmap-motion-tls', $hostExe, $mode)
            $sample=[regex]::Match($motion, "(?m)^bitmap_probe codec=$codec transport=TCP/TLS size=(?<size>[1-9][0-9]*x[1-9][0-9]*) frames=60 ")
            Confirm $sample.Success "Packaged $mode physical motion must submit 60 frames over pinned TLS"
            $size=$sample.Groups['size'].Value
            if (!$motionSize) { $motionSize=$size }
            Confirm ($size -eq $motionSize -and
                $motion -match '(?m)^bitmap_motion_source .*\bmatched=65 ' -and
                $motion -match '(?m)^bitmap_probe_stage stage=paint_request_to_submit samples=60 ' -and
                $motion.Contains('PASS production Host admission and physical motion capture over pinned TLS')) `
                "Packaged $mode physical motion markers, matched size, timing or Host approval evidence missing"
            if ($expectedHardwareFrames.ContainsKey($mode)) {
                $expected=$expectedHardwareFrames[$mode]
                Confirm ($motion -match "(?m)^bitmap_probe .*\bhardware_encode_frames=$expected ") `
                    "Packaged $mode must present the requested encoder path on all 60 frames"
            }
            if ($mode -eq 'rgb-refresh') {
                Confirm ($motion -match '(?m)^bitmap_probe_rgb full=[0-9]+ tiles=[0-9]+ delta=[1-9][0-9]*\r?$' -and
                    $motion -match '(?m)^bitmap_probe_rgb_refresh dropped=[1-9][0-9]* independent=[1-9][0-9]* frames_after_drop=[2-5] requests=1\r?$') `
                    'Packaged RGB motion must present delta frames and recover the skipped reference with one refresh request'
            }
        }
        if ($VerifyPhysicalEncoderPaths) {
            $null=Invoke-App 'packaged-bitmap-hardware-policy' $viewerExe @('--bitmap-probe-contracts', $hostExe, 'h264-hardware-policy') -ExpectedExitCode 1
            $policyError=Get-Content -LiteralPath (Join-Path $output 'packaged-bitmap-hardware-policy.stderr.txt') -Raw
            Confirm ($policyError -match '(?m)^Bitmap probe requested HardwarePreferred, received software encoded H\.264 at frame [1-9][0-9]*\r?$') `
                'Packaged hardware probe must reject the software path required by Host policy'
        }
        $physicalMotion='PASS_SAME_MACHINE_TCP_TLS'
    }
    if ($VerifySessionLimits) {
        $sessionLimits='FAIL'
        $limits = @(
            @{ host='idle'; viewer='input-idle'; reason='InputIdleTimeout' },
            @{ host='maximum'; viewer='maximum-duration'; reason='MaximumDuration' }
        )
        foreach ($limit in $limits) {
            $session = Invoke-App "packaged-physical-session-$($limit.host)" $SmokeApplication @($hostExe, '--physical-session-limit', $limit.host)
            $verifiedDeadline = $session -match "(?m)^PASS physical Host/TLS $($limit.reason): .*explicit termination, no reconnect, native resources zero"
            Confirm $verifiedDeadline "Packaged Host did not verify the physical session deadline $($limit.reason)"
            $lifecycle = Invoke-App "packaged-viewer-session-$($limit.host)" $viewerExe @('--quic-recovery-lifecycle', $limit.viewer)
            Confirm ($lifecycle.Contains("$($limit.reason) sets the status and stops recovery")) "Packaged Viewer did not verify the deadline notice and stop recovery for $($limit.reason)"
        }
        $sessionLimits='PASS_SAME_MACHINE_TCP_TLS_AND_SYNTHETIC_VIEWER'
    }
    if ($VerifyMstscVideo) {
        $legacyVideo = Invoke-App 'packaged-video-version-rejection' $SmokeApplication @($hostExe, '--reject-video-version')
        Confirm ($legacyVideo.Contains('PASS pinned TLS Host rejected the previous media version before consent and media attachment')) 'Packaged media version rejection evidence missing'
        $initialVideo = Invoke-App 'packaged-initial-video-policy' $SmokeApplication @($hostExe, '--video-settings', 'initial-policy')
        Confirm ($initialVideo.Contains('PASS initial video settings clamped in approval and used by the first generation')) 'Packaged initial video settings evidence missing'
        $initialViewer = Invoke-App 'packaged-viewer-video-policy' $viewerExe @('--video-settings-contracts', $hostExe, 'video-policy')
        Confirm ($initialViewer.Contains('PASS Host video policy: initial geometry, local resize and viewport input, live clamp and Viewer reason')) 'Packaged Viewer initial and live settings evidence missing'
        Confirm ($initialViewer.Contains('PASS bitrate pacing displayed an effective 6 FPS and recovered to the negotiated 15 FPS')) 'Packaged bitrate pacing notice evidence missing'
        Confirm ($initialViewer.Contains('PASS automatic quality skipped a capped no-op while an explicit request still received Host limits')) 'Packaged automatic quality Host ceiling evidence missing'
        Confirm ($initialViewer.Contains('PASS follow-window resize and disable kept the Host-capped 720p generation')) 'Packaged window following Host ceiling evidence missing'
        Confirm ($initialViewer.Contains('PASS adaptive file budget followed initial and live Host grants: 62500, 3125, 62500 bytes/s')) 'Packaged adaptive file budget evidence missing'
        $viewerProfiles = [ordered]@{
            'h264' = 'PASS actual WPF video settings mode=h264: FPS/bitrate/automatic menu, pending/cooldown/keyframe-present confirmation'
            'encoder-runtime-fallback' = 'PASS runtime hardware failure reported the new software MFT after a software frame was presented'
            'encoder-pending-fallback' = 'PASS pending video settings settled at a software keyframe after hardware encoder failure'
            'experience-preset' = 'PASS experience presets: connection defaults, live settings, labeled deferred media changes and Custom'
            'host-encoder-policy' = 'PASS host-encoder-policy: Host policy reported for the actual software H.264 stream'
            'video-rate-control' = 'PASS MFT confirmed peak VBR before and after changing the configured bitrate'
            'video-gop' = 'PASS requested two-second H.264 GOP reached the software MFT and was read back as 60 frames'
        }
        foreach ($check in $viewerProfiles.GetEnumerator()) {
            $profileResult = Invoke-App ("packaged-" + $check.Key) $viewerExe @('--video-settings-contracts', $hostExe, $check.Key)
            Confirm ($profileResult.Contains($check.Value)) "Packaged Viewer profile evidence missing for $($check.Key)"
        }
        $connectionFile = Invoke-App 'packaged-viewer-connection-file' $viewerExe @('--connection-file-contracts')
        Confirm ($connectionFile -match '(?m)^PASS \d+ connection file serialization, bounds, credential isolation and fingerprint contracts') 'Packaged connection file validation evidence missing'
        $connectionImport = Invoke-App 'packaged-viewer-connection-import' $viewerExe @('--connection-file-ui-contracts', (Join-Path $output 'connection-import-fixtures'))
        Confirm ($connectionImport.Contains('PASS WPF connection import: route preview, mismatch rejection, cancellation, independent fingerprint and credential-free persistence')) 'Packaged WPF connection import evidence missing'
        $qualityBudget = Invoke-App 'packaged-quality-budget' $viewerExe @('--video-settings-contracts', $hostExe, 'video-quality-initial-budget')
        Confirm ($qualityBudget.Contains('PASS unsolicited quality budget fallback presented CBR at generation 2')) 'Packaged quality-budget fallback evidence missing'
        $qualityRgb = Invoke-App 'packaged-quality-budget-rgb-auto' $viewerExe @('--video-settings-contracts', $hostExe, 'video-quality-budget-rgb-auto')
        Confirm ($qualityRgb.Contains('PASS Auto presented 1440p RGB after switching from UDP to TCP')) 'Packaged RGB transport fallback evidence missing'
        Confirm ($qualityRgb.Contains('PASS CQ budget and CBR initialization failure presented RGB and the matching notice')) 'Packaged RGB encoder fallback evidence missing'
        $chroma = Invoke-App 'packaged-h264-444' $viewerExe @('--video-settings-contracts', $hostExe, 'h264-444')
        Confirm ($chroma.Contains('PASS sustained WPF 4:4:4 frames=60')) 'Packaged 4:4:4 presentation evidence missing'
        Confirm ($chroma -match 'PASS diagnostic ZIP 4:4:4 decode samples=[1-9][0-9]+') 'Packaged 4:4:4 diagnostic samples missing'
        foreach ($processors in 16,8) {
            $sixThreads = $processors -eq 16
            $negotiated = Invoke-App "packaged-h264-444-1440p-$processors" $viewerExe @('--bitmap-probe-contracts', $hostExe, 'h264-444-1440p') -LogicalProcessors $processors
            Confirm ($negotiated -cmatch "(?m)^bitmap_probe_444 six_threads=$sixThreads\r?$") "Packaged 4:4:4 thread negotiation did not match the $processors-processor budget"
            Confirm ($negotiated -match '(?m)^bitmap_probe codec=H264444 transport=TCP/TLS size=2560x1440 frames=60 ' -and
                $negotiated -match '(?m)^PASS WPF .* native_live_resources=0\r?$') "Packaged 4:4:4 1440p presentation or cleanup evidence missing for the $processors-processor budget"
        }
        $chromaFallback = Invoke-App 'packaged-h264-444-runtime-fallback' $viewerExe @('--video-settings-contracts', $hostExe, 'h264-444-runtime-fallback')
        Confirm ($chromaFallback.Contains('PASS runtime 4:4:4 fallback presented H.264 4:2:0 at generation 2')) 'Packaged 4:4:4 runtime fallback evidence missing'
        $chromaRestart = Invoke-App 'packaged-h264-444-decoder-restart' $viewerExe @('--video-settings-contracts', $hostExe, 'h264-444-decoder-restart')
        Confirm ($chromaRestart.Contains('PASS Viewer restarted the terminated FFmpeg decoder and continued 4:4:4 at generation 1')) 'Packaged Viewer FFmpeg restart evidence missing'
        $chromaQueue = Invoke-App 'packaged-h264-444-backpressure' $viewerExe @('--video-settings-contracts', $hostExe, 'h264-444-backpressure')
        Confirm ($chromaQueue.Contains('PASS 4:4:4 backpressure bounded encoded work without dropping queued frames')) 'Packaged 4:4:4 backpressure evidence missing'
        $gpuNotice = Invoke-App 'packaged-encoder-runtime-fallback-gpu' $viewerExe @('--video-settings-contracts', $hostExe, 'encoder-runtime-fallback-gpu')
        Confirm ($gpuNotice.Contains('PASS owned GPU fallback notice is input-transparent and closes once')) 'Packaged GPU fallback notice evidence missing'
        $gpuResolution = Invoke-App 'packaged-window-resolution-gpu' $viewerExe @('--video-settings-contracts', $hostExe, 'window-resolution-gpu')
        Confirm ($gpuResolution.Contains('PASS follow-window menu applies 720p, requests 1080p after resize, and restores the manual setting after presentation')) 'Packaged GPU resolution transition evidence missing'
        Confirm ($gpuResolution.Contains('PASS minimized GPU window retained its pending configuration until restore')) 'Packaged GPU restore evidence missing'
        $sharedGpu = Invoke-App 'packaged-shared-gpu-windows' $viewerExe @('--gpu-display-session-contracts', $hostExe)
        Confirm ($sharedGpu.Contains('PASS shared GPU canvas and per-window submission timing, same-frame window skew and one decode per shared frame')) 'Packaged shared GPU window submission evidence missing'
        Confirm ($sharedGpu.Contains('PASS display-switch Host worker join and zero native resources')) 'Packaged shared GPU window cleanup evidence missing'
        foreach ($renderer in @('gpu', 'bitmap')) {
            $sameSizeDecode = Invoke-App "packaged-same-size-decoder-$renderer" $viewerExe @('--video-settings-contracts', $hostExe, "same-size-decoder-$renderer")
            Confirm ($sameSizeDecode.Contains("PASS same-size H.264 decoder reuse renderer=$renderer reused=4")) "Packaged same-size decoder reuse evidence missing for $renderer"
            if ($renderer -eq 'gpu') {
                Confirm ($sameSizeDecode.Contains('PASS one GPU swapchain presented all five same-size video generations')) 'Packaged GPU swapchain reuse evidence missing'
            }
        }
        $staticSettings = Invoke-App 'packaged-gpu-static-settings' $SmokeApplication @($hostExe, '--wpf', $viewerExe, 'gpu-static-settings')
        Confirm ($staticSettings -match '(?m)^video_settings_probe generation=2 size=1640x640 bitrate=4000000 idle_window_frames=0 request_to_present_ms=[0-9]+\.[0-9]{2}\r?$' -and
            $staticSettings -match '(?m)^PASS WPF renderer=d3d11 .*full_frame_readback_bytes=0 .*native_live_resources=0' -and
            $staticSettings -match '(?m)^session_cleanup native_live_resources=0 ') 'Packaged static settings GPU timing or native cleanup evidence missing'
        $bitrateOutput = Invoke-App 'packaged-runtime-bitrate-software' $hostExe @('--codec-runtime-bitrate', 'software')
        $bitrate = $bitrateOutput.Trim() -replace '^runtime_bitrate ', '' | ConvertFrom-Json
        Confirm ($bitrate.name -eq 'Microsoft software H264 MFT' -and $bitrate.initialBitrate -eq 8000000 -and $bitrate.newBitrate -eq 2000000 -and
            $bitrate.measuredFrames -eq 90 -and @($bitrate.before, $bitrate.after, $bitrate.fresh).Where({
                $_.frames -eq $bitrate.measuredFrames -and $_.mbps -gt 0 -and $null -ne $_.readback.MeanBitrate
            }).Count -eq 3) 'Packaged software MFT bitrate output or readback evidence missing'
        $softwareResolution = Invoke-App 'packaged-software-resolution-budget' $viewerExe @('--video-settings-contracts', $hostExe, 'software-resolution-budget')
        Confirm ($softwareResolution -match '(?m)^PASS sustained software encoder pressure changed presented H\.264 from 1080p to 720p in [0-9]+\.[0-9]+s') 'Packaged software encoder pressure downgrade evidence missing'
        $independentQuality = Invoke-App 'independent-display-quality-budget' $SmokeApplication @('--independent-display-quality-budget')
        Confirm ($independentQuality.Contains('PASS independent CQ reached its 100 kbit/s budget and recovered with a CBR keyframe and a 6 FPS ceiling')) 'Independent display CQ fallback evidence missing'
        $independentDisplays = [ordered]@{
            'dual-4k-display-window-contracts' = 'PASS WPF dual 4K primary preview, two independent full-resolution windows, and disconnect cleanup'
            'dual-4k-gpu-window-contracts' = 'PASS WPF dual 4K independent GPU swapchains, zero frame readback, and disconnect cleanup'
            'dual-4k-gpu-fallback-contracts' = 'PASS one independent display fell back to bitmap while the other kept its GPU swapchain'
            'dual-4k-stream-recovery-contracts' = 'PASS one independent transport loss rebinds its original GPU window without replacing the other stream'
            'dual-4k-first-frame-timeout-contracts' = 'PASS stalled independent first frame times out and rebinds without disturbing the other stream'
            'dual-4k-bitrate-budget-contracts' = 'PASS 6 Mbit/s Host budget: 2 Mbit/s configured for each of three encoders'
        }
        foreach ($check in $independentDisplays.GetEnumerator()) {
            $displayResult = Invoke-App ("packaged-" + $check.Key) $viewerExe @("--$($check.Key)", $hostExe)
            Confirm ($displayResult.Contains($check.Value) -and
                $displayResult.Contains('PASS settings generation change rebinds both independent streams in their existing windows') -and
                $displayResult.Contains('PASS display-switch Host worker join and zero native resources')) "Packaged independent display evidence missing for $($check.Key)"
            if ($check.Key -eq 'dual-4k-bitrate-budget-contracts') {
                Confirm ($displayResult.Contains('PASS both independent encoders confirmed peak-constrained VBR at 2 Mbit/s across frame-rate changes')) 'Packaged independent display VBR evidence missing'
            }
        }
        foreach ($mode in @('sustained-software', 'sustained-hardware', 'sustained-hardware-fallback')) {
            $bitmapResult = Invoke-App "packaged-dual-4k-bitmap-$mode" $viewerExe @('--dual-4k-display-window-contracts', $hostExe, $mode)
            $primaryDecoder = if ($mode -eq 'sustained-software') { 'software' } else { 'hardware' }
            $leftDecoder = if ($mode -eq 'sustained-hardware') { 'hardware' } else { 'software' }
            Confirm ($bitmapResult.Contains('PASS both independent bitmap windows present the final changed frame') -and
                $bitmapResult.Contains('PASS settings generation change rebinds both independent streams in their existing windows') -and
                $bitmapResult.Contains('PASS display-switch Host worker join and zero native resources') -and
                $bitmapResult -match "(?m)^display_media_receive display=test-primary .* frames=12 .* bitmap_decoder=$primaryDecoder .* bitmap_submit_samples=12 " -and
                $bitmapResult -match "(?m)^display_media_receive display=test-left .* frames=12 .* bitmap_decoder=$leftDecoder .* bitmap_submit_samples=12 ") "Packaged sustained independent bitmap decode evidence missing for $mode"
            if ($mode -eq 'sustained-hardware-fallback') {
                Confirm ($bitmapResult.Contains('PASS independent hardware decode failure rebinds only the failed display for software decode')) 'Packaged independent bitmap hardware failure isolation evidence missing'
            }
        }
    }
    Confirm ((Invoke-App 'host-ui-version' $shellExe @('--version')).Trim() -ceq $hostPackage.metadata.version) 'Host UI version mismatch'
    Confirm ((Invoke-App 'viewer-version' $viewerExe @('--version')).Trim() -ceq $viewerPackage.metadata.version) 'Viewer version mismatch'
    Confirm ((Invoke-App 'service-version' $serviceExe @('--version')).Trim() -ceq ('v'+$hostPackage.metadata.version)) 'Service version mismatch'
    $hostQuic = Join-Path $hostPackage.root 'Host/msquic.dll'
    $viewerQuic = Join-Path $viewerPackage.root 'Viewer/msquic.dll'
    $sharedQuic = $hostPackage.metadata.quic_runtime_source -ceq 'shared-dotnet-runtime'
    if ($sharedQuic) {
        Confirm (!(Test-Path -LiteralPath $hostQuic) -and !(Test-Path -LiteralPath $viewerQuic)) 'Unexpected bundled MsQuic in slim packages'
    } else {
        Confirm ((Test-Path -LiteralPath $hostQuic -PathType Leaf) -and (Test-Path -LiteralPath $viewerQuic -PathType Leaf)) 'Bundled MsQuic runtime missing'
        Confirm ((Get-FileHash -LiteralPath $hostQuic -Algorithm SHA256).Hash -ceq (Get-FileHash -LiteralPath $viewerQuic -Algorithm SHA256).Hash) 'Bundled MsQuic runtime mismatch'
    }
    $provider=$hostPackage.metadata.quic_tls_provider
    $runtimeSource=$hostPackage.metadata.quic_runtime_source
    if($runtimeSource -or $viewerPackage.metadata.quic_runtime_source){
        Confirm ($runtimeSource -cin @('dotnet-runtime','microsoft-nuget','shared-dotnet-runtime') -and $runtimeSource -ceq $viewerPackage.metadata.quic_runtime_source) 'MsQuic runtime source mismatch'
    }
    if($provider -or $viewerPackage.metadata.quic_tls_provider){
        Confirm ($provider -cin @('schannel','openssl') -and $provider -ceq $viewerPackage.metadata.quic_tls_provider) 'MsQuic provider mismatch'
        Confirm ($deployment.quicTlsProvider -ceq $provider) 'Host loaded a different QUIC TLS provider than its manifest'
        if (!$sharedQuic) {
            $hostQuicVersion=(Get-Item -LiteralPath $hostQuic).VersionInfo.FileVersion
            Confirm ($hostQuicVersion -ceq $hostPackage.metadata.quic_runtime_version -and $hostQuicVersion -ceq $viewerPackage.metadata.quic_runtime_version) 'MsQuic version metadata mismatch'
        }
        if($provider -ceq 'openssl'){
            Confirm ((Get-FileHash -LiteralPath $hostQuic -Algorithm SHA256).Hash -ceq '3FEA76E87287FEE7C5069D90BD4816BA8DB1F0712AB97215D4297749AEE31BE3') 'Unreviewed OpenSSL MsQuic binary'
            foreach($package in $packages){
                foreach($notice in @('LICENSE','THIRD-PARTY-NOTICES')){
                    Confirm (Test-Path -LiteralPath (Join-Path $package.root "ThirdParty/MsQuic-OpenSSL-2.5.13/$notice") -PathType Leaf) 'OpenSSL redistribution notice missing'
                }
            }
        }
        if($provider -ceq 'schannel' -and $runtimeSource -ceq 'microsoft-nuget'){
            Confirm ((Get-FileHash -LiteralPath $hostQuic -Algorithm SHA256).Hash -ceq 'ADDFF9F940BD2DFE914D390EA508242EE11D89EF963BD7D9160AF33AC1243CF2') 'Unreviewed Schannel MsQuic binary'
            foreach($package in $packages){
                Confirm (Test-Path -LiteralPath (Join-Path $package.root 'ThirdParty/MsQuic-schannel-2.5.13/LICENSE') -PathType Leaf) 'Schannel redistribution notice missing'
            }
        }
    }
    $servicePayloadVersion = Invoke-App 'host-service-payload' $SmokeApplication @('--service-package-contract', $hostPackage.root)
    Confirm ($servicePayloadVersion.Trim() -ceq $hostPackage.metadata.version) 'Package-only service validation failed'
    $identity=[Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $principal=[Security.Principal.WindowsPrincipal]::new($identity)
        if($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){
            $steps.Add([pscustomobject]@{name='ordinary-token-worker-rejection';status='NOT_TESTED';reason='Run package checks from an ordinary Windows console'})
        } else {
            $workerExe=Join-Path $hostPackage.root 'ElevatedInput/RelaxDesk.ElevatedInput.exe'
            $null=Invoke-App 'ordinary-token-worker-rejection' $workerExe @([guid]::NewGuid().ToString('N'),[string]$PID,$identity.User.Value,'all') 10 4
            $scope=@([guid]::NewGuid().ToString('N'),[string]$PID,$identity.User.Value,'all')
            $null=Invoke-App 'ordinary-token-consent-rejection' $workerExe (@('--local-consent',('A'*64))+$scope) 10 4
            $null=Invoke-App 'invalid-consent-fingerprint-rejection' $workerExe (@('--local-consent','invalid')+$scope) 10 2
        }
    } finally {$identity.Dispose()}
    if($SkipMachineServicePreview){
        $steps.Add([pscustomobject]@{name='host-service-readonly-preflight';status='NOT_TESTED';reason='Machine service preview explicitly skipped'})
    } else {
        $identity=[Security.Principal.WindowsIdentity]::GetCurrent();$owner=$identity.User.Value;$identity.Dispose()
        $preview=Invoke-App 'host-service-readonly-preflight' $serviceExe @('--install-service','--package',$hostPackage.root,'--owner-sid',$owner,'--what-if') | ConvertFrom-Json
        Confirm (!$preview.Changed -and $preview.Version -ceq $hostPackage.metadata.version) 'Service package readonly preview failed'
    }
    $ui=Invoke-App 'host-one-click-ui' $shellExe @('--service-setup-ui-contracts',$hostExe,(Join-Path $output 'ui-fixtures'))
    Confirm ($ui -match 'PASS ([0-9]+) actual WPF service setup UI contracts:' -and [int]$Matches[1] -ge 54) 'One-click UI acceptance marker missing'
    $inputUi = Invoke-App 'packaged-viewer-input' $viewerExe @('--input-ui-contracts')
    Confirm ($inputUi.Contains('standalone motion drops without cancelling and a rejected click position prevents button submission')) 'Packaged Viewer control queue overflow evidence missing'
    foreach($mode in @('deflate','approval-fallback-cpu','udp-cpu','auto-recovery-cpu')){
        $session=Invoke-App ('cross-role-'+$mode) $SmokeApplication @($hostExe,'--wpf',$viewerExe,$mode)
        Confirm ($session.Contains('PASS WPF') -and $session.Contains('native_live_resources=0')) 'Cross-role synthetic session/cleanup evidence missing'
        if($mode -eq 'auto-recovery-cpu'){
            Confirm ($session -match 'recovery_tcp_frames=[1-9][0-9]* recovery_udp_frames=[1-9][0-9]*') 'Packaged Viewer Auto transport switch missing'
        }
    }
    if ($VerifyDirectQuicReconnect) {
        $upgraded = Invoke-App 'packaged-direct-quic-reconnect' $SmokeApplication @($hostExe, '--direct-quic-reconnect', 'upgrade')
        Confirm ($upgraded.Contains('PASS Direct TCP reconnect presents a first frame and upgrades video to QUIC on the original TCP control flow')) 'Packaged Host direct QUIC recovery evidence missing'
        Confirm ($upgraded.Contains('PASS Loss of recovered direct QUIC video restores the original TCP video stream')) 'Packaged Host recovered direct QUIC fallback evidence missing'
        Confirm ($upgraded.Contains('PASS Direct video upgrades again with a fresh QUIC ticket after TCP fallback')) 'Packaged Host repeated direct QUIC recovery evidence missing'
        $tcpOnly = Invoke-App 'packaged-direct-tcp-reconnect' $SmokeApplication @($hostExe, '--direct-quic-reconnect', 'tcp')
        Confirm ($tcpOnly.Contains('PASS Explicit TCP reconnect does not negotiate a QUIC video upgrade')) 'Packaged Host explicit TCP recovery evidence missing'
        $cancelled = Invoke-App 'packaged-direct-quic-cancel' $SmokeApplication @($hostExe, '--direct-quic-reconnect', 'cancel')
        Confirm ($cancelled.Contains('PASS Closing the TCP reconnect cancels the pending QUIC upgrade and Host listens again')) 'Packaged Host direct QUIC cancellation evidence missing'
        $failedProbe = Invoke-App 'packaged-direct-quic-probe-failure' $SmokeApplication @($hostExe, '--direct-quic-reconnect', 'probe-failure')
        Confirm ($failedProbe.Contains('PASS Failed direct QUIC probe preserves TCP video and control')) 'Packaged Host direct QUIC probe failure evidence missing'
    }
    $quicSession = Invoke-App 'packaged-host-quic' $SmokeApplication @($hostExe, '--quic-production') 150
    Confirm ($quicSession.Contains('PASS production Host/SessionClient: UDP, Auto UDP, Auto fallback') -and
        $quicSession.Contains('PASS persistent QUIC loss caused Host TCP fallback') -and
        $quicSession.Contains('PASS Auto recovered UDP again after previously recovering and falling back') -and
        $quicSession.Contains('PASS recovered-path loss triggered Host TCP fallback') -and
        $quicSession.Contains('PASS session TLS audio continued through repeated TCP/UDP video switches') -and
        $quicSession.Contains('PASS video recovered over a new QUIC connection while audio continued over TCP/TLS') -and
        $quicSession.Contains('PASS healthy static UDP video stayed connected through the datagram silence interval') -and
        $quicSession.Contains('PASS requested static desktop refresh delivered a decodable key frame over the same UDP path')) 'Packaged Host QUIC, fallback, or static refresh evidence missing'
    Confirm ($quicSession -match '(?m)^PASS shaped UDP 524288 B/s cap, 8/20 ms delay pulses, shaped_packets=[1-9][0-9]*, reordered_pairs=[1-9][0-9]*, QUIC_reordered=[1-9][0-9]*, advancing H\.264 and jitter statistics') 'Packaged Host shaped UDP delay, reordering or jitter evidence missing'
    Confirm ($quicSession -match '(?m)^PASS static UDP four-second window: video_fragments=0, heartbeats=[1-9][0-9]*, heartbeat_payload_bytes=[1-9][0-9]*' -and
        $quicSession.Contains('PASS static TCP fallback stayed idle for one second and refreshed with a decodable key frame')) 'Packaged Host static media or fallback evidence missing'
    Confirm ($quicSession -match '(?m)^PASS datagram loss relay dropped=[1-9][0-9]*, host_estimated_lost=[1-9][0-9]*, sent=[1-9][0-9]*' -and
        $quicSession.Contains('PASS loss relay drove the running H.264 encoder from 8 to 6 Mbit/s target')) 'Packaged Host measured UDP loss or bitrate adaptation evidence missing'
    $autoFiles = Invoke-App 'packaged-auto-files' $SmokeApplication @($hostExe, '--file-transfer-auto', (Join-Path $output 'auto-file-fixtures')) 150
    Confirm ($autoFiles.Contains('PASS Auto switched from TCP to UDP during the same download, file SHA-256 verified and TLS control kept alive')) 'Packaged Host file integrity during Auto recovery evidence missing'
    Confirm ($autoFiles.Contains('PASS session TLS audio advanced during the download and TCP-to-UDP video recovery')) 'Packaged Host concurrent audio evidence missing'
    Confirm ($autoFiles -match '(?m)^PASS shared downstream included TLS audio: audio_tls_bytes=[1-9][0-9]*') 'Packaged Host shared downstream audio evidence missing'
    $udpFiles = Invoke-App 'packaged-udp-files' $SmokeApplication @($hostExe, '--file-transfer-udp', (Join-Path $output 'udp-file-fixtures')) 150
    Confirm ($udpFiles -match '(?m)^PASS shared downstream cap=[1-9][0-9]* B/s: active download video_transport=UDP, video_forwarded_bytes=[1-9][0-9]*, file_tls_bytes=[1-9][0-9]*' -and
        $udpFiles.Contains('PASS concurrent video and files with UDP media capped')) 'Packaged Host shared UDP video and TLS file bandwidth evidence missing'
    $clipboardCopy = Invoke-App 'packaged-file-copy' $viewerExe @('--unified-session-contracts', $hostExe, (Join-Path $output 'file-copy-fixtures')) 150
    Confirm ($clipboardCopy.Contains('PASS single session approval: automatic remote/local file clipboard copy')) 'Packaged automatic file copy evidence missing'
    $fileReattach = Invoke-App 'packaged-file-reattach' $viewerExe @('--file-reattach-contracts', $hostExe, (Join-Path $output 'file-reattach-fixtures')) 90
    Confirm ($fileReattach -match 'PASS WPF kept the same upload job, resumed at byte [1-9][0-9]*, and matched SHA-256.*with live video and original control') 'Packaged file reattachment and upload queue evidence missing'
    $controlFallback = Invoke-App 'packaged-control-fallback' $viewerExe @('--control-fallback-contracts', $hostExe, (Join-Path $output 'control-fallback-fixtures')) 90
    Confirm ($controlFallback -match 'PASS WPF replaced failed QUIC control with original TLS.*while UDP video and file attachment continued') 'Packaged QUIC control handoff evidence missing'
    if ([Net.Sockets.Socket]::OSSupportsIPv6) {
        $ipv6Files = Invoke-App 'packaged-ipv6-file-reattach' $viewerExe @('--file-reattach-contracts', $hostExe, (Join-Path $output 'ipv6-file-fixtures'), 'ipv6')
        Confirm ($ipv6Files.Contains('PASS WPF IPv6 loopback session retained TCP video and control during file reattachment')) 'Packaged IPv6 TCP recovery evidence missing'
        $ipv6Control = Invoke-App 'packaged-ipv6-control-fallback' $viewerExe @('--control-fallback-contracts', $hostExe, (Join-Path $output 'ipv6-control-fixtures'), 'ipv6')
        Confirm ($ipv6Control.Contains('PASS WPF IPv6 loopback session retained UDP video after control fallback')) 'Packaged IPv6 QUIC fallback evidence missing'
    } else {
        $steps.Add([pscustomobject]@{name='packaged-ipv6-sessions';status='NOT_TESTED';reason='IPv6 is unavailable on this OS'})
    }
    $ticketCheck = Invoke-App 'packaged-direct-control-ticket' $hostExe @('--direct-control-ticket-contract')
    Confirm ($ticketCheck.Contains('PASS pinned TLS direct control attachment rejects malformed, wrong-channel and replayed bindings')) 'Packaged direct control ticket isolation evidence missing'
    if ($TestsApplication) {
        $directControl = Invoke-App 'packaged-direct-control-migration' $TestsApplication @('--relay-direct-control-migration', $hostExe, $viewerExe)
        Confirm ($directControl -match '(?m)^PASS WPF Relay direct control returned to the same Relay session .*with video still presenting') 'Packaged Relay to direct control migration evidence missing'
        $reconnectedControl = Invoke-App 'packaged-direct-control-reconnect' $TestsApplication @('--relay-direct-control-wpf-reconnect', $hostExe, $viewerExe)
        Confirm ($reconnectedControl.Contains('PASS WPF automatically recovered video and control on pinned Relay after both control paths closed')) 'Packaged dual-path control recovery evidence missing'
        $reattachedFile = Invoke-App 'packaged-direct-control-file-reattach' $TestsApplication @('--relay-direct-control-wpf-file-reattach', $hostExe, $viewerExe)
        Confirm ($reattachedFile.Contains('while direct control and video remained active') -and
            $reattachedFile.Contains('PASS WPF reattached upload matches the original SHA-256')) 'Packaged file recovery with direct control evidence missing'
        $rollbackControl = Invoke-App 'packaged-direct-control-rollback' $TestsApplication @('--relay-direct-control-disabled', $hostExe)
        Confirm ($rollbackControl.Contains('PASS Host rollback keeps authorized Relay control and direct TCP video')) 'Packaged direct control rollback evidence missing'
    }
    if ($VerifyAdaptiveIce) {
        $changed = Invoke-App 'packaged-ice-network-change' $TestsApplication @('--relay-background-ice-network-change', $hostExe) -IceLibrary $iceLibrary
        Confirm ($changed.Contains('PASS interrupted background ICE releases the old attempt and offers a fresh ticket without reconnecting') -and
            $changed.Contains('PASS background ICE upgrades TCP video after first frame with unchanged control, file, audio and clipboard') -and
            $changed.Contains('PASS loss of the nominated UDP path switches to Relay in the same approved session')) 'Packaged ICE network-change evidence missing'
        $rollback = Invoke-App 'packaged-ice-rollback' $TestsApplication @('--relay-background-ice-disabled', $hostExe) -IceLibrary $iceLibrary
        Confirm ($rollback.Contains('PASS background ICE rollback retains startup ICE, pinned QUIC video, and the approved Relay session')) 'Packaged ICE rollback evidence missing'
        $attachmentFailure = Invoke-App 'packaged-ice-quic-failure' $TestsApplication @('--relay-background-ice-quic-failure', $hostExe) -IceLibrary $iceLibrary
        Confirm ($attachmentFailure.Contains('ice_recovery_quic result=failed') -and
            $attachmentFailure.Contains('PASS an unsuccessful background ICE attempt leaves TCP video and business channels active')) 'Packaged ICE attachment failure evidence missing'
    } else {
        $steps.Add([pscustomobject]@{name='packaged-adaptive-ice';status='NOT_TESTED';reason='Native adaptive ICE verification was not requested'})
    }
    if ($VerifyFirstFrameDiagnostics) {
        $deniedFrame = Invoke-App 'packaged-denied-first-frame' $TestsApplication @('--relay-wpf-denied-first-frame', $hostExe, $viewerExe)
        Confirm ($deniedFrame.Contains('operation=first-frame-failure stage=awaiting-approval reconnect=False error_type=HostConsentRejectedException')) 'Packaged Viewer rejection diagnostic evidence missing'
    }

    $fallbackStatistics = Invoke-App 'packaged-viewer-fallback-statistics' $viewerExe @('--statistics-contracts', $hostExe, (Join-Path $output 'fallback-statistics-fixtures'), 'oversized') 150
    Confirm ($fallbackStatistics.Contains('PASS WPF shows the authenticated oversized UDP frame fallback reason')) 'Packaged Viewer fallback statistics evidence missing'
    $sessionEnd = Invoke-App 'packaged-host-session-end' $SmokeApplication @($hostExe, '--session-unavailable')
    foreach ($reason in @('WindowsSessionUnavailable','WindowsLocked','WindowsSessionChanged','WindowsDesktopUnavailable')) {
        Confirm ($sessionEnd.Contains("PASS actual Host/TLS synthetic $reason")) "Packaged Host session termination evidence missing for $reason"
    }
    Confirm ($sessionEnd.Contains('PASS actual Host/TLS synthetic WindowsDesktopUnavailable after desktop pause expiry')) 'Packaged Host desktop pause expiry evidence missing'
    $inputLifecycle = Invoke-App 'packaged-full-control-input' $SmokeApplication @($hostExe, '--session-access')
    Confirm ($inputLifecycle.Contains('PASS one full-control approval enables clipboard, scoped files, audio and display selection over TLS')) 'Packaged whole-connection feature negotiation evidence missing'
    Confirm ($inputLifecycle.Contains('PASS full-control disconnect releases input and requires fresh consent') -and
        $inputLifecycle.Contains('PASS full-control worker loss releases input and requires fresh consent')) 'Packaged full-control input cleanup or fresh consent evidence missing'
    if ($VerifyAudioRecovery) {
        $audioRecovery = Invoke-App 'packaged-audio-recovery' $SmokeApplication @($hostExe, '--audio-recovery-smoke')
        Confirm ($audioRecovery.Contains('PASS Host audio transport reattached after an isolated fault with original video and control intact')) 'Packaged Host audio recovery evidence missing'
    }
    $lockedTransport = Invoke-App 'packaged-host-locked-console' $hostExe @('--locked-console-transport-contract')
    Confirm ($lockedTransport.Contains('PASS production Host TLS media and real worker pipes: same-account recovery')) 'Packaged locked-console transport evidence missing'
    $deviceTrust = Invoke-App 'packaged-first-approval' $shellExe @('--password-login-contracts',$hostExe,(Join-Path $output 'device-trust-fixtures'))
    Confirm ($deviceTrust.Contains('PASS password TLS, legacy rejection, first approval, unattended return, pinned reconnect, device mismatch, and revocation')) 'Packaged first approval and recognized-device authentication evidence missing'

    $details=[pscustomobject]@{version=$hostPackage.metadata.version;revision=$hostPackage.metadata.revision;native_sha256=$native[0];quic_tls_provider=$provider;quic_runtime_version=$hostPackage.metadata.quic_runtime_version;packages=@($packages | ForEach-Object {[pscustomobject]@{role=$_.metadata.role;archive=$_.archive;sha256=$_.sha256;bytes=$_.bytes;manifest_files=$_.manifest_files}})}
    $status=if($VerifyPhysicalMotion -or $VerifyPhysicalEncoderPaths){'PASS_SEPARATE_PACKAGES_LOCAL_PHYSICAL_VIDEO'}
        elseif($VerifySessionLimits){'PASS_SEPARATE_PACKAGES_LOCAL_PHYSICAL_SESSION_LIMITS'}
        else{'PASS_SEPARATE_PACKAGES_SYNTHETIC_ONLY'}
    if($SkipMachineServicePreview){$status+='_MACHINE_PREVIEW_SKIPPED'}
} finally {
    [pscustomobject]@{status=$status;assertions=$checks;details=$details;steps=$steps.ToArray();local_physical_motion=$physicalMotion;session_limits=$sessionLimits;home_dual_pc='NOT_TESTED';uac_and_scm_mutation='NOT_TESTED';physical_capture_input_audio='NOT_TESTED'} | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'result.json') -Encoding utf8
}
Write-Host "PASS separate packages: $checks assertions; result=$output/result.json"
