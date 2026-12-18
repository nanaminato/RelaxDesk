# Benchmark Plan

## 2026-12-13 文件传输窗口与原生 QUIC

在 Windows 本机运行 Release 版 RelaxDesk.Smoke，参数为 `--file-window-benchmark 0`、`--file-window-benchmark 20` 和 `--file-window-benchmark 100`。每轮在 TCP 回环上使用同一份 8,388,685 字节固定种子数据，先上传再下载并逐字节比较。代理只在服务器到客户端的方向增加延迟，允许多段数据同时等待，不限制带宽。数值为单轮文件有效载荷速度，单位 MiB/s。

| 注入延迟 | 原上传 | 新上传 | 原下载 | 新下载 |
| --- | ---: | ---: | ---: | ---: |
| 0 ms | 64.57 | 114.27 | 97.56 | 243.26 |
| 20 ms | 1.94 | 18.73 | 1.97 | 22.22 |
| 100 ms | 0.56 | 5.91 | 0.56 | 6.47 |

另运行 `RelaxDesk.Smoke.exe <Host.exe> --quic-stream-audio-recovery-smoke`。两端使用同版原生 DLL、Opus 和本机合成 Host，文件限速 20 MiB/s。应用层窗口及二进制帧启用后、原生优化前的上传和下载分别为 0.84 和 0.89 MiB/s；原生文件流并发及计时修正后，两次上传分别为 18.77 和 16.54 MiB/s，下载分别为 18.50 和 18.19 MiB/s。该测试验证加密文件流、内容一致性、剪贴板流绑定和 Opus 重接，不代表跨机局域网吞吐量。


## 2026-12-12 Windows 自动模式视频回退

同机合成桌面，认证后经本机 QUIC 转发器接收一帧，再丢弃后续全部 UDP 数据报，TCP 备用连接可用。计时从开启丢包到 Viewer 读出第一张完整、独立且序号前进的 TCP 帧。每组 3 次，单位 ms。命令见[弱网恢复](design/WEAK-NETWORK-RECOVERY.md)。

| 编码 | 启用 UDP 后，优化发送等待前 | 取消旧写入并限制分片排队后 | 中位数变化 |
| --- | --- | --- | --- |
| RGB 独立分块 | 2218 / 2212 / 2212 | 963 / 948 / 959 | 2212 → 959 |
| H.264 4:4:4 | 4518 / 4533 / 4534 | 3006 / 3021 / 3012 | 4533 → 3012 |

4:4:4 仍接近接收端 3 秒静默期限。这些数字只衡量回环中备用通道接管数据的时间。样本不包含渲染、输入响应、两条通道同时断流或 MSTSC 对照。

