# 弱网快速恢复机制

## 目标与范围

Windows Viewer 在网卡没有报告路由变更、短时断流后仍显示已连接时，也能主动检查视频和控制通道。用户观察到数秒网络异常后画面停顿 10～30 秒。该现象尚未在同条件下复现，无法仅凭 OUT 为零判断是哪一段停滞。静止桌面可以合法地不产生新帧。

## 检测与恢复

复用 Viewer 的 250 ms 轮询和已认证的 ping-v2、pong-v2、keyframe-v2。每次连接独立计时，使用单调时钟。首帧前、暂停、最小化、窗口不可见和已有路由探测期间不启动检测。恢复显示后重新建立基线。原有 UDP 回退、网络变更、定期心跳和认证流程不变。

1. 连续两个采样区间有新画面后突然停顿，或近期有远程输入、持续收帧却没有新画面，达到 500 ms 后发一次专用探测。正常静止时收到快速应答就结束检查，不刷新画面。探测与普通心跳分开匹配，不把额外样本送入自适应画质控制。
2. 收帧仍在前进但没有呈现、Host 报告视频排队，或探测应答耗时达到 750 ms 时，请求关键帧。应答尚未到达时可提前排队一次刷新。限制请求频率，避免恢复时堆积多张大帧。恢复呈现即退出检测。
3. 探测收到慢应答（750 ms 以上），且探测发出后仍未收到新帧时，下一次采样尝试降档。仅适用于已开启自动画质、支持动态设置且没有待确认请求的标准视频。码率减半，帧率取原值的四分之三，最低为 100 kbit/s 和 5 FPS。允许自动降低分辨率时按现有码率档位限制高度。自动调节后 15 秒内不再触发这种快速降档。沿用现有稳定窗口逐步升档，不写入用户偏好。
4. 探测满 5 秒仍无对应应答，且没有收到新帧，交给既有连接恢复流程。沿用证书固定、会话授权、重试预算、取消和输入清理。仅视频停顿不能证明控制连接已断。静止桌面不循环探测。
5. 记录 weak_network 事件、传输方式、呈现停顿时间、收帧与呈现计数。probe_rtt_ms 为探测入队至收到应答的时间，-1 表示尚未收到。gap_ms 包括静止时间。Unresolved 表示已请求刷新但到期未观察到新画面，SlowReply 表示触发降档评估，不保证设置已应用。只记录计数和时序，不记录输入内容。计时粒度受 UI 线程调度影响。

## 在原窗口重连

已建立的 Windows 会话发生可重试的传输故障时，Viewer 保持原主窗口、全屏状态和工具栏。重连提示覆盖视频区域，用户可随时取消。旧连接的按键、剪贴板、声音、文件和图形资源仍按原流程清理。工具栏暂时禁用，视口输入保持关闭。握手成功后继续等待新会话实际显示有效帧，若正在恢复显示器选择，还会等待对应显示代次就绪。认证失败、远端明确终止、用户取消或重试耗尽时退出重连视图。

位图路径保留最后一张已显示的图像。D3D11 路径在媒体线程退出前，从最后提交的解码表面重绘并读取一次，交换链繁忙时重试预算为 40 ms。仅缓存于内存，不读取本机桌面。没有可用表面、窗口遮挡导致读回失败、画面超过 16777216 像素或锁屏控制模式下使用纯色背景。请求动态验证码时清除旧图。辅助显示窗口随旧视频流关闭，重新获得授权后按显示器 ID 和保存的窗口位置尝试恢复。

## Android 连接端

直连时，支持 TCP 视频换流的 Host 会在停帧探测中返回已写入的视频序号。只有控制探测成功、Host 写入进度领先且持续收不到视频时，Android 才请求替换视频连接，保留原控制会话。静止桌面没有新帧时，仅凭静默不会换流。

QUIC 检测到视频帧尾缺失时会请求关键帧。解码队列等待关键帧期间，如果仍收到依赖旧参考帧的数据，会间隔至少一秒重试，避免首次请求丢失后一直等待。

Android 复用上述停帧检测、刷新、自动降档与双通道失联判定。消息在控制写线程重新编号，收到 pong 时先用实际发送序号查回入队序号，专用探测不计入常规自适应样本。系统报告默认网络变更、地址变化或应用回到前台时，优先通过原网络变更探测检查通道。单纯 Wi-Fi 漫游如果没有系统通知，仍可由画面停顿触发探测。RGB 不触发 MediaCodec 重置和快速降档。

- 请求关键帧后再等约 1 秒。如果期间至少收到两帧、呈现计数仍未增加，解码线程在排空输出后复查进度，再清理失效解码器和旧参考链。无新数据时不重置。该动作本身不会禁用 HEVC。
- 可重试的传输故障发生后，尝试用 PixelCopy 读取远程 Surface，最长边不超过 1920 像素，等待预算 120 ms。仅在内存保留，不复制本机界面。锁屏控制、没有有效 Surface 或复制失败时使用原有遮罩。取消、进入后台、请求动态验证码及收到新会话首帧时清除旧图。重连期间阻止输入，恢复后不补发旧触控。
- 进入后台时解绑 Surface 并停止画面停滞判定，既有控制连接仍受传输超时约束。回到前台重新绑定 Surface，收到新帧后才恢复输入。

