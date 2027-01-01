# 系统音频传输与播放

## 格式和授权

系统音频沿用会话审批和独立音频绑定。Viewer 在支持封装的 libopus 时提议 48 kHz 双声道、20 ms Opus，Host 在授予系统音频权限且本机也有编解码库时回显一个格式标记。无损模式或缺少编解码库时使用原有 PCM16。Windows 和 Android 设置中的音频质量在下次连接生效。

| 模式 | 起始目标 |
| --- | ---: |
| 自动 | Opus 128 kbit/s，Datagram 按现有 QUIC 网络观测调至 64、128 或 192 kbit/s |
| 节省流量 | Opus 64 kbit/s |
| 标准 | Opus 128 kbit/s |
| 高品质 | Opus 256 kbit/s |
| 无损 | PCM16，1,536 kbit/s 原始载荷 |

编码器复用 libopus，和麦克风共用底层封装、分别持有状态。采集输出的 PCM 在发送线程拼成 960 样本帧。静音抑制、设备边界和采集队列丢弃后重置编码器，保留 Host 样本时间戳，首个恢复包标记不连续。可靠流的新 Opus 帧使用 RDO1，限制载荷长度、帧时长、标志、序列和时间戳。PCM 保留 RDA1。

## 选路和拥塞

初始优先使用已通过媒体票据绑定的 QUIC Datagram。音频 RDB1 和视频 RDF1 共用连接，收包端按类型分发。RDB1 头为 32 字节，包含从音频票据派生的流标识、序列、100 ns 时间戳和不连续标志。音频每包一个 Opus 帧，编码器按协商预算减去头部限制载荷。256 kbit/s 档要求至少 768 字节的 Datagram 预算。视频回退后，Viewer 会接管原连接的读取以继续处理音频。

没有可用 Datagram 时，Opus 使用同一媒体连接上的可靠流，或沿用直连 TCP/TLS、Relay 路由。PCM 使用独立 TCP/TLS 附件。Datagram 中断时，现有恢复票据流程建立独立可靠附件，并废弃原 Datagram 的缓存和标识。可靠附件继续承载音频，Host 在 15 秒冷却后试探原 QUIC 连接或已恢复的 QUIC 视频连接。回升使用新票据和流标识，连续通过六个间隔 250 ms、按协商载荷上限发送的探测包后才切换。探测失败保留可靠播放，下一次等待 30 秒，再失败延长至 60 秒。旧流标识的迟到包由分发器淘汰。Datagram 静音期间发送 250 ms 心跳。接收端连续两秒收不到该流的有效包，或发送端持续无法提交时，触发音频独立恢复。

Host 为音频保留少量 MsQuic Datagram 提交配额并启用 Datagram 优先级。可靠流优先级沿用控制高于音频、音频高于文件的顺序。自动音质和 FEC 根据现有 QUIC 视频控制器的连续样本更新，使用连接级丢包和 RTT 趋势。无独立拥塞算法。传输仍由 MsQuic 限速。固定档位保留目标码率，但仍可依路径条件启用 FEC。

## 播放

Datagram 用独立的有界重排队列，启动目标 40 ms，按到达时间差估算抖动并将目标约束在 20–120 ms。接收队列最多 10 帧，200 ms 后可淘汰陈旧帧。短缺口用下一包提供的 Opus FEC 或 PLC，连续大缺口重置并对恢复音频短暂淡入。显式静音及设备边界不填补历史音频。可靠流仍严格检查顺序。Windows 保留 WASAPI、设备重开和基于 Host 样本与本地视频提交的同步决策。独立音频重连继续使用会话原有的视频时钟锚点。Android 共用解码及 Datagram 重排，AudioTrack 使用设备支持的缓冲下限和 40 ms 中较大值。Android 原生库用现有 ABI 打包路径加载。

