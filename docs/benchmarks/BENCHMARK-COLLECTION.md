# Reproducible synthetic collection

These tools collect software/API and process-resource evidence from generated images. They do not drive real office applications or certify visible desktop correctness, input-to-photon, NIC throughput or matched MSTSC performance. Physical workflow remains [Home acceptance](../acceptance/PHYSICAL-ACCEPTANCE.md).

From a Release solution build (use a fresh output directory for every run):

```powershell
./scripts/benchmark-video.ps1 -Frames 300 -ArtifactsDirectory build/my-artifacts -OutputDirectory benchmarks/my-video
./scripts/benchmark-renderers.ps1 -Frames 120 -ArtifactsDirectory build/my-artifacts -OutputDirectory benchmarks/my-renderers -Modes deflate,software,hardware-cpu
python scripts/summarize-renderers.py benchmarks/my-renderers --modes deflate software hardware-cpu
```

Run the source office acceptance suite against the same Release build:

```powershell
dotnet build/my-artifacts/bin/RelaxDesk.Smoke/release/RelaxDesk.Smoke.dll --office-suite-source build/my-artifacts build/my-office-results
```

The suite saves a per-case stdout and stderr log alongside `result.json`. It exercises file integrity during Auto switching, WPF media recovery and statistics after fallback, and saves software text-quality measurements from a generated editor frame. It uses the loopback network and synthetic desktop sources and does not request Windows administrator consent.

### Viewer performance details

Open the connection statistics dialog and expand **Performance details** to see the live queues, drops and stage P50/P95. The keyframe request count is cumulative for the session and includes manual refreshes. A request alone does not show that recovery succeeded. The receive-to-render-submission samples start when the Viewer receives a frame and end when it submits that frame for rendering. Control RTT and physical input-to-photon have different measurement endpoints.

The dimensions in the connection dialog refer to three stages of the main stream. Host capture is the captured frame before scaling or encoding. Transmitted frame is the media header size of the frame presented by the Viewer. Viewer video area is the destination rectangle in physical pixels, after zoom and clipping. It excludes the letterbox and measures layout rather than scanout. The Host includes capture dimensions in its encoder status only when the Viewer advertises support, so older Hosts report the capture size as unavailable. The diagnostic ZIP includes the same dimensions.

For a two-PC statistics overhead comparison, keep the Host workload, transport, codec, source resolution, Viewer viewport, and frame-rate and bitrate limits fixed. Use the same repeatable Host workload for each 60-second sample. Alternate three pairs with the connection statistics dialog closed and open with Performance details expanded. Keep the Viewer visible in both modes. Sample Viewer CPU, working set and GPU engines with `scripts/measure-resources.ps1` using the Viewer PID. Capture the diagnostic bundle at the end of each interval and record the received and submitted frame deltas, application bytes, queue drops and stage P50/P95. Stage percentiles use the latest bounded session samples, so reconnect and use the same warmup before each interval. Record a static workload separately to capture idle traffic. Report physical input-to-photon from the separate camera procedure in [physical acceptance](../acceptance/PHYSICAL-ACCEPTANCE.md).

For a scripted bitmap comparison on a direct TCP connection, use the office motion target and run the same Viewer probe with and without the trailing `--statistics-on`. Run `--office-motion-target --fps 30` on the Host desktop first and use an already approved and saved Viewer login. The probe uses a 30-second steady interval following its warmup. The enabled run opens the full statistics dialog from the first frame and fails if it does not refresh. The bitmap probe reports the state and update count, submitted FPS and bytes, stage percentiles, average Viewer CPU from probe initialization through reporting, and the ending working set.

```powershell
RelaxDesk.Viewer.exe --remote-bitmap-probe <IP> <port> <user> h264-software --office-motion --steady-state --fps 30
RelaxDesk.Viewer.exe --remote-bitmap-probe <IP> <port> <user> h264-software --office-motion --steady-state --fps 30 --statistics-on
```

On 2026-12-08, two Windows PCs used direct LAN TCP/TLS and the same source build based on `ff92f9e8` with the statistics changes. The Host captured the 2560 × 1440 office motion target at a 30 FPS request, using H.264 software encoding. The Viewer used hardware decoding and WPF bitmap presentation. The six runs used closed, open, open, closed, closed, open order. Each submitted 885 marked frames in 30.005–30.031 seconds after about 3 seconds of warmup. The open dialog refreshed 33 times in every run. Both modes retained the same background session counters.