### Android 验收

```powershell
dotnet run --project src/RelaxDesk.Android.Tests -c Release
python scripts/test-android-emulator.py <APK> --serial <emulator-serial> --adb <adb.exe> --aapt <aapt.exe> --api 36 --video-settings-host <Host.dll> --stall-test
python scripts/test-android-emulator.py <APK> --serial <emulator-serial> --adb <adb.exe> --aapt <aapt.exe> --api 36 --video-settings-host <Host.dll> --rebind-test
```

使用专用 API 36 x86_64 模拟器和 TCP 测试 APK。回环转发器只暂停该合成 Host 的 TCP 数据转发，不修改系统网络。第一轮暂停 3 秒，验证刷新后原会话重新呈现；第二轮暂停 8 秒，验证触发重连、冻结画面、设备身份一致、只重连认证以及再次呈现。随后短暂打开系统设置并返回，核对 MediaCodec 重新配置且会话未再次重连。测试端配置较大接收缓冲以减少 Host 写超时的影响，结果不等价于实际无线链路。真机另测 Wi-Fi 漫游、蜂窝切换、前后台切换、触控拖动时断流、用户取消和锁屏。使用带原生库的包另测 QUIC。

## 验收

在仓库根目录执行以下命令。专项测试包括模拟时钟和本机明文 TCP 消息回环，不测真实网络时延。

```powershell
dotnet run --project src/RelaxDesk.Tests -- --weak-network-recovery
dotnet build src/RelaxDesk.Viewer
$viewer = (Resolve-Path src/RelaxDesk.Viewer/bin/Debug/net11.0-windows/RelaxDesk.Viewer.exe).Path
& $viewer --reconnect-view-contracts
& $viewer --reconnect-gpu-contracts
dotnet build src/RelaxDesk.Host
$hostApp = (Resolve-Path src/RelaxDesk.Host/bin/Debug/net11.0-windows/RelaxDesk.Host.exe).Path
dotnet run --project src/RelaxDesk.Tests -- --relay-direct-control-wpf-reconnect $hostApp $viewer
& ./src/RelaxDesk.Viewer/bin/Debug/net11.0-windows/RelaxDesk.Viewer.exe --automatic-quality-contracts src/RelaxDesk.Viewer/obj/stall-fixtures
```

GPU 测试需要可用的原生图形库和硬件 H.264 编解码。回环重连测试使用 RGB 画面，主动中断两条控制路径，检查冻结画面、原窗口、工具栏和新连接的媒体恢复。双机手动补测全屏、混合 DPI、多显示器授权变化、验证码、锁屏、取消和远端结束；确认断网期间的按键与点击没有送到新会话。

用[弱网测试指南](WEAK-NETWORK-TESTING.md)的双机环境，在隔离测试链路上分别测试直连 TCP、自动模式和实际 QUIC。保持窗口前台，连续滚动带时间标记的内容。每轮稳定 12 秒，分别双向断流 0.5、1、3、5、10 秒，恢复后继续 20 秒。补测只中断视频、持续丢包 10%、30 降至 2 Mbit/s、静止桌面、最小化和手动断开。分别记录连接建立和故障时的实际路径。每组至少 20 轮，报告中位数、P95、失败次数和误重连次数。

用整形器恢复放行时刻作为起点，记录首个新画面和首次输入产生可见响应的时间。Viewer 日志只能测量观察到的间隙，不能替代外部恢复时刻。目标为 0.5～1 秒断流后额外等待不超过 500 ms，3 秒后 1 秒，5 秒后 1.5 秒，10 秒后 2 秒。上述目标尚未通过物理验收。与 MSTSC 对照时保持机器、分辨率、线路和负载一致。

## 三项优化与传输边界（2026-12-12）

### P1 识别视频单独停滞

在已有停帧探测上，协商了 `tcp-video-rebind-v1` 的 Windows 直连会话会在专用 ping 的 Text 携带能力名。Host 校验完整请求和控制序号，在对应 pong 的 Text 返回最后一次完整写出的帧序号。它代表写入进度，不能证明对端已收帧。普通心跳、旧端和静止桌面仍走原逻辑。

若写出序号领先 Viewer 实收序号，先请求关键帧。从探测发出算起满 2 秒仍未收帧且已获得领先证据，触发 Rebind。收到新帧、控制探测无应答或仅呈现卡住时不执行这次换流。控制和视频一起失联仍按上面的 5 秒规则处理。计时从采样和探测开始，不等于网络恢复后的实际延迟。

### P2 让画面模式与传输选择分开