[2026-12-12 短测：视频写入分配、GPU 缩放和采集等待](design/SHORT-OPTIMIZATIONS.md#短时验证)


## The “80% of MSTSC” goal

“80% performance” is not a standardized metric. It is a provisional product goal, **not a result**. Establish a reproducible multidimensional comparison for office/productivity tasks: input responsiveness, frame pacing, text clarity, bandwidth and host/client resources. Do not average incompatible values into one misleading number.

MSTSC requires an RDP-enabled comparison host (e.g. Windows Pro/Server); Home is the target for RelaxDesk and cannot act as a supported native RDP host.

## Matched conditions

- Same viewer and host CPU/GPU classes where possible; record exact OS editions/builds, resolution, scaling, monitor refresh rate, GPU model, driver, codec, color space and power mode.
- Same LAN topology, RTT, loss and bandwidth conditions. Repeat with representative higher RTT and loss.
- Same tasks and measurement instruments. Repeat samples; report median/P50, P95, distributions and confidence limits when available.
- Compare MSTSC, RelaxDesk, and (when available) a high-performance pixel-streaming tool such as Sunshine/Moonlight.

## Adaptive ICE phase timing

Build the Windows test target with `-p:RelaxDeskIceTests=true` and use a matching x64 Host build. The Host and test output directories must both be able to load the packaged `RelaxDesk.Native.dll`. Supply the pinned build of `juice.dll` to the runner.

```powershell
scripts/measure-adaptive-ice.ps1 -TestsDll $testsDll -HostDll $hostDll -IceLibrary $juiceDll -OutputDirectory build/adaptive-ice-timing -Samples 30
```

The runner executes the synthetic loopback scenarios serially. It saves each run's logs, raw measurements and nearest-rank p50/p95 in `result.json`. A run measures approval submission to the first frame received by SessionClient, first frame to the first keyframe on the upgraded path, and the deliberate UDP cut to the first TCP fallback frame. The rejected-nomination scenario records the first-frame time and verifies continued TCP media. Use physical Windows Home and Android fixtures to measure presentation latency, input responsiveness and network-specific success rates.

For successful upgrades, the result also includes the Viewer fallback trigger, the authenticated Host reason when available, and received Relay video bytes at upgrade and during the next 250 ms. The counter covers inner TLS bytes carried as WebSocket payload on the video channel. It excludes WebSocket/TCP/IP overhead and all other channels.

The 2026-12-04 run used the `115d814` Windows x64 Host package and the `ea05d4c` test client on Windows Server 2022 build 20348. All 30 runs completed each of the three scenarios. Each cell shows p50 / p95 in milliseconds.

| Scenario | Approval to first frame | First frame to QUIC keyframe | UDP cut to TCP frame |
| --- | ---: | ---: | ---: |
| Background upgrade | 537.52 / 556.19 | 486.96 / 533.69 | 1,112.85 / 1,136.72 |
| TCP reconnect | 517.94 / 543.70 | 312.26 / 501.75 | 1,112.52 / 1,147.15 |
| Rejected nomination | 516.60 / 531.25 | — | — |

The 90 measurements are in `build/adaptive-ice-current-benchmark/result.json`. New reports also include the OS version and SHA-256 hashes for the test runner, Host entry point and ICE library. The loopback measurements do not establish NAT traversal rates or physical display latency.

In those samples, received Relay video bytes at upgrade were 163,126 / 193,348 (p50 / p95) for background upgrade and 71,337 / 193,348 for TCP reconnect. All 60 successful upgrades recorded zero Relay video bytes in the following 250 ms. After the forced UDP cut, all 60 recorded Viewer reason `udp-host-fallback` and authenticated Host reason `udp-host-send-interrupted`. New reports expose these distributions and reason counts in `RelaySummary`.

The Windows test runner also accepts `--relay-background-ice-delay <Host.dll>`. This applies a 180 ms propagation delay in each direction after the QUIC upgrade, verifies sustained video over that path, then cuts UDP and verifies same-session TCP fallback. The proxy counts delayed datagrams separately in each direction and rejects a run if its own queues drop packets. The delay setting is a fixture parameter, independent of the native QUIC RTT estimate.

`--relay-background-ice-delay-loss <Host.exe>` additionally drops every 50th downstream UDP datagram after the first QUIC frame. The fixture verifies a nonempty Relay keyframe over TCP/TLS in the original session whether loss triggers fallback or the fixture cuts UDP after the observation window. It reports UDP frame throughput and counts injected loss separately from queue overflow. The delay-only probe requires at least ten UDP frames in its observation window. With the `0cfb3dc` Host on Windows Server 2022, the loss triggered fallback with `udp-datagrams-silent` after three observed UDP frames and ten injected drops. The separate delay-only run delivered 84 UDP frames before the forced cut and restored Relay video in 762.81 ms. Both are loopback observations. Logs are in `build/adaptive-delay-loss/`.

The loss fixture emits `ADAPTIVE_LOSS_SAMPLE` with the fallback trigger and time from enabling impairment to the first Relay frame. If the fixture has to cut UDP, it also reports cut-to-frame time separately. In three runs with `0cfb3dc`, the loss triggered fallback between 5.20 and 5.61 seconds after impairment began, with four UDP frames and 10–11 injected drops per run. Queue overflow was zero. The `udp-datagrams-silent` reason refers to the lack of a complete frame or heartbeat within the media deadline. Arrival of partial frame fragments alone can still produce this reason. Logs and samples are in `build/adaptive-loss-timing/`.

The `--relay-background-ice-network-change <Host.dll>` fixture reads TCP video while waiting for the next ICE offer, as a live viewer would. On 2026-12-04, the `528b11b` x64 Host package delivered 399 TCP frames during the simulated retry interval, the first QUIC keyframe arrived 15.37 s after the first TCP frame, and TCP recovered 1.08 s after the UDP cut. The client received zero Relay video bytes in the 250 ms observation after upgrade in this run. An earlier fixture left TCP unread during the retry interval, allowing queued payload to enter its post-upgrade count. The counter measures delivery to the application and cannot identify when a queued payload was sent. The revised run is recorded at `build/adaptive-ice-rollback-windows/network-change-continuity.txt`.

The packaged `528b11b` x64 Host also passed both `--relay-background-ice-idle <Host.exe> initial|reconnect` fixtures on 2026-12-04. In each run the Relay video standby forwarded zero downstream bytes during at least 35 seconds of active UDP video under a 30-second Relay idle limit. Cutting UDP restored TCP/TLS video in the same approved session in 1,080.08 ms after initial connection and 1,083.14 ms after TCP reconnect. The original control stream answered a heartbeat after fallback in both runs. Raw logs are `build/adaptive-ice-rollback-windows/standby-idle-initial.txt` and `build/adaptive-ice-rollback-windows/standby-idle-reconnect.txt`.

On 2026-12-04 the packaged x64 Host from `528b11b` passed one run of each delayed loopback fixture. After applying the delay, the nominated ICE path delivered 85 frames in the four-second observation, with 2,309 downstream and 532 upstream datagrams delayed and zero proxy queue drops. Cutting UDP returned video to the same approved Relay session in 743.14 ms. The independent delayed-control fixture returned a matching Relay pong 553.47 ms after cutting direct control, preserving video and files. Raw logs are in `build/adaptive-ice-rollback-windows/delayed.txt` and `build/adaptive-ice-rollback-windows/delayed-control.txt`. These are single-run observations using separate delay models.

## Adaptive control timing

```powershell
dotnet build src/RelaxDesk.Tests -c Release
$testsDll = 'src/RelaxDesk.Tests/bin/Release/net11.0/RelaxDesk.Tests.dll'
scripts/measure-adaptive-control.ps1 -TestsDll $testsDll -HostApplication $hostExe -OutputDirectory build/adaptive-control-timing -Samples 30
```

The runner starts a fresh synthetic Host and authenticated HTTPS/WSS Relay fixture for each run. A sample pairs two sessions from the same build. Both use direct TCP video and start with Relay control. The baseline keeps control on Relay, and the other session requests direct control migration. The runner reverses the order for each successive pair. It records approval submission to first frame received by SessionClient for both sessions, and records first frame to observed direct control and direct cut to the matching Relay pong for the migration session. Observation includes the initial control round trip and test polling. The report contains per-run logs, raw measurements, paired first-frame differences, and nearest-rank p50/p95. A run must pass the session and attachment assertions before entering the summary. Physical presentation and NAT success rates require separate tests.

The packaged x64 Host from `10c522c` completed 10 paired loopback runs with a freshly built test client. Approval to the first received frame measured 414.33/442.30 ms (P50/P95) with Relay control and 411.65/452.26 ms when migrating control. First frame to observed direct control measured 26.06/32.80 ms. Cutting direct control to the matching Relay pong measured 12.84/13.44 ms. The samples are in `build/mstsc-packaged-control-timing-current`. The first-frame distributions overlap in this sample.

The 2026-12-04 run with the packaged x64 Host from revision `999a966` completed 30 of 30 loopback runs. Approval to first frame measured 503.31/516.50 ms (p50/p95), first frame to observed direct control 19.77/20.78 ms, and direct cut to Relay pong 13.81/14.69 ms.

The 2026-12-04 paired run used the packaged x64 Host from revision `528b11b` on Windows build 20348 and completed all 30 pairs. Times are in milliseconds.

| Measurement | p50 | p95 |
| --- | ---: | ---: |
| Approval to first frame, Relay control | 499.90 | 515.04 |
| Approval to first frame, direct control migration | 501.99 | 519.84 |
| Paired first-frame difference, migration minus Relay | 3.70 | 30.94 |
| First frame to observed direct control | 19.88 | 20.72 |
| Direct cut to matched Relay pong | 13.63 | 14.70 |

The local report at `build/adaptive-diagnostics-control-benchmark/result.json` contains the 60 individual samples and binary hashes. The session client measured receipt, and physical presentation, NAT traversal, and cross-network reliability still require the device matrix.

The packaged `5522068` Host completed a fresh 30-pair run on Windows Server 2022. Approval to first-frame receipt was 503.68/518.32 ms with Relay control and 503.97/521.37 ms with migration enabled (p50/p95). The paired migration-minus-baseline difference was −2.97/+27.52 ms. First frame to direct control took 19.78/20.95 ms, and the cut to a matching Relay pong took 13.67/14.85 ms. The report with all 60 synthetic loopback samples is `build/adaptive-current-control-benchmark/result.json`.

A separate set of 30 alternating pairs on the same packaged Host measured first frame at 503.70/512.02 ms (p50/p95) with Relay control and 508.06/517.75 ms with migration enabled. The within-pair migration-minus-baseline differences were +3.18 ms p50 and +21.99 ms p95. These are descriptive loopback results, with no established non-inferiority margin.

Thirty `--relay-direct-control-migration <Host.exe> <Viewer.exe>` runs used both ZIP-extracted x64 applications from `d0f6787` on 2026-12-04. The WPF CPU renderer reported its first frame at 522/536 ms from attempt start and at 65/69 ms from completed negotiation (p50/p95). The toolbar showed Relay control again 108.3/124.8 ms after the direct control cut. All 30 runs presented video and retained the original session and file attachment through fallback. Raw logs and summaries are in `build/adaptive-wpf-present-benchmark/`. The fixture measures software presentation and toolbar observation on one machine. Physical scanout and cross-device latency require independent measurements.

The paired WPF baseline `--relay-wpf-control-baseline <Host.exe> <Viewer.exe>` keeps direct TCP video and disables direct control migration on the fixture Host. On 2026-12-04, 30 alternating pairs using the `d0f6787` Host package and the same local Viewer build completed both scenarios. Attempt start to first presentation was 519/533 ms with Relay control and 519/541 ms with migration enabled (p50/p95). Within-pair differences were 0/27 ms from attempt start and −1/6 ms from completed negotiation. The comparison is descriptive and uses synthetic loopback. Raw logs and paired results are in `build/adaptive-wpf-paired/`.

`dotnet <RelaxDesk.Tests.dll> --relay-direct-control-delayed-relay <Host.exe>` adds 180 ms to each control WebSocket message write in both directions immediately before cutting direct control. The fixture verifies injected delay on both sides, acknowledgment on the original Relay stream, and continuous video with the same file attachment. The measurement includes handoff signaling and the subsequent heartbeat. It models serialized control writes on loopback, with media and other attachment paths outside the delay injection.

The packaged `5522068` Host passed both delay fixtures on Windows Server 2022. Delayed Relay control recovered a matching pong 553.65 ms after the direct cut, with video and the file attachment intact. In the separate UDP delay fixture, 84 frames arrived during the 180 ms delay in each direction. Cutting UDP restored Relay video in 758.08 ms in the same approved session. These are individual loopback samples with different delay injection points. Logs are in `build/adaptive-5522068-latency/`.

To measure steady-state control carriage, run `dotnet <RelaxDesk.Tests.dll> --relay-direct-control-traffic <Host.exe> baseline` and repeat with `migration`. Each run checks that direct TCP video advances and the expected control route stays active while 12 control heartbeats receive matching replies over roughly 12 seconds. The counters cover inner TLS bytes carried on the Viewer-side Relay control WebSocket, including standby keepalive traffic. They exclude the initial route setup, WebSocket framing, outer TLS, TCP/IP, and other channels.

One loopback pair on revision `999a966` measured 5,598 bytes in each direction for Relay control, compared with zero incoming and 482 outgoing bytes during direct control with Relay standby. This pair measures the fixed heartbeat workload only.

Three alternating pairs using the `0cfb3dc` x64 Host reproduced those byte counts in every approximately 12-second loopback sample. All six sessions confirmed release of tracked native resources on disconnect. The sampled Host peak was 771–773 handles with Relay control and 772–779 with direct control. Process-wide handles remained above the initial idle snapshot after disconnect. See `build/adaptive-0cfb3dc-control-traffic/result.json` for both snapshots and the per-session CPU and memory measurements.

The same command samples the Host process once per heartbeat and reports sampled maxima for working set, private bytes, and handles. CPU milliseconds are the Host process CPU-time delta across the window. The report also includes the idle listener snapshot, the snapshot when the listener returns after disconnect, and confirmation that the native session resources were released. Process-wide caches and runtime initialization can persist after disconnect. Sequential sessions in the same long-running process require separate evidence for a leak assessment.

Run `dotnet <RelaxDesk.Tests.dll> --relay-direct-control-sequential <Host.exe>` for 10 separately approved sessions on one Host process. Each session checks direct video, migrates Relay control to direct TCP, cuts direct control, verifies the original Relay pong and preserved video/file attachments, then disconnects. Use `baseline` to keep control on Relay, or append `baseline 30` and `migration 30` for longer comparisons. The fixture checks native session resource release at each disconnect and records the Host's memory, handles, threads, and TCP states for the fixture listener endpoint. It repeats the snapshot three seconds after stopping the Relay bridge for up to 10 sessions, or after 20 seconds for a longer run. Connected TCP sockets remaining at that point fail the test. Total handle counts also include process-wide resources outside the listener endpoint.

The packaged `0cfb3dc` Host completed 10 baseline and 10 migration sessions with hardware H.264, with one Host process per group. Each session released the tracked native resources. Neither listener had connected TCP sockets in the three-second idle snapshot. Both began at 347 handles and ended at 728 with Relay control and 710 with migration. These process snapshots do not measure indefinite retention. Raw results are in `build/adaptive-0cfb3dc-sequential/`.

For a codec comparison, add `deflate` to request only Deflate or `software` to force the synthetic Host's software H.264 backend. The first-frame codec and the Host's encoder mode are recorded separately. On the 2026-12-04 loopback runs, the default H.264 baseline and migration groups had 1,002 and 998 handles after 30 sessions and the idle window. The Deflate baseline had 583 and the software H.264 baseline had 603. No connected TCP entries remained on the fixture listener in any of those final snapshots. These runs narrow the larger increase to the default encoder configuration on the test machine. Individual retained handles still need attribution.

After explicitly shutting down the hardware encoder activation object, the same 30-session groups still ended with 992 and 1,018 handles after the idle window. Hardware and software codec smoke tests and native session cleanup checks passed. This lifecycle correction did not resolve the measured process-wide handle increase.

Use `RelaxDesk.Host.exe --codec-lifetime create` to create and destroy 30 hardware H.264 encoders without submitting frames, or use `submit` to submit four generated BGRA frames per encoder. The probe checks that tracked native objects are released after every iteration and records process handles after 20 seconds of idle time. Add `same-thread` to run all iterations on one dedicated thread. The same growth reproduced without a network connection, a decoder, or frame submission. An independent D3D11-device-only experiment retained fewer handles and did not account for the full increase.

Sending the stream-end messages and explicitly detaching the D3D manager before shutting down the encoder preserved hardware and software codec correctness. The create-only, same-thread test still ended with 751 handles after the idle window, versus 765 in the previous run. The 30-session Relay migration regression passed and ended at 952 handles. These individual measurements do not establish a change in the long-run retention rate.

For the `b057a6b` x64 Host package, 30 Deflate baseline sessions and 30 Deflate migration sessions each passed their per-session native cleanup checks on 2026-12-04. After the 20-second idle window, neither group had connected TCP sockets on the fixture listener. The baseline process went from 335 to 589 handles and the migration process from 329 to 577. These single-run process snapshots leave the retained handles unattributed. Raw results are in `build/adaptive-current-resource-comparison/`.

Two more 30-session migration groups used the same package with hardware and software H.264. Every session released tracked native resources, and neither listener retained connected TCP sockets after 20 seconds. The hardware group continued growing through the last ten sessions, from 981 handles at session 20 to 1,084 at session 30 and 1,041 after idle. The software group went from 661 to 643 and ended at 599. Deflate migration went from 616 to 617 and ended at 577. The comparison reproduces the greater handle retention with hardware encoding on this machine. It leaves the handle types and their lifetime unresolved. See `build/adaptive-current-resource-comparison/codec-comparison.json`.

An isolated `b057a6b` Host run of `--codec-lifetime create same-thread` passed all 30 hardware encoder lifecycles without opening a network session or submitting frames. Windows Process Snapshotting sampled handle types at 175 ms and 31.06 s from launch. The largest increases were `WaitCompletionPacket` (+119), `Event` (+107), `IRTimer` (+47), `TpWorkerFactory` (+24) and `IoCompletion` (+23). The earliest snapshot was taken after process launch and includes some initialization. The snapshots classify handles without identifying their creating component or determining whether the objects are retained indefinitely. See `build/adaptive-handle-types/type-comparison.json`. [Windows Process Snapshotting API](https://learn.microsoft.com/en-us/windows/win32/api/_proc_snap/)

The Host now retains one successful Media Foundation initialization for the listener lifetime and releases it at shutdown. An isolated comparison of `--codec-lifetime create same-thread` and `--codec-lifetime create same-thread-keep-runtime` completed all 30 cycles in each mode, ending at 774 and 407 handles after idle. A separate 30-session hardware H.264 migration run against the updated Host passed all cleanup checks and ended at 677 handles, compared with 1,041 in the earlier `b057a6b` package run. The new run retained no connected TCP sockets on the test listener. These measurements use the same native DLL and loopback fixture. The updated Host was a local build and the previous Host came from the ZIP. Results are in `build/adaptive-mf-lifetime/`. [Media Foundation startup and shutdown](https://learn.microsoft.com/en-us/windows/win32/medfound/initializing-media-foundation)

## Device-manager verification

Run these checks after building Host and Viewer for Windows.

```powershell
$viewer = Resolve-Path src/RelaxDesk.Viewer/bin/Release/net11.0-windows/RelaxDesk.Viewer.exe
$hostExe = Resolve-Path src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.exe
& $viewer --device-manager-contracts $hostExe build/device-manager-verification
& $viewer --device-session-contracts $hostExe build/device-manager-verification
```

Run this in a signed-in Windows desktop with access to Credential Manager and the current-user TLS key store. The fixture reports a scan duration for one responding loopback Host and one unreachable loopback port. It also renders the empty state, card view and compact list to PNG. The second contract opens two approved loopback sessions with synthetic desktop frames, isolated clipboard/audio providers, and local thumbnail cleanup. Measure a separate LAN run with multiple responding and timing-out Hosts to evaluate scan responsiveness under load.

On Windows build 20348 with Intel Graphics, the device-manager fixture measured 2,014.9 ms for the two-endpoint loopback scan. The separate synthetic WPF loopback runs rendered 60 frames in each mode. The bitmap run reported 0.59 ms P95 render submission. The D3D11 run reported 0.43 ms P95 draw submission, 0.35 ms P95 Present call, and zero full-frame readback bytes. These stage measurements do not represent physical input-to-photon latency.

On physical Windows Home devices, verify direct TLS/approval, correct per-device settings on reconnect, cancel during approval, Relay lease changes, two different active Hosts, the clipboard ownership rule, and clean disconnect. Exercise DXGI/WGC, CPU/GPU rendering, input, clipboard, file and sound with real hardware. Test scale and keyboard navigation at the supported Windows DPI settings.

## Workloads

1. Idle static desktop.
2. High-contrast text and IDE editing, including East Asian IME.
3. 60-second continuous browser/document scroll.
4. Window drag/resize, minimizing/maximizing and application switching.
5. Video content or continuously changing graphics.
6. Multi-monitor pointer movement, DPI differences and coordinate boundaries (later).
7. Connection loss/reconnect and desktop switch/UAC tests (later).

## Metrics

| Measure | How to report |
| --- | --- |
| Input-to-photon latency | Prefer external instrument/high-speed camera; P50/P95; specify trigger/display measurement |
| Capture latency | P50/P95 with frame timestamps |
| Encode, queue, decode, render | Per-stage P50/P95; record clock-domain caveats |
| Effective frames / dropped / stale frames | FPS and frame pacing, not only peak FPS |
| Bandwidth | Average/peak Mbps for each workload |
| CPU/GPU usage | Host/viewer; include dedicated video encode/decode engines if observable |
| Text fidelity | Screenshots/visual comparison, pixel artifacts and legibility |
| Idle load | CPU/GPU, network activity, repeated identical frames |

Frame capture P95 <=5ms, encode/decode P95 <=8ms, and LAN input-to-photon P95 <=50ms can be tracked as **stretch targets only** until measured. Hardware, monitor, codec and capture semantics may make them unrealistic on some systems.

## Current results and reproduction

See the [current benchmark index](../benchmarks/README.md) for retained measurements and limitations. The latest retained [Android LAN comparison](../benchmarks/2026-11-28-s9380-60fps-drops.md) measures one phone and one Host; it does not establish stable 60 FPS or an MSTSC performance ratio.

Use [collector commands and evidence rules](benchmarks/BENCHMARK-COLLECTION.md), the [weak-network test guide](benchmarks/WEAK-NETWORK-TESTING.md) and [physical acceptance checklist](acceptance/PHYSICAL-ACCEPTANCE.md) to reproduce and extend measurements. Record failures and limitations alongside successful samples. Synthetic tests and API submission timings do not replace physical input-to-photon measurements.

Old development logs, package hashes and intermediate acceptance reports have been removed from the current documentation tree. Their original versions remain in Git history.

### Windows Viewer connection information

The dialog shows averages from the most recent 10 seconds of available samples. Video measures local frame receipt to render submission. Control measures the full control-channel round trip, including queueing. Audio estimates how long new samples wait behind the existing WASAPI output buffer, using its padding at the time of a successful write. These timings do not measure physical display or speaker output and do not share a clock with the Host. Full diagnostic counters and percentiles remain available in the copyable reports.

### Windows Viewer minimize bandwidth

Run the WPF fixture from a signed-in Windows desktop using the current Viewer and Host builds with their native dependencies:

```powershell
& $viewer --video-settings-contracts $hostDll minimize-bandwidth
& $viewer --video-settings-contracts $hostDll minimize-bandwidth-udp
& $viewer --video-settings-contracts $hostDll static
```

The two bandwidth fixtures render a changing synthetic desktop and play synthetic Host system audio into a test sink. Each runs ten minimize/restore cycles. The foreground and minimized counts sum ten nominal 400 ms windows per state. Minimized sampling starts 150 ms after the Host's pause acknowledgement. The first pause also includes an extra four seconds with per-second checks for continuing audio, zero video frame bytes and the original carrier. Restore timing runs from the request to restore the WPF window to submission of a newer keyframe or independent frame. RDM2 byte counts include media headers and payloads. Control, QUIC keepalives, audio and network framing are outside that count.

On 2026-12-08 both Windows loopback runs used DeflateBgra fallback and the software WPF renderer. The static fixture also passed, including a fresh frame after restoring an unchanged desktop.

| Carrier | Foreground video bytes | Minimized video bytes | Restore p50 | Restore p95 |
|---|---:|---:|---:|---:|
| TCP/TLS | 8,206,150 | 0 | 24.30 ms | 30.74 ms |
| QUIC Datagram | 8,279,356 | 0 | 28.83 ms | 32.02 ms |

For physical LAN acceptance, use two Windows machines running the same build. Connect directly to the Host's LAN address and repeat separately with TCP/TLS and confirmed QUIC video. Turn on detailed Viewer diagnostics and play the same changing desktop and continuous system-audio source on the Host. Minimize for 30 seconds and repeat ten times per carrier. In the Viewer log, group by correlation ID and compare the cumulative `video_rx_bytes` at the pause acknowledgement and the restore request. This interval can contain frames already in flight at acknowledgement. Record packet-capture byte totals by direction for the peer endpoints to include keepalives, audio, and network overhead. Use `video_resume submit_ms` for restore p50/p95. Check playback and any explicitly enabled, authorized microphone throughout, and repeat the restore check with a static desktop and with one visible display window left open. Physical LAN, H.264 performance and virtual microphone endpoint continuity require those target devices.

### Live system audio frame counts

The negotiated system audio path can use QUIC Datagram, a QUIC reliable stream, or a dedicated TCP/TLS attachment. PCM remains on the reliable TCP/TLS path. Use the connection statistics to identify the active carrier and see the [system audio benchmark](../benchmarks/2026-12-06-system-audio.md) for the current codec and transport fixtures.

Enable diagnostic logging on both roles before opening the test session. Host logging is enabled by default. Play continuous audio on the Host for at least 35 seconds with Viewer audio unmuted. Search `%LOCALAPPDATA%\RelaxDesk\logs\host.log` on the Host and `%LOCALAPPDATA%\RelaxDesk\logs\viewer.log` on the Viewer for `audio_frames`. Use the Windows account running each role when resolving the path.

Join records by `session_id` and `source_window_start_100ns`. Sum repeated records for the same stage and window if the audio stream reattaches. Both roles use the Host's source audio timestamp, so no wall-clock synchronization is needed. Each window covers 10 seconds of source audio, including the portions of any packet crossing the boundary. A stage publishes when it reaches a later window and flushes the last fragment when the stream ends. Compare interior windows bracketed by later records, since the first and last windows can be partial. An absent record from a stalled stage may still be pending. No samples or credentials are logged.

Compare Host `captured` with approximately 480,000 frames in a full window of continuous audio. Compare `captured` minus `silence_suppressed` with `sent`, then compare `sent` with Viewer `received` and `received` with `wasapi_written`. The Viewer also records `late_dropped` when its A/V clock rejects samples. WASAPI writes count frames accepted by the device buffer after sample-level drift correction. A later device flush can discard frames that were already counted as written.

Host `send_queue_dropped` counts frames evicted by the bounded send queue, using the discarded samples' timestamps. Host `audio_write` groups complete packet write attempts by their first source sample and reports attempts, failures, total and maximum elapsed microseconds, and counts at or above 20 and 50 ms. Divide total time by attempts for the mean. Timing covers submission of the header and payload as one stream write or one Datagram. It excludes capture and encoder queueing.

### Media buffer and RGB compression comparison

Run the managed buffer regression and microbenchmark after building Release.

```powershell
dotnet run --project src/RelaxDesk.Smoke -c Release -- --media-buffer-contracts
```

The 1080p Deflate fixture compares the allocating and pooled decode paths after warm-up, using thread allocations and elapsed time per frame. The RGB comparison starts with an already encoded tile candidate and checks selected payload size and decoded pixels against full comparison. It measures the scanline comparison stage.

For the hardware encoder comparison, run `build/native/Release/RelaxDesk.NativeProbe.exe --render-test`. To measure the baseline with the same changing-pixel workload, copy the probe beside the pre-change native DLL and run it from that directory. Compare `encoder_metrics` across runs on the same GPU and driver. The probe submits 70 synthetic 640×360 frames and averages native timings over the final 62. It also checks decoded pixels, window resizing, and resource cleanup.

### Paced H.264 and office motion comparison

For paced 1080p30 and 1080p60 codec timing, run the Host with `--codec-paced-1080p software` or `--codec-paced-1080p hardware`. The Viewer command `--office-motion-quality` compares scrolling text and a dark grayscale ramp using a common software decoder. [Paced H.264 and office motion results](../benchmarks/2026-12-06-h264-paced-office.md)

### Software H.264 GOP comparison

```powershell
./scripts/build-native.ps1 -BuildDirectory build/mstsc-gop-native
python scripts/measure-encoder-gop.py build/mstsc-gop-native/Release/RelaxDesk.Native.dll
```

The fixture submits 180 synthetic 1280×720 BGRA frames to the Windows Media Foundation software encoder at a configured 30 FPS and target of 8 Mbit/s. Three runs per setting alternate their order. A small dark bar moves across a fixed text-like pattern. Timing covers the native BGRA encode call and excludes capture, frame pacing, networking, decoding, and presentation. The encoder receives no external keyframe requests.

| GOP setting | MFT readback | Keyframe indices, zero-based | Output per run | Encode P50 / P95 |
| --- | --- | --- | --- | --- |
| Automatic | 90 frames | 0, 90 | 40,147 bytes | 13.175 / 13.411 ms |
| 2 seconds | 60 frames | 0, 60, 120 | 45,489 bytes | 13.167 / 13.395 ms |

Each timing distribution contains 540 frames. These results establish the setting change for one local software encoder and workload. Hardware MFT behavior, real desktop traffic, and physical latency remain to be measured.

### Software H.264 rate control comparison

```powershell
./scripts/build-native.ps1 -BuildDirectory build/mstsc-rate-control-native
python scripts/measure-encoder-gop.py build/mstsc-rate-control-native/Release/RelaxDesk.Native.dll --rate-control
```

This uses the same synthetic 720p30 workload and alternating order as the GOP comparison, with a 90-frame GOP for both modes. The configured bitrate is 8 Mbit/s. With constrained VBR, this is the peak requested from the encoder. Both modes produced keyframes at indices 0 and 90 in each run.

| Requested and confirmed mode | Output per 180-frame run | Encode P50 / P95 |
| --- | --- | --- |
| CBR | 40,147 bytes | 13.262 / 13.481 ms |
| Peak-constrained VBR | 40,494 bytes | 13.236 / 13.456 ms |

The input has limited motion and both streams use far less than the configured bitrate. These measurements compare encoding cost and confirm the modes used. Physical desktop traffic, visual quality, and peak behavior under congestion require separate tests.

### Software H.264 constant quality comparison

```powershell
./scripts/build-native.ps1 -BuildDirectory build/mstsc-quality-native
python scripts/measure-encoder-gop.py build/mstsc-quality-native/Release/RelaxDesk.Native.dll --constant-quality
```

The fixture uses the same 720p30 synthetic input and alternating order as the preceding comparisons. Both configurations read back a 90-frame GOP and produced keyframes at indices 0 and 90. The fixed-QP run read back quality mode and QP 28.

| Confirmed configuration | Output per 180-frame run | Encode P50 / P95 |
| --- | --- | --- |
| CBR, target 8 Mbit/s | 40,147 bytes | 13.138 / 13.379 ms |
| Constant quality, QP 28 | 35,829 bytes | 13.111 / 13.444 ms |

The comparison measures one local software encoder and a low-motion synthetic input. It does not measure visual quality or the session bitrate budget. The separate Viewer loopback fixture `--video-settings-contracts <Host.dll> video-quality-budget` uses a complex synthetic frame to exercise the budget and confirms a software CBR keyframe after fallback.

### QUIC video fragmentation and single-parity FEC model

```powershell
dotnet run --project src/RelaxDesk.Tests -c Release -- --datagram-loss-model
dotnet run --project src/RelaxDesk.Tests -c Release -- --datagram-slice-loss
```

The production frame writer supplies the fragment counts and application datagram sizes below. The budgets are QUIC DATAGRAM payload sizes in bytes. The Windows native transport gets its send limit from MsQuic and the attachment selects the smaller of that limit and the peer's receive budget.

The completion model assumes independent loss per datagram and no deadline expiry. With `n` data datagrams and loss probability `p`, frame completion is `(1-p)^n`. One hypothetical XOR parity datagram can recover one missing data datagram if parity arrives, increasing completion to `(1-p)^n × (1+np)`. The byte cost assumes one extra datagram the size of the largest data datagram, before QUIC and IP overhead.

| Budget | Frame KiB | Data datagrams | Extra bytes with parity | Completion at 1% loss | Completion with parity at 1% loss |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 900 | 8 | 10 | 10.63% | 90.44% | 99.48% |
| 900 | 64 | 75 | 1.34% | 47.06% | 82.35% |
| 900 | 256 | 298 | 0.34% | 5.00% | 19.91% |
| 1200 | 8 | 8 | 14.25% | 92.27% | 99.66% |
| 1200 | 64 | 56 | 1.80% | 56.96% | 88.86% |
| 1200 | 256 | 223 | 0.45% | 10.63% | 34.34% |

Keep the negotiated payload budget and defer a wire-format change for frame-wide parity. At 1% independent loss, one parity datagram still leaves most 256 KiB frames incomplete. Path MTU, burst losses, shared QUIC packets and latency under the playout deadline require network tests before choosing a smaller budget or evaluating parity across smaller groups.

#### Encrypted UDP loopback with packet impairment

```powershell
dotnet run --project src/RelaxDesk.Smoke -c Release -- --quic-datagram-impairment build/mstsc-quic-congestion-native/Release/RelaxDesk.Native.dll
```

The probe sends 50 frames per case, starting a frame every 100 ms, through a loopback relay that forwards opaque encrypted UDP. Loss drops every 100th downstream UDP packet, including QUIC traffic unrelated to a frame. The shaping case uses the fixture's 512 KiB/s nominal rate, periodic delay and adjacent-packet reordering. Completeness is observed for 300 ms after the send loop. P95 covers submission through reassembly for the frames that completed.

| Frame payload | Relay configuration | Complete frames | UDP packets dropped | Frame P95 |
| ---: | --- | ---: | ---: | ---: |
| 8 KiB | Baseline | 50 / 50 | 0 | 16.70 ms |
| 8 KiB | Periodic packet loss | 47 / 50 | 3 | 16.54 ms |
| 64 KiB | Baseline | 50 / 50 | 0 | 16.53 ms |
| 64 KiB | Periodic packet loss | 6 / 50 | 26 | 171.18 ms |
| 8 KiB | Shaping and reordering | 41 / 50 | 0 | 889.84 ms |

The shaping case reordered 31 packet pairs. The 64 KiB loss result includes QUIC congestion and sender and receiver queue behavior. The independent-loss model assumes independent datagram delivery. This probe measures one startup and run per case on Windows loopback. See the [CUBIC and BBR comparison](#cubic-and-bbr-under-loopback-impairment) for repeated trials.

#### QUIC video send queue under packet loss

```powershell
dotnet run --project src/RelaxDesk.Smoke -c Release -- --quic-datagram-send-queue build/mstsc-quic-congestion-native/Release/RelaxDesk.Native.dll
```

The same relay dropped every 100th downstream UDP packet. The probe sent 50 frames of 64 KiB per case and tested the limits in the order 248, 32, 96, 96, 32, 248. The limit caps pending video datagrams submitted to MsQuic. Eight slots remain reserved for audio.

| Pending video limit | Complete frames per case | P95 across case results |
| ---: | ---: | ---: |
| 248 | 6 / 50 in both cases | 170.94–172.80 ms |
| 96 | 5 / 50 in both cases | 109.55–139.50 ms |
| 32 | 22 / 50 in both cases | 32.32–32.49 ms |

Each case dropped 26–28 UDP packets. Frame P95 covers only completed frames.

The extended probe adds the following clean and shaped cases, with 50 frames per case.

| Relay configuration | Frame payload | Pending video limit | Complete frames | Frame P95 |
| --- | ---: | ---: | ---: | ---: |
| Clean | 64 KiB | 248 | 50 / 50 | 16.15 ms |
| Clean | 64 KiB | 32 | 50 / 50 | 32.21 ms |
| Shaping and reordering | 8 KiB | 32 | 50 / 50 | 390.89 ms |
| Shaping and reordering | 8 KiB | 248 | 40 / 50 | 886.51 ms |

The 64 KiB shaped trial at limit 32 exceeded the 15-second case deadline during submission. Its offered payload rate was 640 KiB/s against a nominal relay rate of 512 KiB/s. The reported shaped cases offer 80 KiB/s. In the extended periodic-loss cases, limits 32 and 248 completed 22 / 50 and 5–6 / 50 respectively. The production limit stays at 248 given the clean-path latency cost.

#### Burst video with concurrent audio over QUIC

```powershell
dotnet run --project src/RelaxDesk.Smoke -c Release -- --quic-datagram-mixed-media build/mstsc-quic-congestion-native/Release/RelaxDesk.Native.dll
```

Each case plays 50 synthetic video submissions at 10 FPS, with a 64 KiB frame every fifth submission and 8 KiB elsewhere. The same QUIC endpoint concurrently submits 250 synthetic 320-byte audio payloads at 20 ms intervals using the Opus datagram framing and receiver playout buffer. The probe checks payload integrity and measures audio through buffer release. It excludes codec, device and rendering time. The relay drops every 100th downstream UDP packet.

| Pending video limit | Complete video | Video P95 | Complete bursts | Burst P95 | Audio released | Audio P95 |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 248 | 42 / 50 | 16.74 ms | 4 / 10 | 109.38 ms | 248 / 250 | 79.28 ms |
| 32 | 43 / 50 | 30.73 ms | 5 / 10 | 31.88 ms | 247 / 250 | 79.08 ms |
| 32 | 41 / 50 | 30.75 ms | 4 / 10 | 31.91 ms | 248 / 250 | 78.96 ms |
| 248 | 43 / 50 | 16.32 ms | 5 / 10 | 15.70 ms | 247 / 250 | 79.00 ms |

Each case dropped 10–11 UDP packets. A second pass reproduced 41–43 complete video frames and 246–248 audio packets released per case, with audio P95 between 78.89 and 79.10 ms. No audio submission exceeded its 60 ms deadline in either pass. Burst P95 is based on four or five complete bursts per case. A physical link and simultaneous capture, decode and audio playback still need measurement.

### Host idle disconnect over pinned TLS

```powershell
dotnet run --project src/RelaxDesk.Smoke -c Release -- src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.dll --session-idle
dotnet run --project src/RelaxDesk.Smoke -c Release -- src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.dll --session-maximum
```

Build Host with the Windows native library first. The loopback fixture uses a two-second idle limit and a synthetic display. Six accepted input callbacks keep the control connection alive beyond that limit. Continuing with heartbeats alone closes the TLS control connection and leaves zero live native resources. The fixture does not inject operating-system input or capture a physical display.

The maximum-duration fixture adds a six-second absolute limit to the same two-second idle limit. It keeps receiving video and sending input until the Host closes the connection. In the local run the Host accepted 16 inputs, then closed the session and reported zero live native resources.

### MsQuic congestion settings baseline

```powershell
./scripts/build-native.ps1 -BuildDirectory build/mstsc-quic-congestion-native
dotnet run --project src/RelaxDesk.Smoke -c Release -- --quic-datagram-probe build/mstsc-quic-congestion-native/Release/RelaxDesk.Native.dll
```

The Windows loopback probe reads connection settings after the pinned QUIC handshake. Both endpoints reported algorithm 0 (CUBIC), an initial congestion window of 10 packets, and send pacing enabled. The same connection transferred an 8,200-byte frame using a negotiated DATAGRAM budget of 1,187 bytes. The algorithm identifier and defaults match [Microsoft's MsQuic settings reference](https://github.com/microsoft/msquic/blob/main/docs/Settings.md).

These readings describe the configuration at connection setup. Compare frame delivery and media latency under a bottleneck and burst loss before tuning. Physical path MTU and frame arrival deadlines remain to be measured. Windows Host detailed logging records the settings when the initial QUIC media attachment succeeds.

The same native probe sets DSCP 34 on the Host connection, reads back 34 from MsQuic, then exchanges encrypted datagrams. The WPF UDP statistics contract also checks that the active Host media connection reports the requested value when run with `RELAXDESK_QUIC_DSCP=34`. This verifies the runtime setting. Packet markings on a physical interface and QoS behavior on network equipment require a separate capture and congestion test. [MsQuic connection parameters](https://github.com/microsoft/msquic/blob/main/docs/Settings.md#connection-parameters)

#### CUBIC and BBR under loopback impairment

On Windows 11 Home build 26300 with MsQuic `2.5.12.161031966`, the same experimental native DLL ran the default CUBIC configuration and a BBR configuration. The experiment defined `QUIC_API_ENABLE_PREVIEW_FEATURES` in a temporary copy of `quic_datagrams.cpp` and set `QUIC_SETTINGS.IsSet.CongestionControlAlgorithm` and `CongestionControlAlgorithm` to select BBR before `ConfigurationOpen`. Both endpoints reported the requested algorithm, a 10-packet initial window and pacing enabled in `--quic-datagram-probe` before each run. [MsQuic 2.5.12 header](https://github.com/microsoft/msquic/blob/v2.5.12/src/inc/msquic.h)

The `--quic-datagram-impairment` cases ran in CUBIC, BBR, BBR, CUBIC, CUBIC, BBR order after the role-package suite exited. Each case offered 50 frames at 100 ms intervals, with up to 248 pending video datagrams. Connection budgets were 1,187 or 1,196 bytes. The table gives the range across three runs for each algorithm. Frame P95 uses the completed frames in each run.

| Payload and downstream condition | CUBIC complete / 50 | BBR complete / 50 | CUBIC P95 (ms) | BBR P95 (ms) |
| --- | ---: | ---: | ---: | ---: |
| 8 KiB clean | 50 | 50 | 16.15–16.26 | 16.10–16.52 |
| 8 KiB, drop every 100th UDP packet | 47 | 47 | 16.23–16.25 | 16.12–16.46 |
| 64 KiB clean | 50 | 50 | 16.37–16.65 | 16.17–277.66 |
| 64 KiB, drop every 100th UDP packet | 6 | 22–23 | 172.56–218.04 | 16.33–62.49 |
| 8 KiB, shaping and reordering | 37–42 | 44 | 891.52–910.63 | 890.15–924.30 |

The relay dropped 26 packets per CUBIC run and 28–29 per BBR run in the 64 KiB loss case. BBR delivered more frames there, with median run P95 falling from 184.59 to 62.44 ms. One BBR clean run at the same payload reached 277.66 ms. Keep CUBIC as the default pending physical-path measurements with sustained desktop video. The local experiment used synthetic payloads, one MsQuic version and the loopback adapter. The configuration patch, per-run settings and raw results are in `build/mstsc-quic-congestion-comparison`.

### Concurrent 4K H.264 encoding

```powershell
dotnet run --project src/RelaxDesk.Viewer -c Release -- --multi-display-encoding-probe software
dotnet run --project src/RelaxDesk.Viewer -c Release -- --multi-display-encoding-probe hardware
```

On the Intel Core Ultra 7 265K test system, one or two independent native H.264 encoders consumed synthetic 3840×2160 BGRA. Each used a 30 FPS time base and an 8 Mbit/s target. After 15 warm-up frames per stream, the encoders started together and each submitted 60 frames as fast as possible. Throughput is per stream. P95 covers BGRA conversion and encoding as observed by the caller.

| Encoder | Concurrent streams | Throughput per stream | P95 per stream |
| --- | ---: | ---: | ---: |
| Software | 1 | 8.73 FPS | 115.32 ms |
| Software | 2 | 8.65–8.69 FPS | 116.14–116.26 ms |
| Hardware | 1 | 91.35 FPS | 11.30 ms |
| Hardware | 2 | 88.04–88.61 FPS | 11.95–12.11 ms |

This probe verifies concurrent encoder capacity on one machine and returned all native resource counters to zero. The system exposed one physical 2560×1440 display. Dual 4K capture, transport, independent decode and presentation still need verification. The measured software path is below 30 FPS even with one 4K stream, which gives a concrete budget for a lower-resolution software fallback.

The Windows smoke executable's `--independent-display-tls` test exercises two independent certificate-pinned TLS streams using the display media binding. It concurrently encodes two synthetic 3840×2160 keyframes, uses sequence 1 in both streams, and checks the decoded center pixel against each bound display's source color. Native resource counts return to zero. This verifies isolated loopback transport and decoding. Live Host attachment, physical capture and window presentation remain separate checks.

The `--independent-display-capture` test opens the physical primary display through its own capture and codec pair and sends one keyframe on a display-bound, certificate-pinned TLS connection over loopback. On the available 2560×1440 display, DXGI capture took 12.324 ms and native hardware H.264 encoding took 8.910 ms. Software decoding after transport returned the expected BGRA size, and native resource counts returned to zero. These are single-frame observations. The probe writes no image to disk and uses only a local TCP listener.

`--independent-display-capture-scaled` uses GDI and software H.264 with a 720p limit. On the same 2560×1440 display, the first capture took 55.737 ms, and BGRA downsampling plus encoding took 26.521 ms. The bound TLS stream delivered a 1280×720 keyframe that decoded to the expected BGRA size. This run covers the software path on a landscape display. Physical rotation and sustained dual-screen performance remain to be measured.

With detailed Host logging enabled, each closed independent stream reports `display_media_metrics` with its display ID, display and video generations, frame count, RDM2 application bytes and P50/P95 stage times. The average FPS and application bitrate include idle time after binding. TLS and IP overhead require a separate measurement. The dual 4K bitrate-budget fixture verifies separate encode and send samples for both displays. Capture samples are emitted only for physical capture.

Detailed Viewer logging adds `display_media_receive` when each independent stream ends, with matching display and generation fields, received RDM2 frame count and bytes, and decode and presentation timings. The bitmap stage measures bitmap creation and WPF submission. The GPU stages measure new-frame presentation and redraw separately. These timings do not measure physical input-to-photon latency. The two-bitmap and mixed GPU/bitmap WPF fixtures verified the corresponding timing records.

Use `first_submit_session_ms` to compare the first submissions from windows opened together within one Viewer session. It uses one monotonic origin for both streams. One synthetic dual 4K run observed a 0.332 ms difference in bitmap mode and 20.462 ms in GPU mode. These are single startup samples. They include attachment, decoder initialization and presentation scheduling, and do not measure steady-state synchronization or physical scanout.

## 通过局域网网关采样真实桌面

在测试机上构建 Release Viewer，使用配套的 RelaxNetLab CLI 启动探针。参数为
`--gateway-probe HOST PORT GATEWAY tcp|udp|auto`。HOST 和 GATEWAY 必须为不同的私有 IPv4 地址。
探针只读取唯一匹配的已保存直连设备，要求已保存凭据且设备指纹和原地址的信任记录相符。
网关只替换连接地址，不自动确认指纹或接管现有会话。测试会展示真实桌面，应在专用会话运行。
UDP 协商时如标准输入被重定向，调用方须在收到 `gateway_quic port=...` 后 3 秒内按行回复
`ready`。每轮支持初始与恢复两个 QUIC 端口。自动模式在首次呈现后观察 38 秒，强制 UDP 每次成功建立后观察 25 秒，测试探针最多重连一次。

`gateway_frame` 记录媒体读取时间，`gateway_present` 记录 Viewer 的 DisplayPresented 回调时间。
均使用本机 Unix 毫秒。不要将回调间隔解读为物理显示器扫描时间或输入响应延迟。
静止桌面可能自然降低帧率。复测时应保持负载一致，并记录实际使用的传输协议。

## 连接信息中的媒体延迟

Windows Viewer 开启「显示实时连接统计」查看简要数据，在「连接信息」查看明细。Android 在会话工具栏「更多操作」中打开「实时指标」显示浮层，并从同一面板打开「延迟详情」，点「分阶段耗时」展开。读数约每 500 ms 更新，平均值与 P95 按最近 10 秒的有效样本计算。当前媒体读数在 2 秒无新样本后显示 —，平均值仍可保留到窗口到期。RTT 的当前值保留 10 秒。

- 控制心跳测得网络 RTT。客户端声明并由 Host 确认 `media-clock-v1` 后，Host 在请求视频队列统计的 pong-v2 内附加可选的 `VideoQueue.Clock100Ns`，单位为 100 ns，与视频编码前的时间戳及系统音频采集使用相同的单调时钟。未协商时省略该字段，旧端继续使用原有时基。
- 客户端用最近 30 秒内往返时间最短的有效心跳估算时钟偏移，假定上下行用时对称。无有效时钟、负估值或样本过期时显示 —。网络不对称、排队、设备缓冲均会引入误差。
- 视频估值从编码前的 Host 时间戳算到客户端提交画面，加上帧携带的采集耗时。采集可能包含等待桌面更新的时间。排队与传输为扣除编码及收帧至提交耗时后的合计估值。
- 音频估值从源音频时间戳算到首批样本写入，另加 WASAPI 或 AudioTrack 输出队列等待。音画延迟差取音频与最近 250 ms 内最新视频估值之差的绝对值。未测量屏幕发光时间、扬声器实际出声或输入到画面的响应时间。
- 本地回归可运行 `dotnet run --project src/RelaxDesk.Tests -c Release -- --core`，以及 `RelaxDesk.Viewer.exe --statistics-contracts <Host可执行文件> <临时目录>`。Android 在测试会话中检查短按、长按、滚动展开、返回与静音后的读数过期。