| Per-run metric | Closed median (range) | Open median (range) |
| --- | ---: | ---: |
| Submitted FPS | 29.49 (29.47–29.49) | 29.49 (29.48–29.50) |
| Viewer CPU, % of all logical processors | 0.96 (0.84–1.15) | 1.14 (0.94–1.17) |
| Viewer ending working set, MiB | 451.38 (437.03–465.61) | 473.11 (471.84–476.31) |
| Receive to render submission P50, ms | 6.63 (6.57–6.69) | 6.46 (6.44–6.54) |
| Receive to render submission P95, ms | 7.62 (7.44–7.66) | 7.22 (7.05–7.25) |
| Submission interval P95, ms | 37.44 (37.22–39.22) | 38.11 (37.35–40.04) |

Opening the dialog increased the median ending working set by 21.73 MiB. The observed CPU ranges overlapped and median FPS was unchanged. The receive-to-submission differences are observations from three runs per mode on this renderer. Raw run logs and the summary are in `build/issue-7-two-pc/measurements.json` and its adjacent run directories. This experiment did not collect physical input-to-photon or GPU engine utilization.

Omit `-ArtifactsDirectory` for conventional project build paths. For a final self-contained bundle, use `-PackageRoot <extracted-bundle>` instead; it launches EXEs without a globally installed SDK/runtime. Default renderer modes also include `gpu`, which requires actual supported window/Present conditions; explicitly select runnable modes when blocked. Selected modes are recorded and never presented as a complete four-mode comparison. `Frames` is 60–1800; renderer tests use a fixed received-media budget, not equal wall-clock duration or guaranteed submitted/displayed FPS.

The Smoke driver reports only `Role`, PID and process creation UTC ticks for its owned Host/Viewer. Discovery does not require WMI process enumeration and does not collect command lines, pins, tokens or inputs. Sampling verifies PID plus creation time, skips mismatched identities, resets CPU deltas across identity changes and disposes process handles. Each direction of video/control remains production code with normal authentication/approval. New diagnostic lines are emitted only by Smoke, with no production protocol change.

`run.json` records source type, selected modes/budget, UTC, OS version, logical processors, available GPU names/drivers (or query failure), and SHA-256 of applications plus adjacent RelaxDesk DLLs, including native code. `processes.json` records roles/identities. `resources.json` is always an array, including zero or one sample. CPU is percent of all logical processors; its first sample is unknown. GPU engine labels are separate driver counters, not an aggregate utilization percentage. Absent resource/GPU data remains unknown rather than invented zero. GPU query failures are recorded without preventing CPU/memory collection. Queries request a two-second provider timeout; sampling and child waits are bounded, and only owned driver trees are terminated on failure.

`result.json` records explicit PASS/FAIL and actual child exit code. Windows PowerShell 5.1 requires retaining the process handle before exit; a missing exit code is a failure. New summaries require PASS and exit 0. Historical command-line-based records remain readable with `LEGACY_EXIT_NOT_RECORDED`; unknown/duplicate roles fail. New role records without a terminal result fail. Source-exact stream tests and high-speed physical camera measurements remain separate evidence.

Tool verification (Windows PowerShell 5.1 and PowerShell 7 supported):

```powershell
./scripts/test-benchmark-tools.ps1
python scripts/test-summarize-renderers.py
```

The first uses its own real process for identity/CPU/memory contracts without desktop/input operations. Python uses invented fixtures to verify summary integrity; those values are not benchmark samples. Record each run's version, exit status and limitations. Current measurements are listed in the [benchmark index](../../benchmarks/README.md).

## Remote bitmap collection

Start password sharing on the Host. On the Viewer computer, connect normally, verify the Host fingerprint, save the login and disconnect. Run the modes being compared over the same link, with the same display and a repeatable moving desktop workload on the Host. Approve the connection if prompted. Keep the Viewer window visible during each run.

```powershell
RelaxDesk.Viewer.exe --remote-bitmap-probe <IP> <port> <user> h264
RelaxDesk.Viewer.exe --remote-bitmap-probe <IP> <port> <user> h264-hardware
RelaxDesk.Viewer.exe --remote-bitmap-probe <IP> <port> <user> h264-software
RelaxDesk.Viewer.exe --remote-bitmap-probe <IP> <port> <user> h264-444
RelaxDesk.Viewer.exe --remote-bitmap-probe <IP> <port> <user> rgb-full
RelaxDesk.Viewer.exe --remote-bitmap-probe <IP> <port> <user> rgb
```

The Viewer uses its saved login and verified fingerprint on TCP/TLS. The probe observes video and leaves input, clipboard, file and audio actions inactive locally. After five warmup submissions it measures 60 frames at the same resolution and display and video generations. A codec fallback, geometry or generation change, or incomplete sample fails the run. The sample has 45 seconds from connection.