播放前比较 Host PCM 样本计数与采集时间戳，以及本地 WASAPI IAudioClock 或 Android AudioTrack 的播放位置与设备时间戳。两个时钟各自在自己的单调时域内估计速率。共享线性重采样器用连续的分数样本位置校正双声道 PCM，单时钟估计限制为 ±2,000 ppm。Datagram 放包节奏同时跟踪 Host 时间戳速率，设备切换、静音冲刷及新流会重置估计。设备时间戳暂不可用时用标称播放速率，采集速率校正仍可工作。 [WASAPI 播放时钟](https://learn.microsoft.com/en-us/windows/win32/api/audioclient/nf-audioclient-iaudioclock-getposition) · [Android AudioTrack 时间戳](https://learn.microsoft.com/en-us/dotnet/api/android.media.audiotrack.gettimestamp?view=net-android-37.0)

Windows 会话统计显示音频格式、协议、路径、采样周期内的已交付载荷码率、队列时长、迟到丢弃及恢复次数。Opus 会话同时显示 Host 采集发送队列的深度和淘汰计数。队列时长和音画提交偏差分别反映软件缓冲与时钟估算。真实扬声器输出到屏幕显示的同步与端到端延迟仍需外部测量。

参考 [QUIC Datagram](https://www.rfc-editor.org/rfc/rfc9221.html)、[Opus 包化与 FEC](https://www.rfc-editor.org/rfc/rfc7587.html)、[WebRTC NetEq 播放缓冲](https://webrtc.googlesource.com/src/+/refs/heads/main/modules/audio_coding/neteq/g3doc/index.md)。

### 积压恢复和诊断

接收端淘汰过期或溢出的包时会推进播放序号，避免再为已淘汰的包生成补偿帧。发生淘汰，或连续三个播放时隙的队列比目标和当前帧之和多出至少三帧时，播放器追赶到目标深度，从保留的首个原包重置解码器并淡入。队列中有原包时，连续补偿最多三帧。正常静音期间不会因缺少媒体帧强制重连。

Android 和 Windows 发布版不显示音频 Datagram 的逐项恢复计数。调试时可按以下口径分析当前通道。

- 缺包表示播放时缺失的序号，可能包含迟到的包。本地主动淘汰单独计数。重同步记录积压或连续补偿触发的重新对齐次数。
- 原包解码比例为成功解码的原包帧数除以原包、PLC 和 FEC 帧数之和。该值反映解码器的输入来源，无法证明扬声器实际出声。
- Android Debug 构建的诊断日志可按 `RelaxDeskAudio` 过滤，比较 `dg_lost`、`dg_evicted`、`dg_resync`、`dg_decoded`、`dg_plc` 和 `dg_fec` 的增量。

## 构建和验收

在 Windows x64 完整构建后，可用下列命令复测 30 秒虚拟时钟回放。三组分别设置 0%、3%、10% 的周期性丢包和 0、15、65 毫秒的最大附加抖动。前 25 帧不丢包，后两组额外丢弃第 470–475 帧。每组暂停消费两次，每次 200 毫秒，期间照常收包。测试目录含 Opus 时还会对合成音调进行编解码并检查末段信号。

```powershell
dotnet build src/RelaxDesk.Tests -c Release --artifacts-path build/artifacts/loss-replay
$d = 'build/artifacts/loss-replay/bin/RelaxDesk.Tests/release'
Copy-Item build/opus/codec/opus.dll $d -Force
dotnet "$d/RelaxDesk.Tests.dll" --audio-core-contracts
```

Windows 角色使用已有 `scripts/build-microphone-opus.ps1` 生成 DLL，并用角色打包参数 `-OpusDirectory build/opus/codec` 随对应许可分发。系统音频没有虚拟麦克风驱动前置条件。Android 使用同一份已固定的 Opus 源码，可以分别为 `arm64-v8a` 和 `x86_64` 运行 `scripts/build-android-opus.ps1 -NdkDirectory <NDK> -Abi <ABI>`，随后传入 `-p:RelaxDeskMobileNativeDir=<仓库>/build/android-native`。工具在 PATH 外时传入 `-CMake` 和 `-Ninja`。

复测命令和未测试场景见[系统音频基准](../BENCHMARKS.md#系统音频)。

Android 真机切网、60 分钟漂移采集及外部音画测量见[Android 音频验收](../acceptance/ANDROID-AUDIO-ACCEPTANCE.md)。