| 画面 | TCP/TLS | QUIC 数据报 | 切换首帧 |
| --- | --- | --- | --- |
| H.264 / H.265 | 支持 | 支持 | 关键帧 |
| Windows H.264 4:4:4 | 支持 | 支持，仍需两端 FFmpeg 和 Host 策略允许 | 关键帧 |
| Windows / Android RGB | 整帧、分块，可协商差分 | 整帧、独立分块 | 不依赖旧帧 |

建议先选自动。直连有可用 QUIC 时尝试 UDP，保留已有 TCP 回退。Windows 直连强制 UDP 没有备用通道，不通或超过大小限制时可能结束连接。设备中继仍按已有路径协商。Android 原画需要原生 QUIC 支持和可用候选地址。只有确定不协商 UDP 或直连迁移的可靠路径才请求 RGB 差分，自动模式协商过 UDP 后回退 TCP 也不会临时开启差分。需要差分时可明确选择 TCP。

数据报帧上限 8 MiB，包含头和元数据。丢分片时整帧作废。未追上发送进度时，心跳不再无限延长 3 秒无完整帧的等待。自动模式可以回退 TCP。Host 在单个分片连续 750 ms 无法进入发送队列时尝试回退，已进入队列的分片不累计这段时间。选中备用路径后取消旧 UDP 写入，超大帧改走 TCP 时单独计时。大幅变化的高分辨率 RGB 可能频繁回退，弱网下应与标准视频对测。Viewer 的 adaptive_path 日志记录 requested、fallback、video_path 和 control_path，weak_network 记录故障时的实际传输。请同时核对工具栏编码，避免把编码回退误判为传输回退。

### P3 保留原控制连接并独立换流

首版限已通过密码与设备认证、有附件路由、无 QUIC 或直连迁移竞争路径的 Windows 直连 TCP 会话，每连接一次。锁屏、旧版、Android、未协商该能力的会话保留现有恢复路径。视频仍有进度的严重积压、完全收不到探测应答、已经切换过一次等情形不保证可单独换流。

1. Viewer 通过已认证控制流发送带能力名的 keyframe-v2。Host 签发 5 秒有效的一次性票据，在同序号 tcp-video-offer-v1 中交付。Viewer 拒绝无请求、错序和重复应答。
2. 新视频连接沿用证书固定与 media-v2 绑定。Host 仅在验证成功后切换，清空 RGB 参考，等待独立帧。绑定期间控制读循环等待握手，Viewer 预算 4 秒，Host 预算 5 秒。
3. Viewer 停止旧流读取，要求新流第一帧序号递增且能独立解码，首帧等待上限 5 秒。接收端单读者完成切换，旧帧不能再进入新流。失败交给原有会话错误处理，认证失败不作为可重试网络错误。没有跳过原 TCP 流中的任意字节，也不重放输入。

### 本机复测

先构建本页所列 Host、Viewer 和原生模块，确保 Host 可找到项目配套 FFmpeg，或将 RELAXDESK_FFMPEG_444 指向该可执行文件。

```powershell
dotnet run --project src/RelaxDesk.Tests -- --weak-network-recovery
$hostApp = (Resolve-Path src/RelaxDesk.Host/bin/Debug/net11.0-windows/RelaxDesk.Host.exe).Path
foreach ($mode in 'rebind','rgb-udp','444-udp','rgb-fallback','444-fallback') {
    dotnet run --project src/RelaxDesk.Smoke -- $hostApp --direct-quic-reconnect $mode
    if ($LASTEXITCODE) { throw "Failed $mode" }
}
```

本机合成桌面测试使用固定证书、临时口令与显式测试审批。rebind 主动请求新通道并在原控制连接确认 pong。两个 udp 用例检查实际收到的首帧编码和 UDP 传输，两个 fallback 用例在首帧后丢弃全部 UDP 包并检查 TCP 首帧，不覆盖完整显示、持续吞吐和真实干扰。双机验收还需覆盖四种模式、视频单向黑洞、仅控制可用、票据过期、切换时锁屏、二次中断和超大 RGB 帧。

## Windows 强制 UDP 与自动模式

强制 UDP 在媒体静默 3 秒后通过控制通道请求关键帧，保留同一条 QUIC 连接再等待最多 5 秒。
有效空闲心跳仍按正常静默窗口续期，调用方取消立即生效。若对端提前断开，Viewer 仍按照经过身份校验的重连策略处理，保留 UDP 视频要求。
解码器持续收到无法解码的依赖帧时，每秒最多再请求一次关键帧。自动模式保留原本的 3 秒切换条件，可在 TCP 视频可用期间另行协商 QUIC。

2026-12-12 在 .2 → .4 → .3 的 N11 测试中，两次自动模式均收到 UDP、TCP、再回到 UDP 的完整视频帧。
强制 UDP 分别观察到原连接恢复、对端关闭后重新认证连接。后者恢复较慢，尚未达到 3 秒断流后额外等待 1 秒以内的目标。
这些数据来自专门构建的 Windows Viewer 和现有 Host，未测试 Android、其他编码组合及输入可用性。