`rgb-full` requests independent scanline Deflate frames. `rgb` requires negotiated RGB delta support and reports the mix of scanline, independent tiled, and delta frames as `bitmap_probe_rgb`. Record all three counts since the workload determines how many captures can reuse tiles.

`h264-hardware` requests hardware-preferred encoding. `h264-software` requests software-only encoding. Each mode fails if a submitted frame uses the other encoding path, so a Host policy override or an encoder fallback cannot silently enter the comparison.

`bitmap_probe` records the actual codec, size, submission rate, hardware-encoded and hardware-decoded frame counts, and application bytes associated with submitted frames. `bitmap_probe_stage` reports P50/P95 for Host capture and encode, Viewer decode and bitmap submission, decode-to-submit, receive-to-submit and frame intervals. The `PASS WPF` line includes total received frames and video traffic for the connection, including warmup. Receive-to-submit starts after the Viewer receives a complete media frame. Apply the separate physical measurement procedure to capture display latency.

### Repeatable office motion across two Windows PCs

On the Host's unlocked desktop, share the primary screen and run `RelaxDesk.Viewer.exe --office-motion-target` from a matching Viewer build. The target covers the primary screen and scrolls an office text scene in physical pixel steps using the default WPF composition mode. Leave it visible and keep the pointer outside the marker strip. Click the target to focus it if needed and press Esc to close it.

On the other PC, append `--office-motion` to the probe commands above. Use the same Host screen and link for each mode and keep the receiving window visible. The probe validates the marker and its inverse in decoded pixels and in the submitted WPF bitmap. It warms up on five distinct markers and samples the next 60 distinct markers. `bitmap_remote_motion` reports matched, repeated and unobserved markers, including warmup. The two PCs use separate clocks. Use `host_capture`, `host_encode`, `decode` and `receive_to_submit` to compare each stage and use an external measurement for display latency.

For a 30 versus 60 FPS comparison, append `--fps 30` or `--fps 60` to both the target and the remote probe. The target scales its scroll step by the requested paint rate to keep nominal scroll speed fixed. `bitmap_probe_rate` reports the requested and negotiated limits and the configured bitrate. `bitmap_probe_encoder` reports changes in the encoder's effective limit, including software or bitrate pacing.

For sustained motion, insert `--steady-state` before the probe's optional `--fps` argument. Starting from the first valid submission, the probe warms up for at least three seconds and five distinct markers, then measures until the first valid submission at or past 30 seconds. It requires at least 60 distinct measured markers within the existing 45-second deadline. `bitmap_probe_window` reports the actual warmup and measurement lengths. Keep the same workload active for the entire run. For example, start the target with `--fps 60` and run `RelaxDesk.Viewer.exe --remote-bitmap-probe <IP> <port> <user> h264-hardware --office-motion --steady-state --fps 60` on the Viewer.

The steady-state record includes `sample_start_utc` and `sample_end_utc`. The Viewer anchors the start to UTC and uses its monotonic elapsed time for the end. Use synchronized clocks for cross-machine comparison and record any known offset.

To collect the full comparison, keep the target running on the Host at the requested rate and run this on the Viewer computer with its saved Host login and verified fingerprint. Approve each connection on the Host when prompted.

```powershell
./scripts/benchmark-office-motion.ps1 -ViewerApplication $viewerExe -HostAddress $hostIp -HostUser $hostUser `
    -OutputDirectory build/office-motion-60 -FrameRate 60
```

The script runs hardware and software H.264, 4:4:4, full-frame RGB and delta RGB twice, reversing the order on the second pass. `-Modes`, `-Repeats` and `-HostPort` can narrow the comparison or select another approved endpoint. For a 30 FPS comparison, restart the target with `--fps 30` and collect into a new directory with `-FrameRate 30`. Keep the Host screen, Viewer window and link conditions fixed per comparison. Use the existing camera procedure for physical display latency.

`summary.json` reports the submitted frames, actual window duration, application video bitrate, codec path and per-stage P50/P95 from each successful probe. It also retains failed runs alongside the stdout and stderr files. The matrix reports an incomplete result and exits nonzero if any sample fails, the negotiated frame rate differs, or the bitmap size changes between runs. `run.json` records the Viewer binary hashes and local system information.

Add `-MeasureViewerResources` to save one `*.resources.json` file per run for the Viewer process. `summary.json` reports the number of CPU intervals fully inside the measurement window and the number of in-window observations with a GPU engine counter. For Host CPU/GPU measurements, run `measure-resources.ps1 -ProcessIds <Host process ID> -Seconds <duration> -OutputPath <Host log>` on the Host while the matrix runs. For FFmpeg sessions, also sample the active FFmpeg process separately if comparing total CPU cost. Compare only CPU intervals whose `CpuIntervalStartUtc` and `Utc` fall inside each run's UTC window. Keep GPU engine counters separate and retain `GpuError` when the counters are unavailable.

### Native desktop capture cadence

On an unlocked Windows console, start `RelaxDesk.Viewer.exe --office-motion-target` and leave it visible. From a separate process on the same console, run `RelaxDesk.Smoke.exe --desktop-capture-cadence` using the matching native DLL. Press Esc in the target window after sampling. The probe warms up on five advancing desktop timestamps and measures the next 90. It reports the intervals between source timestamps, the intervals between completed capture calls, the duration of successful capture calls, and counts of timeouts and repeated timestamps. The JSON also identifies the active capture backend and HDR conversion. Use this run to isolate capture cadence before comparing it with encoded or submitted frames.

Append `--fps 30` or `--fps 60` to both the motion target and the cadence probe to exercise the capture hint for that frame rate. On systems that report the Windows Graphics Capture property, `capture.wgc_min_update_interval_100ns` records the actual session minimum in 100 ns units. The production loopback reports the same value on its `bitmap_motion_host capture_color` line. Use the measured source intervals to calculate capture cadence.

### Production Host motion on one Windows machine

```powershell
RelaxDesk.Viewer.exe --physical-host-bitmap-motion-tls <Host.exe> h264
RelaxDesk.Viewer.exe --physical-host-bitmap-motion-tls <Host.exe> h264-hardware
RelaxDesk.Viewer.exe --physical-host-bitmap-motion-tls <Host.exe> h264-software
RelaxDesk.Viewer.exe --physical-host-bitmap-motion-tls <Host.exe> h264-444
```

Run from the unlocked console with local approval selected in the Host's admission policy. Use matching binaries and working FFmpeg for 4:4:4. The probe starts a loopback-only Host with an ephemeral certificate and a random password. The Viewer pins that certificate, proves possession of an ephemeral device key, and receives a one-time local approval over the test Host's stdio bridge. The Host uses its current video policy and captures the primary display at its physical resolution.

A temporary scrolling window requests numbered paints at up to 30 FPS using the Windows high-resolution frame timer. The Viewer sits behind the source so its updates stay out of the captured image. It verifies each marker in the decoded pixels and the submitted WPF bitmap. After five warmup markers, the probe collects 60 distinct submitted markers. `bitmap_motion_source` reports the paint request rate, repeated submissions and source markers absent from the Viewer sample. A missing marker can result from composition, capture pacing or from dropping a frame before submission.

`bitmap_motion_source` also reports the total paint requests and WPF `OnRender` calls. These counts include activity after the last matched marker and show whether the test window kept requesting and rendering new markers when submissions stopped.

The standalone target records `office_motion_display` when it closes. The same-machine probe includes it in its summary. `initial` and `latest` are the first and last session display states reported by Windows. `off_events` counts entry into the off state, including an initial off notification. Preserve this line with a failed run when the target keeps rendering and its marker is missing from the capture. [Windows session display notifications](https://learn.microsoft.com/windows/win32/power/power-setting-guids)

`paint_request_to_submit` measures from requesting the numbered paint to submitting its decoded bitmap on the same machine. `host_capture` and `host_encode` are the timings in the submitted frame headers. `bitmap_motion_host` includes the Host process CPU percentage normalized by logical processor count and covers the Host media session including warmup. This source also uses the default WPF composition mode. Physical display timing and performance across two machines have separate acceptance runs. [Recorded motion measurements](../guides/RGB-LOSSLESS-SETTINGS.md#生产-host-动态桌面)

The same-machine probe uses the source timestamp in capture metadata to report `paint_request_to_source` and `source_to_receive` when the timestamp falls between the paint request and receipt of the complete frame, and the source-to-receive interval can contain the measured Host encode time. `bitmap_probe_source_timing` counts included and excluded samples for these two stages. `source_to_receive` includes capture delivery, encoding, backlog and transport. `receive_to_submit` measures the remaining interval through WPF submission. The Host's `queue_wait` reports time from application enqueue to dequeue. Each stage reports its own sample count and distribution. [Windows Graphics Capture frame timestamp](https://learn.microsoft.com/uwp/api/windows.graphics.capture.direct3d11captureframe.systemrelativetime)

Append `--fps 30` or `--fps 60` to set both the source paint target and the requested session limit. Capture, encode and submission rates remain independently measured. Use the reported negotiated and encoder limits when interpreting a run.

Use `--steady-state` before the optional `--fps` argument for the same 30-second measurement window on one Windows machine. When testing a downstream cap, place `--downstream-mbps <rate>` before `--steady-state`.

Run `RelaxDesk.Viewer.exe --bitmap-probe-contracts <Host.exe> h264-444 --steady-state` to verify the longer sampling window with the loopback Host's synthetic source. Omit `--steady-state` for the short 60-frame check. The synthetic source exercises authentication, decode and submission without using the physical capture backend.

Append `--downstream-mbps 100` to pace only the Host-to-Viewer TCP video bytes. The loopback forwarder applies the decimal Mbit/s budget from the start of the encrypted media connection. The normal password, certificate pin and approval flow runs on the direct control connection. `bitmap_motion_link` reports the cap and total forwarded TLS bytes, including setup and warmup. Use the same Viewer and FFmpeg for both Host builds and alternate their run order. This experiment models a video bandwidth ceiling and TCP backpressure. Physical NICs, added path delay, packet loss and shared audio or file contention have separate tests.

To include these measurements in Windows role ZIP verification, pass `-VerifyPhysicalMotion` to `scripts/verify-role-packages.ps1` from the unlocked console. The verifier runs the extracted Host and Viewer, clears the FFmpeg path override, and requires 60 distinct measured frames at the same physical size for 4:2:0, 4:4:4, and lossless RGB. The RGB probe skips a delta frame and checks that one refresh request restores the session. The outputs are saved as `packaged-physical-motion-h264.stdout.txt`, `packaged-physical-motion-h264-444.stdout.txt`, and `packaged-physical-motion-rgb-refresh.stdout.txt`. In `result.json`, `local_physical_motion` records the same-machine TCP/TLS result. `-VerifyMstscVideo` independently runs the synthetic media settings and renderer checks.

With `-VerifyMstscVideo`, the extracted binaries also run the 1440p 4:4:4 bitmap contract. `packaged-h264-444-1440p-16.stdout.txt` and `packaged-h264-444-1440p-8.stdout.txt` record the two simulated .NET processor budgets inherited by Viewer and Host. The verifier checks that six-thread negotiation succeeds at 16 processors, remains disabled at 8, and both runs submit 60 frames using the bundled FFmpeg.

Pass `-VerifyPhysicalEncoderPaths` to check both `h264-software` and `h264-hardware` from the extracted roles. Use a Host with hardware H.264 available and sharing policy that permits it. The verifier checks the hardware-encoded frame counts and the negative case where Host policy requires software encoding. The run saves `packaged-physical-motion-h264-software.stdout.txt`, `packaged-physical-motion-h264-hardware.stdout.txt`, and `packaged-bitmap-hardware-policy.stderr.txt`. The switch can also be combined with `-VerifyPhysicalMotion`.

## Remote GPU collection

Start password sharing in the Host window. On the Viewer computer, save the Host credentials and verify the fingerprint in a normal connection, then disconnect. Keep the desktop active during the Auto recovery sample so that both transports receive frames. Approve the connection in the Host window if prompted.

```powershell
./scripts/benchmark-renderers.ps1 -ArtifactsDirectory build/my-artifacts -OutputDirectory benchmarks/my-remote-gpu -Modes desktop-gpu-udp,desktop-gpu-auto-recovery -CaptureHostAddress <IP> -CaptureHostPort 48200 -CaptureHostUser <user>
python scripts/summarize-renderers.py benchmarks/my-remote-gpu --modes desktop-gpu-udp desktop-gpu-auto-recovery
```

Both modes use timed samples and collect GPU presentation and resources from the local Viewer. The summary leaves Host encode and resource measurements unavailable. Collect Host-side resources on the Host computer when needed. The run manifest identifies the binaries and environment on the Viewer computer. Use the physical acceptance checklist to record the actual network and hardware.

For a same-size bitrate change over TCP, keep the Host desktop still and run the Viewer probe with the saved Host credentials and verified fingerprint.

```powershell
RelaxDesk.Viewer.exe --remote-gpu-probe <IP> <port> <user> tcp-settings
```

The probe waits 1.5 seconds after the initial GPU presentation, then requests a new H.264 bitrate. `video_settings_probe` reports the time from queuing the request to the first successful GPU submission of the acknowledged generation. Use samples with `idle_window_frames=0` when comparing idle capture. Repeat on each Host build with the same Viewer, display and encoder. Pair the Viewer timings with the Host's `video_settings` generation and its `adaptive_bitrate` record. On rebuilds, `mft_init_ms` measures construction of the replacement encoder and `previous_dispose_ms` measures disposal of the previous encoder. The Viewer result measures software presentation latency through the GPU submission.
